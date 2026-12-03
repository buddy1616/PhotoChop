using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static Frame NoiseEffect(Frame frame, Effect effect)
    {
        if (effect.A == 0) return frame;
        var source = frame.Pixels;
        var result = new PixelBuffer(source.Width, source.Height, PixelBuffer.Settings(source));
        var random = new Random((int)effect.B);
        double Sample() => random.NextDouble() * 2 - 1;
        for (int i = 0; i < source.Width * source.Height; i++)
        {
            var pixel = PixelBuffer.Get(source, i);
            double grain = Sample();
            if (effect.Kind == EffectKind.FilmGrain)
            {
                double luminance = pixel.R * .2126 + pixel.G * .7152 + pixel.B * .0722;
                grain = (grain + Sample() + Sample()) / 3 * (.25 + .75 * Math.Sin(Math.PI * luminance));
            }
            double r = grain, g = grain, b = grain;
            if (effect.Kind == EffectKind.ColorNoise) { g = Sample(); b = Sample(); }
            result.Set(i, pixel with
            {
                R = Math.Clamp(pixel.R + r * effect.A, 0, 1),
                G = Math.Clamp(pixel.G + g * effect.A, 0, 1),
                B = Math.Clamp(pixel.B + b * effect.A, 0, 1)
            });
        }
        return frame with { Pixels = result.Finish() };
    }

    private static Frame ExtrudeEffect(Frame front, Effect effect)
    {
        if (effect.Opacity == 0) return front;
        double angle = effect.A * Math.PI / 180;
        double dx = Math.Cos(angle), dy = Math.Sin(angle);
        int endX = (int)Math.Round(dx * effect.B), endY = (int)Math.Round(dy * effect.B);
        int left = Math.Min(0, endX), top = Math.Min(0, endY);
        var source = front.Pixels;
        int width = source.Width + Math.Abs(endX), height = source.Height + Math.Abs(endY);
        Format.Dimensions(width, height);
        var ink = PixelValue.FromArgb(Format.Color(effect.Ink));
        var side = new PixelBuffer(source.Width, source.Height, PixelBuffer.Settings(source));
        double Alpha(int x, int y) => (uint)x < source.Width && (uint)y < source.Height
            ? PixelBuffer.Alpha(source, y * source.Width + x) : 0;
        for (int y = 0; y < source.Height; y++)
        for (int x = 0; x < source.Width; x++)
        {
            double nx = Alpha(x - 1, y) - Alpha(x + 1, y);
            double ny = Alpha(x, y - 1) - Alpha(x, y + 1);
            double light = Math.Clamp(-.2 - .48 * (nx * dx + ny * dy), -.75, .42);
            double Shade(double channel) => light > 0 ? channel + (1 - channel) * light : channel * (1 + light);
            side.Set(y * source.Width + x, ink with
            {
                R = Shade(ink.R), G = Shade(ink.G), B = Shade(ink.B),
                A = ink.A * Alpha(x, y)
            });
        }
        var precision = WorkingPrecision(source);
        using var bitmap = RasterBitmap(side.Finish(), precision);
        using var output = Surface(width, height, precision);
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.Transparent);
        using (var walls = new SKPaint { Color = SKColors.White.WithAlpha(Byte(effect.Opacity)) })
        {
            canvas.SaveLayer(walls);
            var previous = (X: int.MaxValue, Y: int.MaxValue);
            for (int i = (int)Math.Ceiling(effect.B); i > 0; i--)
            {
                var offset = (X: (int)Math.Round(dx * i), Y: (int)Math.Round(dy * i));
                if (offset == previous) continue;
                canvas.DrawBitmap(bitmap, offset.X - left, offset.Y - top);
                previous = offset;
            }
            canvas.Restore();
        }
        using var face = RasterBitmap(source, precision);
        canvas.DrawBitmap(face, -left, -top);
        canvas.Flush();
        return new Frame(Unpremultiply(output, precision), front.X + left, front.Y + top);
    }
}
