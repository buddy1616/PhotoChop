using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private Layer? SelectedLayoutGroup() =>
        active?.Engine.Current?.AllLayers().FirstOrDefault(layer => layer.IsLayoutGroup && layer.Id == DestinationGroup());

    private void CreateLayoutGroup()
    {
        if (active?.Engine.Current is null) return;
        if (LayoutDialog("New Layout Group", new LayoutSettings(20, 15), false) is not { } style) return;
        string id = Format.Id();
        Run("layout.createGroup", new LayoutLayerArgs(id, NextLayerName("Layout Group"), style), selectId: id);
    }

    private void CreateLayoutObject()
    {
        if (SelectedLayoutGroup() is not { } group || active is null) return;
        var layout = group.Layout!;
        var name = NextLayerName("Layout Object");
        var initial = new LayoutSettings(layout.Width / 4, layout.Height / 4, layout.Unit, Fill: "#FFD4AE73", Label: name);
        if (LayoutDialog("New Layout Object", initial, true) is not { } style) return;
        active.Collapsed.Remove(group.Id);
        string id = Format.Id();
        Run("layout.createObject", new LayoutLayerArgs(id, name, style, group.Id), selectId: id);
    }

    private void EditLayout(Layer layer)
    {
        if (layer.Layout is not { } options) return;
        if (LayoutDialog(layer.IsLayoutObject ? "Layout Object Properties" : "Layout Group Properties",
            options with { Opacity = layer.Opacity }, layer.IsLayoutObject) is { } style)
            Run("layout.update", style, layer.Id);
    }

    private LayoutSettings? LayoutDialog(string title, LayoutSettings initial, bool isObject)
    {
        var window = new Window { Owner = EditorOwner, Title = title, Width = 400,
            SizeToContent = SizeToContent.Height, ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var fields = new StackPanel { Margin = new Thickness(14) };
        window.Content = fields;
        void Add(string label, FrameworkElement field)
        {
            fields.Children.Add(new Label { Content = label, Target = field });
            fields.Children.Add(field);
        }
        TextBox Number(string label, double value)
        {
            var box = new TextBox { Text = value.ToString("G", CultureInfo.CurrentCulture) };
            NumericWheel.Enable(box);
            Add(label, box);
            return box;
        }

        var label = new TextBox { Text = initial.Label, MaxLength = 4000 };
        var shapes = new ComboBox { ItemsSource = Enum.GetValues<LayoutShape>(), SelectedItem = initial.Shape };
        TextBox? sides = null;
        if (isObject)
        {
            Add("Label", label);
            Add("Shape", shapes);
            sides = Number("Polygon sides", initial.Sides);
            var sidesBox = sides;
            void ShapeChanged() => sidesBox.IsEnabled = shapes.SelectedItem is LayoutShape.Polygon;
            shapes.SelectionChanged += (_, _) => ShapeChanged();
            ShapeChanged();
        }
        var units = new ComboBox { ItemsSource = Enum.GetValues<LayoutUnit>(), SelectedItem = initial.Unit };
        Add("Units", units);
        var width = Number("Width", initial.Width);
        var height = Number("Height", initial.Height);
        string fill = initial.Fill, stroke = initial.Stroke;
        Add(isObject ? "Fill color" : "Background color", StyleFields.Swatch(window, "Fill color", fill, color => fill = color));
        Add("Stroke color", StyleFields.Swatch(window, "Stroke color", stroke, color => stroke = color));
        var strokeWidth = Number(isObject ? "Inside stroke (px)" : "Outside stroke (px)", initial.StrokeWidth);
        var opacity = StyleFields.Range(initial.Opacity * 100, 0, 100);
        Add("Opacity (%)", opacity.Row);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
        fields.Children.Add(message);
        LayoutSettings? result = null;
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var apply = Button("Apply", () =>
        {
            try
            {
                double Parse(TextBox box) => double.Parse(box.Text, CultureInfo.CurrentCulture);
                result = new LayoutSettings(Parse(width), Parse(height), (LayoutUnit)units.SelectedItem,
                    fill, stroke, Parse(strokeWidth), opacity.Slider.Value / 100, label.Text,
                    (LayoutShape)shapes.SelectedItem, sides is null ? initial.Sides : int.Parse(sides.Text, CultureInfo.CurrentCulture));
                result.Validate();
                window.DialogResult = true;
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or OverflowException)
            {
                result = null;
                message.Text = error.Message;
            }
        });
        apply.IsDefault = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(4) });
        fields.Children.Add(buttons);
        return window.ShowDialog() == true ? result : null;
    }
}
