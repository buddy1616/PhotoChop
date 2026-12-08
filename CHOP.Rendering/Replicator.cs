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

        bool horizontal = options.Type != ReplicationType.Linear || options.Axis == ReplicationAxis.Horizontal;
        bool vertical = options.Type != ReplicationType.Linear || options.Axis == ReplicationAxis.Vertical;
        var (left, right) = horizontal ? Range(options.Horizontal, options.Columns) : (0, 0);
        var (top, bottom) = vertical ? Range(options.Vertical, options.Rows) : (0, 0);
        bool empty = options.Type switch
        {
            ReplicationType.Radial => options.Spokes == 1,
            ReplicationType.Random => options.RandomCopies == 0,
            ReplicationType.Fractal => options.FractalDepth == 0,
            _ => left == right && top == bottom
        };
        if (empty) return frame;

        if (!fixedBounds)
        {
            var crop = styleSourceCrops.GetValue(frame.Pixels, CropStyleSource);
            if (crop.Pixels is not { } content) return frame;
            frame = new Frame(content, frame.X + crop.X, frame.Y + crop.Y);
        }
        var sourceRect = SKRect.Create(frame.Pixels.Width, frame.Pixels.Height);
        switch (options.Type)
        {
            case ReplicationType.Radial: return ReplicateTransformed(frame, Radial(sourceRect, options));
            case ReplicationType.Random: return ReplicateTransformed(frame, RandomPlacement(options));
            case ReplicationType.Fractal: return ReplicateTransformed(frame, Fractal(sourceRect, options));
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
    private static IEnumerable<SKMatrix> Radial(SKRect sourceRect, Replication options)
    {
        var (dx, dy) = options.CenterDirection switch
        {
            ReplicationCenterDirection.Right => (1, 0),
            ReplicationCenterDirection.Top => (0, -1),
            ReplicationCenterDirection.Bottom => (0, 1),
            _ => (-1, 0)
        };
        float centerX = sourceRect.MidX + dx * options.Radius;
        float centerY = sourceRect.MidY + dy * options.Radius;
        for (int spoke = 1; spoke < options.Spokes; spoke++)
            yield return SKMatrix.CreateRotationDegrees(360f * spoke / options.Spokes, centerX, centerY);
    }

    private static IEnumerable<SKMatrix> RandomPlacement(Replication options)
    {
        var random = new Random(options.Seed);
        for (int i = 0; i < options.RandomCopies; i++)
            yield return SKMatrix.CreateTranslation(random.Next(-options.RandomSpread, options.RandomSpread + 1),
                random.Next(-options.RandomSpread, options.RandomSpread + 1));
    }

    private static IEnumerable<SKMatrix> Fractal(SKRect sourceRect, Replication options)
    {
        float factor = options.FractalScalePercent / 100f;
        IEnumerable<SKMatrix> Branch(int depth, float x, float y, float scale)
        {
            if (depth > options.FractalDepth) yield break;
            float childScale = scale * factor;
            for (int branch = 0; branch < 3; branch++)
            {
                double angle = (branch * 120 - 90) * Math.PI / 180;
                float childX = x + (float)Math.Cos(angle) * options.FractalDistance * scale;
                float childY = y + (float)Math.Sin(angle) * options.FractalDistance * scale;
                foreach (var matrix in Branch(depth + 1, childX, childY, childScale))
                    yield return matrix;
                yield return new SKMatrix(childScale, 0, childX - sourceRect.MidX * childScale,
                    0, childScale, childY - sourceRect.MidY * childScale, 0, 0, 1);
            }
        }
        return Branch(1, sourceRect.MidX, sourceRect.MidY, 1);
    }

    private static Frame ReplicateTransformed(Frame frame, IEnumerable<SKMatrix> placements)
    {
        var sourceRect = SKRect.Create(frame.Pixels.Width, frame.Pixels.Height);
        var bounds = sourceRect;
        var matrices = placements.ToArray();
        foreach (var matrix in matrices)
            bounds = SKRect.Union(bounds, matrix.MapRect(sourceRect));
        var area = EnclosingPixels(bounds);
        Format.Dimensions(area.Width, area.Height);
        var precision = WorkingPrecision(frame.Pixels);
        using var source = RasterBitmap(frame.Pixels, precision);
        using var output = Surface(area.Width, area.Height, precision);
        using var canvas = new SKCanvas(output);
        using var image = SKImage.FromBitmap(source);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-area.X, -area.Y);
        foreach (var matrix in matrices)
        {
            canvas.Save();
            canvas.Concat(matrix);
            canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
            canvas.Restore();
        }
        canvas.DrawBitmap(source, 0, 0);
        canvas.Flush();
        return new(Unpremultiply(output, precision), frame.X + area.X, frame.Y + area.Y);
    }

}
