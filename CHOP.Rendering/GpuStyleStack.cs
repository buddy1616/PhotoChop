using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public sealed partial class GpuCompositor
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pixels, EffectTextureKeys> haloEffectKeys = new();

        private sealed record StyleStage(Pixels Source, SKImage Input, Effect[] Prefix, int X, int Y, SKImage Silhouette, int ShapeX, int ShapeY,
            Action<SKImage, int, int> Continue, bool HaloOnly = false);

        private bool TryDrawStyleStack(SKCanvas target, Layer layer, Area? fillArea, SKPaint paint, object? owner,
            object? maskOwner, object? documentOwner, Effect[] ordered, Effect? backdropGlow = null, Frame? supplied = null, SKImage? suppliedImage = null)
        {
            bool hasMask = layer.MaskEnabled && layer.Mask is not null || ActiveVectorMask(layer.VectorMask);
            if (ordered.Length > 12 || backdropGlow is null &&
                    (ordered.Length == 0 || supplied is null && !hasMask && (ordered.Length == 1 || ordered.All(CanRunPointwise))) ||
                backdropGlow is not null && !effectOptions.AllowsOuterGlow ||
                ordered.Any(effect => !effectOptions.Allows(effect.Kind) || ReducesOverlayCoverage(effect)) ||
                layer.FillOpacity != 1 && !effectOptions.Allows(EffectKind.Opacity))
                return false;
            if (layer.FillOpacity != 1)
                ordered = [.. ordered, new Effect("fill-opacity", EffectKind.Opacity, A: layer.FillOpacity)];

            var source = supplied ?? renderer.PrepareLayer(hasMask ? layer with { Mask = null, VectorMask = null, FillOpacity = 1 } :
                layer with { FillOpacity = 1 }, [], fillArea: fillArea);
            if (source is null) return true;
            if (source.Pixels.Native is not null ||
                Math.Max(source.Pixels.Width, source.Pixels.Height) > context.MaxRenderTargetSize) return false;

            var haloPrefix = backdropGlow is null ? null : ordered.Append(backdropGlow).ToArray();
            var prefixes = Enumerable.Range(1, ordered.Length).Select(length => ordered[..length]).ToArray();
            bool completed = false;
            if (suppliedImage is not null)
                DrawNext(0, suppliedImage, source.X, source.Y, suppliedImage, source.Pixels);
            else if (hasMask)
                UseMaskedStyleSource(layer, source, owner, maskOwner, (key, image) =>
                    DrawNext(0, image, source.X, source.Y, image, key));
            else textures.Use(source.Pixels, Upload, image => DrawNext(0, image, source.X, source.Y, image, source.Pixels),
                renderer.Diagnostics, "GPU texture cache", owner);
            return completed;

            void DrawNext(int index, SKImage image, int x, int y, SKImage silhouette, Pixels key)
            {
                if (index == ordered.Length)
                {
                    if (backdropGlow is null) DrawResult();
                    else
                    {
                        var glowStage = new StyleStage(key, image, haloPrefix!, x, y, silhouette, source.X, source.Y,
                            (halo, hx, hy) =>
                            {
                                using var blender = CreateBlender(backdropGlow.Mode, backdropGlow.ProfiledCmykStyle);
                                using var glowPaint = new SKPaint { Color = paint.Color, BlendMode = ToSkiaBlend(backdropGlow.Mode) };
                                if (blender is not null) glowPaint.Blender = blender;
                                target.DrawImage(halo, hx, hy, new SKSamplingOptions(SKFilterMode.Linear), glowPaint);
                                DrawResult();
                            }, HaloOnly: true);
                        TryDrawOuterGlow(target, layer, fillArea, paint, owner, backdropGlow, glowStage);
                    }

                    void DrawResult()
                    {
                        target.DrawImage(image, x, y, new SKSamplingOptions(SKFilterMode.Linear), paint);
                        renderer.Diagnostics?.Count("GPU resident style stack");
                        completed = true;
                    }
                    return;
                }

                var effect = ordered[index];
                var stage = new StyleStage(key, image, prefixes[index], x, y, silhouette, source.X, source.Y,
                    (result, left, top) => DrawNext(index + 1, result, left, top, silhouette, key));
                bool success = effect.Kind switch
                {
                    EffectKind.Stroke => TryDrawStroke(target, layer, fillArea, paint, owner, effect, stage),
                    EffectKind.DropShadow when effect.Spread == 100 =>
                        TryDrawHardShadow(target, layer, fillArea, paint, owner, effect, stage),
                    EffectKind.DropShadow => TryDrawSoftShadow(target, layer, fillArea, paint, owner, effect, stage),
                    EffectKind.GaussianBlur => TryDrawGaussian(target, layer, fillArea, paint, owner, effect, stage),
                    EffectKind.InnerShadow or EffectKind.Glow when effect.Kind == EffectKind.InnerShadow ||
                        effect.Alignment != StrokeAlignment.Outside =>
                        TryDrawInnerStyle(target, layer, fillArea, paint, owner, effect, stage),
                    EffectKind.Glow when effect.Alignment == StrokeAlignment.Outside && effectOptions.AllowsOuterGlow =>
                        TryDrawOuterGlow(target, layer, fillArea, paint, owner, effect, stage),
                    EffectKind.BevelEmboss =>
                        TryDrawBevel(target, layer, fillArea, paint, owner, effect, stage),
                    _ => CanRunPointwise(effect) && DrawStyleStage(stage, effect,
                        size => new(0, 0, size.Width, size.Height), RenderPointwise, owner)
                };
                if (!success) renderer.Diagnostics?.Count($"GPU style stack rejected · {effect.Kind} · unsupported parameters or GPU surface");

                SKImage? RenderPointwise(SKImage input, Area region)
                {
                    using var shader = BuildPointwiseShader(input, [effect], png =>
                    {
                        SKShader? result = null;
                        textures.Use(renderer.ReadPatternTile(png), Upload, tile => result = PatternTileShader(tile),
                            renderer.Diagnostics, "GPU pattern tile cache", documentOwner);
                        return result;
                    });
                    if (shader is null) return null;
                    using var surface = CreateSpatialSurface(region.Width, region.Height);
                    if (surface is null) return null;
                    DrawPointwiseShader(surface.Canvas, shader);
                    return surface.Snapshot();
                }
            }
        }

        private bool DrawStyleStage(StyleStage stage, Effect effect, Func<SKSizeI, Area> bounds,
            Func<SKImage, Area, SKImage?> render, object? owner)
        {
            var region = bounds(new(stage.Input.Width, stage.Input.Height));
            if (Math.Max(region.Width, region.Height) > context.MaxRenderTargetSize) return false;
            var diagnostics = renderer.Diagnostics;
            var keys = stage.HaloOnly ? haloEffectKeys : stackEffectKeys;
            var key = keys.GetOrCreateValue(stage.Source).Get(stage.Source, stage.Prefix, out var expired);
            if (expired is not null) textures.RemoveExpiredEffect(expired, diagnostics);
            try
            {
                textures.Use(key, _ =>
                {
                    using var timing = diagnostics?.Measure($"GPU style submission · {effect.Kind}");
                    var result = render(stage.Input, region) ?? throw new PointwiseUnavailableException();
                    diagnostics?.Count($"GPU effect · {effect.Kind}");
                    return result;
                }, image => stage.Continue(image, stage.X + region.X, stage.Y + region.Y),
                    diagnostics, "GPU style stage cache", owner, (long)region.Width * region.Height * 4);
                return true;
            }
            catch (PointwiseUnavailableException) { return false; }
        }
    }
}
