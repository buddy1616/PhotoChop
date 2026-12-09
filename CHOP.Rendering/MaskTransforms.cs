using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public Area MaskTransformBounds(Document doc, Layer layer)
    {
        var mask = layer.Mask!;
        return EnclosingPixels(RasterMaskMatrix(doc, layer).MapRect(SKRect.Create(mask.X, mask.Y, mask.Width, mask.Height)));
    }

    public AlphaMask TransformMask(Document doc, Layer layer, Area area, Projective transform, bool antialias)
    {
        var mask = layer.Mask!;
        if (transform == Projective.Identity) return mask;
        var world = RasterMaskMatrix(doc, layer);
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        var localForward = FromSkia(world).Then(transform).Then(FromSkia(inverse));
        var localMatrix = ToSkia(localForward);
        var original = SKRect.Create(mask.X, mask.Y, mask.Width, mask.Height);
        var sourceCanvas = SKRect.Create(area.X, area.Y, area.Width, area.Height);
        bool wholeMask = doc.Selection is null && sourceCanvas.Contains(world.MapRect(original));
        if (wholeMask && IntegerTranslation(localMatrix))
            return mask with { X = checked(mask.X + (int)localMatrix.TransX), Y = checked(mask.Y + (int)localMatrix.TransY) };
        var localReverse = localForward.Inverse();
        var source = inverse.MapRect(sourceCanvas);
        if (!source.IntersectsWith(original)) return mask;
        source.Intersect(original);
        if (source.IsEmpty) return mask;
        var destination = localMatrix.MapRect(source);
        var bounds = EnclosingPixels(SKRect.Union(source, destination));
        var output = ExpandMask(mask, bounds);
        var bytes = ReferenceEquals(output, mask) ? (byte[])mask.Alpha.Clone() : output.Alpha;
        bool changed = false;
        double Coverage(double x, double y)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || x < original.Left || x >= original.Right || y < original.Top || y >= original.Bottom) return 0;
            if (wholeMask) return 1;
            var point = world.MapPoint((float)x, (float)y);
            if (!sourceCanvas.Contains(point)) return 0;
            return doc.Selection is null ? 1 : doc.SelectionAmount((int)Math.Floor(point.X), (int)Math.Floor(point.Y)) / 255d;
        }
        int samples = antialias && !IntegerTranslation(localMatrix) ? 4 : 1;
        for (int y = bounds.Y; y < bounds.Y + bounds.Height; y++)
        for (int x = bounds.X; x < bounds.X + bounds.Width; x++)
        {
            int index = (y - output.Y) * output.Width + x - output.X;
            byte before = bytes[index];
            double value = 0;
            for (int j = 0; j < samples; j++)
            for (int i = 0; i < samples; i++)
            {
                double sx = x + (i + .5) / samples, sy = y + (j + .5) / samples;
                double cut = Coverage(sx, sy);
                double remaining = before + (mask.Outside - before) * cut;
                var from = localReverse.Map(sx, sy);
                double picked = Coverage(from.X, from.Y);
                if (picked > 0)
                {
                    int fromIndex = ((int)Math.Floor(from.Y) - mask.Y) * mask.Width + (int)Math.Floor(from.X) - mask.X;
                    remaining += (mask.Alpha[fromIndex] - remaining) * picked;
                }
                value += remaining;
            }
            byte next = (byte)Math.Round(value / (samples * samples));
            if (before == next) continue;
            bytes[index] = next;
            changed = true;
        }
        return changed ? output with { Alpha = bytes } : mask;
    }

    public RasterEdit CopyMaskPixels(Document doc, Layer layer)
    {
        var area = doc.Selection ?? new Area(0, 0, doc.Width, doc.Height);
        var world = RasterMaskMatrix(doc, layer);
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        var bytes = new byte[checked(area.Width * area.Height * 4)];
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            int i = (y * area.Width + x) * 4;
            byte gray = SampleMask(layer.Mask!, inverse, area.X + x, area.Y + y);
            bytes[i] = bytes[i + 1] = bytes[i + 2] = gray;
            bytes[i + 3] = doc.Selection is null ? (byte)255 : doc.SelectionAmount(area.X + x, area.Y + y);
        }
        return new(new(area.Width, area.Height, bytes), area.X, area.Y);
    }
}
