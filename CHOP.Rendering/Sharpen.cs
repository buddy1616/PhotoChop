using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static Frame Sharpen(Frame frame, double strength, double radius)
    {
        if (strength == 0) return frame;
        var source = frame.Pixels;
        var blurred = Blur(frame, radius);
        var output = new PixelBuffer(source.Width, source.Height, PixelBuffer.Settings(source));
        for (int y = 0; y < source.Height; y++)
        for (int x = 0; x < source.Width; x++)
        {
            int index = y * source.Width + x;
            var original = PixelBuffer.Get(source, index);
            int bx = x + frame.X - blurred.X, by = y + frame.Y - blurred.Y;
            var soft = PixelBuffer.Get(blurred.Pixels, by * blurred.Pixels.Width + bx);
            double Map(double value, double low) => Math.Clamp(value + strength * (value - low), 0, 1);
            output.Set(index, original with
            {
                R = Map(original.R, soft.R), G = Map(original.G, soft.G), B = Map(original.B, soft.B)
            });
        }
        return frame with { Pixels = output.Finish() };
    }
}
