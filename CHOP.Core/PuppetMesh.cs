namespace Chop.Core;

/// <summary>Offsets for a 3×3 grid in units of the artwork width and height.</summary>
public sealed record PuppetMesh(PointD[] Offsets)
{
    public static PuppetMesh Flat() => new(new PointD[9]);

    internal void Validate()
    {
        if (Offsets is not { Length: 9 } || Offsets.Any(point =>
            !double.IsFinite(point.X) || !double.IsFinite(point.Y) || Math.Abs(point.X) > 1 || Math.Abs(point.Y) > 1))
            throw new InvalidDataException("A puppet mesh needs nine finite offsets between -1 and 1.");
    }

    internal static PuppetMesh? Interpolate(PuppetMesh? left, PuppetMesh? right, double t)
    {
        if (left == right) return left;
        var a = (left ?? Flat()).Offsets;
        var b = (right ?? Flat()).Offsets;
        return new(a.Zip(b, (first, second) =>
            new PointD(first.X + (second.X - first.X) * t, first.Y + (second.Y - first.Y) * t)).ToArray());
    }
}
