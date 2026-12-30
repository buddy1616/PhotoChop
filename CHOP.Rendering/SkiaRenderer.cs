using System.Buffers.Binary;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

/// <summary>CPU renderer with immutable input snapshots and a weakly keyed operation cache.</summary>
public sealed partial class SkiaRenderer : IRasterBackend
{
    private sealed record Frame(Pixels Pixels, int X = 0, int Y = 0);
    private sealed record Evaluation(Frame Frame, Effect Effect, Evaluation? Input, int X, int Y, bool FixedBounds = false);
    private const long EffectCacheBudget = 64 * 1024 * 1024;

    private sealed class Evaluations
    {
        public readonly List<Evaluation> Nodes = [];
        public Evaluation? IsolatedGlow;
    }

    private static readonly Lazy<SKRuntimeEffect> addBlend = new(() =>
    {
        var effect = SKRuntimeEffect.CreateBlender("""
            half4 main(half4 src, half4 dst) {
                half overlap = src.a * dst.a;
                half3 add = min(src.rgb * dst.a + dst.rgb * src.a, half3(overlap));
                half3 rgb = src.rgb * (1 - dst.a) + dst.rgb * (1 - src.a) + add;
                return half4(rgb, src.a + dst.a - overlap);
            }
            """, out var error);
        return effect ?? throw new InvalidOperationException(error);
    });

    private readonly ConditionalWeakTable<Pixels, Evaluations> evaluations = new();
    private static readonly Pixels EmptyGeneratedRaster = new(1, 1, new byte[4]);
    private readonly ConditionalWeakTable<Layer, Pixels> vectors = new();
    private readonly ConditionalWeakTable<RichText, RichTextRaster> textRasters = new();
    private readonly ConditionalWeakTable<Pixels, ConditionalWeakTable<AlphaMask, MaskRaster>> maskedRasters = new();
    private readonly ConditionalWeakTable<Layer, GroupRaster> groupRasters = new();

    private sealed class RichTextRaster
    {
        public Pixels? Value;
        public double Size;
    }

    private sealed class MaskRaster
    {
        public Frame? Value;
        public int X, Y;
    }

    private sealed class GroupRaster
    {
        public WeakReference<Pixels>? Value;
        public Area Region;
        public SKMatrix World;
        public ColorSettings? Precision;
        public int X, Y;
    }

    private Pixels TextRaster(Layer layer)
    {
        if (layer.Typography is not { } rich) return vectors.GetValue(layer, Rasterize);
        var cached = textRasters.GetOrCreateValue(rich);
        lock (cached)
        {
            if (cached.Value is null || cached.Size != layer.Size)
                (cached.Value, cached.Size) = (RasterizeRichText(layer, rich), layer.Size);
            return cached.Value!;
        }
    }

    private Frame MaskedRaster(Frame frame, AlphaMask mask)
    {
        var cached = maskedRasters.GetOrCreateValue(frame.Pixels).GetOrCreateValue(mask);
        lock (cached)
        {
            if (cached.Value is null || cached.X != frame.X || cached.Y != frame.Y)
            {
                cached.Value = ApplyMask(frame, mask);
                (cached.X, cached.Y) = (frame.X, frame.Y);
            }
            return cached.Value;
        }
    }

    public Pixels DecodePng(byte[] data) => DecodeImage(data, pngOnly: true);

    public Pixels DecodeImage(byte[] data) => DecodeImage(data, pngOnly: false);

    private static Pixels DecodeImage(byte[] data, bool pngOnly)
    {
        if (!pngOnly && ExtendedImageDecoder.IsSupported(data)) return ExtendedImageDecoder.Decode(data);
        using var codec = SKCodec.Create(new SKMemoryStream(data)) ?? throw new InvalidDataException("Invalid image data.");
        if (codec.EncodedFormat != SKEncodedImageFormat.Png &&
            (pngOnly || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp or SKEncodedImageFormat.Ico)))
            throw new InvalidDataException(pngOnly ? "Expected PNG data." : "Choose a PNG, JPEG, WebP, or ICO image.");
        Format.Dimensions(codec.Info.Width, codec.Info.Height);
        return ReadIntoArray(codec.Info.Width, codec.Info.Height, (info, address) =>
        {
            var result = codec.GetPixels(info, address);
            if (result != SKCodecResult.Success) throw new InvalidDataException($"Image decode failed: {result}.");
            return true;
        });
    }

    public byte[] EncodePng(Pixels pixels, double? pixelsPerInch = null)
    {
        using var bitmap = Bitmap(pixels);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidDataException("PNG encoding failed.");
        var png = data.ToArray();
        if (pixelsPerInch is not { } ppi) return png;
        const int afterHeader = 33;
        const int chunkLength = 21;
        var output = new byte[png.Length + chunkLength];
        png.AsSpan(0, afterHeader).CopyTo(output);
        var chunk = output.AsSpan(afterHeader, chunkLength);
        BinaryPrimitives.WriteInt32BigEndian(chunk, 9);
        "pHYs"u8.CopyTo(chunk[4..]);
        uint resolution = checked((uint)Math.Round(ppi / .0254));
        BinaryPrimitives.WriteUInt32BigEndian(chunk[8..], resolution);
        BinaryPrimitives.WriteUInt32BigEndian(chunk[12..], resolution);
        chunk[16] = 1;
        uint checksum = uint.MaxValue;
        foreach (byte value in chunk[4..17])
        {
            checksum ^= value;
            for (int bit = 0; bit < 8; bit++)
                checksum = (checksum >> 1) ^ ((checksum & 1) == 0 ? 0 : 0xEDB88320u);
        }
        BinaryPrimitives.WriteUInt32BigEndian(chunk[17..], ~checksum);
        png.AsSpan(afterHeader).CopyTo(output.AsSpan(afterHeader + chunkLength));
        return output;
    }

    private volatile RenderDiagnostics? diagnostics;
    public RenderDiagnostics? Diagnostics { get => diagnostics; set => diagnostics = value; }

    public Pixels Composite(Document document)
    {
        document = PrepareEmitters(document);
        using var timing = Diagnostics?.Measure("CPU document composite");
        document = ResolveDocumentLighting(ResolveFloating(document));
        if (document.IccProfile is { } profile && CompositeCmyk(document) is { Native: { } native } ink)
        {
            using var transform = CmykProfile.Open(profile);
            if (transform is not null) return ConvertCmyk(ink, native, transform);
        }
        var composite = CompositeRegion(ProfiledLayers(document), new Area(0, 0, document.Width, document.Height));
        return document.Color.Mode == ChannelColorMode.Grayscale ? ViewComponent(composite, ColorComponent.Gray, opaque: false) : composite;
    }

    private Pixels CompositeRegion(Layer[] layers, Area region, ColorSettings? precision = null)
    {
        using var bitmap = Surface(region.Width, region.Height, precision);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-region.X, -region.Y);
        DrawTier(bitmap, canvas, layers, region, SKMatrix.Identity, precision);
        canvas.Flush();
        return Unpremultiply(bitmap, precision);
    }

    private void DrawTier(SKBitmap? surface, SKCanvas canvas, ReadOnlySpan<Layer> layers, Area region, SKMatrix parent, ColorSettings? precision = null)
    {
        int start = 0;
        while (start < layers.Length)
        {
            int end = start + 1;
            while (end < layers.Length && layers[end].Clipped) end++;
            var basis = layers[start];
            if (end == start + 1 || basis.Kind == LayerKind.Effect)
                DrawUnclippedTier(surface, canvas, layers.Slice(start, end - start), region, parent, precision);
            else
                DrawClippingStack(canvas, layers.Slice(start, end - start), region, parent, precision);
            start = end;
        }
    }

    private void DrawUnclippedTier(SKBitmap? surface, SKCanvas canvas, ReadOnlySpan<Layer> layers, Area region, SKMatrix parent,
        ColorSettings? precision = null, bool withinClippingStack = false)
    {
        foreach (var layer in layers)
        {
            if (!layer.Visible || layer.Opacity == 0) continue;
            if (IsPassThroughGroup(layer, withinClippingStack))
            {
                var world = SKMatrix.Concat(parent, LayerMatrix(layer, !layer.TransformsEnabled));
                DrawTier(surface, canvas, layer.Children, region, world, precision);
                continue;
            }
            if (layer.Kind != LayerKind.Effect) { Draw(canvas, layer, region, parent, precision: precision); continue; }
            if (!layer.TransformsEnabled) continue;
            using var timing = MeasureLayer(layer);
            var mode = CommandEngine.EffectiveBlend(layer);
            if (mode == Blend.Normal && !layer.Effects.Any(ProcessesPixels)) continue;
            canvas.Flush();
            var original = Unpremultiply(surface!, precision);
            var evaluated = Evaluate(original, layer.Effects, region.X, region.Y);
            bool toneOnly = mode == Blend.Normal &&
                layer.Effects.Where(ProcessesPixels).All(effect => effect.Kind is EffectKind.Burn or EffectKind.Dodge);
            if (mode == Blend.Normal && layer.Opacity == 1 && layer.FillOpacity == 1 &&
                (!layer.MaskEnabled || layer.Mask is null) && !ActiveVectorMask(layer.VectorMask) &&
                evaluated.X == region.X && evaluated.Y == region.Y &&
                evaluated.Pixels.Width == region.Width && evaluated.Pixels.Height == region.Height)
            {
                using var adjusted = RasterBitmap(evaluated.Pixels, precision);
                using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
                canvas.DrawBitmap(adjusted, region.X, region.Y, replace);
                continue;
            }
            var maskMatrix = SKMatrix.Concat(parent, SpatialMatrix(layer));
            if (!maskMatrix.TryInvert(out var inverse)) continue;
            using var vectorCoverage = VectorCoverage(layer.VectorMask, region, maskMatrix);
            var bytes = original.Rgba;
            PixelBuffer? working = precision is null ? null : new(region.Width, region.Height, precision);
            working?.Copy(original, 0, 0, region.Width * region.Height);
            for (int y = 0; y < region.Height; y++)
            for (int x = 0; x < region.Width; x++)
            {
                double mix = layer.Opacity * layer.FillOpacity * (vectorCoverage is null ? 1 : vectorCoverage.GetPixel(x, y).Alpha / 255d);
                int wx = x + region.X, wy = y + region.Y;
                if (layer.MaskEnabled && layer.Mask is { } mask)
                {
                    var point = inverse.MapPoint(wx + .5f, wy + .5f);
                    int mx = (int)Math.Floor(point.X), my = (int)Math.Floor(point.Y);
                    mix *= mask.At(mx, my) / 255d;
                }
                if (mix == 0) continue;
                int dst = (y * region.Width + x) * 4;
                if (toneOnly && working is null)
                {
                    var adjustedBytes = evaluated.Pixels.Rgba;
                    for (int c = 0; c < 3; c++)
                        bytes[dst + c] = (byte)Math.Round(bytes[dst + c] + (adjustedBytes[dst + c] - bytes[dst + c]) * mix);
                    continue;
                }
                int sx = wx - evaluated.X, sy = wy - evaluated.Y;
                bool inside = sx >= 0 && sy >= 0 && sx < evaluated.Pixels.Width && sy < evaluated.Pixels.Height;
                int src = inside ? (sy * evaluated.Pixels.Width + sx) * 4 : 0;
                if (working is not null)
                {
                    var backdrop = PixelBuffer.Get(original, dst / 4);
                    var foreground = inside ? PixelBuffer.Get(evaluated.Pixels, src / 4) : default;
                    double added = foreground.A * mix, kept = backdrop.A * (1 - mix), total = added + kept;
                    var blended = backdrop.A == 0 ? foreground : BlendRgb(backdrop, foreground, mode);
                    double Channel(double b, double f) => (b * kept + f * added) / total;
                    working.Set(dst / 4, total == 0 ? default :
                        new(Channel(backdrop.R, blended.R), Channel(backdrop.G, blended.G), Channel(backdrop.B, blended.B), total));
                    continue;
                }
                var adjusted = evaluated.Pixels.Rgba;
                double addition = inside ? adjusted[src + 3] / 255d * mix : 0;
                double retained = bytes[dst + 3] / 255d * (1 - mix);
                double alpha = addition + retained;
                var sourceColor = PixelBuffer.Get(evaluated.Pixels, src / 4);
                var blendedColor = inside && bytes[dst + 3] != 0
                    ? BlendRgb(PixelBuffer.Get(original, dst / 4), sourceColor, mode)
                    : sourceColor;
                bytes[dst] = alpha == 0 ? (byte)0 : Mix(bytes[dst], Byte(blendedColor.R), retained, addition, alpha);
                bytes[dst + 1] = alpha == 0 ? (byte)0 : Mix(bytes[dst + 1], Byte(blendedColor.G), retained, addition, alpha);
                bytes[dst + 2] = alpha == 0 ? (byte)0 : Mix(bytes[dst + 2], Byte(blendedColor.B), retained, addition, alpha);
                bytes[dst + 3] = Byte(alpha);
            }
            using var result = RasterBitmap(working?.Finish() ?? original, precision);
            using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
            canvas.DrawBitmap(result, region.X, region.Y, paint);
        }
    }

    private RenderDiagnostics.Measurement? MeasureLayer(Layer layer)
    {
        var collector = Diagnostics;
        return collector?.Measure($"Layer {layer.Name} [{layer.Id}] (inclusive CPU wall time)");
    }

    private void Draw(SKCanvas canvas, Layer layer, Area region, SKMatrix parent,
        Action<SKCanvas, Frame, SKPaint?>? drawLeaf = null, ColorSettings? precision = null,
        Func<SKCanvas, Layer, Effect[], Area?, SKPaint, Effect?, bool>? drawEffects = null)
    {
        if (!layer.Visible || layer.Opacity == 0 || layer.Kind == LayerKind.Effect) return;
        if (LayerData.HasCodes(layer) && (!layer.TransformsEnabled || DataReplicator(layer, layer.Effects) is null))
            layer = boundText.GetValue(layer, item => LayerData.Bind(item, null));
        if (layer.Kind == LayerKind.Group && layer.DataObjects is { Length: > 0 } &&
            (!layer.TransformsEnabled || DataReplicator(layer, layer.Effects) is null))
            layer = boundText.GetValue(layer, item => BindDataTree(item, null, [], root: true));
        if (layer.PuppetPart?.Mesh is not null) layer = DeformPuppetArtwork(layer);
        using var timing = MeasureLayer(layer);
        bool bypass = !layer.TransformsEnabled;
        var world = SKMatrix.Concat(parent, LayerMatrix(layer, bypass));
        if (layer.RasterGrid is { } grid) world = SKMatrix.Concat(world, ToSkia(grid));
        var blend = bypass ? layer.Blend : CommandEngine.EffectiveBlend(layer);
        Effect[] effects = bypass ? [] : layer.Effects;
        if (layer.Kind == LayerKind.Fill) effects = effects.Where(effect => effect.Kind != EffectKind.Transform).ToArray();
        var glow = effects.LastOrDefault(ProcessesPixels);
        if (glow is { Kind: EffectKind.Glow, Alignment: StrokeAlignment.Outside, Mode: not Blend.Normal })
            effects = effects.Where(effect => !ReferenceEquals(effect, glow)).ToArray();
        else glow = null;
        using var blender = CreateBlender(blend);
        double opacity = layer.Opacity * layer.VideoGain * (layer.Kind == LayerKind.Group ? layer.FillOpacity : 1);
        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha(Byte(opacity)),
            BlendMode = ToSkiaBlend(blend)
        };
        if (precision is not null) paint.ColorF = new SKColorF(1, 1, 1, (float)opacity);
        if (blender is not null) paint.Blender = blender;
        drawLeaf ??= precision is null ? DrawFrame : DrawNativeFrame;

        void DrawStyled(Frame frame)
        {
            if (glow is not null)
            {
                using var glowBlender = CreateBlender(glow.Mode, glow.ProfiledCmykStyle);
                using var glowPaint = new SKPaint { Color = SKColors.White.WithAlpha(Byte(opacity)), BlendMode = ToSkiaBlend(glow.Mode) };
                if (precision is not null) glowPaint.ColorF = new SKColorF(1, 1, 1, (float)opacity);
                if (glowBlender is not null) glowPaint.Blender = glowBlender;
                drawLeaf(canvas, EvaluateIsolatedGlow(frame, glow), glowPaint);
            }
            drawLeaf(canvas, frame, paint);
        }

        bool DrawScalableText()
        {
            if (layer.Kind != LayerKind.Text || layer.Pixels is not null || layer.PixelShifts.Length != 0 ||
                layer.Typography?.Warp is { Style: not TextWarpStyle.None } ||
                layer.MaskEnabled && layer.Mask is not null || ActiveVectorMask(layer.VectorMask) ||
                layer.FillOpacity != 1 || glow is not null || effects.Any(ProcessesPixels)) return false;
            var matrix = canvas.TotalMatrix;
            if (matrix.ScaleX * matrix.ScaleX + matrix.SkewY * matrix.SkewY <= 1.001f &&
                matrix.ScaleY * matrix.ScaleY + matrix.SkewX * matrix.SkewX <= 1.001f) return false;
            int restore = canvas.SaveCount;
            canvas.Save();
            try
            {
                if (opacity != 1 || blend != Blend.Normal) canvas.SaveLayer(paint);
                canvas.Translate(layer.RasterX, layer.RasterY);
                if (layer.Typography is { } typography) DrawRichTextPicture(canvas, layer, typography);
                else RasterizePlainText(layer, canvas);
            }
            finally { canvas.RestoreToCount(restore); }
            return true;
        }

        var spatial = SpatialMatrix(layer);
        if (spatial != SKMatrix.Identity)
        {
            if (!parent.TryInvert(out var parentInverse)) return;
            var projection = SKMatrix.Concat(parent, SKMatrix.Concat(spatial, parentInverse));
            if (layer.Kind != LayerKind.Group)
            {
                var projected = SKMatrix.Concat(projection, world);
                var projectedFill = layer.Kind == LayerKind.Fill ? FillBounds(region, projected) : (Area?)null;
                canvas.Save();
                try
                {
                    canvas.Concat(projected);
                    if (DrawScalableText()) return;
                    if (drawEffects?.Invoke(canvas, layer, effects, projectedFill, paint, glow) == true) return;
                    if (PrepareLayer(layer, effects, precision, projectedFill, LayoutRotation(layer, canvas.TotalMatrix)) is { } frame) DrawStyled(frame);
                }
                finally { canvas.Restore(); }
                return;
            }
            var unprojected = layer with { Transform = layer.Transform with { Warp = null }, ImagePlacement = null };
            if (CanProjectTextGroup(layer, projection))
            {
                Draw(canvas, unprojected, region, SKMatrix.Concat(projection, parent), precision: precision);
                return;
            }
            if (!projection.TryInvert(out var inverse)) return;
            var neutral = unprojected with { Opacity = 1, FillOpacity = 1, Blend = Blend.Normal,
                Effects = layer.Effects.Where(effect => effect.Kind != EffectKind.BlendMode).ToArray() };
            var sourceBounds = SKRect.Create(region.X, region.Y, region.Width, region.Height);
            var visible = inverse.MapRect(SKRect.Create(region.X, region.Y, region.Width, region.Height));
            var regionToDraw = visible;
            if (projection.Persp0 == 0 && projection.Persp1 == 0)
            {
                double width = Math.Ceiling(visible.Right) - Math.Floor(visible.Left);
                double height = Math.Ceiling(visible.Bottom) - Math.Floor(visible.Top);
                if (width > Format.MaxDimension || height > Format.MaxDimension || width * height > Format.MaxPixels)
                    regionToDraw.Intersect(sourceBounds);
                if (regionToDraw.IsEmpty) return;
            }
            else regionToDraw = sourceBounds;
            var local = EnclosingPixels(regionToDraw);
            using var output = Surface(local.Width, local.Height, precision);
            using var drawing = new SKCanvas(output);
            drawing.Clear(SKColors.Transparent);
            drawing.Translate(-local.X, -local.Y);
            Draw(drawing, neutral, local, parent, precision: precision);
            drawing.Flush();
            using var image = SKImage.FromBitmap(output);
            canvas.Save();
            canvas.Concat(projection);
            canvas.DrawImage(image, local.X, local.Y, new SKSamplingOptions(SKFilterMode.Linear), paint);
            canvas.Restore();
            return;
        }

        if (layer.Kind == LayerKind.Group && TryDrawPlacedGroup(canvas, layer, region, parent, paint, precision)) return;

        if (layer.Kind == LayerKind.Group)
        {
            if (glow is null && TryDrawGroupSurface(canvas, layer, effects, region, world, paint, precision)) return;
            if (!layer.IsLayoutGroup && glow is null && !effects.Any(ProcessesPixels) && (layer.Mask is null || !layer.MaskEnabled) && !ActiveVectorMask(layer.VectorMask))
            {
                using var group = Surface(region.Width, region.Height, precision);
                using var groupCanvas = new SKCanvas(group);
                groupCanvas.Clear(SKColors.Transparent);
                groupCanvas.Translate(-region.X, -region.Y);
                DrawTier(group, groupCanvas, layer.Children, region, world, precision);
                groupCanvas.Flush();
                canvas.DrawBitmap(group, region.X, region.Y, paint);
            }
            else DrawStyled(RenderGroup(layer, effects, region, world, precision));
            return;
        }

        var fillArea = layer.Kind == LayerKind.Fill ? FillBounds(region, world) : (Area?)null;
        canvas.Save();
        try
        {
            canvas.Concat(world);
            if (DrawScalableText()) return;
            if (drawEffects?.Invoke(canvas, layer, effects, fillArea, paint, glow) == true) return;
            if (PrepareLayer(layer, effects, precision, fillArea, LayoutRotation(layer, canvas.TotalMatrix)) is { } evaluated) DrawStyled(evaluated);
        }
        finally { canvas.Restore(); }
    }

    private bool TryDrawGroupSurface(SKCanvas canvas, Layer layer, Effect[] effects, Area region,
        SKMatrix world, SKPaint paint, ColorSettings? precision)
    {
        if (layer.IsLayoutGroup || layer.MaskEnabled && layer.Mask is not null || ActiveVectorMask(layer.VectorMask) ||
            IsPassThroughGroup(layer) || HasAdjustmentChild(layer) || precision?.Mode == ChannelColorMode.Cmyk) return false;
        var active = effects.Where(ProcessesPixels).ToArray();
        SKColorFilter? filter = null;
        if (active is not [])
        {
            if (active is not [{ Kind: EffectKind.ColorOverlay, Mode: Blend.Normal, Opacity: 1 } overlay] ||
                Format.Color(overlay.Ink) >> 24 != 255) return false;
            filter = SKColorFilter.CreateBlendMode(new SKColor(Format.Color(overlay.Ink)), SKBlendMode.SrcIn);
        }

        using (filter)
        {
            paint.ColorFilter = filter;
            int restore = canvas.SaveCount;
            canvas.SaveLayer(paint);
            try { DrawTier(null, canvas, layer.Children, region, world, precision); }
            finally { canvas.RestoreToCount(restore); }
        }
        return true;

        static bool HasAdjustmentChild(Layer group) => group.Children.Any(child => child.Visible && child.Opacity > 0 &&
            (child.Kind == LayerKind.Effect || IsPassThroughGroup(child) && HasAdjustmentChild(child)));
    }

    private Frame RenderGroup(Layer layer, Effect[] effects, Area region, SKMatrix world, ColorSettings? precision)
    {
        var cached = groupRasters.GetOrCreateValue(layer);
        lock (cached)
        {
            if (cached.Region == region && cached.World == world && cached.Precision == precision &&
                cached.Value?.TryGetTarget(out var previous) == true)
                return new(previous, cached.X, cached.Y);
            var result = Render();
            (cached.Value, cached.Region, cached.World, cached.Precision) = (new(result.Pixels), region, world, precision);
            (cached.X, cached.Y) = (result.X, result.Y);
            return result;
        }

        Frame Render()
        {
            if (DataReplicator(layer, effects) is { } replicator)
                return EvaluateDataReplication(effects, replicator, (prefix, instance, tile) =>
                    RenderGroup(BindDataTree(layer, instance, [], root: true) with { Effects = prefix }, prefix,
                        region, world, precision));
            using var group = Surface(region.Width, region.Height, precision);
            using var groupCanvas = new SKCanvas(group);
            groupCanvas.Clear(SKColors.Transparent);
            groupCanvas.Translate(-region.X, -region.Y);
            if (layer.IsLayoutGroup)
            {
                DrawLayoutBackground(groupCanvas, layer, world);
                groupCanvas.Save();
                using var clip = CreateLayoutPath(layer);
                clip.Transform(world);
                groupCanvas.ClipPath(clip);
            }
            DrawTier(group, groupCanvas, layer.Children, region, world, precision);
            if (layer.IsLayoutGroup) groupCanvas.Restore();
            groupCanvas.Flush();
            using var vectorCoverage = VectorCoverage(layer.VectorMask, region, world);
            var groupMask = layer.MaskEnabled ? layer.Mask : null;
            using var maskPaint = new SKPaint { BlendMode = SKBlendMode.DstIn };
            if (groupMask is not null)
            {
                using var maskSurface = Surface(region.Width, region.Height);
                using var maskCanvas = new SKCanvas(maskSurface);
                using var maskBitmap = Bitmap(MaskPixels(groupMask));
                using var sourcePaint = new SKPaint { BlendMode = SKBlendMode.Src };
                maskCanvas.Clear(SKColors.White.WithAlpha(groupMask.Outside));
                maskCanvas.Translate(-region.X, -region.Y);
                maskCanvas.Concat(world);
                maskCanvas.DrawBitmap(maskBitmap, groupMask.X, groupMask.Y, sourcePaint);
                maskCanvas.Flush();
                groupCanvas.DrawBitmap(maskSurface, region.X, region.Y, maskPaint);
            }
            if (vectorCoverage is not null) groupCanvas.DrawBitmap(vectorCoverage, region.X, region.Y, maskPaint);
            groupCanvas.Flush();
            return Evaluate(Unpremultiply(group, precision), effects, region.X, region.Y);
        }
    }

    // Render affine groups with text at output resolution when their group effects are pixel-local.
    private static bool CanProjectTextGroup(Layer layer, SKMatrix projection) =>
        projection.Persp0 == 0 && projection.Persp1 == 0 && SupportsProjectedGroup(layer) &&
        layer.Children.Any(HasEditableText);

    private static bool SupportsProjectedGroup(Layer layer) =>
        !layer.IsLayoutGroup && !(layer.MaskEnabled && layer.Mask is not null) && !ActiveVectorMask(layer.VectorMask) &&
        (!layer.TransformsEnabled || !layer.Effects.Any(effect => ProcessesPixels(effect) && effect.Kind != EffectKind.ColorOverlay)) &&
        layer.Children.All(child => !child.Visible || child.Opacity == 0 ||
            child.Kind != LayerKind.Effect && (child.Kind != LayerKind.Group || SupportsProjectedGroup(child)));

    private static bool HasEditableText(Layer layer) => layer.Visible && layer.Opacity > 0 &&
        (layer.Kind == LayerKind.Text && layer.Pixels is null || layer.Children.Any(HasEditableText));

    private bool TryDrawPlacedGroup(SKCanvas canvas, Layer layer, Area region, SKMatrix parent, SKPaint paint,
        ColorSettings? precision)
    {
        if (layer.Placement == new Placement() || !parent.TryInvert(out var parentInverse)) return false;
        var projection = SKMatrix.Concat(parent, SKMatrix.Concat(PlacementMatrix(layer.Placement), parentInverse));
        if (CanProjectTextGroup(layer, projection))
        {
            Draw(canvas, layer with { Placement = new() }, region, SKMatrix.Concat(projection, parent), precision: precision);
            return true;
        }
        if (!projection.TryInvert(out var inverse)) return false;
        Area local;
        try { local = EnclosingPixels(inverse.MapRect(SKRect.Create(region.X, region.Y, region.Width, region.Height))); }
        catch (Exception error) when (error is InvalidDataException or OverflowException) { return false; }

        var source = layer with { Placement = new(), Opacity = 1, FillOpacity = 1, Blend = Blend.Normal,
            Effects = layer.Effects.Where(effect => effect.Kind != EffectKind.BlendMode).ToArray() };
        using var intermediate = Surface(local.Width, local.Height, precision);
        using var intermediateCanvas = new SKCanvas(intermediate);
        intermediateCanvas.Clear(SKColors.Transparent);
        intermediateCanvas.Translate(-local.X, -local.Y);
        Draw(intermediateCanvas, source, local, parent, precision: precision);
        intermediateCanvas.Flush();
        using var image = SKImage.FromBitmap(intermediate);
        canvas.Save();
        canvas.Concat(projection);
        canvas.DrawImage(image, local.X, local.Y, new SKSamplingOptions(SKFilterMode.Linear), paint);
        canvas.Restore();
        return true;
    }

    private static Area FillBounds(Area canvas, SKMatrix world)
    {
        if (!world.TryInvert(out var inverse)) return canvas;
        return EnclosingPixels(inverse.MapRect(SKRect.Create(canvas.X, canvas.Y, canvas.Width, canvas.Height)));
    }

    private static double? LayoutRotation(Layer layer, SKMatrix matrix) => layer.IsLayoutObject
        ? Math.Atan2(matrix.SkewY, matrix.ScaleX) * 180 / Math.PI : null;

    private Frame? PrepareLayer(Layer layer, Effect[] effects, ColorSettings? precision = null, Area? fillArea = null, double? layoutRotation = null)
    {
        if (DataReplicator(layer, effects) is { } replicator && layer.Kind == LayerKind.Text)
            return EvaluateDataReplication(effects, replicator, (prefix, instance, _) =>
                PrepareLayer(LayerData.Bind(layer, instance), prefix, precision, fillArea, layoutRotation)!);
        if (LayerData.HasCodes(layer)) layer = boundText.GetValue(layer, item => LayerData.Bind(item, null));
        var variant = precision is null ? AnimatedFillKey(layer, effects, fillArea) : null;
        if (variant is { } cachedKey && animatedFills.Find(cachedKey,
            fillArea?.X ?? layer.RasterX, fillArea?.Y ?? layer.RasterY) is { } cached)
        {
            Diagnostics?.Count("Animated fill compact cache hit");
            return ApplyFillOpacity(cached);
        }

        Frame frame;
        if (layer.Kind == LayerKind.Path)
        {
            var stroke = effects.FirstOrDefault(effect => effect.Enabled && effect.Kind == EffectKind.Stroke);
            var fill = effects.FirstOrDefault(effect => effect.Enabled && effect.Kind == EffectKind.PathFill);
            if (RasterizePath(layer.Contours, stroke, fill) is not { } vector) return null;
            frame = new(precision is null ? vector.Pixels : PixelBuffer.Convert(vector.Pixels, precision), vector.X, vector.Y);
            effects = effects.Where(effect => !ReferenceEquals(effect, stroke) && effect.Kind != EffectKind.PathFill).ToArray();
        }
        else
        {
            var raster = layer.Kind is LayerKind.Raster or LayerKind.Chop or LayerKind.Text ? ResolveRaster(layer) : null;
            Pixels? source = layer.Kind switch
            {
                LayerKind.Raster or LayerKind.Chop => raster?.Pixels,
                LayerKind.Text => raster?.Pixels ?? TextRaster(layer),
                LayerKind.Audio => layer.Visualizer is { IsVisual: true } ? vectors.GetValue(layer, input =>
                    AudioRaster(input) ?? EmptyGeneratedRaster) : null,
                LayerKind.Video => VideoMedia.Frame(layer),
                LayerKind.ParticleEmitter => layer.ParticlePixels,
                LayerKind.QrCode => vectors.GetValue(layer, input => RenderQrCode(input.QrCode ?? new(), input.Width)),
                LayerKind.Fill => FillSource(layer, fillArea?.Width ?? layer.Width, fillArea?.Height ?? layer.Height),
                LayerKind.Rectangle when layer.IsLayoutObject => LayoutObjectRaster(layer, layoutRotation),
                _ => vectors.GetValue(layer, Rasterize)
            };
            if (source is null || ReferenceEquals(source, EmptyGeneratedRaster)) return null;
            int pad = LayoutPadding(layer);
            frame = new(precision is null ? source : PixelBuffer.Convert(source, precision),
                (fillArea?.X ?? raster?.X ?? layer.RasterX) - pad, (fillArea?.Y ?? raster?.Y ?? layer.RasterY) - pad);
        }
        if (layer.Kind == LayerKind.ParticleEmitter && layer.Emitter is { } emitter)
        {
            if (emitter.Options.EmitterViewport is null || emitter.Options.EmitterVelocity is null) return null;
            frame = EmitParticles(frame, emitter.Options);
        }
        if (layer.MaskEnabled && layer.Mask is { } mask) frame = MaskedRaster(frame, mask);
        using var coverage = VectorCoverage(layer.VectorMask, new(frame.X, frame.Y, frame.Pixels.Width, frame.Pixels.Height), SKMatrix.Identity);
        if (coverage is not null)
        {
            var masked = ApplyMask(frame with { X = 0, Y = 0 }, new(frame.Pixels.Width, frame.Pixels.Height,
                Read(coverage).Rgba.Where((_, index) => index % 4 == 3).ToArray()));
            frame = masked with { X = frame.X, Y = frame.Y };
        }
        int sourceX = frame.X;
        frame = Evaluate(frame.Pixels, effects, frame.X, frame.Y, fixedBounds: layer.Kind == LayerKind.Audio);
        if (variant is { } keyToRemember) animatedFills.Remember(keyToRemember, frame, sourceX);
        return ApplyFillOpacity(frame);

        Frame ApplyFillOpacity(Frame source) => layer.FillOpacity == 1 ? source :
            Evaluate(source.Pixels, [new("fill-opacity", EffectKind.Opacity, A: layer.FillOpacity)], source.X, source.Y);
    }

    private readonly FrameImageCache frameImages = new(128L * 1024 * 1024);

    private void DrawFrame(SKCanvas canvas, Frame frame, SKPaint? paint = null) =>
        frameImages.Use(frame.Pixels, CreateFrameImage, image =>
            canvas.DrawImage(image, frame.X, frame.Y, new SKSamplingOptions(SKFilterMode.Linear), paint),
            Diagnostics, "CPU frame image cache");

    public RasterEdit BakeSingleEffect(Document document, Layer layer, Effect effect)
    {
        var source = layer with { Mask = null, VectorMask = null, FillOpacity = 1, Effects = [effect] };
        var result = PrepareLayer(source, [effect], NativePrecision(document));
        return result is { } frame ? new(frame.Pixels, frame.X, frame.Y)
            : throw new InvalidDataException("The layer has no pixels to bake.");
    }

    public RasterEdit RasterizeLayer(Document document, Layer layer)
    {
        if (layer.Kind == LayerKind.ParticleEmitter || layer.Effects.Any(effect => effect.Enabled && effect.Replication?.Type == ReplicationType.ParticleEmitter))
            layer = PrepareEmitters(document.ReplaceLayer(layer.Id, layer)).AllLayers()
                .FirstOrDefault(item => item.Id == layer.Id) ?? layer;
        if (document.Lighting is not { Kind: GlobalLightKind.Directional, Altitude: 45 })
            layer = ResolveDocumentLighting(document.ReplaceLayer(layer.Id, layer)).AllLayers()
                .FirstOrDefault(item => item.Id == layer.Id) ?? layer;
        if (layer.Kind is LayerKind.Group or LayerKind.Fill || SpatialMatrix(layer) != SKMatrix.Identity)
        {
            var parent = NativeParentMatrix(document.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
            if (!parent.TryInvert(out var inverse)) throw new InvalidDataException("The parent group transform cannot be inverted.");
            var region = EnclosingPixels(inverse.MapRect(SKRect.Create(document.Width, document.Height)));
            return new(CompositeRegion([layer], region, NativePrecision(document)), region.X, region.Y);
        }
        Effect[] effects = layer.TransformsEnabled ? layer.Effects : [];
        if (PrepareLayer(layer, effects, NativePrecision(document)) is not { } frame)
        {
            var (width, height) = layer is { Kind: LayerKind.Audio, Visualizer: { IsVisual: true } spectrum }
                ? spectrum.SizeOn(layer) : (layer.Width, layer.Height);
            return new(new Pixels(width, height, new byte[width * height * 4]), layer.RasterX, layer.RasterY);
        }
        if (layer.ActiveTransform == new Transform() && layer.Placement == new Placement() && layer.RasterGrid is null)
            return new(frame.Pixels, frame.X, frame.Y);

        var matrix = LayerMatrix(layer, !layer.TransformsEnabled);
        if (layer.RasterGrid is { } grid) matrix = SKMatrix.Concat(matrix, ToSkia(grid));
        var area = EnclosingPixels(matrix.MapRect(SKRect.Create(frame.X, frame.Y, frame.Pixels.Width, frame.Pixels.Height)));
        if (NativePrecision(document) is { } precision && matrix.TryInvert(out var inverseMatrix))
            return new(Resample(frame.Pixels, area, inverseMatrix, frame.X, frame.Y, precision), area.X, area.Y);
        using var output = Surface(area.Width, area.Height);
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-area.X, -area.Y);
        canvas.Concat(matrix);
        DrawFrame(canvas, frame);
        canvas.Flush();
        return new(Unpremultiply(output), area.X, area.Y);
    }

    private static Area EnclosingPixels(SKRect bounds)
    {
        int x = checked((int)Math.Floor(bounds.Left)), y = checked((int)Math.Floor(bounds.Top));
        int width = checked((int)Math.Ceiling(bounds.Right) - x), height = checked((int)Math.Ceiling(bounds.Bottom) - y);
        Format.Dimensions(width, height);
        return new(x, y, width, height);
    }

    private static SKMatrix? NativeParentMatrix(IEnumerable<Layer> layers, string id, SKMatrix parent)
    {
        foreach (var layer in layers)
        {
            if (layer.Id == id) return parent;
            if (layer.Kind == LayerKind.Group &&
                NativeParentMatrix(layer.Children, id, SKMatrix.Concat(parent, LayerMatrix(layer, !layer.TransformsEnabled))) is { } found)
                return found;
        }
        return null;
    }

    private static Layer[] IsolatedBranch(IEnumerable<Layer> layers, string id)
    {
        foreach (var layer in layers)
        {
            if (layer.Id == id) return [layer];
            if (layer.Kind == LayerKind.Group && IsolatedBranch(layer.Children, id) is { Length: > 0 } child)
                return [layer with { Children = child }];
        }
        return [];
    }

    public PointD[][] TextEditOutline(Document document, Layer layer)
    {
        if (WorldMatrix(document.Layers, layer.Id, SKMatrix.Identity) is not { } matrix) return [];
        var rich = layer.Typography;
        PointD[][] outline;
        if (rich?.Shape is { } shape) outline = shape;
        else
        {
            var pixels = rich is { Width: > 0, Height: > 0 } ? null : layer.Pixels ?? TextRaster(layer);
            outline = TextRectangle(rich is { Width: > 0 } ? rich.Width : pixels!.Width,
                rich is { Height: > 0 } ? rich.Height : pixels!.Height);
        }
        return outline.Select(ring => ring.Select(point =>
        {
            var mapped = matrix.MapPoint((float)(point.X + layer.RasterX), (float)(point.Y + layer.RasterY));
            return new PointD(mapped.X, mapped.Y);
        }).ToArray()).Where(ring => ring.All(point => double.IsFinite(point.X) && double.IsFinite(point.Y))).ToArray();
    }

    public static PointD[][] TextRectangle(double width, double height) =>
        [[new(0, 0), new(width, 0), new(width, height), new(0, height)]];

    public static Area? BoundedTextBounds(Document doc, Layer layer)
    {
        if (layer.Kind != LayerKind.Text || layer.Typography is not { Width: > 0, Height: > 0 } text ||
            WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) is not { } matrix) return null;
        return EnclosingPixels(matrix.MapRect(SKRect.Create(layer.RasterX, layer.RasterY, (float)text.Width, (float)text.Height)));
    }

    public Area? TextTransformBounds(Document doc, Layer layer)
    {
        if (layer.Kind != LayerKind.Text || WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) is not { } matrix)
            return null;
        var raster = ResolveRaster(layer) ?? new RasterEdit(TextRaster(layer), layer.RasterX, layer.RasterY);
        var bounds = ContentBounds(raster.Pixels, raster.X, raster.Y, emptyIfTransparent: true);
        return bounds.IsEmpty ? BoundedTextBounds(doc, layer) : EnclosingPixels(matrix.MapRect(bounds));
    }

    public Area? VisibleLayerBounds(Document doc, string id)
    {
        var layers = IsolatedBranch(doc.Layers, id);
        if (layers.Length == 0) return null;
        var pixels = Composite(doc with { Layers = layers });
        int left = pixels.Width, right = -1, top = pixels.Height, bottom = -1;
        for (int y = 0; y < pixels.Height; y++)
        for (int x = 0; x < pixels.Width; x++)
        {
            if (pixels.Rgba[(y * pixels.Width + x) * 4 + 3] == 0) continue;
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        return right < left ? null : new Area(left, top, right - left + 1, bottom - top + 1);
    }

    public static SKMatrix? TextMoveMatrix(Layer[] layers, string id) =>
        FindMatrix(layers, id, SKMatrix.Identity, SKMatrix.Identity, includeTargetEffects: false);

    public (RasterEdit Raster, SKMatrix World)? TextMoveRaster(Document doc, Layer layer)
    {
        if (layer.Kind != LayerKind.Text || !layer.Visible || layer.Opacity == 0 ||
            TextMoveMatrix(doc.Layers, layer.Id) is not { Persp0: 0, Persp1: 0, Persp2: 1 } world)
            return null;
        // Keep dragging independent of the document's masks and effect stacks.
        var raster = ResolveRaster(layer) ?? new RasterEdit(TextRaster(layer), layer.RasterX, layer.RasterY);
        return (raster, world);
    }

    public static bool IsTopText(Layer[] layers, string id)
    {
        var top = layers.LastOrDefault(layer => layer.Visible && layer.Opacity > 0);
        return top is not null && (top.Id == id || IsPassThroughGroup(top) && IsTopText(top.Children, id));
    }

    public bool HitsText(Document doc, Layer layer, PointD point)
    {
        if (layer.Kind != LayerKind.Text || !layer.Visible || layer.Opacity == 0 ||
            WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) is not { } world || !world.TryInvert(out var inverse))
            return false;
        var local = inverse.MapPoint((float)point.X, (float)point.Y);
        var text = layer.Pixels ?? TextRaster(layer);
        return local.X >= layer.RasterX && local.Y >= layer.RasterY &&
            local.X < layer.RasterX + text.Width && local.Y < layer.RasterY + text.Height;
    }

    private static Frame? RasterizePath(PathContour[] contours, Effect? stroke, Effect? fill)
    {
        if (stroke is null && fill is null) return null;
        using var closed = new SKPath { FillType = SKPathFillType.EvenOdd };
        using var open = new SKPath();
        bool anyClosed = false, anyOpen = false;
        foreach (var contour in contours)
        {
            if (contour.Nodes.Length < 2 || (!contour.Closed && stroke is null)) continue;
            var builder = contour.Closed ? closed : open;
            if (contour.Closed) anyClosed = true; else anyOpen = true;
            AddContour(builder, contour);
        }
        if (!anyClosed && !anyOpen) return null;
        var range = anyClosed ? closed.Bounds : open.Bounds;
        if (anyOpen && anyClosed)
        {
            var b = open.Bounds;
            range = new SKRect(Math.Min(range.Left, b.Left), Math.Min(range.Top, b.Top),
                Math.Max(range.Right, b.Right), Math.Max(range.Bottom, b.Bottom));
        }
        float padding = (float)(stroke?.A ?? 0) + 2;
        range.Inflate(padding, padding);
        var bounds = EnclosingPixels(range);
        using var bitmap = Surface(bounds.Width, bounds.Height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-bounds.X, -bounds.Y);
        if (anyClosed && fill is not null)
        {
            using var fillPaint = new SKPaint { Color = new SKColor(Format.Color(fill.Ink)), IsAntialias = true };
            canvas.DrawPath(closed, fillPaint);
        }
        if (stroke is not null)
        {
            using var paint = new SKPaint
            {
                Color = new SKColor(Format.Color(stroke.Ink)).WithAlpha(Byte(PixelValue.FromArgb(Format.Color(stroke.Ink)).A * stroke.Opacity)), IsAntialias = true, Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)stroke.A, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round
            };
            if (anyOpen) canvas.DrawPath(open, paint);
            if (anyClosed)
            {
                if (stroke.Alignment != StrokeAlignment.Center)
                {
                    canvas.ClipPath(closed, stroke.Alignment == StrokeAlignment.Inside ? SKClipOperation.Intersect : SKClipOperation.Difference, true);
                    paint.StrokeWidth *= 2;
                }
                canvas.DrawPath(closed, paint);
            }
        }
        canvas.Flush();
        return new Frame(Unpremultiply(bitmap), bounds.X, bounds.Y);
    }

    private static Pixels? RasterizePlainText(Layer layer, SKCanvas? destination = null)
    {
        using var paint = new SKPaint { Color = new SKColor(Format.Color(layer.Color)), IsAntialias = true };
        using var typeface = CreateTypeface(layer.Font);
        using var font = new SKFont(typeface, (float)layer.Size);
        string[] lines = layer.Text.Replace("\r", "").Split('\n');
        float lineHeight = Math.Max(font.Spacing, font.Size);
        float widest = lines.Max(line => font.MeasureText(line));
        float rise = (float)(layer.TextBend * widest * .22);
        float guard = rise == 0 ? 0 : font.Size;
        int width = Math.Clamp((int)Math.Ceiling(widest + 2 * guard) + 4, 1, 16384);
        int height = Math.Clamp((int)Math.Ceiling(lineHeight * lines.Length + Math.Abs(rise) + guard) + 4,
            1, Math.Min(16384, 32_000_000 / width));
        using var text = destination is null ? Surface(width, height) : null;
        using var ownedCanvas = text is null ? null : new SKCanvas(text);
        var canvas = destination ?? ownedCanvas!;
        if (ownedCanvas is not null) canvas.Clear(SKColors.Transparent);
        for (int i = 0; i < lines.Length && i * lineHeight < height; i++)
        {
            float baseline = 1 - font.Metrics.Ascent + i * lineHeight;
            if (rise == 0 || lines[i].Length == 0)
            {
                canvas.DrawText(lines[i], 1, baseline, SKTextAlign.Left, font, paint);
                continue;
            }
            float span = font.MeasureText(lines[i]);
            float lineRise = rise * span / widest;
            float y = baseline + Math.Max(0, rise);
            using var path = new SKPath();
            path.MoveTo(1 + guard, y);
            path.QuadTo(1 + guard + span / 2, y - 2 * lineRise, 1 + guard + span, y);
            canvas.DrawTextOnPath(lines[i], path, new SKPoint(0, 0), SKTextAlign.Center, font, paint);
        }
        if (text is null) return null;
        canvas.Flush();
        return Unpremultiply(text);
    }

    private static Pixels Rasterize(Layer layer)
    {
        if (layer.IsLayoutObject) return RasterizeLayoutObject(layer);
        if (layer.Kind == LayerKind.Text)
            return layer.Typography is { } rich ? RasterizeRichText(layer, rich)! : RasterizePlainText(layer)!;
        using var paint = new SKPaint { Color = new SKColor(Format.Color(layer.Color)), IsAntialias = true };
        using var shape = Surface(layer.Width, layer.Height);
        using var shapeCanvas = new SKCanvas(shape);
        shapeCanvas.Clear(SKColors.Transparent);
        var bounds = SKRect.Create(layer.Width, layer.Height);
        if (layer.Kind == LayerKind.Ellipse) shapeCanvas.DrawOval(bounds, paint);
        else if (layer.CornerRadius > 0)
        {
            float radius = (float)Math.Min(layer.CornerRadius, Math.Min(layer.Width, layer.Height) / 2d);
            shapeCanvas.DrawRoundRect(bounds, radius, radius, paint);
        }
        else shapeCanvas.DrawRect(bounds, paint);
        shapeCanvas.Flush();
        return Unpremultiply(shape);
    }

    private static SKTypeface CreateTypeface(string family)
    {
        if (!family.Equals("Liberation Sans", StringComparison.OrdinalIgnoreCase) &&
            SKTypeface.FromFamilyName(family) is { } custom)
            return custom;
        using var stream = typeof(SkiaRenderer).Assembly.GetManifestResourceStream("Chop.LiberationSans.ttf")!;
        return SKTypeface.FromStream(stream) ?? throw new InvalidOperationException("Could not load the bundled text font.");
    }

    private static bool ProcessesPixels(Effect effect) => effect.Enabled && effect.Kind != EffectKind.BlendMode;

    private static IEnumerable<Effect> OrderedEffects(Effect[] effects)
    {
        if (effects.All(effect => effect.PhotoshopStyle) &&
            effects.Select(effect => effect.PhotoshopOrder()).SequenceEqual(effects.Select(effect => effect.PhotoshopOrder()).Order()))
            return effects.OrderBy(effect => effect.Kind is EffectKind.ColorOverlay or EffectKind.GradientOverlay or EffectKind.PatternOverlay ? -1 : effect.PhotoshopOrder());
        return effects;
    }

    private Frame Evaluate(Pixels source, Effect[] effects, int x = 0, int y = 0, bool fixedBounds = false)
    {
        if (!effects.Any(ProcessesPixels)) return new(source, x, y);
        var cache = evaluations.GetOrCreateValue(source);
        lock (cache)
        {
            Evaluation? input = null;
            var silhouette = new Frame(source, x, y);
            bool trackSilhouette = effects.Any(effect => effect.Enabled && effect.Kind == EffectKind.BevelEmboss);
            Frame? strokeSilhouette = null;
            foreach (var effect in OrderedEffects(effects))
            {
                if (!ProcessesPixels(effect)) continue;
                if (ReducesOverlayCoverage(effect)) strokeSilhouette ??= input?.Frame ?? silhouette;
                var node = cache.Nodes.Find(item => item.Effect == effect && ReferenceEquals(item.Input, input) && item.X == x && item.Y == y && item.FixedBounds == fixedBounds);
                Diagnostics?.Count(node is null ? "Rendered effect cache miss" : "Rendered effect cache hit");
                if (node is null)
                {
                    node = new Evaluation(ApplyEffect(input?.Frame ?? silhouette, effect,
                        effect.Kind == EffectKind.Stroke ? strokeSilhouette : silhouette, fixedBounds), effect, input, x, y, fixedBounds);
                    cache.Nodes.Add(node);
                }
                if (trackSilhouette && effect.Kind == EffectKind.Transform)
                    silhouette = input is null || ReferenceEquals(input.Frame.Pixels, silhouette.Pixels)
                        ? node.Frame : ApplyEffect(silhouette, effect);
                if (strokeSilhouette is { } geometry && effect.Kind == EffectKind.Transform)
                    strokeSilhouette = ApplyEffect(geometry, effect);
                input = node;
            }
            if (cache.Nodes.Sum(node => node.Frame.Pixels.StorageBytes) > EffectCacheBudget)
            {
                cache.Nodes.Clear();
                long size = 0;
                for (var node = input; node is not null; node = node.Input) size += node.Frame.Pixels.StorageBytes;
                if (size <= EffectCacheBudget)
                    for (var node = input; node is not null; node = node.Input) cache.Nodes.Add(node);
                Diagnostics?.Count("Rendered effect cache trim");
            }
            if (cache.IsolatedGlow is { } glow &&
                cache.Nodes.Sum(node => node.Frame.Pixels.StorageBytes) + glow.Frame.Pixels.StorageBytes > EffectCacheBudget)
                cache.IsolatedGlow = null;
            return input?.Frame ?? new Frame(source, x, y);
        }
    }

    private static bool ReducesOverlayCoverage(Effect effect) =>
        effect.Enabled && effect.Kind == EffectKind.ColorOverlay && !effect.PhotoshopStyle &&
        effect.Opacity > 0 && (Format.Color(effect.Ink) >> 24) < 255;

    private Frame ApplyEffect(Frame frame, Effect effect, Frame? silhouette = null, bool fixedBounds = false)
    {
        using var timing = Diagnostics?.Measure($"Effect {effect.Kind} (CPU)");
        var source = frame.Pixels;
        if (effect.Kind == EffectKind.Transform)
        {
            var transform = Matrix(effect.Spatial!);
            var area = transform.MapRect(SKRect.Create(frame.X, frame.Y, source.Width, source.Height));
            int x = (int)Math.Floor(area.Left), y = (int)Math.Floor(area.Top);
            int width = (int)Math.Ceiling(area.Right) - x, height = (int)Math.Ceiling(area.Bottom) - y;
            Format.Dimensions(width, height);
            if (source.Native is { } native && transform.TryInvert(out var inverse))
                return new(Resample(source, new(x, y, width, height), inverse, frame.X, frame.Y, native.Settings), x, y);
            using var bitmap = Bitmap(source);
            using var image = SKImage.FromBitmap(bitmap);
            using var output = Surface(width, height);
            using var canvas = new SKCanvas(output);
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(-x, -y);
            canvas.Concat(transform);
            canvas.DrawImage(image, frame.X, frame.Y, new SKSamplingOptions(SKFilterMode.Linear));
            canvas.Flush();
            return new Frame(Unpremultiply(output), x, y);
        }
        if (effect.Kind is EffectKind.Glow or EffectKind.InnerShadow or EffectKind.BevelEmboss or
            EffectKind.GradientOverlay or EffectKind.PatternOverlay) return RenderLayerStyle(frame, effect, silhouette);
        if (effect.Kind == EffectKind.Sharpen) return Sharpen(frame, effect.A, effect.B);
        if (effect.Kind == EffectKind.GaussianBlur) return Blur(frame, effect.A);
        if (effect.Kind == EffectKind.MotionBlur) return MotionBlur(frame, effect.A, effect.B);
        if (effect.Kind == EffectKind.Stroke) return StrokeEffect(frame, effect, silhouette);
        if (effect.Kind == EffectKind.DropShadow) return ShadowEffect(frame, effect);
        if (effect.Kind == EffectKind.Replicator) return Replicate(frame, effect.Replication ?? new(), fixedBounds);
        if (effect.Kind == EffectKind.Extrude) return ExtrudeEffect(frame, effect);
        if (effect.Kind == EffectKind.Noise || Effect.IsLegacyNoise(effect.Kind))
            return NoiseEffect(frame, effect.NormalizeNoise());
        if (effect.Kind == EffectKind.BitCrush)
        {
            int block = Math.Max(1, (int)Math.Round(effect.A));
            var crushed = new PixelBuffer(source.Width, source.Height, PixelBuffer.Settings(source));
            for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
                crushed.Copy(source, y / block * block * source.Width + x / block * block, y * source.Width + x);
            return frame with { Pixels = crushed.Finish() };
        }

        if (effect.Kind is EffectKind.Burn or EffectKind.Dodge && source.Native is null)
        {
            if (effect.A == 0) return frame;
            var lut = ToneLookup(effect.A, effect.Kind == EffectKind.Dodge);
            byte[] rgba = new byte[source.Rgba.Length];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = lut[source.Rgba[i]];
                rgba[i + 1] = lut[source.Rgba[i + 1]];
                rgba[i + 2] = lut[source.Rgba[i + 2]];
                rgba[i + 3] = source.Rgba[i + 3];
            }
            return frame with { Pixels = new(source.Width, source.Height, rgba) };
        }
        var buffer = new PixelBuffer(source.Width, source.Height, PixelBuffer.Settings(source));
        var ink = effect.Kind == EffectKind.ColorOverlay ? PixelValue.FromArgb(Format.Color(effect.Ink)) : default;
        bool replaceCoverage = ReducesOverlayCoverage(effect);
        double amount = (replaceCoverage ? 1 : ink.A) * effect.Opacity;
        double coverage = replaceCoverage ? 1 - effect.Opacity * (1 - ink.A) : 1;
        var perceptualInk = effect.Kind == EffectKind.ColorOverlay && effect.Mode == Blend.Color && effect.CmykInk is not null
            ? PerceptualLab(ink) : (Lab?)null;
        static double MixOverlay(double original, double color, double amount) => original + (color - original) * amount;
        float hueR = 0, hueG = 0, hueB = 0;
        if (effect.Kind == EffectKind.HueSaturation)
        {
            double angle = effect.A * Math.PI / 180;
            hueR = (float)((1 + 2 * Math.Cos(angle)) / 3);
            hueG = (float)((1 - Math.Cos(angle) - Math.Sqrt(3) * Math.Sin(angle)) / 3);
            hueB = (float)((1 - Math.Cos(angle) + Math.Sqrt(3) * Math.Sin(angle)) / 3);
        }
        void ApplyRow(int row)
        {
            for (int i = row * source.Width; i < (row + 1) * source.Width; i++)
            {
                var sample = PixelBuffer.Get(source, i);
                double r = sample.R, g = sample.G, b = sample.B;
                switch (effect.Kind)
                {
                    case EffectKind.Burn:
                    case EffectKind.Dodge:
                        (r, g, b) = (ToneChannel(r, effect.A, effect.Kind == EffectKind.Dodge),
                            ToneChannel(g, effect.A, effect.Kind == EffectKind.Dodge), ToneChannel(b, effect.A, effect.Kind == EffectKind.Dodge));
                        break;
                    case EffectKind.ColorOverlay:
                        var blended = perceptualInk is { } lab ? PerceptualRecolor(sample, lab) : BlendRgb(sample, ink, effect.Mode);
                        (r, g, b) = (MixOverlay(r, blended.R, amount), MixOverlay(g, blended.G, amount), MixOverlay(b, blended.B, amount));
                        break;
                    case EffectKind.BrightnessContrast:
                        double contrast = (1 + effect.B) / Math.Max(0.01, 1 - effect.B);
                        r = (r - 0.5) * contrast + 0.5 + effect.A;
                        g = (g - 0.5) * contrast + 0.5 + effect.A;
                        b = (b - 0.5) * contrast + 0.5 + effect.A;
                        break;
                    case EffectKind.HueSaturation:
                        (r, g, b) = (hueR * r + hueG * g + hueB * b, hueB * r + hueR * g + hueG * b, hueG * r + hueB * g + hueR * b);
                        double gray = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                        double saturation = 1 + effect.B;
                        r = gray + (r - gray) * saturation;
                        g = gray + (g - gray) * saturation;
                        b = gray + (b - gray) * saturation;
                        break;
                    case EffectKind.Grayscale: r = g = b = 0.2126 * r + 0.7152 * g + 0.0722 * b; break;
                }
                if (effect.Kind == EffectKind.Opacity) buffer.CopyWithAlpha(source, i, i, sample.A * effect.A);
                else buffer.Set(i, new(r, g, b, sample.A * coverage));
            }
        }
        if ((long)source.Width * source.Height >= 262144)
            Parallel.For(0, source.Height, ApplyRow);
        else
            for (int row = 0; row < source.Height; row++) ApplyRow(row);
        return frame with { Pixels = buffer.Finish() };
    }

    private static Frame AlphaEffect(Frame frame, int radius, bool grow, uint ink, double opacity, int padding)
    {
        var source = frame.Pixels;
        int width = source.Width + padding * 2, height = source.Height + padding * 2;
        Format.Dimensions(width, height);
        var precision = WorkingPrecision(source);
        var color = PixelValue.FromArgb(ink);
        double opacityScale = color.A * opacity;
        if (precision is not null)
        {
            var buffer = new PixelBuffer(width, height, precision);
            WriteAlpha((index, value) => buffer.Set(index, color with { A = value * opacityScale }));
            return new(buffer.Finish(), frame.X - padding, frame.Y - padding);
        }

        var rgba = GC.AllocateUninitializedArray<byte>(width * height * 4);
        byte red = (byte)(ink >> 16), green = (byte)(ink >> 8), blue = (byte)ink;
        WriteAlpha((index, value) =>
        {
            int pixel = index * 4;
            rgba[pixel] = red;
            rgba[pixel + 1] = green;
            rgba[pixel + 2] = blue;
            // Keep the same byte rounding used by the original Skia alpha filter path.
            rgba[pixel + 3] = (byte)Math.Round(Math.Round(value * 255) * opacityScale);
        });
        return new(new(width, height, rgba), frame.X - padding, frame.Y - padding);

        float ReadAlpha(int x, int y)
        {
            int sx = x - padding, sy = y - padding;
            return (uint)sx < (uint)source.Width && (uint)sy < (uint)source.Height
                ? (float)PixelBuffer.Alpha(source, sy * source.Width + sx) : 0;
        }

        void WriteAlpha(Action<int, float> write)
        {
            if (radius == 0)
            {
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    write(y * width + x, ReadAlpha(x, y));
                return;
            }

            var horizontal = GC.AllocateUninitializedArray<float>(width * height);
            int capacity = Math.Max(width, height);
            var positions = new int[capacity];
            var values = new float[capacity];
            int row = 0, column = 0;
            for (; row < height; row++)
                FilterLine(width, x => ReadAlpha(x, row), (x, value) => horizontal[row * width + x] = value);
            for (; column < width; column++)
                FilterLine(height, y => horizontal[y * width + column], (y, value) => write(y * width + column, value));

            // A monotonic queue yields the same square neighborhood extrema in linear time.
            void FilterLine(int length, Func<int, float> read, Action<int, float> store)
            {
                int head = 0, tail = 0, next = 0;
                for (int center = 0; center < length; center++)
                {
                    int last = Math.Min(length - 1, center + radius);
                    while (next <= last)
                    {
                        float value = read(next);
                        while (head < tail && (grow ? values[tail - 1] <= value : values[tail - 1] >= value)) tail--;
                        positions[tail] = next++;
                        values[tail++] = value;
                    }
                    while (head < tail && positions[head] < center - radius) head++;
                    store(center, !grow && (center < radius || center + radius >= length) ? 0 : values[head]);
                }
            }
        }
    }

    private static Frame StackFrames(Frame bottom, Frame top, Blend mode = Blend.Normal)
    {
        int x = Math.Min(bottom.X, top.X), y = Math.Min(bottom.Y, top.Y);
        int width = Math.Max(bottom.X + bottom.Pixels.Width, top.X + top.Pixels.Width) - x;
        int height = Math.Max(bottom.Y + bottom.Pixels.Height, top.Y + top.Pixels.Height) - y;
        Format.Dimensions(width, height);
        var precision = WorkingPrecision(top.Pixels) ?? WorkingPrecision(bottom.Pixels);
        using var output = Surface(width, height, precision);
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-x, -y);
        DrawNativeFrame(canvas, bottom, null);
        using var paint = new SKPaint { BlendMode = ToSkiaBlend(mode) };
        using var blender = CreateBlender(mode);
        if (blender is not null) paint.Blender = blender;
        DrawNativeFrame(canvas, top, paint);
        canvas.Flush();
        return new(Unpremultiply(output, precision), x, y);
    }

    private Frame StrokeEffect(Frame frame, Effect effect, Frame? silhouette = null)
    {
        int total = (int)Math.Round(effect.A);
        int outside = effect.Alignment switch { StrokeAlignment.Outside => total, StrokeAlignment.Center => total / 2, _ => 0 };
        int inside = total - outside;
        var ink = Format.Color(effect.Ink);
        var shape = silhouette ?? frame;
        var outer = AlphaEffect(shape, outside, true, ink, effect.Opacity, outside);
        Frame Style(Frame outline) => effect.Stops is { Length: > 0 }
            ? RenderLayerStyle(outline, effect with { Kind = EffectKind.GradientOverlay, A = effect.B, Mode = Blend.Normal, Opacity = 1 })
            : outline;
        if (outside == total && silhouette is null) return StackFrames(Style(outer), frame);
        var inner = inside == 0 ? shape : AlphaEffect(shape, inside, false, 0xFFFFFFFF, 1, inside);
        PixelBuffer? native = WorkingPrecision(outer.Pixels) is { } precision
            ? new(outer.Pixels.Width, outer.Pixels.Height, precision) : null;
        native?.Copy(outer.Pixels, 0, 0, outer.Pixels.Width * outer.Pixels.Height);
        for (int y = 0; y < outer.Pixels.Height; y++)
        for (int x = 0; x < outer.Pixels.Width; x++)
        {
            int sx = x + outer.X - inner.X, sy = y + outer.Y - inner.Y;
            if (sx < 0 || sy < 0 || sx >= inner.Pixels.Width || sy >= inner.Pixels.Height) continue;
            int i = y * outer.Pixels.Width + x;
            int maskIndex = sy * inner.Pixels.Width + sx;
            if (native is not null)
                native.CopyWithAlpha(outer.Pixels, i, i,
                    PixelBuffer.Alpha(outer.Pixels, i) * (1 - PixelBuffer.Alpha(inner.Pixels, maskIndex)));
            else outer.Pixels.Rgba[i * 4 + 3] = (byte)(outer.Pixels.Rgba[i * 4 + 3] *
                (255 - inner.Pixels.Rgba[maskIndex * 4 + 3]) / 255);
        }
        var outline = Style(native is null ? outer : outer with { Pixels = native.Finish() });
        return outside == total ? StackFrames(outline, frame) : StackFrames(frame, outline, effect.Mode);
    }

    private static Frame ShadowEffect(Frame frame, Effect effect)
    {
        int spread = (int)Math.Round(effect.Size * effect.Spread / 100);
        uint ink = Format.Color(effect.Ink);
        var shadow = AlphaEffect(frame, spread, true, ink, effect.Opacity, spread);
        shadow = Blur(shadow, effect.Size * (1 - effect.Spread / 100));
        if (effect.Contour != StyleContour.Linear)
        {
            double maximum = PixelValue.FromArgb(ink).A * effect.Opacity;
            if (maximum > 0)
            {
                var buffer = new PixelBuffer(shadow.Pixels.Width, shadow.Pixels.Height, PixelBuffer.Settings(shadow.Pixels));
                for (int i = 0; i < shadow.Pixels.Width * shadow.Pixels.Height; i++)
                {
                    double alpha = ContourCurve.Sample(effect.Contour, PixelBuffer.Alpha(shadow.Pixels, i) / maximum) * maximum;
                    buffer.CopyWithAlpha(shadow.Pixels, i, i, alpha);
                }
                shadow = shadow with { Pixels = buffer.Finish() };
            }
        }
        double radians = effect.A * Math.PI / 180;
        shadow = shadow with { X = shadow.X + (int)Math.Round(Math.Cos(radians) * effect.B),
            Y = shadow.Y + (int)Math.Round(Math.Sin(radians) * effect.B) };
        return StackFrames(shadow, frame);
    }

    private static Frame MotionBlur(Frame frame, double distance, double angle)
    {
        if (distance < .01) return frame;
        // An exactly horizontal kernel never samples across row boundaries.
        int paddedWidth = frame.Pixels.Width + 2 * (int)Math.Ceiling(distance / 2);
        if (angle == 0 && frame.Pixels.Native is null && frame.Pixels.Height >= 16 &&
            paddedWidth <= 16384 && (long)paddedWidth * frame.Pixels.Height <= 32_000_000 &&
            CompressIdenticalRows(frame.Pixels) is { } packed)
        {
            var blurred = DrawMotionBlur(frame with { Pixels = packed.Pixels }, distance, angle);
            int stride = blurred.Pixels.Width * 4;
            var pixels = new byte[checked(stride * frame.Pixels.Height)];
            for (int y = 0; y < frame.Pixels.Height; y++)
                blurred.Pixels.Rgba.AsSpan(packed.Rows[y] * stride, stride).CopyTo(pixels.AsSpan(y * stride, stride));
            return new(new(blurred.Pixels.Width, frame.Pixels.Height, pixels), blurred.X, frame.Y);
        }
        return DrawMotionBlur(frame, distance, angle);
    }

    private static (Pixels Pixels, int[] Rows)? CompressIdenticalRows(Pixels source)
    {
        int stride = source.Width * 4;
        int[] rows = new int[source.Height];
        int distinct = 1;
        for (int y = 1; y < source.Height; y++)
        {
            if (!source.Rgba.AsSpan(y * stride, stride).SequenceEqual(source.Rgba.AsSpan((y - 1) * stride, stride)))
            {
                distinct++;
                if (distinct > source.Height / 2) return null;
            }
            rows[y] = distinct - 1;
        }
        var compact = new byte[checked(stride * distinct)];
        for (int y = 0; y < source.Height; y++)
            if (y == 0 || rows[y] != rows[y - 1])
                source.Rgba.AsSpan(y * stride, stride).CopyTo(compact.AsSpan(rows[y] * stride, stride));
        return (new(source.Width, distinct, compact), rows);
    }

    private static Frame DrawMotionBlur(Frame frame, double distance, double angle)
    {
        if (distance < .01) return frame;
        double radians = angle * Math.PI / 180;
        double dx = Math.Cos(radians) * distance, dy = Math.Sin(radians) * distance;
        int padX = (int)Math.Ceiling(Math.Abs(dx) / 2), padY = (int)Math.Ceiling(Math.Abs(dy) / 2);
        int width = frame.Pixels.Width + 2 * padX, height = frame.Pixels.Height + 2 * padY;
        if (width > 16384 || height > 16384 || (long)width * height > 32_000_000)
        {
            padX = padY = 0;
            width = frame.Pixels.Width;
            height = frame.Pixels.Height;
        }
        var precision = WorkingPrecision(frame.Pixels);
        using var output = Surface(width, height, precision);
        using var canvas = new SKCanvas(output);
        using var bitmap = RasterBitmap(frame.Pixels, precision);
        bitmap.SetImmutable();
        using var image = SKImage.FromBitmap(bitmap);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Plus };
        canvas.Clear(SKColors.Transparent);
        int taps = Math.Clamp((int)Math.Ceiling(distance) + 1, 2, 63);
        for (int i = 0; i < taps; i++)
        {
            double position = i / (double)(taps - 1) - .5;
            byte weight = (byte)(Math.Round((i + 1) * 255d / taps) - Math.Round(i * 255d / taps));
            if (precision is null) paint.Color = SKColors.White.WithAlpha(weight);
            else paint.ColorF = new SKColorF(1, 1, 1, 1f / taps);
            canvas.DrawImage(image, (float)(padX + dx * position), (float)(padY + dy * position),
                new SKSamplingOptions(SKFilterMode.Linear), paint);
        }
        canvas.Flush();
        return new Frame(Unpremultiply(output, precision), frame.X - padX, frame.Y - padY);
    }

    private static Frame Blur(Frame frame, double sigma)
    {
        if (sigma <= 0) return frame;
        var source = frame.Pixels;
        int padding = (int)Math.Ceiling(3 * sigma);
        int width = source.Width + padding * 2, height = source.Height + padding * 2;
        if (width > 16384 || height > 16384 || (long)width * height > 32_000_000)
        {
            padding = 0;
            width = source.Width;
            height = source.Height;
        }

        var precision = WorkingPrecision(source);
        using var input = RasterBitmap(source, precision);
        using var output = Surface(width, height, precision);
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.Transparent);
        if (sigma < 1)
        {
            // Skia quantizes small CPU blur radii. Evaluate the subpixel kernel directly
            // in premultiplied space so transparent neighbors cannot contribute stray RGB.
            int radius = (int)Math.Ceiling(3 * sigma);
            var kernel = Enumerable.Range(-radius, radius * 2 + 1)
                .Select(i => Math.Exp(-(double)i * i / (2 * sigma * sigma))).ToArray();
            double sum = kernel.Sum();
            using var paint = new SKPaint { BlendMode = SKBlendMode.Plus };
            for (int y = -radius; y <= radius; y++)
            for (int x = -radius; x <= radius; x++)
            {
                double weight = kernel[x + radius] * kernel[y + radius] / (sum * sum);
                if (precision is null)
                {
                    byte quantized = Byte(weight);
                    if (quantized == 0) continue;
                    paint.Color = SKColors.White.WithAlpha(quantized);
                }
                else paint.ColorF = new SKColorF(1, 1, 1, (float)weight);
                canvas.DrawBitmap(input, padding + x, padding + y, paint);
            }
        }
        else
        {
            using var filter = SKImageFilter.CreateBlur((float)sigma, (float)sigma, SKShaderTileMode.Decal);
            using var paint = new SKPaint { ImageFilter = filter };
            canvas.DrawBitmap(input, padding, padding, paint);
        }
        canvas.Flush();
        return new Frame(Unpremultiply(output, precision), frame.X - padding, frame.Y - padding);
    }

    private static Frame ApplyMask(Frame frame, AlphaMask mask)
    {
        var source = frame.Pixels;
        var buffer = new PixelBuffer(source.Width, source.Height, PixelBuffer.Settings(source));
        int left = mask.Outside == 255 ? (int)Math.Clamp((long)mask.X - frame.X, 0, source.Width) : 0;
        int top = mask.Outside == 255 ? (int)Math.Clamp((long)mask.Y - frame.Y, 0, source.Height) : 0;
        int right = mask.Outside == 255 ? (int)Math.Clamp((long)mask.X + mask.Width - frame.X, 0, source.Width) : source.Width;
        int bottom = mask.Outside == 255 ? (int)Math.Clamp((long)mask.Y + mask.Height - frame.Y, 0, source.Height) : source.Height;
        buffer.Copy(source, 0, 0, source.Width * source.Height);
        for (int y = top; y < bottom; y++)
        for (int x = left; x < right; x++)
        {
            int i = y * source.Width + x;
            buffer.CopyWithAlpha(source, i, i, PixelBuffer.Alpha(source, i) * mask.At(x + frame.X, y + frame.Y) / 255d);
        }
        return frame with { Pixels = buffer.Finish() };
    }

    private static Pixels MaskPixels(AlphaMask mask)
    {
        var rgba = new byte[mask.Alpha.Length * 4];
        for (int i = 0; i < mask.Alpha.Length; i++) rgba[i * 4 + 3] = mask.Alpha[i];
        return new(mask.Width, mask.Height, rgba);
    }

    public AlphaMask PaintMask(Document doc, Layer layer, StrokeArgs stroke)
    {
        var original = layer.Mask!;
        var mask = ExpandMaskForStroke(doc, layer, stroke);
        if (stroke.Erase) stroke = stroke with { Color = "#FF000000", Erase = false };
        var (area, coverage) = StrokeCoverage(doc, layer, stroke, mask.Width, mask.Height, mask.X, mask.Y,
            eightBit: true, includeTargetEffects: false);
        var color = PixelValue.FromArgb(Format.Color(stroke.Color));
        double opacity = stroke.Opacity * (stroke.Tone == TonalStroke.None ? color.A : 1);
        if (area.Width == 0 || area.Height == 0 || opacity == 0) return original;
        byte[]? alpha = null;
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            double amount = opacity * coverage[y * area.Width + x] / 255;
            if (amount == 0) continue;
            int index = (area.Y + y) * mask.Width + area.X + x;
            double previous = mask.Alpha[index] / 255d;
            byte next = stroke.Tone == TonalStroke.None
                ? MaskGray((color with { A = amount }).Over(new(previous, previous, previous, 1)))
                : Byte(ToneChannel(previous, amount, stroke.Tone == TonalStroke.Dodge));
            if (next == mask.Alpha[index]) continue;
            (alpha ??= ReferenceEquals(mask, original) ? (byte[])mask.Alpha.Clone() : mask.Alpha)[index] = next;
        }
        Diagnostics?.Count("CPU mask brush region pixels", (long)area.Width * area.Height);
        if (alpha is null) return original;
        var painted = mask with { Alpha = alpha };
        if (ReferenceEquals(mask, original)) maskDirtyAreas.Add(painted, new(new(mask), area));
        return painted;
    }

    private sealed class ResolvedRasterEntry
    {
        public RasterEdit? Raster;
        public int X, Y;
    }
    private readonly ConditionalWeakTable<PixelShift[], ConditionalWeakTable<Pixels, ResolvedRasterEntry>> resolved = new();
    private readonly Dictionary<(string Color, int Width, int Height), WeakReference<Pixels>> fills = new();

    private Pixels FillSource(Layer layer, int width, int height)
    {
        var key = (layer.Color, width, height);
        lock (fills)
        {
            if (fills.TryGetValue(key, out var cached) && cached.TryGetTarget(out var pixels)) return pixels;
            if (fills.Count >= 32) fills.Clear();
            using var image = Surface(width, height);
            image.Erase(new SKColor(Format.Color(layer.Color)));
            pixels = Unpremultiply(image);
            fills[key] = new(pixels);
            return pixels;
        }
    }

    /// <summary>Show the selected mask alone as opaque grayscale in document coordinates.</summary>
    public Pixels MaskView(Document doc, Layer layer)
    {
        var mask = layer.Mask!;
        var bytes = new byte[mask.Alpha.Length * 4];
        for (int i = 0; i < mask.Alpha.Length; i++)
        {
            int p = i * 4;
            bytes[p] = bytes[p + 1] = bytes[p + 2] = mask.Alpha[i];
            bytes[p + 3] = 255;
        }
        using var output = Surface(doc.Width, doc.Height);
        using var canvas = new SKCanvas(output);
        using var image = Bitmap(new(mask.Width, mask.Height, bytes));
        canvas.Clear(new SKColor(mask.Outside, mask.Outside, mask.Outside));
        canvas.Concat(FindMatrix(doc.Layers, layer.Id, SKMatrix.Identity, SKMatrix.Identity, false) ?? SKMatrix.Identity);
        canvas.DrawBitmap(image, mask.X, mask.Y);
        canvas.Flush();
        return Unpremultiply(output);
    }

    public RasterEdit? ResolveRaster(Layer layer)
    {
        if (layer.Pixels is not { } source) return null;
        if (layer.PixelShifts.Length == 0) return new(source, layer.RasterX, layer.RasterY);
        var entry = resolved.GetOrCreateValue(layer.PixelShifts).GetOrCreateValue(source);
        lock (entry)
        {
            if (entry.Raster is { } cached && entry.X == layer.RasterX && entry.Y == layer.RasterY)
                return cached;
            var edited = new RasterEdit(source, layer.RasterX, layer.RasterY);
            foreach (var shift in layer.PixelShifts) edited = ApplyShift(edited, shift);
            entry.X = layer.RasterX;
            entry.Y = layer.RasterY;
            return entry.Raster = edited;
        }
    }

    public RasterEdit PaintArea(Document doc, Layer layer, Area bounds, Func<int, int, bool> contains, uint color) =>
        PaintArea(doc, layer, bounds, contains, (_, _) => PixelValue.FromArgb(color));

    private RasterEdit PaintArea(Document doc, Layer layer, Area bounds, Func<int, int, bool> contains, Func<float, float, PixelValue> sample, bool erase = false,
        Func<PixelValue, PixelValue, PixelValue>? blend = null)
    {
        var raster = ResolveRaster(layer) ?? new RasterEdit(new Pixels(layer.Width, layer.Height,
            new byte[layer.Width * layer.Height * 4]), layer.RasterX, layer.RasterY);
        var world = WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        var localBounds = inverse.MapRect(SKRect.Create(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        if (erase)
        {
            localBounds.Intersect(SKRect.Create(raster.X, raster.Y, raster.Pixels.Width, raster.Pixels.Height));
            if (localBounds.IsEmpty) return raster;
        }
        var area = EnclosingPixels(localBounds);
        var patch = new PixelBuffer(area.Width, area.Height, doc.Color);
        bool changed = false;
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            int lx = area.X + x, ly = area.Y + y;
            int dest = y * area.Width + x;
            if (lx >= raster.X && ly >= raster.Y &&
                lx - raster.X < raster.Pixels.Width && ly - raster.Y < raster.Pixels.Height)
                patch.Copy(raster.Pixels, (ly - raster.Y) * raster.Pixels.Width + lx - raster.X, dest);
            var point = world.MapPoint(lx + .5f, ly + .5f);
            int px = (int)Math.Floor(point.X), py = (int)Math.Floor(point.Y);
            if (px < bounds.X || py < bounds.Y || px >= bounds.X + bounds.Width || py >= bounds.Y + bounds.Height || !contains(px, py)) continue;
            double amount = doc.SelectionMask is { Soft: true } ? doc.SelectionAmount(px, py) / 255d : 1;
            if (erase)
            {
                var current = patch.Get(dest);
                if (current.A == 0 || amount == 0) continue;
                patch.CopyWithAlpha(patch.Finish(), dest, dest, current.A * (1 - amount));
            }
            else
            {
                var color = sample(point.X, point.Y);
                color = color with { A = color.A * amount };
                if (color.A == 0) continue;
                var backdrop = patch.Get(dest);
                patch.Set(dest, (blend?.Invoke(backdrop, color) ?? color).Over(backdrop));
            }
            changed = true;
        }
        var pixels = patch.Finish();
        if (!changed) return raster;
        var edit = new PixelShift(area, [], 0, 0, Patch: pixels);
        return ApplyShift(raster, edit) with { Shift = edit };
    }

    public PixelSelection? BucketRegion(Document doc, Layer layer, BucketArgs options, bool clipToSelection = true, bool sealMatchingEdges = false, bool sampleMask = false)
    {
        if (!double.IsFinite(options.Point.X) || !double.IsFinite(options.Point.Y) ||
            options.Point.X < 0 || options.Point.Y < 0 || options.Point.X >= doc.Width || options.Point.Y >= doc.Height) return null;
        int x = (int)options.Point.X, y = (int)options.Point.Y, width = doc.Width, height = doc.Height;
        if (clipToSelection && doc.Selection is not null && !doc.Selected(x, y)) return null;
        var visible = sampleMask ? null : layer.Kind switch
        {
            LayerKind.Raster or LayerKind.Chop => null,
            LayerKind.Effect => Composite(doc),
            _ => CompositeRegion(IsolatedBranch(doc.Layers, layer.Id), new Area(0, 0, width, height))
        };
        var raster = !sampleMask && layer.Kind is LayerKind.Raster or LayerKind.Chop ? ResolveRaster(layer) : null;
        var world = sampleMask ? RasterMaskMatrix(doc, layer) : WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        uint ColorAt(int px, int py)
        {
            if (sampleMask) return 0xFF000000 | (uint)(SampleMask(layer.Mask!, inverse, px, py) * 0x010101);
            if (visible is { } rendered)
            {
                int offset = (py * width + px) * 4;
                return rendered.Rgba[offset + 3] == 0 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(rendered.Rgba.AsSpan(offset));
            }
            if (raster is null) return 0;
            var local = inverse.MapPoint(px + .5f, py + .5f);
            var lx = (int)Math.Floor(local.X) - raster.X;
            var ly = (int)Math.Floor(local.Y) - raster.Y;
            if (lx < 0 || ly < 0 || lx >= raster.Pixels.Width || ly >= raster.Pixels.Height) return 0;
            int index = (ly * raster.Pixels.Width + lx) * 4;
            return raster.Pixels.Rgba[index + 3] == 0 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(raster.Pixels.Rgba.AsSpan(index));
        }
        var seed = ColorAt(x, y);
        var states = new byte[width * height];
        var pending = new Queue<int>();
        uint ink = sealMatchingEdges ? Format.Color(options.Color) : 0;
        var fringe = (seed >> 24) == 0 && (ink >> 24) == 255 ? new Queue<int>() : null;
        bool Inside(int px, int py) => px >= 0 && py >= 0 && px < width && py < height;
        bool Allowed(int px, int py) => !clipToSelection || doc.Selection is null || doc.Selected(px, py);

        // A transparent seed has no meaningful RGB. The initial flood still defines connectivity.
        // Seal only the matching, nondecreasing-coverage fringe, so the fill cannot reach outside transparency.
        static bool MatchesInk(byte channel, byte fill, uint alpha) => Math.Abs(channel - fill) * alpha <= 255;

        void SealEdge(int px, int py, uint color, uint priorAlpha)
        {
            uint alpha = color >> 24;
            if (fringe is null || alpha == 0 || alpha == 255 || alpha < priorAlpha ||
                !MatchesInk((byte)color, (byte)(ink >> 16), alpha) ||
                !MatchesInk((byte)(color >> 8), (byte)(ink >> 8), alpha) ||
                !MatchesInk((byte)(color >> 16), (byte)ink, alpha)) return;
            states[py * width + px] = 3;
            fringe.Enqueue(py * width + px);
        }

        void Add(int px, int py)
        {
            if (!Inside(px, py)) return;
            int i = py * width + px;
            if (states[i] != 0) return;
            states[i] = 2;
            if (!Allowed(px, py)) return;
            uint color = ColorAt(px, py);
            for (int shift = 0; shift < 32; shift += 8)
            {
                if (Math.Abs((byte)(color >> shift) - (byte)(seed >> shift)) <= options.Tolerance) continue;
                SealEdge(px, py, color, 0);
                return;
            }
            states[i] = 1;
            pending.Enqueue(i);
        }
        Add(x, y);
        while (pending.TryDequeue(out var i))
        {
            int px = i % width, py = i / width;
            Add(px - 1, py); Add(px + 1, py); Add(px, py - 1); Add(px, py + 1);
        }
        if (fringe is not null)
        {
            while (fringe.TryDequeue(out var edge))
            {
                int px = edge % width, py = edge / width;
                uint alpha = ColorAt(px, py) >> 24;
                Extend(px - 1, py, alpha); Extend(px + 1, py, alpha);
                Extend(px, py - 1, alpha); Extend(px, py + 1, alpha);
            }
        }
        void Extend(int px, int py, uint alpha)
        {
            if (!Inside(px, py) || !Allowed(px, py) || states[py * width + px] is 1 or 3) return;
            SealEdge(px, py, ColorAt(px, py), alpha);
        }
        var (bounds, mask) = PixelSelection.Create(width, height, (px, py) => states[py * width + px] is 1 or 3);
        return mask ?? (bounds is { } area ? new PixelSelection(area, Enumerable.Repeat((byte)1, area.Width * area.Height).ToArray()) : null);
    }

    public PointD LayerPointFromCanvas(Document document, Layer layer, PointD point)
    {
        var world = WorldMatrix(document.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        return FromSkia(world).Inverse().Map(point.X, point.Y);
    }

    public Projective ParentCoordinates(Document doc, Layer layer)
    {
        var parent = doc.AllLayers().FirstOrDefault(item => item.Children.Any(child => child.Id == layer.Id));
        return parent is null ? Projective.Identity :
            FromSkia(WorldMatrix(doc.Layers, parent.Id, SKMatrix.Identity) ?? SKMatrix.Identity);
    }

    public Projective ToParentSpace(Document doc, Layer layer, Projective transform)
    {
        var parent = ParentCoordinates(doc, layer);
        var image = layer.ImagePlacement ?? Projective.Identity;
        var coordinates = image.Then(parent);
        return coordinates.Then(transform).Then(coordinates.Inverse());
    }

    private static SKMatrix ToSkia(Projective m) =>
        new((float)m.A, (float)m.B, (float)m.C, (float)m.D, (float)m.E, (float)m.F, (float)m.G, (float)m.H, (float)m.I);

    private static Projective FromSkia(SKMatrix m) =>
        new(m.ScaleX, m.SkewX, m.TransX, m.SkewY, m.ScaleY, m.TransY, m.Persp0, m.Persp1, m.Persp2);

    private static SKMatrix SpatialMatrix(Layer layer) => ToSkia(
        (layer.TransformsEnabled && layer.Kind != LayerKind.Fill ? layer.Transform.Warp ?? Projective.Identity : Projective.Identity)
            .Then(layer.ImagePlacement ?? Projective.Identity));

    private static bool IsPixelGrid(SKMatrix m)
    {
        static bool Near(float value, float expected) => Math.Abs(value - expected) < .0001;
        bool axes = Near(Math.Abs(m.ScaleX), 1) && Near(Math.Abs(m.ScaleY), 1) && Near(m.SkewX, 0) && Near(m.SkewY, 0);
        bool swappedAxes = Near(Math.Abs(m.SkewX), 1) && Near(Math.Abs(m.SkewY), 1) && Near(m.ScaleX, 0) && Near(m.ScaleY, 0);
        return (axes || swappedAxes) && Near(m.TransX, MathF.Round(m.TransX)) &&
            Near(m.TransY, MathF.Round(m.TransY)) && Near(m.Persp0, 0) && Near(m.Persp1, 0) && Near(m.Persp2, 1);
    }

    public Layer PrepareRasterEditing(Document doc, Layer layer, bool compact = false)
    {
        var world = WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        if (IsPixelGrid(world)) return layer;
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        var parentGrid = FindMatrix(doc.Layers, layer.Id, SKMatrix.Identity, SKMatrix.Identity, false, false) ?? SKMatrix.Identity;
        var grid = FromSkia(parentGrid).Inverse();
        var raster = ResolveRaster(layer);
        var area = new Area(0, 0, doc.Width, doc.Height);
        if (raster is not null)
        {
            // Keep any off-canvas source pixels that fit within the supported raster limits.
            var bounds = world.MapRect(SKRect.Create(raster.X, raster.Y, raster.Pixels.Width, raster.Pixels.Height));
            try
            {
                if (compact && layer.Mask is null && !ActiveVectorMask(layer.VectorMask) &&
                    (!layer.TransformsEnabled || !layer.Effects.Any(ProcessesPixels)))
                {
                    var content = ContentBounds(raster.Pixels, raster.X, raster.Y, emptyIfTransparent: true);
                    if (content.IsEmpty) return layer;
                    content.Inflate(1, 1);
                    area = EnclosingPixels(world.MapRect(content));
                }
                else area = EnclosingPixels(new SKRect(Math.Min(0, bounds.Left), Math.Min(0, bounds.Top),
                    Math.Max(doc.Width, bounds.Right), Math.Max(doc.Height, bounds.Bottom)));
            }
            catch (Exception error) when (error is InvalidDataException or OverflowException)
            {
                throw new InvalidDataException("The transformed raster exceeds the editable pixel area.", error);
            }
        }
        Pixels pixels;
        if (raster is { } native && doc.Color != PixelBuffer.Rgba8)
            pixels = Resample(native.Pixels, area, inverse, native.X, native.Y, doc.Color);
        else if (raster is { } input)
        {
            using var output = Surface(area.Width, area.Height);
            using var canvas = new SKCanvas(output);
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(-area.X, -area.Y);
            canvas.Concat(world);
            DrawFrame(canvas, new Frame(input.Pixels, input.X, input.Y));
            canvas.Flush();
            pixels = Unpremultiply(output);
        }
        else pixels = new Pixels(area.Width, area.Height, new byte[area.Width * area.Height * 4]);
        AlphaMask? mask = null;
        if (layer.Mask is not null)
        {
            var gray = MaskView(doc, layer);
            var alpha = new byte[doc.Width * doc.Height];
            for (int i = 0; i < alpha.Length; i++) alpha[i] = gray.Rgba[i * 4];
            mask = new AlphaMask(doc.Width, doc.Height, alpha);
        }
        return layer with
        {
            Pixels = pixels, RasterX = area.X, RasterY = area.Y, RasterGrid = grid,
            PixelShifts = [], Effects = layer.Effects.Where(effect => effect.Kind != EffectKind.Transform).ToArray(), Mask = mask
        };
    }

    public AlphaMask ReprojectMask(Document doc, Layer layer)
    {
        var grayscale = MaskView(doc, layer);
        var alpha = new byte[doc.Width * doc.Height];
        for (int i = 0; i < alpha.Length; i++) alpha[i] = grayscale.Rgba[i * 4];
        return new(doc.Width, doc.Height, alpha);
    }

    private readonly ConditionalWeakTable<Document, Document> resolvedFloating = new();

    public Document ResolveFloating(Document doc) => doc.Floating is null ? doc : resolvedFloating.GetValue(doc, CommitFloating);

    private Document CommitFloating(Document doc)
    {
        var floating = doc.Floating!;
        var committed = doc with { Floating = null };
        if (floating.X == 0 && floating.Y == 0) return committed;
        var layer = doc.AllLayers().FirstOrDefault(item => item.Id == floating.LayerId);
        if (layer is null) return committed;
        var original = committed with { Selection = floating.Source, SelectionMask = floating.Mask };
        var moved = CommitCachedMove(original, layer, floating) ?? MoveSelection(original, layer, floating.Source, floating.X, floating.Y);
        return moved is null ? committed : committed.ReplaceLayer(layer.Id, moved);
    }

    public RasterEdit? CopyPixels(Document doc, string id)
    {
        doc = ResolveFloating(doc);
        var branch = IsolatedBranch(doc.Layers, id);
        if (branch.Length == 0) return null;
        var area = doc.Selection ?? VisibleLayerBounds(doc, id);
        if (area is not { } box) return null;
        var pixels = CompositeRegion(branch, box, NativePrecision(doc));
        if (doc.SelectionMask is null) return new(pixels, box.X, box.Y);
        var selection = new PixelBuffer(box.Width, box.Height, doc.Color);
        for (int y = 0; y < box.Height; y++)
        for (int x = 0; x < box.Width; x++)
        {
            int offset = y * box.Width + x;
            byte amount = doc.SelectionAmount(x + box.X, y + box.Y);
            if (amount == 255) selection.Copy(pixels, offset, offset);
            else if (amount > 0) selection.CopyWithAlpha(pixels, offset, offset, PixelBuffer.Alpha(pixels, offset) * amount / 255d);
        }
        return new(selection.Finish(), box.X, box.Y);
    }

    public Layer BakeStroke(Layer layer, OutlineArgs outline)
    {
        if (ResolveRaster(layer) is not { } raster) return layer;
        var stroked = StrokeEffect(new Frame(raster.Pixels, raster.X, raster.Y),
            new Effect("stroke", EffectKind.Stroke, A: outline.Thickness, Ink: outline.Color, Alignment: outline.Alignment));
        return layer with { Pixels = stroked.Pixels, RasterX = stroked.X, RasterY = stroked.Y, PixelShifts = [] };
    }

    public Layer CrushSelection(Document doc, Layer layer, int size)
    {
        var editable = PrepareRasterEditing(doc, layer);
        if (ResolveRaster(editable) is not { } raster) return layer;
        var working = doc.ReplaceLayer(layer.Id, editable);
        var world = WorldMatrix(working.Layers, editable.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        var before = raster.Pixels;
        var data = new PixelBuffer(before.Width, before.Height, doc.Color);
        data.Copy(before, 0, 0, before.Width * before.Height);
        var area = doc.Selection!.Value;
        if (!world.TryInvert(out var inverse)) return layer;
        for (int y = 0; y < raster.Pixels.Height; y++)
        for (int x = 0; x < raster.Pixels.Width; x++)
        {
            var point = world.MapPoint(x + raster.X + .5f, y + raster.Y + .5f);
            byte weight = doc.SelectionAmount((int)Math.Floor(point.X), (int)Math.Floor(point.Y));
            if (weight == 0) continue;
            int fx = area.X + ((int)point.X - area.X) / size * size;
            int fy = area.Y + ((int)point.Y - area.Y) / size * size;
            var src = inverse.MapPoint(fx + .5f, fy + .5f);
            int sx = (int)Math.Floor(src.X) - raster.X, sy = (int)Math.Floor(src.Y) - raster.Y;
            int destination = y * before.Width + x;
            bool inside = sx >= 0 && sy >= 0 && sx < before.Width && sy < before.Height;
            int sample = sy * before.Width + sx;
            if (inside && weight == 255) data.Copy(before, sample, destination);
            else data.Set(destination, PixelValue.Lerp(data.Get(destination), inside ? PixelBuffer.Get(before, sample) : default, weight / 255d));
        }
        return editable with { Pixels = data.Finish(), RasterX = raster.X, RasterY = raster.Y, PixelShifts = [] };
    }

    public Layer? MoveSelection(Document doc, Layer layer, Area selection, int dx, int dy)
    {
        var editable = PrepareRasterEditing(doc, layer);
        Layer[] Replace(Layer[] layers) => layers.Select(item => item.Id == layer.Id ? editable
            : item.Children.Length == 0 ? item : item with { Children = Replace(item.Children) }).ToArray();
        var working = ReferenceEquals(editable, layer) ? doc : doc with { Layers = Replace(doc.Layers) };
        var edit = TransformPixels(working, editable, selection, new Projective(1, 0, dx, 0, 1, dy));
        return edit?.Shift is null ? null : editable with
        {
            Pixels = edit.Pixels, RasterX = edit.X, RasterY = edit.Y, PixelShifts = []
        };
    }

    public RasterEdit? TransformPixels(Document doc, Layer layer, Area selection, Projective transform, bool antialias = false)
    {
        if (ResolveRaster(layer) is not { } raster) return null;
        var source = raster.Pixels;
        var world = WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        var before = SKRect.Create(selection.X, selection.Y, selection.Width, selection.Height);
        var after = ToSkia(transform).MapRect(before);
        var reverse = transform.Inverse();
        var localReverse = FromSkia(world).Then(reverse).Then(FromSkia(inverse));
        bool filter = antialias && !IntegerTranslation(ToSkia(localReverse));
        var localBefore = inverse.MapRect(before);
        localBefore.Intersect(SKRect.Create(raster.X, raster.Y, source.Width, source.Height));
        var localAfter = inverse.MapRect(after);
        if (localBefore.IsEmpty) return null;
        var area = EnclosingPixels(new SKRect(Math.Min(localBefore.Left, localAfter.Left), Math.Min(localBefore.Top, localAfter.Top),
            Math.Max(localBefore.Right, localAfter.Right), Math.Max(localBefore.Bottom, localAfter.Bottom)));
        if (!filter && doc.Color == PixelBuffer.Rgba8 && source.Native is null && doc.SelectionMask is null &&
            doc.Selection == selection && IntegerTranslation(world) &&
            before.Contains(world.MapRect(SKRect.Create(raster.X, raster.Y, source.Width, source.Height))))
            return TransformWholeRgbaRaster(raster, area, reverse, world.TransX, world.TransY);

        var buffer = new PixelBuffer(area.Width, area.Height, doc.Color);
        int SourceIndex(int x, int y) => x >= raster.X && y >= raster.Y &&
            x - raster.X < source.Width && y - raster.Y < source.Height
            ? (y - raster.Y) * source.Width + x - raster.X : -1;
        PixelValue FilterTransformedPixel(int x, int y)
        {
            var origin = localReverse.Map(x + .5, y + .5);
            var horizontal = localReverse.Map(x + 1.5, y + .5);
            var vertical = localReverse.Map(x + .5, y + 1.5);
            static int Samples(PointD a, PointD b)
            {
                double extent = Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
                return double.IsFinite(extent) ? (int)Math.Ceiling(Math.Clamp(extent * 2, 4, 12)) : 4;
            }

            int columns = Samples(origin, horizontal), rows = Samples(origin, vertical);
            double red = 0, green = 0, blue = 0, alpha = 0;
            for (int sy = 0; sy < rows; sy++)
            for (int sx = 0; sx < columns; sx++)
            {
                var from = localReverse.Map(x + (sx + .5) / columns, y + (sy + .5) / rows);
                if (!double.IsFinite(from.X) || !double.IsFinite(from.Y)) continue;
                int index = SourceIndex((int)Math.Floor(from.X), (int)Math.Floor(from.Y));
                if (index < 0) continue;
                var canvas = world.MapPoint((float)from.X, (float)from.Y);
                byte coverage = doc.SelectionAmount((int)Math.Floor(canvas.X), (int)Math.Floor(canvas.Y));
                if (coverage == 0) continue;
                var pixel = PixelBuffer.Get(source, index);
                double weight = pixel.A * coverage / 255d;
                red += pixel.R * weight;
                green += pixel.G * weight;
                blue += pixel.B * weight;
                alpha += weight;
            }
            return alpha > 0 ? new(red / alpha, green / alpha, blue / alpha, alpha / (columns * rows)) : default;
        }

        bool changed = false;
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            int lx = area.X + x, ly = area.Y + y;
            int index = y * area.Width + x;
            var point = world.MapPoint(lx + .5f, ly + .5f);
            int original = SourceIndex(lx, ly);
            byte cut = doc.SelectionAmount((int)Math.Floor(point.X), (int)Math.Floor(point.Y));
            if (original >= 0)
            {
                if (cut == 0) buffer.Copy(source, original, index);
                else
                {
                    double alpha = PixelBuffer.Alpha(source, original);
                    if (cut < 255) buffer.CopyWithAlpha(source, original, index, alpha * (255 - cut) / 255d);
                    if (alpha != 0) changed = true;
                }
            }

            if (filter)
            {
                if (lx + 1 <= localAfter.Left || lx >= localAfter.Right || ly + 1 <= localAfter.Top || ly >= localAfter.Bottom)
                    continue;
                var filtered = FilterTransformedPixel(lx, ly);
                if (filtered.A <= 0) continue;
                changed = true;
                buffer.Set(index, filtered.Over(buffer.Get(index)));
                continue;
            }

            var from = reverse.Map(point.X, point.Y);
            if (!double.IsFinite(from.X) || !double.IsFinite(from.Y)) continue;
            byte picked = doc.SelectionAmount((int)Math.Floor(from.X), (int)Math.Floor(from.Y));
            if (picked == 0) continue;
            var previous = inverse.MapPoint((float)from.X, (float)from.Y);
            int sample = SourceIndex((int)Math.Floor(previous.X), (int)Math.Floor(previous.Y));
            if (sample < 0 || PixelBuffer.Alpha(source, sample) == 0) continue;
            changed = true;
            var backdrop = buffer.Get(index);
            if (picked == 255 && backdrop.A == 0 || sample == original && picked == cut) buffer.Copy(source, sample, index);
            else
            {
                var foreground = PixelBuffer.Get(source, sample);
                buffer.Set(index, (foreground with { A = foreground.A * picked / 255d }).Over(backdrop));
            }
        }
        if (!changed) return null;
        var edit = new PixelShift(area, [], 0, 0, Patch: buffer.Finish());
        return ApplyShift(raster, edit) with { Shift = edit };
    }

    public RasterEdit ClearSelection(Document doc, Layer layer)
    {
        if (doc.SelectionMask is { Soft: true } && doc.Selection is { } selection)
            return PaintArea(doc, layer, selection, (_, _) => true, (_, _) => default, erase: true);
        var raster = ResolveRaster(layer)!;
        var source = raster.Pixels;
        var world = WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        var mask = PixelSelection.Create(source.Width, source.Height, (x, y) =>
        {
            if (PixelBuffer.Alpha(source, y * source.Width + x) == 0) return false;
            var p = world.MapPoint(x + raster.X + .5f, y + raster.Y + .5f);
            return doc.Selected((int)Math.Floor(p.X), (int)Math.Floor(p.Y));
        });
        if (mask.Bounds is not { } bounds) return raster;
        var operation = new PixelShift(bounds with { X = bounds.X + raster.X, Y = bounds.Y + raster.Y },
            mask.Mask?.Bits ?? [], 0, 0, Clear: true);
        return ApplyShift(raster, operation) with { Shift = operation };
    }

    private static RasterEdit ApplyShift(RasterEdit raster, PixelShift shift)
    {
        var source = raster.Pixels;
        var area = shift.Source;
        int left = Math.Min(raster.X, checked(area.X + shift.Dx));
        int top = Math.Min(raster.Y, checked(area.Y + shift.Dy));
        int right = Math.Max(raster.X + source.Width, checked(area.X + area.Width + shift.Dx));
        int bottom = Math.Max(raster.Y + source.Height, checked(area.Y + area.Height + shift.Dy));
        int width = checked(right - left), height = checked(bottom - top);
        Format.Dimensions(width, height);
        var buffer = new PixelBuffer(width, height, PixelBuffer.Settings(shift.Patch?.Native is not null ? shift.Patch : source));
        int Index(int x, int y) => (y - top) * width + x - left;
        bool Selected(int x, int y) => shift.Bits.Length == 0 || shift.Bits[(y - area.Y) * area.Width + x - area.X] != 0;
        for (int y = 0; y < source.Height; y++)
            buffer.Copy(source, y * source.Width, Index(raster.X, raster.Y + y), source.Width);
        if (shift.Patch is { } patch)
        {
            for (int y = 0; y < patch.Height; y++)
                buffer.Copy(patch, y * patch.Width, Index(area.X, area.Y + y), patch.Width);
            return new(buffer.Finish(), left, top);
        }
        for (int y = area.Y; y < area.Y + area.Height; y++)
        for (int x = area.X; x < area.X + area.Width; x++)
            if (Selected(x, y)) buffer.Set(Index(x, y), default);
        if (!shift.Clear)
            for (int y = area.Y; y < area.Y + area.Height; y++)
            for (int x = area.X; x < area.X + area.Width; x++)
            {
                if (!Selected(x, y)) continue;
                int destination = Index(x + shift.Dx, y + shift.Dy);
                int pixel = (y - raster.Y) * source.Width + x - raster.X;
                var backdrop = buffer.Get(destination);
                var foreground = PixelBuffer.Get(source, pixel);
                if (foreground.A == 0) continue;
                if (backdrop.A == 0) buffer.Copy(source, pixel, destination);
                else buffer.Set(destination, foreground.Over(backdrop));
            }
        return new(buffer.Finish(), left, top);
    }

    public Pixels Stroke(Document doc, Layer layer, StrokeArgs stroke) =>
        PaintStroke(doc, layer, stroke, grow: false).Pixels;

    public RasterEdit StrokeRaster(Document doc, Layer layer, StrokeArgs stroke) =>
        PaintStroke(doc, layer, stroke, grow: !stroke.Erase && stroke.Tone == TonalStroke.None);

    private RasterEdit PaintStroke(Document doc, Layer layer, StrokeArgs stroke, bool grow)
    {
        var raster = ResolveRaster(layer);
        int sourceWidth = raster?.Pixels.Width ?? layer.Width, sourceHeight = raster?.Pixels.Height ?? layer.Height;
        int sourceX = raster?.X ?? layer.RasterX, sourceY = raster?.Y ?? layer.RasterY;
        var bounds = new Area(sourceX, sourceY, sourceWidth, sourceHeight);
        if (grow && (FindMatrix(doc.Layers, layer.Id, SKMatrix.Identity, SKMatrix.Identity, true) ?? SKMatrix.Identity)
            .TryInvert(out var inverse))
        {
            float radius = (float)(stroke.Size / 2 + (stroke.Pencil ? .5 : 0));
            var touched = new SKRect((float)stroke.Points.Min(point => point.X) - radius,
                (float)stroke.Points.Min(point => point.Y) - radius, (float)stroke.Points.Max(point => point.X) + radius,
                (float)stroke.Points.Max(point => point.Y) + radius);
            var selection = doc.Selection ?? new Area(0, 0, doc.Width, doc.Height);
            if (touched.IntersectsWith(SKRect.Create(selection.X, selection.Y, selection.Width, selection.Height)))
            {
                touched.Intersect(SKRect.Create(selection.X, selection.Y, selection.Width, selection.Height));
                var local = inverse.MapRect(touched);
                bounds = EnclosingPixels(SKRect.Union(SKRect.Create(bounds.X, bounds.Y, bounds.Width, bounds.Height), local));
            }
        }

        int width = bounds.Width, height = bounds.Height;
        var settings = doc.Color;
        var buffer = new PixelBuffer(width, height, settings);
        if (raster?.Pixels is { } source)
        {
            if (width == sourceWidth && height == sourceHeight && bounds.X == sourceX && bounds.Y == sourceY)
                buffer.Copy(source, 0, 0, width * height);
            else
                for (int row = 0; row < sourceHeight; row++)
                    buffer.Copy(source, row * sourceWidth, (sourceY + row - bounds.Y) * width + sourceX - bounds.X, sourceWidth);
        }
        bool eightBit = settings.Depth == ChannelDepth.Bit8;
        var (area, coverage) = StrokeCoverage(doc, layer, stroke, width, height, bounds.X, bounds.Y, eightBit, includeTargetEffects: true);
        int firstX = area.X, firstY = area.Y, lastX = firstX + area.Width, lastY = firstY + area.Height, stride = area.Width;
        uint color = Format.Color(stroke.Color);
        double opacity = stroke.Opacity * (stroke.Erase || stroke.Tone != TonalStroke.None ? 1 : (color >> 24) / 255.0);
        var painted = buffer.Finish();
        var tonalRows = painted.Native is null && stroke.Tone != TonalStroke.None ? new byte[256][] : null;
        for (int y = firstY; y < lastY; y++)
        for (int x = firstX; x < lastX; x++)
        {
            double alpha = opacity * coverage[(y - firstY) * stride + x - firstX] / (eightBit ? 255 : 1);
            if (alpha == 0) continue;
            int i = y * width + x;
            if (tonalRows is not null)
            {
                int pixel = i * 4;
                if (painted.Rgba[pixel + 3] == 0) continue;
                int coverageByte = (int)coverage[(y - firstY) * stride + x - firstX];
                var row = tonalRows[coverageByte] ??= ToneLookup(alpha, stroke.Tone == TonalStroke.Dodge);
                painted.Rgba[pixel] = row[painted.Rgba[pixel]];
                painted.Rgba[pixel + 1] = row[painted.Rgba[pixel + 1]];
                painted.Rgba[pixel + 2] = row[painted.Rgba[pixel + 2]];
                continue;
            }
            var backdrop = buffer.Get(i);
            var foreground = PixelValue.FromArgb(color) with { A = alpha };
            if (stroke.Erase) buffer.CopyWithAlpha(buffer.Finish(), i, i, backdrop.A * (1 - alpha));
            else if (stroke.Tone != TonalStroke.None)
            {
                bool dodge = stroke.Tone == TonalStroke.Dodge;
                if (backdrop.A > 0) buffer.Set(i, new(ToneChannel(backdrop.R, alpha, dodge),
                    ToneChannel(backdrop.G, alpha, dodge), ToneChannel(backdrop.B, alpha, dodge), backdrop.A));
            }
            else buffer.Set(i, foreground.Over(backdrop));
        }
        if (raster?.Pixels is { } prior && bounds.X == sourceX && bounds.Y == sourceY && width == sourceWidth && height == sourceHeight)
            strokeDirtyAreas.Add(painted, new(new(prior), new(firstX + sourceX, firstY + sourceY, area.Width, area.Height)));
        return new(buffer.Finish(), bounds.X, bounds.Y);
    }

    private static (Area Bounds, float[] Coverage) StrokeCoverage(Document doc, Layer layer, StrokeArgs stroke,
        int width, int height, int originX, int originY, bool eightBit, bool includeTargetEffects)
    {
        var world = FindMatrix(doc.Layers, layer.Id, SKMatrix.Identity, SKMatrix.Identity, includeTargetEffects) ?? SKMatrix.Identity;
        world = SKMatrix.Concat(world, SKMatrix.CreateTranslation(originX, originY));
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        double radius = stroke.Size / 2;
        double radiusSquared = radius * radius;
        double feather = Math.Max(.5, radius * (1 - stroke.Hardness));
        double solidRadius = Math.Max(0, radius - feather);
        double solidSquared = solidRadius * solidRadius;
        bool affine = world.Persp0 == 0 && world.Persp1 == 0 && world.Persp2 == 1;
        var selection = doc.Selection ?? new Area(0, 0, doc.Width, doc.Height);

        var corners = inverse.MapRect(new SKRect(
            (float)(stroke.Points.Min(p => p.X) - radius), (float)(stroke.Points.Min(p => p.Y) - radius),
            (float)(stroke.Points.Max(p => p.X) + radius), (float)(stroke.Points.Max(p => p.Y) + radius)));
        int firstX = (int)Math.Clamp(Math.Floor(corners.Left), 0, width);
        int firstY = (int)Math.Clamp(Math.Floor(corners.Top), 0, height);
        int lastX = (int)Math.Clamp(Math.Ceiling(corners.Right), firstX, width);
        int lastY = (int)Math.Clamp(Math.Ceiling(corners.Bottom), firstY, height);
        int stride = lastX - firstX;
        var coverage = new float[stride * (lastY - firstY)];

        void Stamp(PointD point)
        {
            if (stroke.Pencil) point = new(Math.Floor(point.X) + .5, Math.Floor(point.Y) + .5);
            var bounds = inverse.MapRect(new SKRect((float)(point.X - radius), (float)(point.Y - radius),
                (float)(point.X + radius), (float)(point.Y + radius)));
            int left = (int)Math.Clamp(Math.Floor(bounds.Left), firstX, lastX);
            int top = (int)Math.Clamp(Math.Floor(bounds.Top), firstY, lastY);
            int right = (int)Math.Clamp(Math.Ceiling(bounds.Right), firstX, lastX);
            int bottom = (int)Math.Clamp(Math.Ceiling(bounds.Bottom), firstY, lastY);
            for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                int i = (y - firstY) * stride + x - firstX;
                if (coverage[i] >= (eightBit ? 255 : 1)) continue;
                float cx = x + .5f, cy = y + .5f;
                var p = affine
                    ? new SKPoint(world.ScaleX * cx + world.SkewX * cy + world.TransX,
                        world.SkewY * cx + world.ScaleY * cy + world.TransY)
                    : world.MapPoint(cx, cy);
                if (p.X < selection.X || p.X >= selection.X + selection.Width ||
                    p.Y < selection.Y || p.Y >= selection.Y + selection.Height) continue;
                double selected = doc.SelectionMask is { } mask ? mask.Amount((int)Math.Floor(p.X), (int)Math.Floor(p.Y)) / 255d : 1;
                if (selected == 0) continue;
                double dx = p.X - point.X, dy = p.Y - point.Y;
                double squared = dx * dx + dy * dy;
                if (squared > radiusSquared) continue;
                double amount = stroke.Pencil || squared <= solidSquared ? 1 : (radius - Math.Sqrt(squared)) / feather;
                amount *= selected;
                coverage[i] = Math.Max(coverage[i], eightBit ? Byte(amount) : (float)amount);
            }
        }

        var previous = stroke.Points[0];
        Stamp(previous);
        double spacing = Math.Max(0.5, radius / 3);
        double remaining = spacing;
        foreach (var point in stroke.Points.Skip(1))
        {
            double dx = point.X - previous.X, dy = point.Y - previous.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (!double.IsFinite(distance) || distance > 1_000_000) throw new InvalidDataException("Stroke segment exceeds the supported length.");
            double offset = remaining;
            for (; offset <= distance; offset += spacing)
                Stamp(new(previous.X + dx * offset / distance, previous.Y + dy * offset / distance));
            remaining = offset - distance;
            previous = point;
        }
        if (remaining < spacing) Stamp(previous);
        return (new(firstX, firstY, stride, lastY - firstY), coverage);
    }

    private static byte[] ToneLookup(double amount, bool dodge)
    {
        var table = new byte[256];
        for (int i = 0; i < table.Length; i++) table[i] = Byte(ToneChannel(i / 255d, amount, dodge));
        return table;
    }

    private static double ToneChannel(double channel, double amount, bool dodge)
    {
        if (amount == 0 || channel is <= 0 or >= 1) return channel;
        return dodge ? 1 - Math.Pow(1 - channel, 1 + amount) : Math.Pow(channel, 1 + amount);
    }

    /// <summary>Maps source coordinates onto the canvas for transformed brush strokes.</summary>
    public static SKMatrix? WorldMatrix(IEnumerable<Layer> layers, string id, SKMatrix parent) =>
        FindMatrix(layers, id, parent, SKMatrix.Identity, true);

    private static SKMatrix? FindMatrix(IEnumerable<Layer> layers, string id, SKMatrix parent, SKMatrix outerEffects, bool includeTargetEffects, bool includeRasterGrid = true)
    {
        foreach (var layer in layers)
        {
            bool skip = !layer.TransformsEnabled;
            var layerOutput = outerEffects;
            if (parent.TryInvert(out var spatialParentInverse))
                layerOutput = SKMatrix.Concat(outerEffects,
                    SKMatrix.Concat(parent, SKMatrix.Concat(SpatialMatrix(layer), spatialParentInverse)));
            bool placedGroup = layer.Kind == LayerKind.Group && layer.Placement != new Placement() && parent.TryInvert(out _);
            var native = SKMatrix.Concat(parent, placedGroup ? (skip ? SKMatrix.Identity : ToSkia(layer.Transform.NativeMatrix(layer.RotationPivot))) : LayerMatrix(layer, skip));
            var effects = SKMatrix.Identity;
            foreach (var effect in layer.Effects)
                if (!skip && layer.Kind != LayerKind.Fill && effect.Enabled && effect.Kind == EffectKind.Transform)
                    effects = SKMatrix.Concat(Matrix(effect.Spatial!), effects);

            if (layer.Kind == LayerKind.Group)
            {
                var placementOutput = layerOutput;
                if (placedGroup && parent.TryInvert(out var parentInverse))
                    placementOutput = SKMatrix.Concat(layerOutput,
                        SKMatrix.Concat(parent, SKMatrix.Concat(PlacementMatrix(layer.Placement), parentInverse)));
                var output = SKMatrix.Concat(placementOutput, effects);
                if (layer.Id == id) return SKMatrix.Concat(includeTargetEffects ? output : placementOutput, native);
                if (FindMatrix(layer.Children, id, native, output, includeTargetEffects, includeRasterGrid) is { } child) return child;
            }
            else if (layer.Id == id)
            {
                if (includeRasterGrid && layer.RasterGrid is { } grid) native = SKMatrix.Concat(native, ToSkia(grid));
                return SKMatrix.Concat(layerOutput, SKMatrix.Concat(native, includeTargetEffects ? effects : SKMatrix.Identity));
            }
        }
        return null;
    }

    private static SKMatrix PlacementMatrix(Placement p) =>
        SKMatrix.Concat(SKMatrix.CreateTranslation((float)p.X, (float)p.Y),
            SKMatrix.CreateScale((float)p.ScaleX, (float)p.ScaleY));

    private static SKMatrix LayerMatrix(Layer layer, bool bypass)
    {
        var placement = PlacementMatrix(layer.Placement);
        return bypass || layer.Kind == LayerKind.Fill ? placement : SKMatrix.Concat(placement, ToSkia(layer.Transform.NativeMatrix(layer.RotationPivot)));
    }

    private static SKMatrix Matrix(Transform t) => SKMatrix.Concat(SKMatrix.CreateTranslation((float)t.X, (float)t.Y),
        SKMatrix.Concat(SKMatrix.CreateRotationDegrees((float)t.Rotation), SKMatrix.CreateScale((float)t.ScaleX, (float)t.ScaleY)));
    private static byte Mix(byte old, byte color, double retained, double alpha, double output) =>
        (byte)Math.Round((old * retained + color * alpha) / output);
    private static byte Byte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
    private static SKBitmap Surface(int width, int height, ColorSettings? precision = null)
    {
        var bitmap = new SKBitmap();
        var info = new SKImageInfo(width, height, precision is null ? SKColorType.Rgba8888 : SKColorType.RgbaF32, SKAlphaType.Premul);
        if (bitmap.TryAllocPixels(info)) return bitmap;
        bitmap.Dispose();
        throw new InvalidDataException($"Could not allocate a {width:N0} × {height:N0} rendering surface.");
    }

    private static SKBitmap Bitmap(Pixels pixels)
    {
        var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
        {
            bitmap.Dispose();
            throw new InvalidDataException($"Could not allocate a {pixels.Width:N0} × {pixels.Height:N0} raster.");
        }
        Marshal.Copy(pixels.Rgba, 0, bitmap.GetPixels(), pixels.Rgba.Length);
        bitmap.NotifyPixelsChanged();
        return bitmap;
    }

    private static Pixels Read(SKBitmap bitmap)
    {
        var bytes = new byte[bitmap.Width * bitmap.Height * 4];
        Marshal.Copy(bitmap.GetPixels(), bytes, 0, bytes.Length);
        return new(bitmap.Width, bitmap.Height, bytes);
    }

    private static Pixels Unpremultiply(SKBitmap bitmap, ColorSettings? precision = null)
    {
        if (precision is not null) return ReadNative(bitmap, precision);
        using var pixmap = bitmap.PeekPixels();
        return ReadIntoArray(bitmap.Width, bitmap.Height, (info, address) =>
            pixmap.ReadPixels(info, address, info.RowBytes));
    }
}
