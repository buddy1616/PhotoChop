using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private const int MaxGpuBlurHalfWidth = 48;

    private static readonly Lazy<SKRuntimeEffect?> GaussianShader = new(() => Compile("""
        uniform shader source;
        uniform float2 direction;
        uniform float weights[49];
        uniform int radius;
        uniform int straight;

        float4 readPixel(float2 point) {
            float4 x = source.eval(point);
            if (straight == 1) x.rgb = floor(x.rgb*x.a*255+.5)/255;
            return x;
        }
        float4 main(float2 p) {
            float4 sum = readPixel(p)*weights[0];
            for (int i = 1; i <= 48; i++) {
                if (i <= radius) {
                    float2 offset = direction * float(i);
                    sum += (readPixel(p + offset) + readPixel(p - offset))*weights[i];
                }
            }
            return floor(clamp(sum, 0, 1)*255+.5)/255;
        }
        """));

    private static float[] BoxGaussianWeights(double sigma)
    {
        // Skia Raster's RGBA approximation applies three centered box windows per axis.
        // The two even windows are oppositely offset and the third has one extra tap.
        int window = Math.Max(1, (int)Math.Floor((float)sigma * (float)(3 * Math.Sqrt(2 * Math.PI) / 4) + .5f));
        int third = window % 2 == 0 ? window + 1 : window;
        var kernel = new double[2 * (window - 1) + third];
        for (int i = 0; i < window; i++)
        for (int j = 0; j < window; j++)
        for (int k = 0; k < third; k++)
            kernel[i + j + k]++;
        double divisor = (double)window * window * third;
        return kernel.Skip(kernel.Length / 2).Select(value => (float)(value / divisor)).ToArray();
    }

    private static (float[] Weights, int Radius) GaussianWeights(double sigma)
    {
        var kernel = BoxGaussianWeights(sigma);
        var weights = new float[MaxGpuBlurHalfWidth + 1];
        kernel.CopyTo(weights, 0);
        return (weights, kernel.Length - 1);
    }

    public sealed partial class GpuCompositor
    {
        private static bool HasMatchingBlurKernel(double sigma) => sigma is >= 2 and <= 16 && GaussianShader.Value is not null;

        private bool CanUseGpuBlur(double sigma, GpuApproximateEffect effect) =>
            HasMatchingBlurKernel(sigma) || (sigma > 0 && effectOptions.AllowsApproximation(effect));

        private SKImage? RenderConfiguredBlur(SKImage image, Area region, double sigma, GpuApproximateEffect effect,
            bool straightSource = true)
        {
            if (HasMatchingBlurKernel(sigma))
            {
                var (weights, radius) = GaussianWeights(sigma);
                return RenderGaussian(image, region, weights, radius, CreateSpatialSurface, straightSource);
            }
            if (sigma <= 0 || !effectOptions.AllowsApproximation(effect)) return null;
            using var surface = CreateSpatialSurface(region.Width, region.Height);
            if (surface is null) return null;
            using var blur = SKImageFilter.CreateBlur((float)sigma, (float)sigma, SKShaderTileMode.Decal);
            if (blur is null) return null;
            using var paint = new SKPaint { ImageFilter = blur };
            surface.Canvas.DrawImage(image, -region.X, -region.Y, paint);
            renderer.Diagnostics?.Count($"GPU approximate effect · {effect}");
            return surface.Snapshot();
        }

        private bool TryDrawGaussian(SKCanvas target, Layer layer, Area? fillArea, SKPaint paint, object? owner, Effect effect, StyleStage? stage = null)
        {
            if (!CanUseGpuBlur(effect.A, GpuApproximateEffect.GaussianBlur)) return false;
            int pad = (int)Math.Ceiling(3 * effect.A);
            return DrawCachedSpatial(target, layer, fillArea, paint, owner, effect, stage,
                pixels =>
                {
                    int width = pixels.Width + 2 * pad, height = pixels.Height + 2 * pad;
                    return width > 16384 || height > 16384 || (long)width * height > 32_000_000
                        ? new(0, 0, pixels.Width, pixels.Height) : new(-pad, -pad, width, height);
                },
                (image, region) => RenderConfiguredBlur(image, region, effect.A, GpuApproximateEffect.GaussianBlur, straightSource: image.AlphaType != SKAlphaType.Premul));
        }
    }

    internal static Pixels? EvaluateGaussianShader(Pixels source, double sigma)
    {
        var (weights, radius) = GaussianWeights(sigma);
        int padding = (int)Math.Ceiling(3 * sigma);
        var region = new Area(-padding, -padding, source.Width + 2 * padding, source.Height + 2 * padding);
        using var image = CreateFrameImage(source);
        using var output = RenderGaussian(image, region, weights, radius, CreateRasterEffectSurface);
        return ReadRasterEffect(output);
    }

    private static SKImage? RenderGaussian(SKImage image, Area region, float[] weights, int radius,
        Func<int, int, SKSurface?> createSurface, bool straightSource = true)
    {
        if (GaussianShader.Value is not { } shader ||
            (straightSource && image.AlphaType is not (SKAlphaType.Unpremul or SKAlphaType.Opaque))) return null;
        var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
        var matrix = SKMatrix.CreateTranslation(-region.X, -region.Y);
        using var source = straightSource
            ? image.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling, matrix)
            : image.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling, matrix);
        if (source is null) return null;
        using var horizontal = Pass(source, 1, 0, straightSource);
        using var intermediate = horizontal?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
        return intermediate is null ? null : Pass(intermediate, 0, 1, false);

        SKImage? Pass(SKShader input, float x, float y, bool straight)
        {
            var uniforms = new SKRuntimeEffectUniforms(shader)
            {
                ["weights"] = weights, ["radius"] = radius, ["straight"] = straight ? 1 : 0,
                ["direction"] = new[] { x, y }
            };
            using var filter = shader.ToShader(uniforms, new SKRuntimeEffectChildren(shader) { ["source"] = input });
            if (filter is null) return null;
            using var surface = createSurface(region.Width, region.Height);
            if (surface is null) return null;
            DrawPointwiseShader(surface.Canvas, filter);
            return surface.Snapshot();
        }
    }
}
