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
            if (effect.NoiseType == NoiseType.FilmGrain)
            {
                double luminance = pixel.R * .2126 + pixel.G * .7152 + pixel.B * .0722;
                grain = (grain + Sample() + Sample()) / 3 * (.25 + .75 * Math.Sin(Math.PI * luminance));
            }
            double r = grain, g = grain, b = grain;
            if (effect.NoiseType == NoiseType.Color) { g = Sample(); b = Sample(); }
            result.Set(i, pixel with
            {
                R = Math.Clamp(pixel.R + r * effect.A, 0, 1),
                G = Math.Clamp(pixel.G + g * effect.A, 0, 1),
                B = Math.Clamp(pixel.B + b * effect.A, 0, 1)
            });
        }
        return frame with { Pixels = result.Finish() };
    }

    private sealed record StyleSourceCrop(Pixels? Pixels, int X, int Y);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pixels, StyleSourceCrop> styleSourceCrops = new();

    private static StyleSourceCrop CropStyleSource(Pixels source)
    {
        var bounds = source.Native is null ? ContentBounds(source, 0, 0, emptyIfTransparent: true) : NativeBounds();
        SKRect NativeBounds()
        {
            int left = source.Width, top = source.Height, right = 0, bottom = 0;
            for (int row = 0; row < source.Height; row++)
            for (int column = 0; column < source.Width; column++)
            {
                if (PixelBuffer.Alpha(source, row * source.Width + column) <= 0) continue;
                left = Math.Min(left, column); right = Math.Max(right, column + 1);
                top = Math.Min(top, row); bottom = Math.Max(bottom, row + 1);
            }
            return new(left, top, right, bottom);
        }
        if (bounds.IsEmpty) return new(null, 0, 0);
        int x = (int)bounds.Left, y = (int)bounds.Top, width = (int)bounds.Width, height = (int)bounds.Height;
        if (width == source.Width && height == source.Height) return new(source, 0, 0);
        var crop = new PixelBuffer(width, height, PixelBuffer.Settings(source));
        for (int row = 0; row < height; row++)
            crop.Copy(source, (row + y) * source.Width + x, row * width, width);
        return new(crop.Finish(), x, y);
    }

    private static Frame ExtrudeEffect(Frame front, Effect effect)
    {
        if (effect.Opacity == 0) return front;
        var original = front;
        var crop = styleSourceCrops.GetValue(original.Pixels, CropStyleSource);
        if (crop.Pixels is null) return front;
        front = new Frame(crop.Pixels, front.X + crop.X, front.Y + crop.Y);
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
        void ShadeRow(int y)
        {
            for (int x = 0; x < source.Width; x++)
            {
                double opacity = Alpha(x, y);
                if (opacity == 0) continue;
                double nx = Alpha(x - 1, y) - Alpha(x + 1, y);
                double ny = Alpha(x, y - 1) - Alpha(x, y + 1);
                double light = Math.Clamp(-.2 - .48 * (nx * dx + ny * dy), -.75, .42);
                double Shade(double channel) => light > 0 ? channel + (1 - channel) * light : channel * (1 + light);
                side.Set(y * source.Width + x, ink with
                {
                    R = Shade(ink.R), G = Shade(ink.G), B = Shade(ink.B),
                    A = ink.A * opacity
                });
            }
        }
        if ((long)source.Width * source.Height >= 131_072) Parallel.For(0, source.Height, ShadeRow);
        else for (int row = 0; row < source.Height; row++) ShadeRow(row);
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
        var extruded = Unpremultiply(output, precision);
        if (ReferenceEquals(original.Pixels, crop.Pixels))
            return new Frame(extruded, front.X + left, front.Y + top);

        // Later effects can use the original frame bounds to lay out gradients and patterns.
        int fullWidth = original.Pixels.Width + Math.Abs(endX), fullHeight = original.Pixels.Height + Math.Abs(endY);
        Format.Dimensions(fullWidth, fullHeight);
        var restored = new PixelBuffer(fullWidth, fullHeight, PixelBuffer.Settings(extruded));
        for (int y = 0; y < height; y++)
            restored.Copy(extruded, y * width, (crop.Y + y) * fullWidth + crop.X, width);
        return new Frame(restored.Finish(), original.X + left, original.Y + top);
    }
}
