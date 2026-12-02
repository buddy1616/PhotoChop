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
        uniform int premultiplied;
        float4 main(float2 p) {
            float4 x = image.eval(p);
            float coverage = p.x < bounds.x || p.y < bounds.y || p.x >= bounds.z || p.y >= bounds.w
                ? outside : mask.eval(p - bounds.xy).a;
            float a = floor(x.a * 255 * coverage + .5) / 255;
            float3 rgb = premultiplied == 0 ? x.rgb : x.a > 0 ? clamp(x.rgb/x.a,0,1) : float3(0);
            return float4(rgb * a, a);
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
            var maskPixels = renderer.gpuMasks.GetValue(mask, m => new(m.Width, m.Height, []));
            bool drawn = false;
            var diagnostics = renderer.Diagnostics;
            textures.Use(pixels, Upload, source =>
            {
                using var image = source.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal,
                    new SKSamplingOptions(SKFilterMode.Nearest));
                if (image is null || source.AlphaType == SKAlphaType.Unknown) return;
                textures.Use(maskPixels, _ => UploadMask(mask), bitmap =>
                {
                    using var alpha = bitmap.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal,
                        new SKSamplingOptions(SKFilterMode.Nearest));
                    if (alpha is null) return;
                    using var shader = runtime.ToShader(new SKRuntimeEffectUniforms(runtime)
                    {
                        ["bounds"] = new float[] { mask.X - frame.X, mask.Y - frame.Y,
                            mask.X - frame.X + mask.Width, mask.Y - frame.Y + mask.Height },
                        ["outside"] = mask.Outside / 255f,
                        ["premultiplied"] = source.AlphaType == SKAlphaType.Premul ? 1 : 0
                    }, new SKRuntimeEffectChildren(runtime) { ["image"] = image, ["mask"] = alpha });
                    if (shader is null) return;
                    target.Save();
                    target.Translate(frame.X, frame.Y);
                    paint.Shader = shader;
                    try { target.DrawRect(SKRect.Create(pixels.Width, pixels.Height), paint); }
                    finally { paint.Shader = null; target.Restore(); }
                    diagnostics?.Count("GPU raster mask application");
                    drawn = true;
                }, diagnostics, "GPU raster mask texture cache", documentOwner, (long)mask.Width * mask.Height * 4);
            }, diagnostics, "GPU texture cache", owner);
            return drawn;
        }

        private SKImage UploadMask(AlphaMask mask)
        {
            if (!renderer.maskDirtyAreas.TryGetValue(mask, out var edit) || !edit.Previous.TryGetTarget(out var prior) ||
                !renderer.gpuMasks.TryGetValue(prior, out var previousKey) ||
                (long)edit.LocalBounds.Width * edit.LocalBounds.Height > (long)mask.Width * mask.Height / 3)
                return Upload(MaskPixels(mask));

            var area = edit.LocalBounds;
            return UploadTexturePatch(previousKey, mask.Width, mask.Height, area, CopyPatch, "mask") ?? Upload(MaskPixels(mask));

            Pixels CopyPatch()
            {
                var bytes = new byte[checked(area.Width * area.Height * 4)];
                for (int y = 0; y < area.Height; y++)
                for (int x = 0; x < area.Width; x++)
                    bytes[(y * area.Width + x) * 4 + 3] = mask.Alpha[(area.Y + y) * mask.Width + area.X + x];
                return new(area.Width, area.Height, bytes);
            }
        }

    }
}
