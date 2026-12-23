using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public AlphaMask AdjustMask(Document doc, Layer layer, Func<double, double> curve)
    {
        var mask = layer.Mask!;
        if (doc.Selection is null)
        {
            var lookup = Enumerable.Range(0, 256).Select(i => Byte(curve(i / 255d))).ToArray();
            return mask with { Alpha = mask.Alpha.Select(i => lookup[i]).ToArray(), Outside = lookup[mask.Outside] };
        }
        if (!RasterMaskMatrix(doc, layer).TryInvert(out var inverse))
            throw new InvalidDataException("Layer transform cannot be inverted.");
        return PaintMaskArea(doc, layer, doc.Selection.Value, (x, y) =>
        {
            double value = curve(SampleMask(mask, inverse, x, y) / 255d);
            return new(value, value, value, 1);
        });
    }

    public AlphaMask FilterMask(Document doc, Layer layer, Effect effect)
    {
        if (effect.Kind == EffectKind.Opacity) return AdjustMask(doc, layer, value => value * effect.A);
        var gray = CopyMaskPixels(doc with { Selection = null, SelectionMask = null }, layer);
        var filtered = Evaluate(gray.Pixels, [effect]);
        return PaintMaskArea(doc, layer, doc.Selection ?? new(0, 0, doc.Width, doc.Height), (x, y) =>
        {
            int sx = x - filtered.X, sy = y - filtered.Y;
            return sx >= 0 && sy >= 0 && sx < filtered.Pixels.Width && sy < filtered.Pixels.Height
                ? PixelBuffer.Get(filtered.Pixels, sy * filtered.Pixels.Width + sx) : default;
        });
    }

    public Layer FilterRaster(Document doc, Layer layer, Effect effect)
    {
        if (ResolveRaster(layer) is not { } raster) return layer;
        var source = raster.Pixels;
        var filtered = Evaluate(source, [effect], raster.X, raster.Y).Pixels;
        if (ReferenceEquals(source, filtered)) return layer;
        Pixels result = filtered;
        if (doc.Selection is not null)
        {
            var world = WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
            var output = new PixelBuffer(source.Width, source.Height, PixelBuffer.Settings(source));
            output.Copy(source, 0, 0, source.Width * source.Height);
            void ApplyRow(int y)
            {
                for (int x = 0; x < source.Width; x++)
                {
                    var point = world.MapPoint(raster.X + x + .5f, raster.Y + y + .5f);
                    byte coverage = doc.SelectionAmount((int)Math.Floor(point.X), (int)Math.Floor(point.Y));
                    if (coverage == 0) continue;
                    int index = y * source.Width + x;
                    if (coverage == 255) output.Copy(filtered, index, index);
                    else output.Set(index, PixelValue.Lerp(PixelBuffer.Get(source, index), PixelBuffer.Get(filtered, index), coverage / 255d));
                }
            }
            if ((long)source.Width * source.Height >= 262144) Parallel.For(0, source.Height, ApplyRow);
            else for (int y = 0; y < source.Height; y++) ApplyRow(y);
            result = output.Finish();
        }
        return layer with { Pixels = result, RasterX = raster.X, RasterY = raster.Y, PixelShifts = [] };
    }

    public Layer AdjustLevels(Document doc, Layer layer, LevelsArgs levels)
        => levels == new LevelsArgs(Channel: levels.Channel) ? layer : AdjustCurve(doc, layer, levels.Channel, levels.Curve());

    public Layer AdjustCurve(Document doc, Layer layer, LevelsChannel channel, Func<double, double> curve)
    {
        if (ResolveRaster(layer) is not { } raster) return layer;
        var source = raster.Pixels;
        var world = WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        var output = new PixelBuffer(source.Width, source.Height, PixelBuffer.Settings(source));
        output.Copy(source, 0, 0, source.Width * source.Height);
        var depth = PixelBuffer.Settings(source).Depth;
        int steps = PixelBuffer.Settings(source).Mode == ChannelColorMode.Cmyk ? 0 :
            depth == ChannelDepth.Bit8 ? 255 : depth == ChannelDepth.Bit16 ? 65535 : 0;
        double[]? lookup = steps == 0 ? null : Enumerable.Range(0, steps + 1).Select(i => curve((double)i / steps)).ToArray();
        int changed = 0;
        void AdjustRow(int y)
        {
            bool rowChanged = false;
            for (int x = 0; x < source.Width; x++)
            {
                double weight = 1;
                if (doc.Selection is not null)
                {
                    var point = world.MapPoint(raster.X + x + .5f, raster.Y + y + .5f);
                    weight = doc.SelectionAmount((int)Math.Floor(point.X), (int)Math.Floor(point.Y)) / 255d;
                    if (weight == 0) continue;
                }
                int index = y * source.Width + x;
                var before = PixelBuffer.Get(source, index);
                if (before.A == 0) continue;
                double Map(double value)
                {
                    double mapped = lookup is null ? curve(value) : lookup[Math.Clamp((int)Math.Round(value * steps), 0, steps)];
                    return value + (mapped - value) * weight;
                }
                var after = before with
                {
                    R = channel is LevelsChannel.Rgb or LevelsChannel.Red ? Map(before.R) : before.R,
                    G = channel is LevelsChannel.Rgb or LevelsChannel.Green ? Map(before.G) : before.G,
                    B = channel is LevelsChannel.Rgb or LevelsChannel.Blue ? Map(before.B) : before.B
                };
                if (before == after) continue;
                output.Set(index, after);
                rowChanged = true;
            }
            if (rowChanged) Interlocked.Exchange(ref changed, 1);
        }
        if ((long)source.Width * source.Height >= 262144) Parallel.For(0, source.Height, AdjustRow);
        else for (int y = 0; y < source.Height; y++) AdjustRow(y);
        return changed != 0 ? layer with { Pixels = output.Finish(), RasterX = raster.X, RasterY = raster.Y, PixelShifts = [] } : layer;
    }
}
