namespace Chop.Core;

public static class TransformBoxGeometry
{
    /// <summary>Resizes a rectangular box from the midpoint of an edge, anchoring the opposite midpoint.</summary>
    public static PointD[] ResizeEdge(PointD[] corners, int edge, PointD drag, bool proportional)
    {
        PointD Middle(int index)
        {
            var a = corners[index];
            var b = corners[(index + 1) % 4];
            return new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        }

        var moving = Middle(edge);
        var anchor = Middle((edge + 2) % 4);
        double nx = moving.X - anchor.X, ny = moving.Y - anchor.Y;
        double lengthSquared = nx * nx + ny * ny;
        if (lengthSquared == 0) return corners;
        double factor = Math.Clamp(1 + (drag.X * nx + drag.Y * ny) / lengthSquared, .01, 100);
        return corners.Select(point =>
        {
            double x = point.X - anchor.X, y = point.Y - anchor.Y;
            if (proportional) return new PointD(anchor.X + x * factor, anchor.Y + y * factor);
            double change = (x * nx + y * ny) / lengthSquared * (factor - 1);
            return new PointD(point.X + nx * change, point.Y + ny * change);
        }).ToArray();
    }
}
