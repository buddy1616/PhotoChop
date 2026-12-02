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
        var boundsLocal = SKRect.Create(layer.RasterX, layer.RasterY, layer.Pixels?.Width ?? layer.Width, layer.Pixels?.Height ?? layer.Height);
        if (layer.Kind == LayerKind.Path)
        {
            var points = layer.Contours.SelectMany(contour => contour.Nodes).SelectMany(node =>
                new[] { node.Point, node.Incoming ?? node.Point, node.Outgoing ?? node.Point }).ToArray();
            if (points.Length == 0) return null;
            boundsLocal = new((float)points.Min(p => p.X), (float)points.Min(p => p.Y),
                (float)points.Max(p => p.X), (float)points.Max(p => p.Y));
        }
        if (layer.IsLayoutGroup) boundsLocal.Inflate((float)layer.Layout!.StrokeWidth, (float)layer.Layout.StrokeWidth);
        return world.MapRect(boundsLocal);
    }

    public unsafe (Pixels Pixels, SKMatrix World, SKRect Bounds)? MoveGhost(Document doc, Layer layer)
    {
        if (layer.Kind is LayerKind.Group or LayerKind.Effect or LayerKind.Fill || !layer.Visible ||
            TextMoveMatrix(doc.Layers, layer.Id) is not { Persp0: 0, Persp1: 0, Persp2: 1 } world) return null;
        var frame = PrepareLayer(layer with { Mask = null, VectorMask = null, FillOpacity = 1 }, [], fillArea: null);
        if (frame is null) return null;
        var source = frame.Pixels;
        var bounds = world.MapRect(ContentBounds(source, frame.X, frame.Y));
        world = SKMatrix.Concat(world, SKMatrix.CreateTranslation(frame.X, frame.Y));
        if (Math.Max(source.Width, source.Height) <= 768) return (source, world, bounds);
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
            if (image is null) return null;
            canvas.DrawImage(image, SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear));
            canvas.Flush();
        }
        world = SKMatrix.Concat(world, SKMatrix.CreateScale(source.Width / (float)width, source.Height / (float)height));
        return (Unpremultiply(preview), world, bounds);
    }
    private static SKRect ContentBounds(Pixels pixels, int x, int y)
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
        return right < 0 ? SKRect.Create(x, y, pixels.Width, pixels.Height)
            : SKRect.Create(x + left, y + top, right - left + 1, bottom - top + 1);
    }

}
