using System.Runtime.CompilerServices;
using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private readonly ConditionalWeakTable<AlphaMask, Pixels> gpuMasks = new();

    private static readonly Lazy<SKRuntimeEffect?> ApplyRasterMaskShader = new(() => Compile("""
        uniform shader image;
        uniform shader mask;
        uniform float4 bounds;
        uniform float outside;
        float4 main(float2 p) {
            float4 x = image.eval(p);
            float coverage = p.x < bounds.x || p.y < bounds.y || p.x >= bounds.z || p.y >= bounds.w
                ? outside : mask.eval(p - bounds.xy).a;
            float a = floor(x.a * 255 * coverage + .5) / 255;
            return float4(x.rgb * a, a);
        }
        """));

    public sealed partial class GpuCompositor
    {
        private bool TryDrawGpuMask(SKCanvas target, Layer layer, AlphaMask mask, Area? fillArea,
            SKPaint paint, object? owner, object? documentOwner)
        {
            if (ApplyRasterMaskShader.Value is not { } runtime || ActiveVectorMask(layer.VectorMask))
                return false;
            var frame = renderer.PrepareLayer(layer with { Mask = null }, [], fillArea: fillArea);
            if (frame is null) return true;
            var pixels = frame.Pixels;
            if (pixels.Native is not null || Math.Max(pixels.Width, pixels.Height) > context.MaxRenderTargetSize ||
                Math.Max(mask.Width, mask.Height) > context.MaxRenderTargetSize) return false;
            var maskPixels = renderer.gpuMasks.GetValue(mask, MaskPixels);
            bool drawn = false;
            var diagnostics = renderer.Diagnostics;
            textures.Use(pixels, Upload, source =>
            {
                using var image = source.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal,
                    new SKSamplingOptions(SKFilterMode.Nearest));
                if (image is null || source.AlphaType is not (SKAlphaType.Unpremul or SKAlphaType.Opaque)) return;
                textures.Use(maskPixels, Upload, bitmap =>
                {
                    using var alpha = bitmap.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal,
                        new SKSamplingOptions(SKFilterMode.Nearest));
                    if (alpha is null) return;
                    using var shader = runtime.ToShader(new SKRuntimeEffectUniforms(runtime)
                    {
                        ["bounds"] = new float[] { mask.X - frame.X, mask.Y - frame.Y,
                            mask.X - frame.X + mask.Width, mask.Y - frame.Y + mask.Height },
                        ["outside"] = mask.Outside / 255f
                    }, new SKRuntimeEffectChildren(runtime) { ["image"] = image, ["mask"] = alpha });
                    if (shader is null) return;
                    target.Save();
                    target.Translate(frame.X, frame.Y);
                    paint.Shader = shader;
                    try { target.DrawRect(SKRect.Create(pixels.Width, pixels.Height), paint); }
                    finally { paint.Shader = null; target.Restore(); }
                    diagnostics?.Count("GPU raster mask application");
                    drawn = true;
                }, diagnostics, "GPU raster mask texture cache", documentOwner);
            }, diagnostics, "GPU texture cache", owner);
            return drawn;
        }
    }
}
