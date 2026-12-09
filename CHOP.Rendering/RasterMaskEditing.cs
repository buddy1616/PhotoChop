using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static SKMatrix RasterMaskMatrix(Document doc, Layer layer) =>
        FindMatrix(doc.Layers, layer.Id, SKMatrix.Identity, SKMatrix.Identity, includeTargetEffects: false) ?? SKMatrix.Identity;

    private static byte MaskGray(PixelValue color) =>
        (byte)((54 * Byte(color.R) + 183 * Byte(color.G) + 19 * Byte(color.B) + 128) / 256);

    public byte SampleMask(Document doc, Layer layer, int x, int y)
    {
        var world = RasterMaskMatrix(doc, layer);
        return world.TryInvert(out var inverse) ? SampleMask(layer.Mask!, inverse, x, y) : layer.Mask!.Outside;
    }

    private static byte SampleMask(AlphaMask mask, SKMatrix inverse, int x, int y)
    {
        var point = inverse.MapPoint(x + .5f, y + .5f);
        int mx = (int)Math.Floor(point.X) - mask.X, my = (int)Math.Floor(point.Y) - mask.Y;
        return mx >= 0 && mx < mask.Width && my >= 0 && my < mask.Height
            ? mask.Alpha[my * mask.Width + mx] : mask.Outside;
    }

    private static AlphaMask ExpandMask(AlphaMask mask, Area edit)
    {
        int left = Math.Min(edit.X, mask.X), top = Math.Min(edit.Y, mask.Y);
        int width = Math.Max(edit.X + edit.Width, mask.X + mask.Width) - left;
        int height = Math.Max(edit.Y + edit.Height, mask.Y + mask.Height) - top;
        if (left == mask.X && top == mask.Y && width == mask.Width && height == mask.Height) return mask;
        Format.Dimensions(width, height);
        var expanded = new byte[checked(width * height)];
        if (mask.Outside != 0) Array.Fill(expanded, mask.Outside);
        for (int row = 0; row < mask.Height; row++)
            mask.Alpha.AsSpan(row * mask.Width, mask.Width).CopyTo(expanded.AsSpan((mask.Y - top + row) * width + mask.X - left));
        return new(width, height, expanded, left, top, mask.Outside);
    }

    private static AlphaMask ExpandMaskForStroke(Document doc, Layer layer, StrokeArgs stroke)
    {
        var mask = layer.Mask!;
        var world = RasterMaskMatrix(doc, layer);
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        float radius = (float)(stroke.Size / 2 + (stroke.Pencil ? .5 : 0));
        var rect = new SKRect((float)stroke.Points.Min(p => p.X) - radius, (float)stroke.Points.Min(p => p.Y) - radius,
            (float)stroke.Points.Max(p => p.X) + radius, (float)stroke.Points.Max(p => p.Y) + radius);
        var limit = doc.Selection ?? new Area(0, 0, doc.Width, doc.Height);
        var target = SKRect.Create(limit.X, limit.Y, limit.Width, limit.Height);
        if (!rect.IntersectsWith(target)) return mask;
        rect.Intersect(target);
        return ExpandMask(mask, EnclosingPixels(inverse.MapRect(rect)));
    }

    public AlphaMask PaintMaskArea(Document doc, Layer layer, Area bounds, Func<int, int, PixelValue> sample)
    {
        var mask = layer.Mask!;
        var world = RasterMaskMatrix(doc, layer);
        if (!world.TryInvert(out var inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        var canvasArea = SKRect.Create(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        var documentArea = SKRect.Create(doc.Width, doc.Height);
        if (!canvasArea.IntersectsWith(documentArea)) return mask;
        canvasArea.Intersect(documentArea);
        var edit = EnclosingPixels(inverse.MapRect(canvasArea));
        AlphaMask? expanded = null;
        byte[]? alpha = null;
        for (int ly = edit.Y; ly < edit.Y + edit.Height; ly++)
        for (int lx = edit.X; lx < edit.X + edit.Width; lx++)
        {
            var point = world.MapPoint(lx + .5f, ly + .5f);
            if (!canvasArea.Contains(point)) continue;
            int x = (int)Math.Floor(point.X), y = (int)Math.Floor(point.Y);
            var ink = sample(x, y);
            double weight = doc.Selection is null ? ink.A : ink.A * doc.SelectionAmount(x, y) / 255;
            if (weight <= 0) continue;
            int mx = lx - mask.X, my = ly - mask.Y;
            byte before = mx >= 0 && mx < mask.Width && my >= 0 && my < mask.Height
                ? mask.Alpha[my * mask.Width + mx] : mask.Outside;
            byte after = (byte)Math.Round(before + (MaskGray(ink) - before) * weight);
            if (before == after) continue;
            if (expanded is null)
            {
                expanded = ExpandMask(mask, edit);
                alpha = ReferenceEquals(expanded, mask) ? (byte[])mask.Alpha.Clone() : expanded.Alpha;
            }
            alpha![(ly - expanded.Y) * expanded.Width + lx - expanded.X] = after;
        }
        if (expanded is null) return mask;
        var result = expanded with { Alpha = alpha! };
        if (ReferenceEquals(expanded, mask))
            maskDirtyAreas.Add(result, new(new(mask), edit with { X = edit.X - mask.X, Y = edit.Y - mask.Y }));
        return result;
    }

    public AlphaMask PaintMaskShape(Document doc, Layer layer, MaskShapeArgs shape)
    {
        var r = SKRect.Create(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Width, shape.Bounds.Height);
        using var path = new SKPath();
        switch (shape.Kind)
        {
            case RasterMaskShape.Ellipse: path.AddOval(r); break;
            case RasterMaskShape.Rectangle: path.AddRoundRect(r, (float)shape.Radius, (float)shape.Radius); break;
            case RasterMaskShape.Polygon:
                path.AddPoly(shape.Points!.Select(point => new SKPoint((float)point.X, (float)point.Y)).ToArray(), close: true);
                break;
        }
        if (shape.Kind == RasterMaskShape.Line)
            return PaintMask(doc, layer, new StrokeArgs(shape.Points!, 1, 1, 1, shape.Color, Erase: false, Pencil: true));
        var ink = PixelValue.FromArgb(Format.Color(shape.Color));
        return PaintMaskArea(doc, layer, shape.Bounds, (x, y) =>
        {
            int coverage = 0;
            for (int j = 0; j < 4; j++)
            for (int i = 0; i < 4; i++)
                if (path.Contains(x + (i + .5f) / 4, y + (j + .5f) / 4)) coverage++;
            return ink with { A = ink.A * coverage / 16 };
        });
    }
}
