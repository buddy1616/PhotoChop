using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    internal static Document ResolveDocumentLighting(Document document)
    {
        if (document.Lighting is { Kind: GlobalLightKind.Directional, Altitude: 45 }) return document;
        var lighting = document.Lighting;
        var origin = lighting.Point ?? new PointD(.5, .5);
        var light = new PointD(origin.X * document.Width, origin.Y * document.Height);
        var elevation = Math.Clamp(lighting.Altitude, 5, 89) * Math.PI / 180;
        Layer Resolve(Layer layer)
        {
            var children = layer.Children.Select(Resolve).ToArray();
            var effects = layer.Effects;
            if (effects.Any(effect => effect.Enabled && effect.UseGlobalLight && Effect.UsesLight(effect.Kind)))
            {
                double angle = document.GlobalLightAngle;
                if (lighting.Kind == GlobalLightKind.Point)
                {
                    var bounds = MoveBounds(document, layer) ?? SKRect.Create(document.Width, document.Height);
                    double dx = light.X - bounds.MidX, dy = light.Y - bounds.MidY;
                    if (Math.Abs(dx) + Math.Abs(dy) > 1e-6)
                        angle = (Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360;
                }
                effects = effects.Select(effect =>
                {
                    if (!effect.UseGlobalLight || !Effect.UsesLight(effect.Kind)) return effect;
                    var adjusted = effect with { A = Effect.LightAngle(effect.Kind, angle) };
                    if (effect.Kind is EffectKind.DropShadow or EffectKind.InnerShadow)
                        adjusted = adjusted with { B = Math.Clamp(effect.B / Math.Tan(elevation), -16384, 16384) };
                    if (effect.Kind == EffectKind.BevelEmboss)
                    {
                        var bevel = effect.Lighting ?? new();
                        adjusted = adjusted with { Lighting = bevel with { Depth = bevel.Depth * Math.Cos(elevation) * Math.Sqrt(2) } };
                    }
                    return adjusted;
                }).ToArray();
            }
            return ReferenceEquals(effects, layer.Effects) && children.SequenceEqual(layer.Children, ReferenceEqualityComparer.Instance)
                ? layer : layer with { Effects = effects, Children = children };
        }
        return document with { Layers = document.Layers.Select(Resolve).ToArray() };
    }
}
