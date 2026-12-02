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
        uniform shader vectorMask;
        uniform int useRaster;
        uniform int useVector;
        uniform float4 bounds;
        uniform float outside;
        uniform int premultiplied;
        float4 main(float2 p) {
            float4 x = image.eval(p);
            float a = x.a;
            if (useRaster != 0) {
                float coverage = p.x < bounds.x || p.y < bounds.y || p.x >= bounds.z || p.y >= bounds.w
                    ? outside : mask.eval(p - bounds.xy).a;
                a = floor(a * 255 * coverage + .5) / 255;
            }
            if (useVector != 0) a = floor(a * 255 * vectorMask.eval(p).a + .5) / 255;
            float3 rgb = premultiplied == 0 ? x.rgb : x.a > 0 ? clamp(x.rgb/x.a,0,1) : float3(0);
            return float4(rgb * a, a);
        }
        """));

    public sealed partial class GpuCompositor
    {
        private sealed class MaskedSources
        {
            public readonly List<(AlphaMask? Raster, VectorMask? Vector, int X, int Y, Pixels Key)> Keys = [];
        }

        private readonly ConditionalWeakTable<Pixels, MaskedSources> maskedSources = new();

        private bool TryDrawGpuMask(SKCanvas target, Layer layer, Area? fillArea,
            SKPaint paint, object? owner, object? maskOwner)
        {
            var frame = renderer.PrepareLayer(layer with { Mask = null, VectorMask = null }, [], fillArea: fillArea);
            if (frame is null) return true;
            var matrix = target.TotalMatrix;
            if (matrix != SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY) ||
                matrix.TransX != MathF.Truncate(matrix.TransX) || matrix.TransY != MathF.Truncate(matrix.TransY))
                return UseMaskedStyleSource(layer, frame, owner, maskOwner, (_, image) =>
                    target.DrawImage(image, frame.X, frame.Y, new SKSamplingOptions(SKFilterMode.Linear), paint));

            return UseMaskShader(layer, frame, owner, maskOwner, shader =>
            {
                target.Save();
                target.Translate(frame.X, frame.Y);
                paint.Shader = shader;
                try { target.DrawRect(SKRect.Create(frame.Pixels.Width, frame.Pixels.Height), paint); }
                finally { paint.Shader = null; target.Restore(); }
            });
        }

        private bool UseMaskedStyleSource(Layer layer, Frame frame, object? owner, object? maskOwner,
            Action<Pixels, SKImage> draw)
        {
            var raster = layer.MaskEnabled ? layer.Mask : null;
            var vector = ActiveVectorMask(layer.VectorMask) ? layer.VectorMask : null;
            var entries = maskedSources.GetOrCreateValue(frame.Pixels).Keys;
            var key = entries.FirstOrDefault(entry => ReferenceEquals(entry.Raster, raster) &&
                ReferenceEquals(entry.Vector, vector) && entry.X == frame.X && entry.Y == frame.Y).Key;
            var diagnostics = renderer.Diagnostics;
            if (key is null)
            {
                if (entries.Count >= 6)
                {
                    textures.RemoveExpiredEffect(entries[0].Key, diagnostics);
                    entries.RemoveAt(0);
                }
                key = new(frame.Pixels.Width, frame.Pixels.Height, []);
                entries.Add((raster, vector, frame.X, frame.Y, key));
            }

            try
            {
                textures.Use(key, _ =>
                {
                    using var surface = CreateSpatialSurface(key.Width, key.Height);
                    if (surface is null || !UseMaskShader(layer, frame, owner, maskOwner,
                        shader => DrawPointwiseShader(surface.Canvas, shader))) throw new PointwiseUnavailableException();
                    return surface.Snapshot();
                }, image => draw(key, image), diagnostics, "GPU masked style source cache", owner, (long)key.Width * key.Height * 4);
                return true;
            }
            catch (PointwiseUnavailableException) { return false; }
        }

        private bool UseMaskShader(Layer layer, Frame frame, object? owner, object? maskOwner, Action<SKShader> draw)
        {
            if (ApplyRasterMaskShader.Value is not { } runtime) return false;
            var pixels = frame.Pixels;
            var mask = layer.MaskEnabled ? layer.Mask : null;
            bool hasVector = ActiveVectorMask(layer.VectorMask);
            if (pixels.Native is not null || Math.Max(pixels.Width, pixels.Height) > context.MaxRenderTargetSize ||
                mask is not null && Math.Max(mask.Width, mask.Height) > context.MaxRenderTargetSize) return false;
            bool drawn = false;
            var diagnostics = renderer.Diagnostics;
            textures.Use(pixels, Upload, source =>
            {
                var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
                using var image = source.ToRawShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling);
                if (image is null || source.AlphaType == SKAlphaType.Unknown) return;
                using var vector = hasVector ? CreateVectorCoverage() : null;
                using var vectorShader = vector?.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling);
                if (hasVector && vectorShader is null) return;
                if (mask is null) Draw(null);
                else
                {
                    var maskPixels = renderer.gpuMasks.GetValue(mask, m => new(m.Width, m.Height, []));
                    textures.Use(maskPixels, _ => UploadMask(mask), bitmap =>
                    {
                        using var alpha = bitmap.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, sampling);
                        if (alpha is not null) Draw(alpha);
                    }, diagnostics, "GPU raster mask texture cache", maskOwner, (long)mask.Width * mask.Height * 4);
                }

                void Draw(SKShader? raster)
                {
                    using var shader = runtime.ToShader(new SKRuntimeEffectUniforms(runtime)
                    {
                        ["bounds"] = mask is null ? new float[4] : new float[] { mask.X - frame.X, mask.Y - frame.Y,
                            mask.X - frame.X + mask.Width, mask.Y - frame.Y + mask.Height },
                        ["outside"] = (mask?.Outside ?? 255) / 255f,
                        ["useRaster"] = raster is null ? 0 : 1, ["useVector"] = vectorShader is null ? 0 : 1,
                        ["premultiplied"] = source.AlphaType == SKAlphaType.Premul ? 1 : 0
                    }, new SKRuntimeEffectChildren(runtime) { ["image"] = image, ["mask"] = raster ?? image,
                        ["vectorMask"] = vectorShader ?? image });
                    if (shader is null) return;
                    draw(shader);
                    if (raster is not null) diagnostics?.Count("GPU raster mask application");
                    if (vectorShader is not null) diagnostics?.Count("GPU vector mask application");
                    drawn = true;
                }
            }, diagnostics, "GPU texture cache", owner);
            return drawn;

            SKImage? CreateVectorCoverage()
            {
                using var timing = diagnostics?.Measure("GPU vector mask submission (CPU)");
                using var surface = CreateSpatialSurface(pixels.Width, pixels.Height);
                if (surface is null) return null;
                using var path = ComposeVectorMask(layer.VectorMask!);
                using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
                surface.Canvas.Translate(-frame.X, -frame.Y);
                surface.Canvas.DrawPath(path, paint);
                return surface.Snapshot();
            }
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
