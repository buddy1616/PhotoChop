using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static readonly Lazy<SKRuntimeEffect?> PackedFillShader = new(() => Compile("""
        uniform shader rows;
        uniform shader rowPixels;
        half4 main(float2 p) {
            float2 address = floor(p) + .5;
            float2 encoded = rows.eval(float2(.5, address.y)).rg;
            float row = floor(encoded.x * 255 + .5) + 256 * floor(encoded.y * 255 + .5);
            return rowPixels.eval(float2(address.x, row + .5));
        }
        """));

    public sealed partial class GpuCompositor
    {
        private bool TryDrawPackedFill(SKCanvas canvas, Layer layer, Effect[] effects, Area? bounds, SKPaint paint, object? owner)
        {
            if (layer.FillOpacity != 1 || !IntegerTranslation(canvas.TotalMatrix) ||
                AnimatedFillKey(layer, effects, bounds) is not { } key ||
                renderer.animatedFills.Get(key) is not { } entry ||
                Math.Max(entry.Width, entry.Rows.Length) > context.MaxRenderTargetSize ||
                PackedFillShader.Value is not { } effect) return false;

            int x = (bounds?.X ?? layer.RasterX) + entry.OffsetX;
            int y = bounds?.Y ?? layer.RasterY;
            var diagnostics = renderer.Diagnostics;
            bool drawn = false;
            textures.Use(entry.TextureKey, _ => Upload(entry.ReadPacked()), packed =>
                textures.Use(entry.RowMapKey, _ => Upload(entry.CreateRowMap()), rows =>
                {
                    using var art = packed.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                    using var mapping = rows.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                    if (art is null || mapping is null) return;
                    using var shader = effect.ToShader(new SKRuntimeEffectUniforms(effect),
                        new SKRuntimeEffectChildren(effect) { ["rows"] = mapping, ["rowPixels"] = art });
                    if (shader is null) return;
                    using var draw = paint.Clone();
                    draw.Shader = shader;
                    canvas.Save();
                    try
                    {
                        canvas.Translate(x, y);
                        canvas.DrawRect(SKRect.Create(entry.Width, entry.Rows.Length), draw);
                    }
                    finally { canvas.Restore(); }
                    drawn = true;
                }, diagnostics, "GPU packed fill row map cache", owner, (long)entry.Rows.Length * 4),
                diagnostics, "GPU packed fill texture cache", owner, (long)entry.Width * entry.PackedHeight * 4);
            if (drawn) diagnostics?.Count("GPU packed fill draw", (long)entry.Width * entry.PackedHeight * 4);
            return drawn;
        }
    }
}
