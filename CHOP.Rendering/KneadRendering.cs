using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public RasterEdit? KneadPixels(Document document, Layer layer, KneadArgs args)
    {
        if (ResolveRaster(layer) is not { } raster) return null;
        var world = WorldMatrix(document.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        var patch = KneadPatch(document, raster, world, args.Strokes);
        return patch is null ? null : ApplyShift(raster, patch) with { Shift = patch };
    }

    public AlphaMask KneadMask(Document document, Layer layer, KneadArgs args)
    {
        var raster = CopyMaskPixels(document with { Selection = null, SelectionMask = null }, layer);
        if (KneadPatch(document with { Color = PixelBuffer.Rgba8 }, raster, SKMatrix.Identity, args.Strokes) is not
            { Patch: { } pixels } patch) return layer.Mask!;
        return PaintMaskArea(document with { Selection = null, SelectionMask = null }, layer, patch.Source,
            (x, y) => PixelBuffer.Get(pixels, (y - patch.Source.Y) * pixels.Width + x - patch.Source.X));
    }

    private static PixelShift? KneadPatch(Document document, RasterEdit raster, SKMatrix world, KneadStroke[] strokes)
    {
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        var domain = document.Selection ?? new Area(0, 0, document.Width, document.Height);
        var canvasBounds = SKRect.Create(domain.X, domain.Y, domain.Width, domain.Height);
        var affected = SKRect.Empty;
        foreach (var stroke in strokes)
        {
            if (stroke.Strength == 0) continue;
            var points = stroke.Points;
            var extent = new SKRect((float)(points.Min(p => p.X) - stroke.Radius), (float)(points.Min(p => p.Y) - stroke.Radius),
                (float)(points.Max(p => p.X) + stroke.Radius), (float)(points.Max(p => p.Y) + stroke.Radius));
            if (!extent.IntersectsWith(canvasBounds)) continue;
            extent.Intersect(canvasBounds);
            affected = affected.IsEmpty ? extent : SKRect.Union(affected, extent);
        }
        if (affected.IsEmpty) return null;
        var area = EnclosingPixels(inverse.MapRect(affected));
        if ((long)area.Width * area.Height > 16_000_000)
            throw new InvalidDataException("The Knead edit spans too many pixels. Apply it in smaller batches.");
        var buffer = new PixelBuffer(area.Width, area.Height, document.Color);
        var source = raster.Pixels;

        int Index(Area rectangle, int x, int y) =>
            x >= rectangle.X && x - rectangle.X < rectangle.Width && y >= rectangle.Y && y - rectangle.Y < rectangle.Height
                ? (y - rectangle.Y) * rectangle.Width + x - rectangle.X : -1;
        var original = new Area(raster.X, raster.Y, source.Width, source.Height);
        PixelValue Read(int x, int y)
        {
            int current = Index(area, x, y);
            if (current >= 0) return buffer.Get(current);
            int index = Index(original, x, y);
            return index >= 0 ? PixelBuffer.Get(source, index) : default;
        }
        int overlapLeft = Math.Max(area.X, original.X);
        int overlapRight = Math.Min(area.X + area.Width, original.X + original.Width);
        if (overlapLeft < overlapRight)
            for (int y = Math.Max(area.Y, original.Y); y < Math.Min(area.Y + area.Height, original.Y + original.Height); y++)
                buffer.Copy(source, Index(original, overlapLeft, y), Index(area, overlapLeft, y), overlapRight - overlapLeft);


        static PixelValue Mix(PixelValue a, PixelValue b, double t)
        {
            double first = a.A * (1 - t), second = b.A * t, alpha = first + second;
            return alpha <= 0 ? default : new((a.R * first + b.R * second) / alpha,
                (a.G * first + b.G * second) / alpha, (a.B * first + b.B * second) / alpha, alpha);
        }
        PixelValue Sample(double x, double y)
        {
            int left = (int)Math.Floor(x), top = (int)Math.Floor(y);
            double u = x - left, v = y - top;
            return Mix(Mix(Read(left, top), Read(left + 1, top), u),
                Mix(Read(left, top + 1), Read(left + 1, top + 1), u), v);
        }

        bool changed = false;
        long work = 0;
        void Dab(KneadStroke stroke, PointD point, double dx, double dy, double amount)
        {
            double radius = stroke.Radius, radiusSquared = radius * radius, strength = stroke.Strength * amount;
            if (strength == 0 || stroke.Mode == KneadMode.Push && dx == 0 && dy == 0) return;
            var local = inverse.MapRect(SKRect.Create((float)(point.X - radius), (float)(point.Y - radius),
                (float)radius * 2, (float)radius * 2));
            var limits = SKRect.Create(area.X, area.Y, area.Width, area.Height);
            if (!local.IntersectsWith(limits)) return;
            local.Intersect(limits);
            var patch = EnclosingPixels(local);
            work += (long)patch.Width * patch.Height;
            if (work > 120_000_000) throw new InvalidDataException("This Knead edit is too large. Apply it in smaller batches.");

            var pool = System.Buffers.ArrayPool<PixelValue>.Shared;
            var draft = pool.Rent(patch.Width * patch.Height);
            try
            {
                for (int row = 0; row < patch.Height; row++)
                for (int col = 0; col < patch.Width; col++)
                {
                    int x = patch.X + col, y = patch.Y + row;
                    var color = Read(x, y);
                    var p = world.MapPoint(x + .5f, y + .5f);
                    double rx = p.X - point.X, ry = p.Y - point.Y;
                    double d = (rx * rx + ry * ry) / radiusSquared;
                    if (d < 1 && canvasBounds.Contains(p))
                    {
                        byte coverage = document.Selection is null ? byte.MaxValue :
                            document.SelectionAmount((int)Math.Floor(p.X), (int)Math.Floor(p.Y));
                        if (coverage == 0)
                        {
                            draft[row * patch.Width + col] = color;
                            continue;
                        }
                        double weight = strength * (1 - d) * (1 - d);
                        var from = stroke.Mode switch
                        {
                            KneadMode.Push => new PointD(p.X - dx * weight, p.Y - dy * weight),
                            KneadMode.Pinch => new PointD(p.X + rx * weight, p.Y + ry * weight),
                            KneadMode.Expand => new PointD(p.X - rx * weight * .75, p.Y - ry * weight * .75),
                            _ => new PointD(point.X + rx * Math.Cos(weight) + ry * Math.Sin(weight),
                                point.Y - rx * Math.Sin(weight) + ry * Math.Cos(weight))
                        };
                        var mapped = inverse.MapPoint((float)from.X, (float)from.Y);
                        var warped = Sample(mapped.X - .5, mapped.Y - .5);
                        color = coverage == 255 ? warped : Mix(color, warped, coverage / 255d);
                    }
                    draft[row * patch.Width + col] = color;
                }
                for (int row = 0; row < patch.Height; row++)
                for (int col = 0; col < patch.Width; col++)
                {
                    int index = Index(area, patch.X + col, patch.Y + row);
                    var next = draft[row * patch.Width + col];
                    if (next == buffer.Get(index)) continue;
                    buffer.Set(index, next);
                    changed = true;
                }
            }
            finally { pool.Return(draft); }
        }

        foreach (var stroke in strokes)
        {
            if (stroke.Points.Length == 1) Dab(stroke, stroke.Points[0], 0, 0, .25);
            for (int i = 1; i < stroke.Points.Length; i++)
            {
                var a = stroke.Points[i - 1];
                var b = stroke.Points[i];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double length = Math.Sqrt(dx * dx + dy * dy);
                if (length == 0) continue;
                int taps = Math.Max(1, (int)Math.Ceiling(length / Math.Max(1, stroke.Radius * .25)));
                for (int tap = 1; tap <= taps; tap++)
                    Dab(stroke, new(a.X + dx * tap / taps, a.Y + dy * tap / taps), dx / taps, dy / taps,
                        stroke.Mode == KneadMode.Push ? 1 : Math.Min(.3, length / taps / stroke.Radius));
            }
        }
        if (!changed) return null;
        return new PixelShift(area, [], 0, 0, Patch: buffer.Finish());
    }
}
