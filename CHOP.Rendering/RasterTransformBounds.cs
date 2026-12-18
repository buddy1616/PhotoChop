using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public Area? RasterTransformBounds(Document document, Layer layer)
    {
        if (ResolveRaster(layer) is not { } raster ||
            WorldMatrix(document.Layers, layer.Id, SKMatrix.Identity) is not { } world) return null;
        if (document.Selection is { } selection)
            return SelectedContentBounds(document, layer, selection);

        var content = ContentBounds(raster.Pixels, raster.X, raster.Y, emptyIfTransparent: true);
        return content.IsEmpty ? null : EnclosingPixels(world.MapRect(content));
    }

    public Document TrimCanvasPadding(Document document)
    {
        Layer[] TrimTier(Layer[] tier)
        {
            var result = tier.Select(Trim).ToArray();
            return result.SequenceEqual(tier, ReferenceEqualityComparer.Instance) ? tier : result;
        }

        Layer Trim(Layer layer)
        {
            if (layer.Children.Length != 0)
            {
                if (layer.Effects.Length != 0) return layer;
                var children = TrimTier(layer.Children);
                return ReferenceEquals(layer.Children, children) ? layer : layer with { Children = children };
            }
            if (layer.Kind != LayerKind.Raster || layer.Pixels is not { } source || layer.PixelShifts.Length != 0 ||
                layer.Mask is not null || layer.VectorMask is not null || layer.Effects.Length != 0 || layer.SourceChannels is not null ||
                WorldMatrix(document.Layers, layer.Id, SKMatrix.Identity) is not { } matrix || !IntegerTranslation(matrix))
                return layer;

            int x = layer.RasterX + (int)matrix.TransX, y = layer.RasterY + (int)matrix.TransY;
            int left = Math.Max(0, -x), top = Math.Max(0, -y);
            int right = Math.Min(source.Width, document.Width - x), bottom = Math.Min(source.Height, document.Height - y);
            if (left >= right || top >= bottom ||
                left == 0 && top == 0 && right == source.Width && bottom == source.Height)
                return layer;

            bool Occupied(int row, int first, int end)
            {
                for (int col = first; col < end; col++)
                    if (PixelBuffer.Alpha(source, row * source.Width + col) > 0) return true;
                return false;
            }
            for (int row = 0; row < source.Height; row++)
            {
                bool outside = row < top || row >= bottom;
                if (outside ? Occupied(row, 0, source.Width) :
                    Occupied(row, 0, left) || Occupied(row, right, source.Width)) return layer;
            }
            int width = right - left, height = bottom - top;
            var cropped = new PixelBuffer(width, height, PixelBuffer.Settings(source));
            for (int row = 0; row < height; row++)
                cropped.Copy(source, (top + row) * source.Width + left, row * width, width);
            return layer with { Pixels = cropped.Finish(), RasterX = layer.RasterX + left, RasterY = layer.RasterY + top,
                Width = width, Height = height };
        }

        var layers = TrimTier(document.Layers);
        return ReferenceEquals(layers, document.Layers) ? document : document with { Layers = layers };
    }

}
