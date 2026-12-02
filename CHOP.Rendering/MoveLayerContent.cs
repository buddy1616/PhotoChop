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
