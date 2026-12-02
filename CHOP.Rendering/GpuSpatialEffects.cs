using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private const int MaxMorphologyRadius = 32;
    private static readonly Lazy<SKRuntimeEffect?> MorphologyShader = new(() => Compile("""
        uniform shader coverage;
        uniform float2 direction;
        uniform int radius;
        uniform int grow;
        float4 main(float2 p) {
            float a = grow == 1 ? 0 : 1;
            for (int i = -32; i <= 32; ++i) {
                if (i >= -radius && i <= radius) {
                    float sampleAlpha = coverage.eval(p + direction * float(i)).a;
                    a = grow == 1 ? max(a, sampleAlpha) : min(a, sampleAlpha);
                }
            }
            return float4(a);
        }
        """));

    private static readonly Lazy<SKRuntimeEffect?> StrokeCoverageShader = new(() => Compile("""
        uniform shader outerEdge;
        uniform shader innerEdge;
        uniform float4 ink;
        uniform int subtractInner;
        float4 main(float2 p) {
            float a = floor(outerEdge.eval(p).a * 255 * ink.a + .5);
            if (subtractInner == 1) {
                float inner = floor(innerEdge.eval(p).a * 255 + .5);
                a = floor(a * (255 - inner) / 255);
            }
            a /= 255;
            return float4(ink.rgb * a, a);
        }
        """));

    private static readonly Lazy<SKRuntimeEffect?> ShadowCoverageShader = new(() => Compile("""
        uniform shader coverage;
        uniform float4 ink;
        uniform int contour;
        float curve(float x) {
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
        float4 main(float2 p) {
            float a = floor(coverage.eval(p).a * 255 * ink.a + .5) / 255;
            if (contour != 0 && ink.a > 0)
                a = floor(curve(a / ink.a) * ink.a * 255 + .5) / 255;
            return float4(ink.rgb * a, a);
        }
        """));

    private static readonly Lazy<SKRuntimeEffect?> SoftShadowContourShader = new(() => Compile(CoverageCurveSource + """
        uniform shader shadow;
        uniform float maximum;
        uniform int contour;
        float4 main(float2 p) {
            float4 sample = shadow.eval(p);
            if (sample.a == 0 || maximum == 0) return sample;
            float alpha = floor(curve(sample.a / maximum, contour) * maximum * 255 + .5) / 255;
            return float4(sample.rgb * (alpha / sample.a), alpha);
        }
        """));

    public sealed partial class GpuCompositor
    {
        private bool TryDrawStroke(SKCanvas target, Layer layer, Area? fillArea, SKPaint paint, object? owner, Effect effect, StyleStage? stage = null)
        {
            int total = (int)Math.Round(effect.A);
            int outside = effect.Alignment switch { StrokeAlignment.Outside => total, StrokeAlignment.Center => total / 2, _ => 0 };
            int inside = total - outside;
            if (total < 1 || outside > MaxMorphologyRadius || inside > MaxMorphologyRadius ||
                (effect.Stops is { Length: > 0 } && !CanRunPointwise(StrokeGradient(effect)))) return false;

            return DrawCachedSpatial(target, layer, fillArea, paint, owner, effect, stage,
                pixels => new(-outside, -outside, pixels.Width + 2 * outside, pixels.Height + 2 * outside),
                (image, region) => RenderStroke(image, region.Width, region.Height, outside, inside, effect, CreateSpatialSurface));
        }

        private bool TryDrawHardShadow(SKCanvas target, Layer layer, Area? fillArea, SKPaint paint, object? owner, Effect effect, StyleStage? stage = null)
        {
            if (effect.Spread != 100 || effect.Size > MaxMorphologyRadius) return false;
            return DrawCachedSpatial(target, layer, fillArea, paint, owner, effect, stage,
                pixels => HardShadowBounds(pixels.Width, pixels.Height, effect).Region,
                (image, region) =>
                {
                    var (_, dx, dy, spread) = HardShadowBounds(image.Width, image.Height, effect);
                    return RenderHardShadow(image, region, dx, dy, spread, effect, CreateSpatialSurface);
                });
        }

        private bool TryDrawSoftShadow(SKCanvas target, Layer layer, Area? fillArea, SKPaint paint, object? owner, Effect effect, StyleStage? stage = null)
        {
            double sigma = effect.Size * (1 - effect.Spread / 100);
            int spread = (int)Math.Round(effect.Size * effect.Spread / 100);
            bool extendedContour = effect.Contour != StyleContour.Linear;
            if (!CanUseGpuBlur(sigma, GpuApproximateEffect.DropShadow) || spread > MaxMorphologyRadius ||
                (extendedContour && (!effectOptions.AllowsApproximation(GpuApproximateEffect.DropShadow) ||
                    SoftShadowContourShader.Value is null)) || ShadowCoverageShader.Value is null) return false;
            int padding = (int)Math.Ceiling(3 * sigma);
            double angle = effect.A * Math.PI / 180;
            int dx = (int)Math.Round(Math.Cos(angle) * effect.B), dy = (int)Math.Round(Math.Sin(angle) * effect.B);
            int left = dx - spread - padding, top = dy - spread - padding;
            int x = Math.Min(0, left), y = Math.Min(0, top);
            return DrawCachedSpatial(target, layer, fillArea, paint, owner, effect, stage,
                pixels => new(x, y, pixels.Width + Math.Max(0, dx + spread + padding) - x,
                    pixels.Height + Math.Max(0, dy + spread + padding) - y),
                (image, region) =>
                {
                    int width = image.Width + 2 * spread, height = image.Height + 2 * spread;
                    int bw = width + 2 * padding, bh = height + 2 * padding;
                    if (bw > 16384 || bh > 16384 || (long)bw * bh > 32_000_000) return null;
                    using var tint = CreateSpatialSurface(width, height);
                    if (tint is null || !DrawShadowCoverage(tint.Canvas, image, width, height,
                        spread, spread, spread, effect with { Contour = StyleContour.Linear }, CreateSpatialSurface)) return null;
                    using var tinted = tint.Snapshot();
                    using var blurred = RenderConfiguredBlur(tinted, new(-padding, -padding, bw, bh),
                        sigma, GpuApproximateEffect.DropShadow, straightSource: false);
                    if (blurred is null) return null;
                    using var result = CreateSpatialSurface(region.Width, region.Height);
                    if (result is null) return null;
                    if (extendedContour)
                    {
                        var shader = SoftShadowContourShader.Value!;
                        using var alpha = blurred.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
                        if (alpha is null) return null;
                        float maximum = (float)(PixelValue.FromArgb(Format.Color(effect.Ink)).A * effect.Opacity);
                        var uniforms = new SKRuntimeEffectUniforms(shader) { ["maximum"] = maximum, ["contour"] = (int)effect.Contour };
                        using var contour = shader.ToShader(uniforms, new SKRuntimeEffectChildren(shader) { ["shadow"] = alpha });
                        if (contour is null) return null;
                        using var contourPaint = new SKPaint { Shader = contour };
                        result.Canvas.Save();
                        result.Canvas.Translate(left - region.X, top - region.Y);
                        result.Canvas.DrawRect(SKRect.Create(0, 0, bw, bh), contourPaint);
                        result.Canvas.Restore();
                        if (HasMatchingBlurKernel(sigma))
                            renderer.Diagnostics?.Count("GPU approximate effect · DropShadow");
                    }
                    else result.Canvas.DrawImage(blurred, left - region.X, top - region.Y);
                    result.Canvas.DrawImage(image, -region.X, -region.Y);
                    return result.Snapshot();
                });
        }

        private bool DrawCachedSpatial(SKCanvas target, Layer layer, Area? fillArea, SKPaint paint, object? owner,
            Effect effect, StyleStage? stage, Func<SKSizeI, Area> bounds, Func<SKImage, Area, SKImage?> render)
        {
            if (stage is not null)
                return DrawStyleStage(stage, effect, bounds, render, owner);

            var source = renderer.PrepareLayer(layer, [], fillArea: fillArea);
            if (source is null) return true;
            var pixels = source.Pixels;
            var region = bounds(new(pixels.Width, pixels.Height));
            if (pixels.Native is not null || Math.Max(region.Width, region.Height) > context.MaxRenderTargetSize) return false;
            var diagnostics = renderer.Diagnostics;
            var key = effectKeys.GetOrCreateValue(pixels).Get(pixels, [effect], out var expired);
            if (expired is not null) textures.RemoveExpiredEffect(expired, diagnostics);

            try
            {
                textures.Use(key, _ =>
                {
                    SKImage? result = null;
                    textures.Use(pixels, Upload, image =>
                    {
                        using var submit = diagnostics?.Measure("GPU spatial effect submission (CPU)");
                        result = render(image, region);
                        if (result is not null) diagnostics?.Count($"GPU effect · {effect.Kind}");
                    }, diagnostics, "GPU texture cache", owner);
                    return result ?? throw new PointwiseUnavailableException();
                }, image => target.DrawImage(image, source.X + region.X, source.Y + region.Y,
                    new SKSamplingOptions(SKFilterMode.Linear), paint), diagnostics, "GPU effect result cache", owner,
                    (long)region.Width * region.Height * 4);
                return true;
            }
            catch (PointwiseUnavailableException) { return false; }
        }

        private long spatialAllocations;

        private SKSurface? CreateSpatialSurface(int width, int height) =>
            AllocateSpatialSurface(new(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));

        private SKSurface? AllocateSpatialSurface(SKImageInfo info)
        {
            using var timing = renderer.Diagnostics?.Measure("GPU spatial target allocation (CPU)");
            var result = SKSurface.Create(context, true, info);
            if (result is not null)
            {
                spatialAllocations++;
                renderer.Diagnostics?.Count("GPU spatial target allocation bytes", (long)info.RowBytes * info.Height);
            }
            result?.Canvas.Clear(SKColors.Transparent);
            return result;
        }
    }

    private static (Area Region, int Dx, int Dy, int Spread) HardShadowBounds(int width, int height, Effect effect)
    {
        int spread = (int)Math.Round(effect.Size);
        double angle = effect.A * Math.PI / 180;
        int dx = (int)Math.Round(Math.Cos(angle) * effect.B), dy = (int)Math.Round(Math.Sin(angle) * effect.B);
        int x = Math.Min(0, dx - spread), y = Math.Min(0, dy - spread);
        return (new(x, y, width + Math.Max(0, dx + spread) - x, height + Math.Max(0, dy + spread) - y), dx, dy, spread);
    }

    private static SKImage? RenderHardShadow(SKImage source, Area region, int dx, int dy, int radius, Effect effect,
        Func<int, int, SKSurface?> createSurface)
    {
        using var surface = createSurface(region.Width, region.Height);
        if (surface is null || !DrawShadowCoverage(surface.Canvas, source, region.Width, region.Height,
            dx - region.X, dy - region.Y, radius, effect, createSurface)) return null;
        surface.Canvas.DrawImage(source, -region.X, -region.Y);
        return surface.Snapshot();
    }

    private static bool DrawShadowCoverage(SKCanvas canvas, SKImage source, int width, int height,
        int x, int y, int radius, Effect effect, Func<int, int, SKSurface?> createSurface)
    {
        if (ShadowCoverageShader.Value is not { } shader) return false;
        using var initial = source.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal,
            new SKSamplingOptions(SKFilterMode.Nearest), SKMatrix.CreateTranslation(x, y));
        if (initial is null) return false;
        using var expanded = radius == 0 ? null : Morphology(initial, width, height, radius, grow: true, createSurface);
        using var filtered = expanded?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
        if (radius != 0 && filtered is null) return false;
        var color = PixelValue.FromArgb(Format.Color(effect.Ink));
        var uniforms = new SKRuntimeEffectUniforms(shader)
        {
            ["ink"] = new[] { (float)color.R, (float)color.G, (float)color.B, (float)(color.A * effect.Opacity) },
            ["contour"] = (int)effect.Contour
        };
        using var shadow = shader.ToShader(uniforms,
            new SKRuntimeEffectChildren(shader) { ["coverage"] = filtered ?? initial });
        if (shadow is null) return false;
        DrawPointwiseShader(canvas, shadow);
        return true;
    }

    private static SKImage? RenderStroke(SKImage source, int width, int height, int outside, int inside, Effect effect,
        Func<int, int, SKSurface?> createSurface)
    {
        if (StrokeCoverageShader.Value is not { } stroke) return null;
        using var initial = source.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal,
            new SKSamplingOptions(SKFilterMode.Nearest), SKMatrix.CreateTranslation(outside, outside));
        if (initial is null) return null;
        using var outerImage = Morphology(initial, width, height, outside, grow: true, createSurface);
        using var innerImage = inside > 0 ? Morphology(initial, width, height, inside, grow: false, createSurface) : null;
        using var outer = outerImage?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
        using var inner = innerImage?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
        if (outer is null || (inside > 0 && inner is null)) return null;

        var ink = PixelValue.FromArgb(Format.Color(effect.Ink));
        var uniforms = new SKRuntimeEffectUniforms(stroke)
        {
            ["ink"] = new[] { (float)ink.R, (float)ink.G, (float)ink.B, (float)(ink.A * effect.Opacity) },
            ["subtractInner"] = inside > 0 ? 1 : 0
        };
        using var coverage = stroke.ToShader(uniforms, new SKRuntimeEffectChildren(stroke)
            { ["outerEdge"] = outer, ["innerEdge"] = inner ?? outer });
        if (coverage is null) return null;
        using var surface = createSurface(width, height);
        if (surface is null) return null;
        if (effect.Stops is { Length: > 0 })
        {
            using var outline = createSurface(width, height);
            if (outline is null) return null;
            DrawPointwiseShader(outline.Canvas, coverage);
            using var image = outline.Snapshot();
            using var gradient = BuildPointwiseShader(image, [StrokeGradient(effect)]);
            if (gradient is null) return null;
            if (inside > 0) surface.Canvas.DrawImage(source, outside, outside);
            DrawOutline(gradient);
            if (inside == 0) surface.Canvas.DrawImage(source, outside, outside);
        }
        else
        {
            if (inside == 0) DrawOutline(coverage);
            surface.Canvas.DrawImage(source, outside, outside);
            if (inside > 0) DrawOutline(coverage);
        }
        return surface.Snapshot();

        void DrawOutline(SKShader shader)
        {
            var mode = inside == 0 ? Blend.Normal : effect.Mode;
            using var blender = CreateBlender(mode);
            using var paint = new SKPaint { Shader = shader, BlendMode = ToSkiaBlend(mode) };
            if (blender is not null) paint.Blender = blender;
            surface.Canvas.DrawPaint(paint);
        }
    }

    private static Effect StrokeGradient(Effect effect) =>
        effect with { Kind = EffectKind.GradientOverlay, A = effect.B, Opacity = 1, Mode = Blend.Normal };

    private static SKImage? Morphology(SKShader input, int width, int height, int radius, bool grow,
        Func<int, int, SKSurface?> createSurface)
    {
        if (MorphologyShader.Value is not { } shader) return null;
        using var horizontal = Pass(input, 1, 0);
        using var child = horizontal?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
        return child is null ? null : Pass(child, 0, 1);

        SKImage? Pass(SKShader coverage, float x, float y)
        {
            var uniforms = new SKRuntimeEffectUniforms(shader)
            {
                ["radius"] = radius, ["grow"] = grow ? 1 : 0, ["direction"] = new[] { x, y }
            };
            using var filter = shader.ToShader(uniforms, new SKRuntimeEffectChildren(shader) { ["coverage"] = coverage });
            if (filter is null) return null;
            using var surface = createSurface(width, height);
            if (surface is null) return null;
            DrawPointwiseShader(surface.Canvas, filter);
            return surface.Snapshot();
        }
    }

    internal static Pixels? EvaluateStrokeShader(Pixels pixels, Effect effect)
    {
        int total = (int)Math.Round(effect.A);
        int outside = effect.Alignment switch { StrokeAlignment.Outside => total, StrokeAlignment.Center => total / 2, _ => 0 };
        int width = pixels.Width + 2 * outside, height = pixels.Height + 2 * outside;
        using var source = CreateFrameImage(pixels);
        using var result = RenderStroke(source, width, height, outside, total - outside, effect, CreateRasterEffectSurface);
        return ReadRasterEffect(result);
    }

    internal static (Pixels? Pixels, Area Bounds) EvaluateHardShadowShader(Pixels pixels, Effect effect)
    {
        var (region, dx, dy, spread) = HardShadowBounds(pixels.Width, pixels.Height, effect);
        using var source = CreateFrameImage(pixels);
        using var result = RenderHardShadow(source, region, dx, dy, spread, effect, CreateRasterEffectSurface);
        return (ReadRasterEffect(result), region);
    }

    private static SKSurface? CreateRasterEffectSurface(int width, int height)
    {
        var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface?.Canvas.Clear(SKColors.Transparent);
        return surface;
    }

    private static Pixels? ReadRasterEffect(SKImage? result) => result is null ? null :
        ReadIntoArray(result.Width, result.Height, (info, address) => result.ReadPixels(info, address, info.RowBytes, 0, 0));
}
