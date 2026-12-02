namespace Chop.Core;

public static partial class LayoutGeometry
{
    public static PointD[] Outline(Layer layer)
    {
        var shape = layer.Layout!.Shape;
        double w = layer.Width, h = layer.Height;
        if (shape == LayoutShape.Line)
        {
            double half = Math.Max(.5, layer.Layout.StrokeWidth / 2);
            return [new(0, h / 2 - half), new(w, h / 2 - half), new(w, h / 2 + half), new(0, h / 2 + half)];
        }
        if (shape == LayoutShape.Rectangle || shape == LayoutShape.RoundedRectangle && CornerPixels(layer) == 0)
            return [new(0, 0), new(w, 0), new(w, h), new(0, h)];
        if (shape == LayoutShape.RoundedRectangle)
        {
            double r = CornerPixels(layer);
            PointD[] centers = [new(w - r, r), new(w - r, h - r), new(r, h - r), new(r, r)];
            return centers.SelectMany((center, corner) => Enumerable.Range(0, 9).Select(step =>
            {
                double a = -Math.PI / 2 + (corner + step / 8d) * Math.PI / 2;
                return new PointD(center.X + r * Math.Cos(a), center.Y + r * Math.Sin(a));
            })).ToArray();
        }
        int sides = shape switch
        {
            LayoutShape.Polygon => layer.Layout.Sides,
            LayoutShape.Triangle => 3,
            _ => 48
        };
        return Enumerable.Range(0, sides).Select(index =>
        {
            var a = Math.Tau * index / sides - Math.PI / 2;
            return new PointD(w / 2 * (1 + Math.Cos(a)), h / 2 * (1 + Math.Sin(a)));
        }).ToArray();
    }

    public static PointD[] BufferedOutline(Layer layer)
    {
        var outline = Outline(layer);
        var radius = BufferPixels(layer);
        if (radius == 0) return outline;
        return outline.Select((point, i) =>
        {
            var a = Normal(outline[(i + outline.Length - 1) % outline.Length], point);
            var b = Normal(point, outline[(i + 1) % outline.Length]);
            double scale = radius / Math.Max(.25, 1 + a.X * b.X + a.Y * b.Y);
            return new PointD(point.X + (a.X + b.X) * scale, point.Y + (a.Y + b.Y) * scale);
        }).ToArray();

        static PointD Normal(PointD start, PointD end)
        {
            double x = end.X - start.X, y = end.Y - start.Y, length = Math.Sqrt(x * x + y * y);
            return length == 0 ? default : new(y / length, -x / length);
        }
    }

    public static PointD SnapEdges(PointD[] moving, PointD[] obstacle, double tolerance)
    {
        if (moving.Length < 2 || obstacle.Length < 2 || tolerance <= 0) return default;
        if (moving.Max(p => p.X) + tolerance < obstacle.Min(p => p.X) ||
            moving.Min(p => p.X) - tolerance > obstacle.Max(p => p.X) ||
            moving.Max(p => p.Y) + tolerance < obstacle.Min(p => p.Y) ||
            moving.Min(p => p.Y) - tolerance > obstacle.Max(p => p.Y)) return default;
        double best = tolerance * tolerance;
        PointD correction = default;
        for (int i = 0; i < moving.Length; i++)
        {
            var a = moving[i];
            var b = moving[(i + 1) % moving.Length];
            for (int j = 0; j < obstacle.Length; j++)
            {
                var c = obstacle[j];
                var d = obstacle[(j + 1) % obstacle.Length];
                // Corners can snap anywhere along an edge, including the middle of a sloped edge.
                var onObstacle = Closest(a, c, d);
                Consider(onObstacle.X - a.X, onObstacle.Y - a.Y);
                var onMoving = Closest(c, a, b);
                Consider(c.X - onMoving.X, c.Y - onMoving.Y);
            }
        }
        return correction;

        void Consider(double x, double y)
        {
            double distance = x * x + y * y;
            if (distance <= best)
            {
                best = distance;
                correction = new(x, y);
            }
        }

        static PointD Closest(PointD point, PointD a, PointD b)
        {
            double x = b.X - a.X, y = b.Y - a.Y;
            double length = x * x + y * y;
            double t = length == 0 ? 0 : Math.Clamp(((point.X - a.X) * x + (point.Y - a.Y) * y) / length, 0, 1);
            return new(a.X + t * x, a.Y + t * y);
        }
    }

    public static Transform RotateAroundCenter(Layer item, double delta)
    {
        double x = item.Width / 2d, y = item.Height / 2d;
        var prior = item.Transform;
        var center = prior.NativeMatrix().Map(x, y);
        var rotated = prior with { Rotation = prior.Rotation + delta, X = 0, Y = 0 };
        var offset = rotated.NativeMatrix().Map(x, y);
        return rotated with { X = center.X - offset.X, Y = center.Y - offset.Y };
    }
}
