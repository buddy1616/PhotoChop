using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static readonly Lazy<SKRuntimeEffect?> OpaqueClipBase = new(() => Compile("""
        uniform shader basis;
        float4 main(float2 p) {
            float4 x = basis.eval(p);
            return float4(x.a > 0 ? x.rgb / x.a : float3(0), 1);
        }
        """));

    private static readonly Lazy<SKRuntimeEffect?> RestoreClipAlpha = new(() => Compile("""
        uniform shader basis;
        uniform shader stack;
        float4 main(float2 p) {
            float a = basis.eval(p).a;
            return float4(stack.eval(p).rgb * a, a);
        }
        """));

    public sealed partial class GpuCompositor
    {
        private bool DrawGpuClippingStack(SKCanvas dst, ReadOnlySpan<Layer> layers, Area region, SKMatrix parent,
            Action<SKCanvas, Layer, SKMatrix, bool, bool> draw)
        {
            var diagnostics = renderer.Diagnostics;
            using var timer = diagnostics?.Measure("GPU clipping submission (CPU)");
            if (OpaqueClipBase.Value is not { } opaque || RestoreClipAlpha.Value is not { } restore)
                return false;

            using var baseSurface = CreateSpatialSurface(region.Width, region.Height);
            using var stackSurface = CreateSpatialSurface(region.Width, region.Height);
            if (baseSurface is null || stackSurface is null) return false;
            var basis = layers[0];
            baseSurface.Canvas.Translate(-region.X, -region.Y);
            draw(baseSurface.Canvas, basis with { Blend = Blend.Normal,
                Effects = basis.Effects.Where(effect => effect.Kind != EffectKind.BlendMode).ToArray() },
                parent, false, true);
            using var baseImage = baseSurface.Snapshot();
            using var baseShader = baseImage.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
            using var opaqueBase = opaque.ToShader(new SKRuntimeEffectUniforms(opaque),
                new SKRuntimeEffectChildren(opaque) { ["basis"] = baseShader });
            if (opaqueBase is null) return false;
            DrawPointwiseShader(stackSurface.Canvas, opaqueBase);
            stackSurface.Canvas.Translate(-region.X, -region.Y);
            foreach (var clipped in layers[1..])
                draw(stackSurface.Canvas, clipped, parent, true, false);
            using var stackImage = stackSurface.Snapshot();
            using var stackShader = stackImage.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
            using var result = restore.ToShader(new SKRuntimeEffectUniforms(restore),
                new SKRuntimeEffectChildren(restore) { ["basis"] = baseShader, ["stack"] = stackShader });
            if (result is null) return false;

            var blend = basis.TransformsEnabled ? CommandEngine.EffectiveBlend(basis) : basis.Blend;
            using var blender = CreateBlender(blend);
            using var paint = new SKPaint { Shader = result, BlendMode = ToSkiaBlend(blend) };
            if (blender is not null) paint.Blender = blender;
            dst.Save();
            dst.Translate(region.X, region.Y);
            dst.DrawRect(SKRect.Create(region.Width, region.Height), paint);
            dst.Restore();
            diagnostics?.Count("GPU clipping stack");
            return true;
        }
    }
}
