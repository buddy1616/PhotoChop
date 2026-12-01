using System.Runtime.InteropServices;
using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public static bool CanCompositeOnGpu(Document document) => GpuIneligibilityReason(document) is null;

    public static string? GpuIneligibilityReason(Document document)
    {
        if ((long)document.Width * document.Height < 1_000_000) return "document below GPU size threshold";
        if (document.Floating is not null) return "floating selection";
        if (document.Color.Mode == ChannelColorMode.Grayscale) return "grayscale document";
        if (document.Color.Mode == ChannelColorMode.Cmyk && document.IccProfile is not null)
            return "ICC-profiled CMYK document";
        int leaves = 0;
        string? reason = Check(document.Layers);
        return reason ?? (leaves < 2 ? "fewer than two eligible render layers" : null);

        string? Check(Layer[] layers)
        {
            foreach (var layer in layers)
            {
                if (!layer.Visible || layer.Opacity == 0) continue;
                if (layer.Clipped) return "clipping stack";
                if (layer.Kind == LayerKind.Effect) return "adjustment layer";
                if (layer.Kind != LayerKind.Group || !CanDrawGroupDirectly(layer)) leaves++;
                else if (Check(layer.Children) is { } childReason) return childReason;
            }
            return null;
        }
    }

    // An isolated group can be prepared on the CPU without reading the GPU backdrop.
    private static bool CanDrawGroupDirectly(Layer layer) =>
        layer.Placement == new Placement() && SpatialMatrix(layer) == SKMatrix.Identity &&
        (layer.Mask is null || !layer.MaskEnabled) && !ActiveVectorMask(layer.VectorMask) &&
        (!layer.TransformsEnabled || !layer.Effects.Any(ProcessesPixels)) &&
        (layer.TransformsEnabled ? CommandEngine.EffectiveBlend(layer) : layer.Blend) == Blend.Normal;

    /// <summary>Uses the caller's current, thread-affine OpenGL context. The caller owns that context.</summary>
    public GpuCompositor CreateGpuCompositor(GRContext context) => new(this, context);

    public sealed class GpuCompositor : IDisposable
    {
        private readonly SkiaRenderer renderer;
        private readonly GRContext context;
        private readonly FrameImageCache textures = new(96L * 1024 * 1024);

        internal GpuCompositor(SkiaRenderer renderer, GRContext context)
        {
            this.renderer = renderer;
            this.context = context;
            context.SetResourceCacheLimit(160L * 1024 * 1024);
        }

        public Pixels? Composite(Document document, Action<SKSurface, RenderDiagnostics>? measureExecution = null)
        {
            var diagnostics = renderer.Diagnostics;
            using var timing = diagnostics?.Measure("GPU document composite (CPU wall time)");
            if (!CanCompositeOnGpu(document)) return null;
            if (context.IsAbandoned) throw new InvalidOperationException("Skia lost the OpenGL context.");
            if (Math.Max(document.Width, document.Height) > context.MaxRenderTargetSize) return null;
            var region = new Area(0, 0, document.Width, document.Height);
            var info = new SKImageInfo(region.Width, region.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(context, true, info);
            if (surface is null) return null;
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            foreach (var layer in document.Layers) DrawLayer(layer, SKMatrix.Identity);
            if (diagnostics is not null) measureExecution?.Invoke(surface, diagnostics);
            var pixels = ReadIntoArray(region.Width, region.Height, (target, address) =>
            {
                long start = diagnostics is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
                bool read = surface.ReadPixels(target, address, target.RowBytes, 0, 0);
                diagnostics?.RecordElapsed("GPU readback (includes flush and GPU wait)", start,
                    read ? (long)target.RowBytes * target.Height : 0);
                return read;
            });
            if (diagnostics is not null)
            {
                context.GetResourceCacheUsage(out _, out long skiaBytes);
                diagnostics.GpuMemory(textures.Bytes, skiaBytes);
            }
            return pixels;

            void DrawLayer(Layer layer, SKMatrix parent)
            {
                if (!layer.Visible || layer.Opacity == 0) return;
                if (layer.Kind != LayerKind.Group || !CanDrawGroupDirectly(layer))
                {
                    renderer.Draw(canvas, layer, region, parent, DrawGpuFrame);
                    return;
                }
                using var timing = renderer.MeasureLayer(layer);
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha(Byte(layer.Opacity * layer.FillOpacity)) };
                bool isolate = !IsPassThroughGroup(layer);
                if (isolate) canvas.SaveLayer(paint);
                var world = SKMatrix.Concat(parent, LayerMatrix(layer, !layer.TransformsEnabled));
                foreach (var child in layer.Children) DrawLayer(child, world);
                if (isolate) canvas.Restore();
            }

            void DrawGpuFrame(SKCanvas target, Frame frame, SKPaint? paint) =>
                textures.Use(frame.Pixels, Upload, image =>
                {
                    using var timing = diagnostics?.Measure("GPU DrawImage submission (CPU)");
                    target.DrawImage(image, frame.X, frame.Y, new SKSamplingOptions(SKFilterMode.Linear), paint);
                }, diagnostics, "GPU texture cache");
        }

        private SKImage Upload(Pixels pixels)
        {
            var diagnostics = renderer.Diagnostics;
            using var image = CreateFrameImage(pixels);
            long start = diagnostics is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            var texture = image.ToTextureImage(context) ??
                throw new InvalidOperationException("Skia could not upload a layer texture.");
            diagnostics?.RecordElapsed("GPU texture upload call (CPU)", start, pixels.Rgba.LongLength);
            return texture;
        }

        public void Dispose()
        {
            textures.Dispose();
            renderer.Diagnostics?.GpuMemory(0, 0);
        }
    }

    private static Pixels ReadIntoArray(int width, int height, Func<SKImageInfo, IntPtr, bool> read)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var bytes = GC.AllocateUninitializedArray<byte>(checked(info.RowBytes * height));
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            if (!read(info, pinned.AddrOfPinnedObject()))
                throw new InvalidOperationException("Could not read the composited image.");
            return new(width, height, bytes);
        }
        finally { pinned.Free(); }
    }

    private static SKImage CreateFrameImage(Pixels pixels)
    {
        using var bitmap = Bitmap(pixels);
        // Let Skia share the native pixels with the image instead of cloning the bitmap again.
        bitmap.SetImmutable();
        return SKImage.FromBitmap(bitmap);
    }

    private sealed class FrameImageCache(long capacity) : IDisposable
    {
        private sealed record Entry(Pixels Source, SKImage Image, long Bytes);
        private readonly LinkedList<Entry> order = new();
        private readonly Dictionary<Pixels, LinkedListNode<Entry>> lookup = new(ReferenceEqualityComparer.Instance);
        private long bytes;

        public long Bytes => bytes;

        public void Use(Pixels pixels, Func<Pixels, SKImage> make, Action<SKImage> draw,
            RenderDiagnostics? diagnostics, string metric)
        {
            long size = pixels.Rgba.LongLength;
            if (size > capacity)
            {
                diagnostics?.Count(metric + " miss (over budget)");
                using var image = make(pixels);
                draw(image);
                return;
            }
            lock (order)
            {
                if (!lookup.TryGetValue(pixels, out var node))
                {
                    diagnostics?.Count(metric + " miss");
                    while (bytes + size > capacity)
                    {
                        diagnostics?.Count(metric + " eviction", order.Last!.Value.Bytes);
                        RemoveOldest();
                    }
                    node = order.AddFirst(new Entry(pixels, make(pixels), size));
                    lookup.Add(pixels, node);
                    bytes += size;
                }
                else
                {
                    diagnostics?.Count(metric + " hit");
                    order.Remove(node);
                    order.AddFirst(node);
                }
                draw(node.Value.Image);
            }
        }

        private void RemoveOldest()
        {
            var item = order.Last!.Value;
            order.RemoveLast();
            lookup.Remove(item.Source);
            bytes -= item.Bytes;
            item.Image.Dispose();
        }

        public void Dispose()
        {
            lock (order)
                while (order.Count > 0) RemoveOldest();
        }
    }
}
