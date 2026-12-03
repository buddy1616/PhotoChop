namespace Chop.Core;

public enum KneadMode { Push, Pinch, Expand, Swirl }
public sealed record KneadStroke(KneadMode Mode, double Radius, double Strength, PointD[] Points);
public sealed record KneadArgs(KneadStroke[] Strokes)
{
    internal void Validate()
    {
        if (Strokes is not { Length: > 0 and <= 1000 } ||
            Strokes.Any(stroke => stroke is null || !Enum.IsDefined(stroke.Mode) ||
                !double.IsFinite(stroke.Radius) || stroke.Radius is < 1 or > 1024 ||
                !double.IsFinite(stroke.Strength) || stroke.Strength is < 0 or > 1 ||
                stroke.Points is not { Length: > 0 } || stroke.Points.Any(point =>
                    !double.IsFinite(point.X) || !double.IsFinite(point.Y) || Math.Abs(point.X) > 32768 || Math.Abs(point.Y) > 32768)) ||
            Strokes.Sum(stroke => (long)stroke.Points.Length) > 20000)
            throw new InvalidDataException("Knead requires valid brushes and at most 20,000 stroke points.");
    }
}
