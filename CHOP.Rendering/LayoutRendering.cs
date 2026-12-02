using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static void DrawLayoutBackground(SKCanvas canvas, Layer layer, SKMatrix world)
    {
        var style = layer.Layout!;
        float stroke = (float)style.StrokeWidth;
        canvas.Save();
        canvas.Concat(world);
        using var shape = CreateLayoutPath(layer);
        using var paint = new SKPaint { Color = new(Format.Color(style.Stroke)), IsAntialias = true };
        if (style.Shadow is { } shadow)
        {
            using var blur = shadow.Blur > 0 ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)shadow.Blur) : null;
            using var drop = new SKPaint { Color = new(Format.Color(shadow.Color)), IsAntialias = true, MaskFilter = blur };
            canvas.Save();
            canvas.Translate((float)shadow.X, (float)shadow.Y);
            canvas.DrawPath(shape, drop);
            if (stroke > 0)
            {
                drop.Style = SKPaintStyle.Stroke;
                drop.StrokeWidth = 2 * stroke;
                canvas.DrawPath(shape, drop);
            }
            canvas.Restore();
        }
        if (stroke > 0)
        {
            canvas.Save();
            canvas.ClipPath(shape, SKClipOperation.Difference, antialias: true);
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 2 * stroke;
            canvas.DrawPath(shape, paint);
            canvas.Restore();
        }
        paint.Style = SKPaintStyle.Fill;
        paint.Color = new(Format.Color(style.Fill));
        canvas.DrawPath(shape, paint);
        canvas.Restore();
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<LayoutSettings, LayoutRaster> layoutRasters = new();
    private sealed class LayoutRaster
    {
        public Pixels? Pixels;
        public double Rotation;
    }

    private Pixels LayoutObjectRaster(Layer layer, double? worldRotation = null)
    {
        var cache = layoutRasters.GetOrCreateValue(layer.Layout!);
        lock (cache)
        {
            int padding = LayoutPadding(layer) * 2;
            var rotation = layer.Layout!.Shape == LayoutShape.Line ? 0 :
                Math.Round(Math.IEEERemainder(worldRotation ?? layer.ActiveTransform.Rotation, 360), 5);
            if (cache.Pixels is not { } raster || raster.Width != layer.Width + padding ||
                raster.Height != layer.Height + padding || cache.Rotation != rotation)
            {
                cache.Pixels = RasterizeLayoutObject(layer, rotation);
                cache.Rotation = rotation;
            }
            return cache.Pixels;
        }
    }

    private static int LayoutPadding(Layer layer) =>
        layer.IsLayoutObject && LayoutGeometry.BufferPixels(layer) is > 0 and var radius ? radius + 2 : 0;

    private static SKPath CreateLayoutPath(Layer layer)
    {
        var settings = layer.Layout!;
        var shape = new SKPath();
        var bounds = SKRect.Create(layer.Width, layer.Height);
        switch (settings.Shape)
        {
            case LayoutShape.Rectangle: shape.AddRect(bounds); break;
            case LayoutShape.RoundedRectangle:
                var radius = (float)LayoutGeometry.CornerPixels(layer);
                shape.AddRoundRect(bounds, radius, radius);
                break;
            case LayoutShape.Ellipse or LayoutShape.Circle: shape.AddOval(bounds); break;
            case LayoutShape.Line:
                float half = (float)Math.Max(.5, settings.StrokeWidth / 2);
                shape.AddRect(new(0, bounds.MidY - half, bounds.Right, bounds.MidY + half));
                break;
            default:
                int sides = settings.Shape == LayoutShape.Triangle ? 3 : settings.Sides;
                for (int i = 0; i < sides; i++)
                {
                    double angle = Math.Tau * i / sides - Math.PI / 2;
                    float x = bounds.MidX + bounds.MidX * (float)Math.Cos(angle);
                    float y = bounds.MidY + bounds.MidY * (float)Math.Sin(angle);
                    if (i == 0) shape.MoveTo(x, y); else shape.LineTo(x, y);
                }
                shape.Close();
                break;
        }
        return shape;
    }

    private static Pixels RasterizeLayoutObject(Layer layer, double worldRotation = 0)
    {
        var style = layer.Layout!;
        int radius = LayoutGeometry.BufferPixels(layer);
        int pad = LayoutPadding(layer);
        using var bitmap = Surface(layer.Width + 2 * pad, layer.Height + 2 * pad);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(pad, pad);
        using var shape = CreateLayoutPath(layer);
        var bounds = SKRect.Create(layer.Width, layer.Height);
        if (radius > 0)
        {
            var color = new SKColor(Format.Color(style.Fill));
            using var buffer = new SKPaint
            {
                Color = color.WithAlpha((byte)((color.Alpha + 1) / 2)), IsAntialias = true,
                Style = SKPaintStyle.Stroke, StrokeJoin = SKStrokeJoin.Round, StrokeWidth = radius * 2
            };
            using var edge = buffer.GetFillPath(shape);
            canvas.Save();
            canvas.ClipPath(shape, SKClipOperation.Difference, antialias: true);
            canvas.DrawPath(shape, buffer);
            if (edge is not null)
            {
                using var dash = SKPathEffect.CreateDash([2, 4], 0);
                using var dotted = new SKPaint { Color = new SKColor(Format.Color(style.Stroke)), IsAntialias = true,
                    Style = SKPaintStyle.Stroke, StrokeWidth = 1.25f, PathEffect = dash, StrokeCap = SKStrokeCap.Round };
                canvas.DrawPath(edge, dotted);
            }
            canvas.Restore();
        }
        if (style.Shape == LayoutShape.Line)
        {
            using var line = new SKPaint { Color = new(Format.Color(style.Stroke)), IsAntialias = true,
                StrokeWidth = (float)Math.Max(1, style.StrokeWidth) };
            canvas.DrawLine(0, bounds.MidY, bounds.Right, bounds.MidY, line);
        }

        if (style.Shape == LayoutShape.Line) canvas.ClipRect(bounds);
        else canvas.ClipPath(shape, antialias: true);
        using var paint = new SKPaint { Color = new(Format.Color(style.Fill)), IsAntialias = true };
        if (style.Shape != LayoutShape.Line)
        {
            canvas.DrawPaint(paint);
            if (style.StrokeWidth > 0)
            {
                paint.Color = new(Format.Color(style.Stroke));
                paint.Style = SKPaintStyle.Stroke;
                paint.StrokeWidth = (float)(style.StrokeWidth * 2);
                canvas.DrawPath(shape, paint);
            }
        }
        if (!string.IsNullOrWhiteSpace(style.Label))
        {
            paint.Style = SKPaintStyle.Fill;
            paint.Color = new(Format.Color(style.Stroke));
            if (paint.Color.Alpha == 0) paint.Color = SKColors.Black;
            using var typeface = CreateTypeface("Liberation Sans");
            using var font = new SKFont(typeface);
            float proportion = style.Shape switch
            {
                LayoutShape.Rectangle or LayoutShape.Line => .9f,
                LayoutShape.Triangle => .45f,
                _ => .63f
            };
            var maxWidth = Math.Max(1, bounds.Width * proportion - (float)(2 * style.StrokeWidth));
            var maxHeight = Math.Max(1, bounds.Height * proportion - (float)(2 * style.StrokeWidth));
            var words = style.Label.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool isLine = style.Shape == LayoutShape.Line;
            double labelRotation = (style.LabelOrientation switch
            {
                LayoutLabelOrientation.Down => 180, LayoutLabelOrientation.Left => -90, LayoutLabelOrientation.Right => 90, _ => 0
            }) - worldRotation;
            if (!isLine)
            {
                var radians = labelRotation * Math.PI / 180;
                float c = Math.Abs((float)Math.Cos(radians)), s = Math.Abs((float)Math.Sin(radians));
                float candidateWidth = c * maxWidth + s * maxHeight, candidateHeight = s * maxWidth + c * maxHeight;
                float shrink = Math.Min(maxWidth / Math.Max(1, c * candidateWidth + s * candidateHeight),
                    maxHeight / Math.Max(1, s * candidateWidth + c * candidateHeight));
                maxWidth = Math.Max(1, shrink * candidateWidth);
                maxHeight = Math.Max(1, shrink * candidateHeight);
            }
            if (isLine && style.LinePlacement != LineLabelPlacement.Center)
                maxHeight = Math.Max(1, maxHeight / 2);
            float low = 1, high = isLine ? Math.Min(maxHeight, (float)style.LineMaxFontSize) : maxHeight;
            List<string> lines = [];
            for (int pass = 0; pass < 12; pass++)
            {
                font.Size = (low + high) / 2;
                var candidate = Wrap();
                if (candidate.Count * font.Spacing <= maxHeight && candidate.All(line => font.MeasureText(line) <= maxWidth))
                {
                    low = font.Size;
                    lines = candidate;
                }
                else high = font.Size;
            }
            font.Size = low;
            float center = style.Shape == LayoutShape.Triangle ? bounds.Height * .62f : bounds.MidY;
            if (isLine)
                center += style.LinePlacement switch
                {
                    LineLabelPlacement.Above => -(font.Spacing + (float)style.StrokeWidth) / 2,
                    LineLabelPlacement.Below => (font.Spacing + (float)style.StrokeWidth) / 2,
                    _ => 0
                };
            float baseline = center - font.Spacing * lines.Count / 2 - font.Metrics.Ascent;
            canvas.Save();
            if (!isLine) canvas.RotateDegrees((float)labelRotation, bounds.MidX, center);
            else if (style.LineDirection == LineLabelDirection.Reverse)
                canvas.RotateDegrees(180, bounds.MidX, center);
            foreach (var line in lines)
            {
                canvas.DrawText(line, bounds.MidX, baseline, SKTextAlign.Center, font, paint);
                baseline += font.Spacing;
            }
            canvas.Restore();

            List<string> Wrap()
            {
                if (style.Shape == LayoutShape.Line) return [string.Join(" ", words)];
                var result = new List<string>();
                string line = "";
                foreach (var word in words)
                {
                    string joined = line.Length == 0 ? word : line + " " + word;
                    if (line.Length > 0 && font.MeasureText(joined) > maxWidth)
                    {
                        result.Add(line);
                        line = word;
                    }
                    else line = joined;
                }
                if (line.Length > 0) result.Add(line);
                return result;
            }
        }
        canvas.Flush();
        return Unpremultiply(bitmap);
    }
}
