using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static Frame Replicate(Frame frame, Replication options, bool fixedBounds,
        Func<LayerData.Instance, Area, Frame>? render = null)
    {
        if (options.Type == ReplicationType.ParticleEmitter) return EmitParticles(frame, options);
        var (left, right, top, bottom) = ReplicationGrid(options);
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
        if (ReplicationPlacements(sourceRect, options) is { } placements)
            return ReplicateTransformed(frame, placements, render);

        int stepX = options.HorizontalSpacing;
        int stepY = options.VerticalSpacing;
        var tile = new Area(frame.X, frame.Y, frame.Pixels.Width, frame.Pixels.Height);
        var variants = new List<(Frame Frame, int X, int Y)>();
        int minX = frame.X + left * stepX, minY = frame.Y + top * stepY;
        int maxX = frame.X + frame.Pixels.Width + right * stepX;
        int maxY = frame.Y + frame.Pixels.Height + bottom * stepY;
        for (int y = top; y <= bottom; y++)
        for (int x = left; x <= right; x++)
        {
            int index = (y - top) * (right - left + 1) + x - left;
            var variant = render?.Invoke(new(index, y - top, x - left), tile) ?? frame;
            int px = checked(variant.X + x * stepX), py = checked(variant.Y + y * stepY);
            variants.Add((variant, px, py));
            minX = Math.Min(minX, px);
            minY = Math.Min(minY, py);
            maxX = Math.Max(maxX, checked(px + variant.Pixels.Width));
            maxY = Math.Max(maxY, checked(py + variant.Pixels.Height));
        }
        int width = checked(maxX - minX), height = checked(maxY - minY);
        Format.Dimensions(width, height);
        var precision = WorkingPrecision(frame.Pixels);
        using var destination = Surface(width, height, precision);
        using var canvas = new SKCanvas(destination);
        canvas.Clear(SKColors.Transparent);
        foreach (var (variant, px, py) in variants)
        {
            using var bitmap = RasterBitmap(variant.Pixels, precision);
            canvas.DrawBitmap(bitmap, px - minX, py - minY);
        }
        canvas.Flush();
        return new(Unpremultiply(destination, precision), minX, minY);
    }
    private static (int Left, int Right, int Top, int Bottom) ReplicationGrid(Replication options)
    {
        static (int First, int Last) Range(ReplicationDirection direction, int count) => (
            direction is ReplicationDirection.Negative or ReplicationDirection.Both ? -count : 0,
            direction is ReplicationDirection.Positive or ReplicationDirection.Both ? count : 0);

        bool horizontal = options.Type != ReplicationType.Linear || options.Axis == ReplicationAxis.Horizontal;
        bool vertical = options.Type != ReplicationType.Linear || options.Axis == ReplicationAxis.Vertical;
        var (left, right) = horizontal ? Range(options.Horizontal, options.Columns) : (0, 0);
        var (top, bottom) = vertical ? Range(options.Vertical, options.Rows) : (0, 0);
        return (left, right, top, bottom);
    }

    private static IEnumerable<SKMatrix>? ReplicationPlacements(SKRect source, Replication options) => options.Type switch
    {
        ReplicationType.Radial => Radial(source, options),
        ReplicationType.Random => RandomPlacement(options),
        ReplicationType.Fractal => Fractal(source, options),
        _ => null
    };

    private static Area ReplicatedBounds(Area area, Replication options)
    {
        if (options.Type == ReplicationType.ParticleEmitter) return options.EmitterViewport ?? area;
        var source = SKRect.Create(area.Width, area.Height);
        if (ReplicationPlacements(source, options) is { } placements)
        {
            var bounds = PlacementBounds(source, placements);
            return bounds with { X = area.X + bounds.X, Y = area.Y + bounds.Y };
        }
        var (left, right, top, bottom) = ReplicationGrid(options);
        int stepX = options.HorizontalSpacing, stepY = options.VerticalSpacing;
        return new(area.X + left * stepX, area.Y + top * stepY,
            area.Width + (right - left) * stepX, area.Height + (bottom - top) * stepY);
    }

    private static Area PlacementBounds(SKRect source, IEnumerable<SKMatrix> placements)
    {
        var bounds = source;
        foreach (var matrix in placements) bounds = SKRect.Union(bounds, matrix.MapRect(source));
        return EnclosingPixels(bounds);
    }

    private static IEnumerable<SKMatrix> Radial(SKRect sourceRect, Replication options)
    {
        double angle = options.RadialAngle() * Math.PI / 180;
        float centerX = sourceRect.MidX + (float)(Math.Cos(angle) * options.Radius);
        float centerY = sourceRect.MidY + (float)(Math.Sin(angle) * options.Radius);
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

    private static Frame ReplicateTransformed(Frame frame, IEnumerable<SKMatrix> placements,
        Func<LayerData.Instance, Area, Frame>? render)
    {
        var sourceRect = SKRect.Create(frame.Pixels.Width, frame.Pixels.Height);
        var matrices = placements.ToArray();
        var tile = new Area(frame.X, frame.Y, frame.Pixels.Width, frame.Pixels.Height);
        var variants = new List<(Frame Frame, SKMatrix Matrix)> { (frame, SKMatrix.Identity) };
        for (int index = 0; index < matrices.Length; index++)
            variants.Add((render?.Invoke(new(index + 1), tile) ?? frame, matrices[index]));
        var bounds = sourceRect;
        foreach (var (variant, matrix) in variants)
        {
            var rect = SKRect.Create(variant.X - frame.X, variant.Y - frame.Y,
                variant.Pixels.Width, variant.Pixels.Height);
            bounds = SKRect.Union(bounds, matrix.MapRect(rect));
        }
        var area = EnclosingPixels(bounds);
        Format.Dimensions(area.Width, area.Height);
        var precision = WorkingPrecision(frame.Pixels);
        using var output = Surface(area.Width, area.Height, precision);
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-area.X, -area.Y);
        // The original is drawn last, as in the regular Replicator.
        foreach (var (variant, matrix) in variants.Skip(1).Append(variants[0]))
        {
            using var bitmap = RasterBitmap(variant.Pixels, precision);
            using var image = SKImage.FromBitmap(bitmap);
            canvas.Save();
            canvas.Concat(matrix);
            canvas.DrawImage(image, variant.X - frame.X, variant.Y - frame.Y, new SKSamplingOptions(SKFilterMode.Linear));
            canvas.Restore();
        }
        canvas.Flush();
        return new(Unpremultiply(output, precision), frame.X + area.X, frame.Y + area.Y);
    }

}
