namespace Chop.Core;

public enum GlobalLightKind { Directional, Point }

public sealed record GlobalLighting(GlobalLightKind Kind = GlobalLightKind.Directional, double Altitude = 45,
    PointD? Point = null);

public sealed record GlobalLightingArgs(GlobalLightKind Kind, double Angle, double Altitude, PointD? Point = null);
