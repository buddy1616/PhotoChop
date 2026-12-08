namespace Chop.Core;

public enum ReplicationType { Linear, Grid, Radial, Random, Fractal }
public enum ReplicationAxis { Horizontal, Vertical }
public enum ReplicationCenterDirection { Left, Right, Top, Bottom }

public enum ReplicationDirection { None, Negative, Positive, Both }

public sealed record Replication(ReplicationDirection Horizontal = ReplicationDirection.Positive, int Columns = 1,
    int HorizontalSpacing = 0, ReplicationDirection Vertical = ReplicationDirection.None, int Rows = 1, int VerticalSpacing = 0,
    ReplicationType Type = ReplicationType.Grid, ReplicationAxis Axis = ReplicationAxis.Horizontal,
    int Spokes = 8, int Radius = 64, ReplicationCenterDirection CenterDirection = ReplicationCenterDirection.Left,
    int RandomCopies = 12, int RandomSpread = 100, int Seed = 1,
    int FractalDepth = 3, int FractalDistance = 80, int FractalScalePercent = 50, double? CenterAngle = null)
{
    public double RadialAngle() => CenterAngle ?? CenterDirection switch
    {
        ReplicationCenterDirection.Right => 0,
        ReplicationCenterDirection.Top => 270,
        ReplicationCenterDirection.Bottom => 90,
        _ => 180
    };

    public void Validate()
    {
        if (!Enum.IsDefined(Type) || !Enum.IsDefined(Axis) || !Enum.IsDefined(CenterDirection))
            throw new InvalidDataException("Choose a valid replication type, axis, and center direction.");
        if (CenterAngle is { } angle && (!double.IsFinite(angle) || angle is < 0 or > 360))
            throw new InvalidDataException("Enter a center angle between 0 and 360 degrees.");
        if (Spokes is < 1 or > 128 || Radius is < 0 or > Format.MaxDimension)
            throw new InvalidDataException("Use 1–128 spokes and a nonnegative distance from center.");
        if (RandomCopies is < 0 or > 128 || RandomSpread is < 0 or > Format.MaxDimension || Seed < 0)
            throw new InvalidDataException("Use 0–128 random copies, a nonnegative spread, and a nonnegative seed.");
        if (FractalDepth is < 0 or > 5 || FractalDistance is < 0 or > Format.MaxDimension ||
            FractalScalePercent is < 10 or > 90)
            throw new InvalidDataException("Use 0–5 fractal levels and a scale from 10% to 90%.");
        if (!Enum.IsDefined(Horizontal) || !Enum.IsDefined(Vertical) || Columns is < 0 or > 32 || Rows is < 0 or > 32 ||
            HorizontalSpacing is < 0 or > Format.MaxDimension || VerticalSpacing is < 0 or > Format.MaxDimension)
            throw new InvalidDataException("Use 0–32 copies per direction and nonnegative spacing in pixels.");
    }
}
