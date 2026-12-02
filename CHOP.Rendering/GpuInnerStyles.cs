using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private const string CoverageCurveSource = """
        float curve(float x, int contour) {
            x = clamp(x, 0, 1);
            if (contour == 1) return 1 - abs(2*x - 1);
            if (contour == 2) return sin(x * 1.57079632679);
            if (contour == 3) return 1 - cos(x * 1.57079632679);
            if (contour == 4) {
                float ring = sin(x * 3.14159265359);
                return ring * ring;
            }
            return x;
        }
        """;

    private static readonly Lazy<SKRuntimeEffect?> InnerStyleShader = new(() => Compile(PointwiseSource
        .Replace("uniform float4 paramsB;", "uniform float4 paramsB; uniform shader coverage; uniform int centered; uniform int premultiplied;\n" + CoverageCurveSource, StringComparison.Ordinal)
        .Replace("if (operation == 0) {", """
            if (operation == 7) {
                if (premultiplied != 0 && x.a > 0)
                    x.rgb = floor(clamp(x.rgb/x.a,0,1)*255+.5)/255;
                float a = coverage.eval(p + paramsB.xy).a;
                int contour = int(paramsB.z);
                float weight = paramsB.w == 1 ? curve(1-a, contour) : 1-curve(a, contour);
                x.rgb = mix(x.rgb, overlay(x.rgb, paramsA.rgb), weight * paramsA.a);
            } else if (operation == 0) {
            """, StringComparison.Ordinal)
        .Replace("return floor(clamp(x,0,1)*255+.5)/255;", """
            if (centered != 0) {
                float outer = curve(coverage.eval(p).a,int(paramsB.z)) * paramsA.a;
                return float4(x.rgb*x.a,x.a) + float4(paramsA.rgb*outer,outer)*(1-x.a);
            }
            x = floor(clamp(x,0,1)*255+.5)/255;
            return float4(x.rgb*x.a,x.a);
            """, StringComparison.Ordinal)));

    private static readonly Lazy<SKRuntimeEffect?> OuterGlowShader = new(() => Compile(CoverageCurveSource + """
        uniform shader coverage;
        uniform float4 ink;
        uniform int contour;
        uniform float exponent;
        float4 main(float2 p) {
            float a = floor(curve(pow(coverage.eval(p).a, exponent), contour) * ink.a * 255 + .5) / 255;
            return float4(ink.rgb * a, a);
        }
        """));

    public sealed partial class GpuCompositor
    {
        private bool TryDrawInnerStyle(SKCanvas target, Layer layer, Area? fillArea, SKPaint paint, object? owner, Effect effect, StyleStage? stage = null)
        {
            bool shadow = effect.Kind == EffectKind.InnerShadow;
            int spread = shadow ? 0 : (int)Math.Round(effect.Size * effect.Spread / 100);
            double sigma = shadow ? effect.Size : effect.Size * (1 - effect.Spread / 100);
            var feature = shadow ? GpuApproximateEffect.InnerShadow : GpuApproximateEffect.InnerGlow;
            if (effect.ProfiledCmykStyle || !CanUseGpuBlur(sigma, feature) || spread > MaxMorphologyRadius ||
                InnerStyleShader.Value is not { } shader) return false;
            int pad = (int)Math.Ceiling(3 * sigma);
            int outputPad = effect.Kind == EffectKind.Glow && effect.Alignment == StrokeAlignment.Center
                ? (int)Math.Ceiling(effect.Size * 3) + spread : 0;
            var ink = PixelValue.FromArgb(Format.Color(effect.Ink));
            double angle = effect.A * Math.PI / 180;
            int dx = shadow ? (int)Math.Round(Math.Cos(angle) * effect.B) : 0;
            int dy = shadow ? (int)Math.Round(Math.Sin(angle) * effect.B) : 0;
            return DrawCachedSpatial(target, layer, fillArea, paint, owner, effect, stage,
                pixels => new(-outputPad, -outputPad, pixels.Width + 2 * outputPad, pixels.Height + 2 * outputPad),
                (image, region) =>
                {
                    using var filtered = CreateBlurredAlpha(image, effect, spread, sigma, feature);
                    var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
                    using var alpha = filtered?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling,
                        SKMatrix.CreateTranslation(-pad - spread, -pad - spread));
                    using var source = image.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling);
                    if (source is null || alpha is null) return null;
                    var uniforms = new SKRuntimeEffectUniforms(shader)
                    {
                        ["operation"] = 7, ["blendMode"] = (int)effect.Mode,
                        ["centered"] = outputPad > 0 ? 1 : 0, ["premultiplied"] = image.AlphaType == SKAlphaType.Premul ? 1 : 0,
                        ["paramsA"] = new[] { (float)ink.R, (float)ink.G, (float)ink.B, (float)(ink.A * effect.Opacity) },
                        ["paramsB"] = new[] { (float)dx, (float)dy, (float)effect.Contour, shadow ? 1f : 0f }
                    };
                    using var styled = shader.ToShader(uniforms, new SKRuntimeEffectChildren(shader)
                        { ["inputImage"] = source, ["coverage"] = alpha });
                    using var result = CreateSpatialSurface(region.Width, region.Height);
                    if (styled is null || result is null) return null;
                    result.Canvas.Translate(-region.X, -region.Y);
                    DrawPointwiseShader(result.Canvas, styled);
                    return result.Snapshot();
                });
        }
        private bool TryDrawOuterGlow(SKCanvas target, Layer layer, Area? fillArea, SKPaint paint, object? owner, Effect effect, StyleStage? stage = null)
        {
            int spread = (int)Math.Round(effect.Size * effect.Spread / 100);
            double sigma = Math.Max(.1, (effect.Size - spread) / 3) * (effect.PreciseGlow ? .75 : 1);
            const GpuApproximateEffect feature = GpuApproximateEffect.OuterGlow;
            bool extendedContour = effect.Contour != StyleContour.Linear || effect.GlowRange != 50;
            if (effect.ProfiledCmykStyle || !CanUseGpuBlur(sigma, feature) || spread > MaxMorphologyRadius ||
                (extendedContour && !effectOptions.AllowsApproximation(feature)) ||
                OuterGlowShader.Value is not { } shader) return false;
            int padding = spread + (int)Math.Ceiling(3 * sigma);
            var ink = PixelValue.FromArgb(Format.Color(effect.Ink));
            return DrawCachedSpatial(target, layer, fillArea, paint, owner, effect, stage,
                pixels => new(-padding, -padding, pixels.Width + 2 * padding, pixels.Height + 2 * padding),
                (image, region) =>
                {
                    using var filtered = CreateBlurredAlpha(image, effect, spread, sigma, feature);
                    if (filtered is not null && extendedContour && HasMatchingBlurKernel(sigma))
                        renderer.Diagnostics?.Count($"GPU approximate effect · {feature}");
                    using var alpha = filtered?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
                    if (alpha is null) return null;
                    var uniforms = new SKRuntimeEffectUniforms(shader)
                    {
                        ["ink"] = new[] { (float)ink.R, (float)ink.G, (float)ink.B, (float)(ink.A * effect.Opacity) },
                        ["contour"] = (int)effect.Contour, ["exponent"] = (float)(50 / effect.GlowRange)
                    };
                    using var styled = shader.ToShader(uniforms, new SKRuntimeEffectChildren(shader) { ["coverage"] = alpha });
                    using var result = CreateSpatialSurface(region.Width, region.Height);
                    if (styled is null || result is null) return null;
                    DrawPointwiseShader(result.Canvas, styled);
                    if (stage?.HaloOnly != true) result.Canvas.DrawImage(image, padding, padding);
                    return result.Snapshot();
                });
        }

        private SKImage? CreateBlurredAlpha(SKImage image, Effect effect, int spread, double sigma, GpuApproximateEffect feature)
        {
            int pad = (int)Math.Ceiling(3 * sigma);
            int w = image.Width + 2 * spread, h = image.Height + 2 * spread;
            int bw = w + 2 * pad, bh = h + 2 * pad;
            if (Math.Max(bw, bh) > Math.Min(16384, context.MaxRenderTargetSize) || (long)bw * bh > 32_000_000) return null;
            var coverageEffect = effect with { Ink = "#FFFFFFFF", Opacity = 1, Contour = StyleContour.Linear };
            using var coverage = CreateSpatialSurface(w, h);
            if (coverage is null || !DrawShadowCoverage(coverage.Canvas, image, w, h, spread, spread,
                spread, coverageEffect, CreateSpatialSurface)) return null;
            using var expanded = coverage.Snapshot();
            return RenderConfiguredBlur(expanded, new(-pad, -pad, bw, bh), sigma, feature, straightSource: false);
        }
    }
}
