using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public Area? RenderedLayerBounds(Document document, string id)
    {
        var layers = IsolatedBranch(ProfiledLayers(ResolveDocumentLighting(document)), id);
        var viewport = SKRect.Create(document.Width, document.Height);
        SKRect? candidate = Measure(layers);
        if (candidate is not { IsEmpty: false } bounds) return null;
        bounds.Inflate(2, 2);
        var area = EnclosingPixels(bounds);
        var pixels = CompositeRegion(layers, area);
        var occupied = ContentBounds(pixels, area.X, area.Y, emptyIfTransparent: true);
        return occupied.IsEmpty ? null : EnclosingPixels(occupied);

        SKRect? Measure(Layer[] tier)
        {
            SKRect? extent = null;
            foreach (var layer in tier)
            {
                if (!layer.Visible || layer.Opacity == 0 || layer.Kind == LayerKind.Effect) continue;
                SKRect? worldBounds = null;
                var effects = layer.TransformsEnabled ? layer.Effects : [];
                if (layer.IsLayoutGroup)
                {
                    if (MoveBounds(document, layer) is { } layout)
                    {
                        float shadow = (float)(layer.Layout?.Shadow is { } drop
                            ? Math.Max(Math.Abs(drop.X), Math.Abs(drop.Y)) + 4 * drop.Blur : 0);
                        layout.Inflate(shadow, shadow);
                        worldBounds = layout;
                    }
                }
                else if (layer.Kind == LayerKind.Group)
                    worldBounds = Measure(layer.Children);
                else if (layer.Kind == LayerKind.Fill)
                    worldBounds = viewport;
                else if (PrepareLayer(layer, effects) is { } frame &&
                    FindMatrix(layers, layer.Id, SKMatrix.Identity, SKMatrix.Identity, includeTargetEffects: false) is { } matrix)
                    worldBounds = matrix.MapRect(SKRect.Create(frame.X, frame.Y, frame.Pixels.Width, frame.Pixels.Height));

                if (worldBounds is not { IsEmpty: false } measured) continue;
                if (layer.Kind is LayerKind.Group or LayerKind.Fill)
                {
                    var world = FindMatrix(layers, layer.Id, SKMatrix.Identity, SKMatrix.Identity, includeTargetEffects: false) ?? SKMatrix.Identity;
                    float scale = Math.Max(1, Math.Max(Math.Abs(world.ScaleX) + Math.Abs(world.SkewX),
                        Math.Abs(world.ScaleY) + Math.Abs(world.SkewY)));
                    foreach (var effect in effects.Where(ProcessesPixels))
                    {
                        float reach = (float)(EffectSupport(effect) ??
                            (effect.Kind is EffectKind.Extrude or EffectKind.MotionBlur ? Math.Max(Math.Abs(effect.A), Math.Abs(effect.B)) + 2 : 0));
                        if (effect.Kind == EffectKind.Replicator)
                        {
                            var repeat = effect.Replication ?? new();
                            reach = repeat.Type switch
                            {
                                ReplicationType.Radial => 2 * repeat.Radius + Math.Max(measured.Width, measured.Height),
                                ReplicationType.Random => repeat.RandomSpread,
                                ReplicationType.Fractal => repeat.FractalDepth * repeat.FractalDistance,
                                _ => Math.Max(repeat.Columns * (measured.Width + repeat.HorizontalSpacing),
                                    repeat.Rows * (measured.Height + repeat.VerticalSpacing))
                            };
                        }
                        measured.Inflate(reach * scale, reach * scale);
                    }
                }
                extent = extent is { } previous ? SKRect.Union(previous, measured) : measured;
            }
            return extent;
        }
    }
}
