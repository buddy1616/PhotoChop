namespace Chop.Core;

public enum LayoutUnit { Feet, Inches, Meters, Centimeters, Millimeters }
public enum LayoutShape { Rectangle, Circle, Ellipse, Triangle, Polygon, Line }

public sealed record LayoutSettings(double Width, double Height, LayoutUnit Unit = LayoutUnit.Feet,
    string Fill = "#FFDDE4E9", string Stroke = "#FF344656", double StrokeWidth = 1, double Opacity = 1,
    string Label = "", LayoutShape Shape = LayoutShape.Rectangle, int Sides = 5)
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
        Format.Color(Fill);
        Format.Color(Stroke);
    }
}

public sealed record LayoutLayerArgs(string Id, string Name, LayoutSettings Settings, string? Parent = null);

public static class LayoutGeometry
{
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

    public static Layer SizeObject(Layer group, Layer item)
    {
        var layout = item.Layout!;
        double scale = Math.Min(group.Width / group.Layout!.Inches(group.Layout.Width),
            group.Height / group.Layout.Inches(group.Layout.Height));
        double scaledWidth = scale * layout.Inches(layout.Width), scaledHeight = scale * layout.Inches(layout.Height);
        if (scaledWidth > group.Width + .5 || (layout.Shape == LayoutShape.Circle ? scaledWidth : scaledHeight) > group.Height + .5)
            throw new InvalidDataException("The object dimensions exceed the layout group.");
        int width = Math.Max(1, (int)Math.Round(scaledWidth));
        int height = Math.Max(1, (int)Math.Round(scaledHeight));
        if (layout.Shape == LayoutShape.Circle) height = width;
        return FitObject(group, item with { Width = width, Height = height, Opacity = layout.Opacity }, item.Transform);
    }
}
