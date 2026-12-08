using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static Frame Replicate(Frame frame, Replication options, bool fixedBounds)
    {
        static (int First, int Last) Range(ReplicationDirection direction, int count) => (
            direction is ReplicationDirection.Negative or ReplicationDirection.Both ? -count : 0,
            direction is ReplicationDirection.Positive or ReplicationDirection.Both ? count : 0);

        var (left, right) = Range(options.Horizontal, options.Columns);
        var (top, bottom) = Range(options.Vertical, options.Rows);
        if (left == right && top == bottom) return frame;

        if (!fixedBounds)
        {
            var crop = styleSourceCrops.GetValue(frame.Pixels, CropStyleSource);
            if (crop.Pixels is not { } content) return frame;
            frame = new Frame(content, frame.X + crop.X, frame.Y + crop.Y);
        }
        int stepX = frame.Pixels.Width + options.HorizontalSpacing;
        int stepY = frame.Pixels.Height + options.VerticalSpacing;
        int width = frame.Pixels.Width + (right - left) * stepX;
        int height = frame.Pixels.Height + (bottom - top) * stepY;
        Format.Dimensions(width, height);
        var precision = WorkingPrecision(frame.Pixels);
        using var source = RasterBitmap(frame.Pixels, precision);
        using var destination = Surface(width, height, precision);
        using var canvas = new SKCanvas(destination);
        canvas.Clear(SKColors.Transparent);
        for (int y = top; y <= bottom; y++)
        for (int x = left; x <= right; x++)
            canvas.DrawBitmap(source, (x - left) * stepX, (y - top) * stepY);
        canvas.Flush();
        return new(Unpremultiply(destination, precision), frame.X + left * stepX, frame.Y + top * stepY);
    }
}
