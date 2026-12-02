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
        if (active?.Engine.Current is not { } document) return;
        if (LayoutDialog("New Layout", new LayoutSettings(20, 15), false) is not { } style) return;
        string id = Format.Id();
        var name = document.AllLayers().Any(layer => layer.Name == "Layout") ? NextLayerName("Layout") : "Layout";
        Run("layout.createGroup", new LayoutLayerArgs(id, name, style), selectId: id);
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
            options with { Opacity = layer.Opacity, Rotation = layer.IsLayoutObject ? layer.Transform.Rotation : null }, layer.IsLayoutObject) is { } style)
            Run("layout.update", style, layer.Id);
    }

    private LayoutSettings? LayoutDialog(string title, LayoutSettings initial, bool isObject)
    {
        var window = new Window { Owner = EditorOwner, Title = title, Width = 400,
            SizeToContent = SizeToContent.Height, ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var fields = new StackPanel { Margin = new Thickness(14) };
        window.MaxHeight = SystemParameters.WorkArea.Height * .92;
        window.Content = new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        void Add(string label, FrameworkElement field)
        {
            fields.Children.Add(new Label { Content = label, Target = field });
            fields.Children.Add(field);
        }
        TextBox Number(string label, double value)
        {
            var box = new TextBox { Text = value.ToString("G", CultureInfo.CurrentCulture) };
            NumericWheel.Enable(box);
            Add(label, label == "Rotation (degrees)" ? AngleRow(box, signed: true) : box);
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
            void ShapeChanged()
            {
                sidesBox.IsEnabled = shapes.SelectedItem is LayoutShape.Polygon;
                sidesBox.Opacity = sidesBox.IsEnabled ? 1 : .38;
            }
            shapes.SelectionChanged += (_, _) => ShapeChanged();
            ShapeChanged();
        }
        var units = new ComboBox { ItemsSource = Enum.GetValues<LayoutUnit>(), SelectedItem = initial.Unit };
        Add("Units", units);
        var width = Number("Length", initial.Width);
        var height = Number("Width", initial.Height);
        TextBox? lineFont = isObject ? Number("Maximum line font size (px)", initial.LineMaxFontSize) : null;
        var linePlacement = new ComboBox { ItemsSource = Enum.GetValues<LineLabelPlacement>(), SelectedItem = initial.LinePlacement };
        var lineDirection = new ComboBox { ItemsSource = Enum.GetValues<LineLabelDirection>(), SelectedItem = initial.LineDirection };
        if (isObject)
        {
            Add("Line label placement", linePlacement);
            Add("Line label direction", lineDirection);
        }
        void UpdateDimensions()
        {
            bool show = !isObject || shapes.SelectedItem is not LayoutShape.Line;
            SetVisibility(width, show);
            SetVisibility(height, show);
            if (lineFont is not null)
            {
                SetVisibility(lineFont, !show);
                SetVisibility(linePlacement, !show);
                SetVisibility(lineDirection, !show);
            }
            void SetVisibility(FrameworkElement field, bool visible)
            {
                int index = fields.Children.IndexOf(field);
                field.Visibility = fields.Children[index - 1].Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        shapes.SelectionChanged += (_, _) => UpdateDimensions();
        UpdateDimensions();
        string fill = initial.Fill, stroke = initial.Stroke;
        Add(isObject ? "Fill color" : "Background color", StyleFields.Swatch(window, "Fill color", fill, color => fill = color));
        Add("Stroke color", StyleFields.Swatch(window, "Stroke color", stroke, color => stroke = color));
        var strokeWidth = Number(isObject ? "Inside stroke (px)" : "Outside stroke (px)", initial.StrokeWidth);
        var initialShadow = initial.Shadow ?? new LayoutShadow();
        var useShadow = new CheckBox { Content = "Drop shadow", IsChecked = initial.Shadow is not null };
        string shadowColor = initialShadow.Color;
        TextBox? shadowX = null, shadowY = null, shadowBlur = null;
        if (!isObject)
        {
            fields.Children.Add(useShadow);
            Add("Shadow color", StyleFields.Swatch(window, "Shadow color", shadowColor, color => shadowColor = color));
            shadowX = Number("Shadow horizontal offset (px)", initialShadow.X);
            shadowY = Number("Shadow vertical offset (px)", initialShadow.Y);
            shadowBlur = Number("Shadow blur (px)", initialShadow.Blur);
        }
        var rotation = isObject ? Number("Rotation (degrees)", initial.Rotation ?? 0) : null;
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
                bool line = isObject && shapes.SelectedItem is LayoutShape.Line;
                result = new LayoutSettings(line ? initial.Width : Parse(width), line ? initial.Height : Parse(height), (LayoutUnit)units.SelectedItem,
                    fill, stroke, Parse(strokeWidth), opacity.Slider.Value / 100, label.Text,
                    (LayoutShape)shapes.SelectedItem, sides?.IsEnabled == true ? int.Parse(sides.Text, CultureInfo.CurrentCulture) : initial.Sides,
                    shadowX is not null && useShadow.IsChecked == true ? new(shadowColor, Parse(shadowX), Parse(shadowY!), Parse(shadowBlur!)) : null,
                    rotation is null ? null : Parse(rotation), line && lineFont is not null ? Parse(lineFont) : initial.LineMaxFontSize,
                    (LineLabelPlacement)linePlacement.SelectedItem, (LineLabelDirection)lineDirection.SelectedItem);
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
