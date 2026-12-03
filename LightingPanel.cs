using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AvalonDock.Layout;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private const string LightingPaneName = "Lighting";
    private readonly ComboBox lightKind = new() { ItemsSource = Enum.GetValues<GlobalLightKind>() };
    private readonly Border lightGradient = new() { Height = 78, Margin = new Thickness(2, 6, 2, 2) };
    private readonly CheckBox lightPreview = new() { Content = "Live preview", IsChecked = true };
    private bool syncingLight;
    private GlobalLightingArgs? lightDrag;

    private FrameworkElement BuildLightingPane()
    {
        var panel = new StackPanel { Margin = new Thickness(8) };
        panel.Children.Add(lightKind);
        panel.Children.Add(lightGradient);
        panel.Children.Add(lightPreview);
        lightKind.SelectionChanged += (_, _) =>
        {
            if (!syncingLight && lightKind.SelectedItem is GlobalLightKind kind && active?.Engine.Current is { } doc)
                Run("document.lighting", LightSettings(doc) with { Kind = kind });
        };
        return panel;
    }

    private static GlobalLightingArgs LightSettings(Document doc) =>
        new(doc.Lighting.Kind, doc.GlobalLightAngle, doc.Lighting.Altitude, doc.Lighting.Point);

    private void RefreshLighting(Document doc)
    {
        var settings = lightDrag ?? LightSettings(doc);
        syncingLight = true;
        lightKind.SelectedItem = settings.Kind;
        syncingLight = false;
        double angle = settings.Angle * Math.PI / 180;
        double dx = Math.Cos(angle), dy = Math.Sin(angle);
        var source = settings.Point ?? new PointD(.5, .5);
        lightGradient.Background = settings.Kind == GlobalLightKind.Point
            ? new RadialGradientBrush(Colors.LemonChiffon, Colors.MidnightBlue)
            { Center = new(source.X, source.Y), GradientOrigin = new(source.X, source.Y), RadiusX = .8, RadiusY = .8 }
            : new LinearGradientBrush(Colors.MidnightBlue, Colors.LemonChiffon,
                new Point(.5 - dx / 2, .5 - dy / 2), new Point(.5 + dx / 2, .5 + dy / 2));
        bool selected = Dock.Layout.Descendents().OfType<LayoutAnchorable>()
            .Any(item => item.ContentId == LightingPaneName && item.IsVisible && item.IsSelected);
        double radius = (1 - settings.Altitude / 90) * .45;
        canvas.LightHandle = selected ? settings.Kind == GlobalLightKind.Point
            ? new PointD(source.X * doc.Width, source.Y * doc.Height)
            : new PointD(doc.Width * (.5 + radius * dx), doc.Height * (.5 + radius * dy)) : null;
        canvas.InvalidateVisual();
    }

    private bool BeginLightDrag(Document doc, Point point, MouseButton button)
    {
        if (tool != "Move" || button != MouseButton.Left || canvas.LightHandle is not { } handle ||
            (new Point(handle.X, handle.Y) - point).Length * canvas.Zoom > 20) return false;
        lightDrag = LightSettings(doc);
        gesture = "Global light";
        canvas.CaptureMouse();
        return true;
    }

    private void DragLight(Document doc, Point point)
    {
        if (lightDrag is not { } light) return;
        double x = Math.Clamp(point.X / doc.Width, 0, 1), y = Math.Clamp(point.Y / doc.Height, 0, 1);
        double dx = x - .5, dy = y - .5;
        lightDrag = light.Kind == GlobalLightKind.Point ? light with { Point = new(x, y) }
            : light with { Angle = (Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360,
                Altitude = 90 * (1 - Math.Min(1, Math.Sqrt(dx * dx + dy * dy) / .45)) };
        if (lightPreview.IsChecked == true && active is { } session)
        {
            preview = session.Engine.Preview(doc, Command.Of("document.lighting", lightDrag));
            UpdateCanvas();
        }
        else RefreshLighting(doc);
    }
}
