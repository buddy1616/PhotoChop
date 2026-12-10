namespace Chop.Core;

public enum ReplicationType { Linear, Grid, Radial, Random, Fractal, ParticleEmitter }
public enum ParticleEmitterKind { Rain, Flame }
public enum ReplicationAxis { Horizontal, Vertical }
public enum ReplicationCenterDirection { Left, Right, Top, Bottom }

public enum ReplicationDirection { None, Negative, Positive, Both }

public sealed record Replication(ReplicationDirection Horizontal = ReplicationDirection.Positive, int Columns = 1,
    int HorizontalSpacing = 0, ReplicationDirection Vertical = ReplicationDirection.None, int Rows = 1, int VerticalSpacing = 0,
    ReplicationType Type = ReplicationType.Grid, ReplicationAxis Axis = ReplicationAxis.Horizontal,
    int Spokes = 8, int Radius = 64, ReplicationCenterDirection CenterDirection = ReplicationCenterDirection.Left,
    int RandomCopies = 12, int RandomSpread = 100, int Seed = 1,
    int FractalDepth = 3, int FractalDistance = 80, int FractalScalePercent = 50, double? CenterAngle = null,
    ParticleEmitterKind Emitter = ParticleEmitterKind.Rain, double RainDirection = 90, double Speed = 260,
    bool PrefillCanvas = false, double Depth = .6, int Density = 24, int ParticleSizePercent = 100, double ParticleRotation = 0,
    double Wobble = 0, double WobbleRate = .65, double FlameWidth = 42, double FlameLifetime = 1.25,
    double FlameFade = .8, double FlameFlicker = .65, double FlameFlickerRate = 5, double FlameSway = .35)
{
    [System.Text.Json.Serialization.JsonIgnore] public Area? EmitterViewport { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public PointD? EmitterVelocity { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public double EmitterTime { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public double? EmitterLoopSeconds { get; init; }

    public double RadialAngle() => CenterAngle ?? CenterDirection switch
    {
        ReplicationCenterDirection.Right => 0,
        ReplicationCenterDirection.Top => 270,
        ReplicationCenterDirection.Bottom => 90,
        _ => 180
    };

    public void Validate()
    {
        static bool Within(double x, double min, double max) => double.IsFinite(x) && x >= min && x <= max;
        if (!Within(Wobble, 0, 1) || !Within(WobbleRate, .1, 8) ||
            !Within(FlameWidth, 0, 2048) || !Within(FlameLifetime, .1, 12) ||
            !Within(FlameSway, 0, 1) || !Within(FlameFade, 0, 1) || !Within(FlameFlicker, 0, 1) || !Within(FlameFlickerRate, .1, 30))
            throw new InvalidDataException("Invalid particle motion, lifetime, fade, or flicker settings.");
        if (!Enum.IsDefined(Emitter) || !double.IsFinite(RainDirection) || RainDirection is < 0 or > 360 ||
            !double.IsFinite(ParticleRotation) || ParticleRotation is < 0 or > 360 ||
            !double.IsFinite(Speed) || Speed is < 1 or > 10000 || !double.IsFinite(Depth) || Depth is < 0 or > 1 ||
            Density is < 1 or > 250 || ParticleSizePercent is < 1 or > 400)
            throw new InvalidDataException("Use 0–360° travel and rotation angles, 1–10,000 px/s speed, 0–100% depth, 1–250 particles/s and 1–400% size.");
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
