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
        using var paint = new SKPaint { Color = new(Format.Color(style.Stroke)), IsAntialias = true };
        if (style.Shadow is { } shadow)
        {
            using var blur = shadow.Blur > 0 ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)shadow.Blur) : null;
            using var drop = new SKPaint { Color = new(Format.Color(shadow.Color)), IsAntialias = true, MaskFilter = blur };
            canvas.DrawRect(SKRect.Create((float)shadow.X - stroke, (float)shadow.Y - stroke,
                layer.Width + 2 * stroke, layer.Height + 2 * stroke), drop);
        }
        if (stroke > 0)
        {
            using var ring = new SKPath { FillType = SKPathFillType.EvenOdd };
            ring.AddRect(SKRect.Create(-stroke, -stroke, layer.Width + 2 * stroke, layer.Height + 2 * stroke));
            ring.AddRect(SKRect.Create(layer.Width, layer.Height));
            canvas.DrawPath(ring, paint);
        }
        paint.Color = new(Format.Color(style.Fill));
        canvas.DrawRect(SKRect.Create(layer.Width, layer.Height), paint);
        canvas.Restore();
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<LayoutSettings, LayoutRaster> layoutRasters = new();
    private sealed class LayoutRaster
    {
        public Pixels? Pixels;
    }

    private Pixels LayoutObjectRaster(Layer layer)
    {
        var cache = layoutRasters.GetOrCreateValue(layer.Layout!);
        lock (cache)
        {
            if (cache.Pixels is not { } raster || raster.Width != layer.Width || raster.Height != layer.Height)
                cache.Pixels = RasterizeLayoutObject(layer);
            return cache.Pixels;
        }
    }

    private static Pixels RasterizeLayoutObject(Layer layer)
    {
        var style = layer.Layout!;
        using var bitmap = Surface(layer.Width, layer.Height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        using var shape = new SKPath();
        var bounds = SKRect.Create(layer.Width, layer.Height);
        switch (style.Shape)
        {
            case LayoutShape.Rectangle: shape.AddRect(bounds); break;
            case LayoutShape.Ellipse or LayoutShape.Circle: shape.AddOval(bounds); break;
            case LayoutShape.Line:
                using (var line = new SKPaint { Color = new(Format.Color(style.Stroke)), IsAntialias = true,
                    StrokeWidth = (float)Math.Max(1, style.StrokeWidth) })
                    canvas.DrawLine(0, bounds.MidY, bounds.Right, bounds.MidY, line);
                shape.AddRect(bounds);
                break;
            default:
                int sides = style.Shape == LayoutShape.Triangle ? 3 : style.Sides;
                for (int i = 0; i < sides; i++)
                {
                    double a = 2 * Math.PI * i / sides - Math.PI / 2;
                    float x = bounds.MidX + bounds.MidX * (float)Math.Cos(a);
                    float y = bounds.MidY + bounds.MidY * (float)Math.Sin(a);
                    if (i == 0) shape.MoveTo(x, y); else shape.LineTo(x, y);
                }
                shape.Close();
                break;
        }

        canvas.ClipPath(shape, antialias: true);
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
            if (isLine && style.LineDirection == LineLabelDirection.Reverse)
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
