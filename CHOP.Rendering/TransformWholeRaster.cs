using System.Runtime.InteropServices;
using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private RasterEdit TransformWholeRgbaRaster(RasterEdit raster, Area area, Projective reverse, float worldX, float worldY)
    {
        using var timing = Diagnostics?.Measure("Whole raster pixel transform");
        var image = raster.Pixels;
        var bytes = new byte[checked(area.Width * area.Height * 4)];
        var input = MemoryMarshal.Cast<byte, uint>(image.Rgba);
        var output = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
        for (int y = 0; y < area.Height; y++)
        {
            float py = area.Y + y + .5f + worldY;
            for (int x = 0; x < area.Width; x++)
            {
                var p = reverse.Map(area.X + x + .5f + worldX, py);
                if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) continue;
                int sx = (int)MathF.Floor((float)p.X - worldX) - raster.X;
                int sy = (int)MathF.Floor((float)p.Y - worldY) - raster.Y;
                if ((uint)sx >= (uint)image.Width || (uint)sy >= (uint)image.Height) continue;
                int index = sy * image.Width + sx;
                if (image.Rgba[index * 4 + 3] != 0) output[y * area.Width + x] = input[index];
            }
        }
        var pixels = new Pixels(area.Width, area.Height, bytes);
        return new(pixels, area.X, area.Y, new PixelShift(area, [], 0, 0, Patch: pixels));
    }
}
