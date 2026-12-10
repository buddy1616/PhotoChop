using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public static SKRect? MoveBounds(Document doc, Layer layer)
    {
        if (!layer.Visible) return null;
        if (layer.Kind == LayerKind.Group && !layer.IsLayoutGroup)
        {
            SKRect? result = null;
            foreach (var child in layer.Children)
                if (MoveBounds(doc, child) is { } bounds)
                    result = result is { } previous ? SKRect.Union(previous, bounds) : bounds;
            return result;
        }
        if (TextMoveMatrix(doc.Layers, layer.Id) is not { } world) return null;
        var (width, height) = layer is { Kind: LayerKind.Audio, Visualizer: { IsVisual: true } spectrum }
            ? spectrum.SizeOn(layer) : (layer.Pixels?.Width ?? layer.Width, layer.Pixels?.Height ?? layer.Height);
        var boundsLocal = SKRect.Create(layer.RasterX, layer.RasterY, width, height);
        if (layer.Kind == LayerKind.Path)
        {
            var points = layer.Contours.SelectMany(contour => contour.Nodes).SelectMany(node =>
                new[] { node.Point, node.Incoming ?? node.Point, node.Outgoing ?? node.Point }).ToArray();
            if (points.Length == 0) return null;
            boundsLocal = new((float)points.Min(p => p.X), (float)points.Min(p => p.Y),
                (float)points.Max(p => p.X), (float)points.Max(p => p.Y));
        }
        if (layer.IsLayoutObject)
        {
            if (layer.Layout!.Shape == LayoutShape.Line)
            {
                float half = (float)Math.Max(.5, layer.Layout.StrokeWidth / 2);
                boundsLocal.Top = boundsLocal.MidY - half;
                boundsLocal.Bottom = boundsLocal.Top + half * 2;
            }
            var padding = LayoutGeometry.BufferPixels(layer);
            boundsLocal.Inflate(padding, padding);
        }
        if (layer.IsLayoutGroup) boundsLocal.Inflate((float)layer.Layout!.StrokeWidth, (float)layer.Layout.StrokeWidth);
        return world.MapRect(boundsLocal);
    }

    private sealed record GhostImage(Pixels Pixels, SKRect ContentBounds);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pixels, GhostImage> moveGhosts = new();

    public unsafe (Pixels Pixels, SKMatrix World, SKRect Bounds)? MoveGhost(Document doc, Layer layer)
    {
        if (layer.Kind is LayerKind.Group or LayerKind.Effect or LayerKind.Fill || !layer.Visible ||
            TextMoveMatrix(doc.Layers, layer.Id) is not { Persp0: 0, Persp1: 0, Persp2: 1 } world) return null;
        if (layer.Kind == LayerKind.ParticleEmitter)
            layer = PrepareEmitters(doc with { AnimateEmitters = false }).AllLayers().First(item => item.Id == layer.Id);
        var frame = PrepareLayer(layer with { Mask = null, VectorMask = null, FillOpacity = 1 }, [], fillArea: null);
        if (frame is null) return null;
        var source = frame.Pixels;
        var ghost = moveGhosts.GetValue(source, CreateGhostImage);
        var local = ghost.ContentBounds;
        local.Offset(frame.X, frame.Y);
        var bounds = world.MapRect(local);
        world = SKMatrix.Concat(world, SKMatrix.CreateTranslation(frame.X, frame.Y));
        world = SKMatrix.Concat(world, SKMatrix.CreateScale(source.Width / (float)ghost.Pixels.Width,
            source.Height / (float)ghost.Pixels.Height));
        return (ghost.Pixels, world, bounds);
    }

    private static unsafe GhostImage CreateGhostImage(Pixels source)
    {
        var bounds = ContentBounds(source, 0, 0);
        if (Math.Max(source.Width, source.Height) <= 768) return new(source, bounds);
        double factor = 768d / Math.Max(source.Width, source.Height);
        int width = Math.Max(1, (int)Math.Round(source.Width * factor)), height = Math.Max(1, (int)Math.Round(source.Height * factor));
        using var preview = Surface(width, height);
        using var canvas = new SKCanvas(preview);
        canvas.Clear(SKColors.Transparent);
        fixed (byte* bytes = source.Rgba)
        {
            var info = new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var pixmap = new SKPixmap(info, (IntPtr)bytes, info.RowBytes);
            using var image = SKImage.FromPixels(pixmap);
            if (image is null) return new(source, bounds);
            canvas.DrawImage(image, SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear));
            canvas.Flush();
        }
        return new(Unpremultiply(preview), bounds);
    }

    private static SKRect ContentBounds(Pixels pixels, int x, int y, bool emptyIfTransparent = false)
    {
        int left = pixels.Width, right = -1, top = pixels.Height, bottom = -1;
        for (int row = 0; row < pixels.Height; row++)
        {
            int start = row * pixels.Width * 4 + 3;
            for (int col = 0; col < pixels.Width; col++)
            {
                if (pixels.Rgba[start + col * 4] == 0) continue;
                top = Math.Min(top, row);
                bottom = row;
                left = Math.Min(left, col);
                right = Math.Max(right, col);
                if (left == 0 && right == pixels.Width - 1) break;
            }
        }
        return right < 0 ? (emptyIfTransparent ? SKRect.Empty : SKRect.Create(x, y, pixels.Width, pixels.Height))
            : SKRect.Create(x + left, y + top, right - left + 1, bottom - top + 1);
    }

}
