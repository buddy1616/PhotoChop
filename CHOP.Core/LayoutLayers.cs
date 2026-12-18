namespace Chop.Core;

public enum LayoutLabelOrientation { Up, Down, Left, Right }
public enum LineLabelPlacement { Above, Center, Below }
public enum LineLabelDirection { Forward, Reverse }

public enum LayoutUnit { Feet, Inches, Meters, Centimeters, Millimeters }
public enum LayoutShape { Rectangle, Circle, Ellipse, Triangle, Polygon, Line, RoundedRectangle }

public sealed record LayoutSettings(double Width, double Height, LayoutUnit Unit = LayoutUnit.Feet,
    string Fill = "#FFDDE4E9", string Stroke = "#FF344656", double StrokeWidth = 1, double Opacity = 1,
    string Label = "", LayoutShape Shape = LayoutShape.Rectangle, int Sides = 5, LayoutShadow? Shadow = null, double? Rotation = null, double LineMaxFontSize = 24,
    LineLabelPlacement LinePlacement = LineLabelPlacement.Center, LineLabelDirection LineDirection = LineLabelDirection.Forward,
    double CornerRadius = 0.5, bool BufferEnabled = false, double BufferRadius = 0.5, LayoutLabelOrientation LabelOrientation = LayoutLabelOrientation.Up)
{
    public double Inches(double length) => length * InchesPerUnit(Unit);

    public static double ConvertLength(double value, LayoutUnit from, LayoutUnit to) =>
        value * InchesPerUnit(from) / InchesPerUnit(to);

    private static double InchesPerUnit(LayoutUnit unit) => unit switch
    {
        LayoutUnit.Feet => 12, LayoutUnit.Meters => 1 / .0254,
        LayoutUnit.Centimeters => 1 / 2.54, LayoutUnit.Millimeters => 1 / 25.4, _ => 1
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
            !Enum.IsDefined(LinePlacement) || !Enum.IsDefined(LineDirection) || !Enum.IsDefined(LabelOrientation))
            throw new InvalidDataException("Invalid layout line label settings.");
        if (!double.IsFinite(CornerRadius) || CornerRadius is < 0 or > 1_000_000 ||
            !double.IsFinite(BufferRadius) || BufferRadius is < 0 or > 1_000_000)
            throw new InvalidDataException("Invalid corner or buffer radius.");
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

public sealed record LayoutLayerArgs(string Id, string Name, LayoutSettings Settings, string? Parent = null, string? Before = null);

public static partial class LayoutGeometry
{
    public static double CornerPixels(Layer item) => Math.Min(Math.Min(item.Width, item.Height) / 2d,
        item.Layout!.CornerRadius * item.Width / item.Layout.Width);

    public static int BufferPixels(Layer item) => item.Layout is { BufferEnabled: true, BufferRadius: > 0 } settings
        ? (int)Math.Ceiling(Math.Min(Format.MaxDimension, settings.BufferRadius * item.Width / settings.Width))
        : 0;

    public static void ValidateBuffer(Layer item)
    {
        int radius = BufferPixels(item);
        int padding = radius > 0 ? radius + 2 : 0;
        Format.Dimensions(checked(item.Width + 2 * padding), checked(item.Height + 2 * padding));
    }

    public static bool Contains(Layer item, double x, double y, double tolerance)
    {
        if (item.Layout!.Shape == LayoutShape.Line)
            return x >= -tolerance && x <= item.Width + tolerance &&
                Math.Abs(y - item.Height / 2d) <= item.Layout.StrokeWidth / 2 + tolerance;
        double nx = x / item.Width * 2 - 1, ny = y / item.Height * 2 - 1;
        if (item.Layout.Shape is LayoutShape.Circle or LayoutShape.Ellipse) return nx * nx + ny * ny <= 1;
        if (item.Layout.Shape == LayoutShape.Rectangle) return Math.Abs(nx) <= 1 && Math.Abs(ny) <= 1;
        if (item.Layout.Shape == LayoutShape.RoundedRectangle)
        {
            if (Math.Abs(nx) > 1 || Math.Abs(ny) > 1) return false;
            var radius = CornerPixels(item);
            var dx = Math.Max(0, Math.Abs(x - item.Width / 2d) - (item.Width / 2d - radius));
            var dy = Math.Max(0, Math.Abs(y - item.Height / 2d) - (item.Height / 2d - radius));
            return dx * dx + dy * dy <= radius * radius;
        }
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
        double px = Math.Clamp(transform.X, left, Math.Max(left, right));
        double py = Math.Clamp(transform.Y, top, Math.Max(top, bottom));
        if (group.Layout?.Shape != LayoutShape.Rectangle && !Fits(px, py))
        {
            double cx = (left + right) / 2, cy = (top + bottom) / 2;
            if (!Fits(cx, cy)) throw new InvalidDataException("The object does not fit inside the layout shape.");
            double lo = 0, hi = 1;
            for (int i = 0; i < 20; i++)
            {
                double step = (lo + hi) / 2;
                if (Fits(cx + (px - cx) * step, cy + (py - cy) * step)) lo = step; else hi = step;
            }
            px = cx + (px - cx) * lo;
            py = cy + (py - cy) * lo;
        }
        return item with { Transform = transform with { X = px, Y = py } };

        bool Fits(double ox, double oy)
        {
            for (int i = 0; i < xs.Length; i++)
                if (!Contains(group, ox + xs[i], oy + ys[i], 0)) return false;
            return true;
        }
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
        var sized = item with { Width = width, Height = height, Opacity = layout.Opacity };
        ValidateBuffer(sized);
        return FitObject(group, sized, item.Transform);
    }
}
