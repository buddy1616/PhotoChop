namespace Chop.Core;

public sealed record CurvesArgs(PointD[] Points, LevelsChannel Channel = LevelsChannel.Rgb)
{
    public Func<double, double> Curve()
    {
        if (!Enum.IsDefined(Channel) || Points is not { Length: >= 2 and <= 32 } ||
            Points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
                point.X is < 0 or > 1 || point.Y is < 0 or > 1) ||
            Points.Zip(Points.Skip(1)).Any(pair => pair.First.X >= pair.Second.X))
            throw new InvalidDataException("Use 2–32 curve points with increasing input values.");

        var slopes = Points.Zip(Points.Skip(1), (a, b) => (b.Y - a.Y) / (b.X - a.X)).ToArray();
        var tangent = new double[Points.Length];
        tangent[0] = slopes[0];
        tangent[^1] = slopes[^1];
        for (int i = 1; i < tangent.Length - 1; i++)
            if (Math.Sign(slopes[i - 1]) == Math.Sign(slopes[i]) && slopes[i] != 0)
                tangent[i] = 2 / (1 / slopes[i - 1] + 1 / slopes[i]);

        return value =>
        {
            if (value <= Points[0].X) return Points[0].Y;
            for (int i = 1; i < Points.Length; i++)
            {
                if (value > Points[i].X) continue;
                var a = Points[i - 1];
                var b = Points[i];
                double distance = b.X - a.X, t = (value - a.X) / distance;
                double v = a.Y + (b.Y - a.Y) * t * t * (3 - 2 * t) +
                    distance * t * (1 - t) * ((1 - t) * tangent[i - 1] - t * tangent[i]);
                return Math.Clamp(v, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y));
            }
            return Points[^1].Y;
        };
    }
}
