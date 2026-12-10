using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static readonly Lazy<SKRuntimeEffect?> DirectGroupMaskShader = new(() => Compile("""
        uniform shader artwork;
        uniform shader mask;
        uniform float4 maskBounds;
        uniform float outside;
        half4 main(float2 p) {
            float4 pixel = floor(artwork.eval(p) * 255 + .5);
            float coverage = p.x >= maskBounds.x && p.y >= maskBounds.y &&
                p.x < maskBounds.z && p.y < maskBounds.w ? mask.eval(p).a : outside;
            return half4(floor(pixel * coverage + .5) / 255);
        }
        """));

    public sealed partial class GpuCompositor
    {
        private bool TryDrawDirectMaskedGroup(SKCanvas target, Layer group, SKMatrix world, Area region, AlphaMask mask,
            object? owner, object? maskOwner, SKPaint paint)
        {
            if (group.Children is not [{ Kind: LayerKind.Raster, Visible: true, Opacity: 1, FillOpacity: 1, Clipped: false } child] ||
                child.TransformsEnabled && child.Effects.Any(ProcessesPixels) ||
                (child.TransformsEnabled ? CommandEngine.EffectiveBlend(child) : child.Blend) != Blend.Normal ||
                child.MaskEnabled && child.Mask is not null || ActiveVectorMask(child.VectorMask) ||
                !IntegerTranslation(world) || !IntegerTranslation(target.TotalMatrix) ||
                !world.TryInvert(out var inverse) || renderer.ResolveRaster(child) is not { } raster ||
                raster.Pixels.Native is not null || DirectGroupMaskShader.Value is not { } effect) return false;

            var childWorld = SKMatrix.Concat(world, LayerMatrix(child, !child.TransformsEnabled));
            if (child.RasterGrid is { } grid) childWorld = SKMatrix.Concat(childWorld, ToSkia(grid));
            var projection = SKMatrix.Concat(world, SKMatrix.Concat(SpatialMatrix(child), inverse));
            childWorld = SKMatrix.Concat(projection, childWorld);
            if (childWorld.SkewX != 0 || childWorld.SkewY != 0 || childWorld.Persp0 != 0 || childWorld.Persp1 != 0 ||
                childWorld.Persp2 != 1 || childWorld.ScaleX <= 0 || childWorld.ScaleY <= 0) return false;
            var artMatrix = SKMatrix.Concat(childWorld, SKMatrix.CreateTranslation(raster.X, raster.Y));
            var maskMatrix = SKMatrix.Concat(world, SKMatrix.CreateTranslation(mask.X, mask.Y));
            var area = artMatrix.MapRect(SKRect.Create(raster.Pixels.Width, raster.Pixels.Height));
            var limit = SKRect.Create(region.X, region.Y, region.Width, region.Height);
            if (!area.IntersectsWith(limit)) return true;

            var bounds = maskMatrix.MapRect(SKRect.Create(mask.Width, mask.Height));
            var diagnostics = renderer.Diagnostics;
            var maskKey = renderer.gpuMasks.GetValue(mask, item => new(item.Width, item.Height, []));
            bool drawn = false;
            textures.Use(raster.Pixels, Upload, artwork =>
                textures.Use(maskKey, _ => UploadMask(mask), coverage =>
                {
                    using var artShader = artwork.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                        new SKSamplingOptions(SKFilterMode.Linear), artMatrix);
                    using var maskShader = coverage.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal,
                        new SKSamplingOptions(SKFilterMode.Nearest), maskMatrix);
                    if (artShader is null || maskShader is null) return;
                    using var shader = effect.ToShader(new SKRuntimeEffectUniforms(effect)
                    {
                        ["maskBounds"] = new[] { bounds.Left, bounds.Top, bounds.Right, bounds.Bottom },
                        ["outside"] = mask.Outside / 255f
                    }, new SKRuntimeEffectChildren(effect) { ["artwork"] = artShader, ["mask"] = maskShader });
                    if (shader is null) return;
                    using var draw = paint.Clone();
                    draw.Shader = shader;
                    target.Save();
                    try
                    {
                        target.ClipRect(limit);
                        target.DrawRect(area, draw);
                    }
                    finally { target.Restore(); }
                    drawn = true;
                }, diagnostics, "GPU raster mask texture cache", maskOwner, (long)mask.Width * mask.Height * 4),
                diagnostics, "GPU direct masked group artwork cache", owner);
            if (drawn) diagnostics?.Count("GPU direct masked group");
            return drawn;
        }
    }
}
