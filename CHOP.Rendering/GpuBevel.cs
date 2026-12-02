using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static readonly Lazy<SKRuntimeEffect?> BevelDistance = new(() => Compile("""
        uniform shader inputImage;
        uniform shader source;
        uniform int radius;
        uniform int vertical;
        uniform float size;
        uniform int alignment;
        float4 main(float2 p) {
            float2 nearest = float2(float(radius * radius));
            for (int i = -17; i <= 17; i++) {
                if (i >= -radius && i <= radius) {
                    float d = float(i*i);
                    if (vertical == 0) {
                        if (inputImage.eval(p + float2(float(i),0)).a < .5) nearest.x = min(nearest.x,d);
                        else nearest.y = min(nearest.y,d);
                    } else {
                        nearest = min(nearest, d + inputImage.eval(p + float2(0,float(i))).rg * 512);
                    }
                }
            }
            if (vertical == 0) return float4(nearest / 512,0,1);
            float signedDistance = source.eval(p).a >= .5
                ? (alignment == 1 ? size : sqrt(nearest.x)-.5)
                : (alignment == 0 ? -size : .5-sqrt(nearest.y));
            float offset = alignment == 0 ? 0 : alignment == 1 ? size : size*.5;
            float relief = clamp((signedDistance+offset) / size,0,1);
            return float4(relief);
        }
        """));

    private static readonly Lazy<SKRuntimeEffect?> BevelBox = new(() => Compile("""
        uniform shader coverage;
        uniform float2 direction;
        uniform int radius;
        uniform float amount;
        float4 main(float2 p) {
            float total = 0;
            for (int i = -17; i <= 17; i++)
                if (i >= -radius && i <= radius) total += coverage.eval(p + direction * float(i)).a;
            return float4(mix(coverage.eval(p).a,total/float(2*radius+1),amount));
        }
        """));

    private static readonly Lazy<SKRuntimeEffect?> BevelLightingShader = new(() => Compile(CoverageCurveSource + """
        uniform shader source;
        uniform shader relief;
        uniform shader shape;
        uniform shader tile;
        uniform float2 lightDirection;
        uniform float depth;
        uniform float opacity;
        uniform float4 highlight;
        uniform float4 shadow;
        uniform float2 contrast;
        uniform int highlightMode;
        uniform int shadowMode;
        uniform int contour;
        uniform int hard;
        uniform int textureKind;
        uniform float2 textureSettings;
        uniform float2 shapeOffset;
        uniform int alignment;
        uniform int premultiplied;
        float heightAt(float2 p) {
            float2 cell = floor(floor(p) / textureSettings.x);
            if (textureKind == 3) {
                float4 texel = tile.eval(cell+.5);
                return (texel.r-.5)*texel.a;
            }
            if (textureKind == 2) {
                float2 band = mod(cell,8);
                return -.35 + (band.x < 3 ? .35 : 0) + (band.y < 3 ? .35 : 0);
            }
            return mod(floor(cell.x/8)+floor(cell.y/8),2) == 0 ? -.28 : .30;
        }
        float4 main(float2 p) {
            float4 x = source.eval(p);
            if (premultiplied != 0 && x.a > 0)
                x.rgb = floor(clamp(x.rgb/x.a,0,1)*255+.5)/255;
            float shapeAlpha = shape.eval(p).a;
            float2 q = p + shapeOffset;
            float2 dx = float2(1,0), dy = float2(0,1);
            float2 slope = depth * float2(relief.eval(p+dx).a-relief.eval(p-dx).a,
                relief.eval(p+dy).a-relief.eval(p-dy).a);
            if (textureKind != 0)
                slope += textureSettings.y * shapeAlpha * float2(heightAt(q+dx)-heightAt(q-dx),heightAt(q+dy)-heightAt(q-dy));
            float light = -dot(slope,lightDirection) / sqrt(1+dot(slope,slope));
            float magnitude = abs(light);
            if (hard == 1) magnitude = magnitude*magnitude*(3-2*magnitude);
            magnitude = 1-pow(1-clamp(magnitude,0,1),light < 0 ? contrast.y : contrast.x);
            float4 ink = light < 0 ? shadow : highlight;
            int mode = light < 0 ? shadowMode : highlightMode;
            float3 blend = mode == 1 ? x.rgb*ink.rgb : mode == 2 ? 1-(1-x.rgb)*(1-ink.rgb) : ink.rgb;
            float strength = curve(magnitude,contour)*ink.a*opacity;
            if (alignment != 1) x.rgb = mix(x.rgb,blend,strength*shapeAlpha);
            float outer = alignment == 0 ? 0 : strength*clamp(2*relief.eval(p).a,0,1);
            float4 result = float4(x.rgb*x.a,x.a) + float4(ink.rgb*outer,outer)*(1-x.a);
            return clamp(result,0,1);
        }
        """));

    public sealed partial class GpuCompositor
    {
        private bool TryDrawBevel(SKCanvas target, Layer layer, Area? fillArea, SKPaint paint, object? owner, Effect effect, StyleStage? stage = null)
        {
            var lighting = effect.Lighting ?? new();
            var texture = effect.Texture;
            if (effect.Size is < 1 or > 16 || effect.ProfiledCmykStyle ||
                lighting.HighlightMode is not (Blend.Normal or Blend.Multiply or Blend.Screen) ||
                lighting.ShadowMode is not (Blend.Normal or Blend.Multiply or Blend.Screen) ||
                (texture is { Depth: > 0 } && (texture.Scale * 256 != Math.Truncate(texture.Scale * 256) ||
                    texture is { Png: null, Preset: TexturePreset.Grain }))) return false;

            double sigma = lighting.Technique switch
            {
                BevelTechnique.ChiselHard => lighting.Soften,
                BevelTechnique.ChiselSoft => Math.Sqrt(lighting.Soften * lighting.Soften + Math.Pow(Math.Max(.65, effect.Size / 10), 2)),
                _ => Math.Sqrt(lighting.Soften * lighting.Soften + effect.Size * effect.Size / 9)
            };
            int radius = sigma == 0 ? 0 : Math.Max(1, (int)Math.Round((Math.Sqrt(1 + 4 * sigma * sigma) - 1) / 2));
            int search = lighting.Technique == BevelTechnique.Smooth ? 0 : (int)Math.Ceiling(effect.Size) + 1;
            if (radius > 17) return false;

            int outputPadding = effect.Alignment == StrokeAlignment.Inside ? 0 : (int)Math.Ceiling(effect.Size * 3);
            return DrawCachedSpatial(target, layer, fillArea, paint, owner, effect, stage,
                pixels => new(-outputPadding, -outputPadding, pixels.Width + 2 * outputPadding, pixels.Height + 2 * outputPadding),
                (image, region) =>
                {
                    var silhouette = stage?.Silhouette ?? image;
                    int shapeX = stage is null ? 0 : stage.X - stage.ShapeX;
                    int shapeY = stage is null ? 0 : stage.Y - stage.ShapeY;
                    int padding = radius * 3 + search;
                    int width = silhouette.Width + 2 * padding, height = silhouette.Height + 2 * padding;
                    if (Math.Max(width, height) > Math.Min(context.MaxRenderTargetSize, 16384) ||
                        (long)width * height > 32_000_000) return null;
                    return RenderBevel(image, silhouette, shapeX, shapeY, region, effect, lighting, texture, sigma, radius,
                        search, padding, width, height, owner);
                });
        }

        private SKImage? RenderBevel(SKImage image, SKImage silhouette, int shapeX, int shapeY, Area region, Effect effect, BevelLighting lighting, LayerTexture? texture,
            double sigma, int radius, int search, int padding, int width, int height, object? owner)
        {
            if (BevelLightingShader.Value is not { } lightShader || BevelDistance.Value is not { } distance ||
                BevelBox.Value is not { } box) return null;
            var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
            using var original = image.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling);
            using var shape = silhouette.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling,
                SKMatrix.CreateTranslation(-shapeX, -shapeY));
            using var padded = silhouette.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling,
                SKMatrix.CreateTranslation(padding, padding));
            if (original is null || shape is null || padded is null) return null;
            SKImage? coverage = null;
            try
            {
                if (search > 0)
                {
                    using var horizontal = Distance(padded, false);
                    using var horizontalShader = horizontal?.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling);
                    if (horizontalShader is null || (coverage = Distance(horizontalShader, true)) is null) return null;
                }
                for (int pass = 0; radius > 0 && pass < 6; pass++)
                {
                    using var child = coverage?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling);
                    using var filter = box.ToShader(new SKRuntimeEffectUniforms(box)
                    {
                        ["direction"] = pass % 2 == 0 ? new float[] { 1, 0 } : new float[] { 0, 1 },
                        ["radius"] = radius, ["amount"] = (float)Math.Min(1, sigma * sigma / 2)
                    }, new SKRuntimeEffectChildren(box) { ["coverage"] = child ?? padded });
                    var next = RenderRelief(filter);
                    if (next is null) return null;
                    coverage?.Dispose();
                    coverage = next;
                }
                using var relief = coverage?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling,
                    SKMatrix.CreateTranslation(-padding - shapeX, -padding - shapeY));
                if (relief is null) return null;
                using var tile = MakeTile();
                if (texture is { Depth: > 0, Png: not null } && tile is null) return null;

                double angle = effect.A * Math.PI / 180;
                double altitude = Math.Cos(effect.B * Math.PI / 180) * (lighting.Down ? -1 : 1);
                var uniforms = new SKRuntimeEffectUniforms(lightShader)
                {
                    ["lightDirection"] = new[] { (float)(Math.Cos(angle) * altitude), (float)(Math.Sin(angle) * altitude) },
                    ["depth"] = (float)(effect.Size * lighting.Depth / 2), ["opacity"] = (float)effect.Opacity,
                    ["highlight"] = InkUniform(lighting.Highlight, lighting.HighlightOpacity),
                    ["shadow"] = InkUniform(lighting.Shadow, lighting.ShadowOpacity),
                    ["contrast"] = new[] { (float)Math.Pow(4, lighting.ContrastFor(false)), (float)Math.Pow(4, lighting.ContrastFor(true)) },
                    ["highlightMode"] = (int)lighting.HighlightMode, ["shadowMode"] = (int)lighting.ShadowMode,
                    ["contour"] = (int)effect.Contour, ["hard"] = lighting.Technique == BevelTechnique.ChiselHard ? 1 : 0,
                    ["textureKind"] = texture is not { Depth: > 0 } ? 0 : texture.Png is not null ? 3 :
                        texture.Preset == TexturePreset.Weave ? 2 : 1,
                    ["alignment"] = Alignment(), ["shapeOffset"] = new[] { (float)shapeX, (float)shapeY },
                    ["premultiplied"] = image.AlphaType == SKAlphaType.Premul ? 1 : 0,
                    ["textureSettings"] = new[] { (float)(texture?.Scale ?? 1), (float)((texture?.Depth ?? 0) / 2) }
                };
                using var styled = lightShader.ToShader(uniforms, new SKRuntimeEffectChildren(lightShader)
                    { ["source"] = original, ["shape"] = shape, ["relief"] = relief, ["tile"] = tile ?? original });
                using var result = CreateSpatialSurface(region.Width, region.Height);
                if (styled is null || result is null) return null;
                result.Canvas.Translate(-region.X, -region.Y);
                DrawPointwiseShader(result.Canvas, styled);
                return result.Snapshot();
            }
            finally { coverage?.Dispose(); }

            SKShader? MakeTile()
            {
                if (texture is not { Depth: > 0, Png: { } png }) return null;
                SKShader? shader = null;
                var pixels = renderer.ReadPatternTile(png);
                textures.Use(pixels, Upload, tile => shader = PatternTileShader(tile), renderer.Diagnostics,
                    "GPU bevel tile cache", owner);
                return shader;
            }

            int Alignment() => effect.Alignment switch { StrokeAlignment.Inside => 0, StrokeAlignment.Outside => 1, _ => 2 };

            SKImage? Distance(SKShader input, bool vertical)
            {
                using var shader = distance.ToShader(new SKRuntimeEffectUniforms(distance)
                {
                    ["radius"] = search, ["vertical"] = vertical ? 1 : 0, ["size"] = (float)effect.Size, ["alignment"] = Alignment()
                }, new SKRuntimeEffectChildren(distance) { ["inputImage"] = input, ["source"] = padded });
                return RenderRelief(shader);
            }

            SKImage? RenderRelief(SKShader? shader)
            {
                if (shader is null) return null;
                using var surface = SKSurface.Create(context, true,
                    new SKImageInfo(width, height, SKColorType.RgbaF16, SKAlphaType.Premul));
                if (surface is null) return null;
                DrawPointwiseShader(surface.Canvas, shader);
                return surface.Snapshot();
            }
        }

        private static float[] InkUniform(string hex, double opacity)
        {
            var color = PixelValue.FromArgb(Format.Color(hex));
            return [(float)color.R, (float)color.G, (float)color.B, (float)(color.A * opacity)];
        }
    }
}
