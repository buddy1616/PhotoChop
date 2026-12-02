namespace Chop.Core;

public enum LineLabelPlacement { Above, Center, Below }
public enum LineLabelDirection { Forward, Reverse }

public enum LayoutUnit { Feet, Inches, Meters, Centimeters, Millimeters }
public enum LayoutShape { Rectangle, Circle, Ellipse, Triangle, Polygon, Line }

public sealed record LayoutSettings(double Width, double Height, LayoutUnit Unit = LayoutUnit.Feet,
    string Fill = "#FFDDE4E9", string Stroke = "#FF344656", double StrokeWidth = 1, double Opacity = 1,
    string Label = "", LayoutShape Shape = LayoutShape.Rectangle, int Sides = 5, LayoutShadow? Shadow = null, double? Rotation = null, double LineMaxFontSize = 24,
    LineLabelPlacement LinePlacement = LineLabelPlacement.Center, LineLabelDirection LineDirection = LineLabelDirection.Forward)
{
    public double Inches(double length) => Unit switch
    {
        LayoutUnit.Feet => length * 12, LayoutUnit.Meters => length / .0254,
        LayoutUnit.Centimeters => length / 2.54, LayoutUnit.Millimeters => length / 25.4, _ => length
    };

    public void Validate()
    {
        if (!Enum.IsDefined(Unit) || !Enum.IsDefined(Shape) || Width is < .0001 or > 1_000_000 ||
            Height is < .0001 or > 1_000_000 || !double.IsFinite(Width) || !double.IsFinite(Height) ||
            !double.IsFinite(StrokeWidth) || StrokeWidth is < 0 or > 4096 || !double.IsFinite(Opacity) ||
            Opacity is < 0 or > 1 || Sides is < 3 or > 64 || Label is null || Label.Length > 4000)
            throw new InvalidDataException("Invalid layout dimensions or appearance.");
        if (Rotation is { } rotation && (!double.IsFinite(rotation) || Math.Abs(rotation) > 360_000))
            throw new InvalidDataException("Invalid layout rotation.");
        if (!double.IsFinite(LineMaxFontSize) || LineMaxFontSize is < 1 or > 512 ||
            !Enum.IsDefined(LinePlacement) || !Enum.IsDefined(LineDirection))
            throw new InvalidDataException("Invalid layout line label settings.");
        Format.Color(Fill);
        Format.Color(Stroke);
        if (Shadow is { } shadow)
        {
            Format.Color(shadow.Color);
            if (!double.IsFinite(shadow.X) || !double.IsFinite(shadow.Y) || !double.IsFinite(shadow.Blur) ||
                Math.Abs(shadow.X) > 4096 || Math.Abs(shadow.Y) > 4096 || shadow.Blur is < 0 or > 512)
                throw new InvalidDataException("Invalid layout shadow.");
        }
    }
}

public sealed record LayoutShadow(string Color = "#66000000", double X = 4, double Y = 4, double Blur = 3);
public sealed record LayoutLineArgs(PointD Start, PointD End);
public sealed record BakeNewArgs(string Id, string[] Layers);

public sealed record LayoutLayerArgs(string Id, string Name, LayoutSettings Settings, string? Parent = null);

public static class LayoutGeometry
{
    public static bool Contains(Layer item, double x, double y, double tolerance)
    {
        if (item.Layout!.Shape == LayoutShape.Line)
            return x >= -tolerance && x <= item.Width + tolerance &&
                Math.Abs(y - item.Height / 2d) <= item.Layout.StrokeWidth / 2 + tolerance;
        double nx = x / item.Width * 2 - 1, ny = y / item.Height * 2 - 1;
        if (item.Layout.Shape is LayoutShape.Circle or LayoutShape.Ellipse) return nx * nx + ny * ny <= 1;
        if (item.Layout.Shape == LayoutShape.Rectangle) return Math.Abs(nx) <= 1 && Math.Abs(ny) <= 1;
        int sides = item.Layout.Shape == LayoutShape.Triangle ? 3 : item.Layout.Sides;
        for (int i = 0; i < sides; i++)
        {
            double a = Math.Tau * i / sides - Math.PI / 2, b = Math.Tau * (i + 1) / sides - Math.PI / 2;
            double ax = Math.Cos(a), ay = Math.Sin(a);
            if ((Math.Cos(b) - ax) * (ny - ay) - (Math.Sin(b) - ay) * (nx - ax) < 0) return false;
        }
        return true;
    }

    public static Layer FitObject(Layer group, Layer item, Transform transform)
    {
        if (transform.Warp is not null) throw new InvalidDataException("Layout objects support affine transforms only.");
        double angle = transform.Rotation * Math.PI / 180;
        double x = item.Width * transform.ScaleX, y = item.Height * transform.ScaleY;
        double[] xs = [0, x * Math.Cos(angle), -y * Math.Sin(angle), x * Math.Cos(angle) - y * Math.Sin(angle)];
        double[] ys = [0, x * Math.Sin(angle), y * Math.Cos(angle), x * Math.Sin(angle) + y * Math.Cos(angle)];
        double left = -xs.Min(), top = -ys.Min();
        double right = group.Width - xs.Max(), bottom = group.Height - ys.Max();
        if (right < left - 1e-7 || bottom < top - 1e-7)
            throw new InvalidDataException("The transformed object is larger than the layout group.");
        return item with { Transform = transform with
        {
            X = Math.Clamp(transform.X, left, Math.Max(left, right)),
            Y = Math.Clamp(transform.Y, top, Math.Max(top, bottom))
        }};
    }

    public static double PixelsPerUnit(Layer group, LayoutSettings layout) =>
        Math.Min(group.Width / group.Layout!.Inches(group.Layout.Width),
            group.Height / group.Layout.Inches(group.Layout.Height)) * layout.Inches(1);

    public static Layer SizeObject(Layer group, Layer item)
    {
        var layout = item.Layout!;
        double scale = PixelsPerUnit(group, layout);
        double scaledWidth = scale * layout.Width, scaledHeight = scale * layout.Height;
        if (scaledWidth > group.Width + .5 || (layout.Shape == LayoutShape.Circle ? scaledWidth : scaledHeight) > group.Height + .5)
            throw new InvalidDataException("The object dimensions exceed the layout group.");
        int width = Math.Max(1, (int)Math.Round(scaledWidth));
        int height = Math.Max(1, (int)Math.Round(scaledHeight));
        if (layout.Shape == LayoutShape.Circle) height = width;
        return FitObject(group, item with { Width = width, Height = height, Opacity = layout.Opacity }, item.Transform);
    }
}
