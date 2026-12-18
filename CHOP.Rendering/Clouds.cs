using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public RasterEdit PaintClouds(Document document, Layer layer, Area bounds, CloudsArgs options)
    {
        var first = PixelValue.FromArgb(Format.Color(options.Background));
        var last = PixelValue.FromArgb(Format.Color(options.Foreground));

        PixelValue Sample(float x, float y)
        {
            double frequency = 1 / options.Scale;
            double amplitude = 1, total = 0, weight = 0;
            for (int octave = 0; octave < options.Detail; octave++)
            {
                double value = CloudNoise(x * frequency, y * frequency, unchecked((uint)options.Seed + (uint)octave), options.Algorithm);
                total += value * amplitude;
                weight += amplitude;
                frequency *= 2;
                amplitude *= .5;
            }
            return PixelValue.Lerp(first, last, Math.Clamp(total / weight, 0, 1));
        }

        static PixelValue Difference(PixelValue backdrop, PixelValue cloud)
        {
            double Mix(double source, double below) => source + (Math.Abs(below - source) - source) * backdrop.A;
            return cloud with { R = Mix(cloud.R, backdrop.R), G = Mix(cloud.G, backdrop.G), B = Mix(cloud.B, backdrop.B) };
        }

        return PaintArea(document, layer, bounds, document.Selection is null ? (_, _) => true : document.Selected,
            Sample, blend: options.Difference ? Difference : null);
    }

    private static double CloudNoise(double x, double y, uint seed, CloudAlgorithm algorithm)
    {
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
        double fx = x - ix, fy = y - iy;
        static double Smooth(double t) => t * t * t * (t * (6 * t - 15) + 10);
        static double Lerp(double a, double b, double t) => a + (b - a) * t;
        double Corner(int cx, int cy)
        {
            uint key = unchecked((uint)(ix + cx) * 0x9e3779b9u ^ (uint)(iy + cy) * 0x85ebca6bu ^ seed * 0xc2b2ae35u);
            double random = RandomFraction(key);
            if (algorithm == CloudAlgorithm.Value) return random;
            double dx = fx - cx, dy = fy - cy;
            int direction = (int)(random * 8);
            return direction switch
            {
                0 => dx, 1 => -dx, 2 => dy, 3 => -dy,
                4 => (dx + dy) * .70710678, 5 => (dx - dy) * .70710678,
                6 => (-dx + dy) * .70710678, _ => (-dx - dy) * .70710678
            };
        }
        double top = Lerp(Corner(0, 0), Corner(1, 0), Smooth(fx));
        double bottom = Lerp(Corner(0, 1), Corner(1, 1), Smooth(fx));
        double noise = Lerp(top, bottom, Smooth(fy));
        return algorithm switch
        {
            CloudAlgorithm.Gradient => .5 + noise * .9,
            CloudAlgorithm.Turbulence => Math.Abs(noise) * 1.8,
            _ => noise
        };
    }
}
