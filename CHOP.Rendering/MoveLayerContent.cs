using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public Layer MoveLayerContent(Document doc, Layer layer, PointD worldDelta)
    {
        // Pixel placement is part of the raster and leaves the layer's editable transform untouched.
        var rasterLayer = layer;
        if (layer.Kind != LayerKind.Raster)
        {
            var baked = RasterizeLayer(doc, layer with { Opacity = 1, Blend = Blend.Normal,
                Effects = layer.Effects.Where(effect => effect.Kind != EffectKind.BlendMode).ToArray() });
            rasterLayer = new Layer(layer.Id, layer.Name, LayerKind.Raster)
            {
                Pixels = baked.Pixels, RasterX = baked.X, RasterY = baked.Y, Width = baked.Pixels.Width, Height = baked.Pixels.Height,
                Opacity = layer.Opacity, Visible = layer.Visible, Blend = CommandEngine.EffectiveBlend(layer), Clipped = layer.Clipped
            };
        }
        var working = ReferenceEquals(layer, rasterLayer) ? doc : doc.ReplaceLayer(layer.Id, rasterLayer);
        if (ReferenceEquals(layer, rasterLayer) && layer.Pixels is not null && layer.Mask is null &&
            !ActiveVectorMask(layer.VectorMask) && (!layer.TransformsEnabled || !layer.Effects.Any(ProcessesPixels)) &&
            WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) is { Persp0: 0, Persp1: 0 } existing &&
            !IsPixelGrid(existing) && existing.TryInvert(out var contentInverse))
        {
            // Move the raster grid without resampling it to the size of the document first.
            var delta = contentInverse.MapVector((float)Math.Round(worldDelta.X, MidpointRounding.AwayFromZero),
                (float)Math.Round(worldDelta.Y, MidpointRounding.AwayFromZero));
            int x = checked((int)Math.Round(delta.X)), y = checked((int)Math.Round(delta.Y));
            var grid = new Projective(1, 0, delta.X - x, 0, 1, delta.Y - y).Then(layer.RasterGrid ?? Projective.Identity);
            return layer with { RasterX = checked(layer.RasterX + x), RasterY = checked(layer.RasterY + y),
                RasterGrid = grid == Projective.Identity ? null : grid };
        }

        var editable = PrepareRasterEditing(working, rasterLayer);
        if (ResolveRaster(editable) is not { } pixels) return layer;
        if (!ReferenceEquals(editable, rasterLayer)) working = working.ReplaceLayer(layer.Id, editable);
        var world = WorldMatrix(working.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        var offset = inverse.MapVector((float)worldDelta.X, (float)worldDelta.Y);
        return editable with
        {
            Pixels = pixels.Pixels, PixelShifts = [],
            RasterX = checked(pixels.X + (int)Math.Round(offset.X, MidpointRounding.AwayFromZero)),
            RasterY = checked(pixels.Y + (int)Math.Round(offset.Y, MidpointRounding.AwayFromZero))
        };
    }
}
