using System.Windows.Controls.Primitives;
using System.Windows.Threading;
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
        string id = Format.Id();
        var name = document.AllLayers().Any(layer => layer.Name == "Layout") ? NextLayerName("Layout") : "Layout";
        var position = NewLayerPosition();
        if (LayoutDialog("New Layout", new LayoutSettings(20, 15), false,
            settings => Command.Of("layout.createGroup", new LayoutLayerArgs(id, name, settings, position.Parent, position.Before))) is { } style)
            Run("layout.createGroup", new LayoutLayerArgs(id, name, style, position.Parent, position.Before), selectId: id);
    }

    private void CreateLayoutObject()
    {
        if (SelectedLayoutGroup() is not { } group || active is null) return;
        var layout = group.Layout!;
        var name = NextLayerName("Layout Object");
        var initial = new LayoutSettings(layout.Width / 4, layout.Height / 4, layout.Unit, Fill: "#FFD4AE73", Label: name);
        string id = Format.Id();
        string? before = ActiveLayer() is { IsLayoutObject: true } current
            ? group.Children.SkipWhile(item => item.Id != current.Id).Skip(1).FirstOrDefault()?.Id : null;
        if (LayoutDialog("New Layout Object", initial, true,
            settings => Command.Of("layout.createObject", new LayoutLayerArgs(id, name, settings, group.Id, before))) is not { } style) return;
        active.Collapsed.Remove(group.Id);
        Run("layout.createObject", new LayoutLayerArgs(id, name, style, group.Id, before), selectId: id);
    }

    private void EditLayout(Layer layer)
    {
        if (layer.Layout is not { } options) return;
        if (LayoutDialog(layer.IsLayoutObject ? "Layout Object Properties" : "Layout Group Properties",
            options with { Opacity = layer.Opacity, Rotation = layer.IsLayoutObject ? layer.Transform.Rotation : null }, layer.IsLayoutObject, settings => Command.Of("layout.update", settings, layer.Id), layer.Id) is { } style)
            Run("layout.update", style, layer.Id);
    }

    private LayoutSettings? LayoutDialog(string title, LayoutSettings initial, bool isObject, Func<LayoutSettings, Command> edit, string? layerId = null)
    {
        var window = new Window { Owner = EditorOwner, Title = title, Width = 400,
            SizeToContent = SizeToContent.Height, ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var fields = new StackPanel { Margin = new Thickness(14) };
        if (layerId is not null) fields.Children.Add(LayerDataButton(window, layerId));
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
        if (isObject) Add("Label", label);
        var shapes = new ComboBox
        {
            ItemsSource = isObject ? Enum.GetValues<LayoutShape>() :
                [LayoutShape.Rectangle, LayoutShape.RoundedRectangle, LayoutShape.Circle, LayoutShape.Ellipse, LayoutShape.Polygon],
            SelectedItem = initial.Shape
        };
        Add("Shape", shapes);
        var sidesBox = Number("Polygon sides", initial.Sides);
        var units = new ComboBox { ItemsSource = Enum.GetValues<LayoutUnit>(), SelectedItem = initial.Unit };
        Add("Units", units);
        var width = Number("Length", initial.Width);
        var height = Number("Width", initial.Height);
        var cornerRadius = Number("Corner radius (layout units)", initial.CornerRadius);
        var useBuffer = new CheckBox { Content = "Buffer zone", IsChecked = initial.BufferEnabled, Margin = new Thickness(0, 6, 0, 0) };
        TextBox? bufferRadius = null;
        if (isObject)
        {
            fields.Children.Add(useBuffer);
            bufferRadius = Number("Buffer radius (layout units)", initial.BufferRadius);
        }
        LayoutUnit formerUnit = initial.Unit;
        units.SelectionChanged += (_, _) =>
        {
            if (units.SelectedItem is not LayoutUnit next || next == formerUnit) return;
            foreach (var box in new[] { width, height, cornerRadius, bufferRadius })
                if (box is not null && double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double number))
                    box.Text = LayoutSettings.ConvertLength(number, formerUnit, next).ToString("G", CultureInfo.CurrentCulture);
            formerUnit = next;
        };
        TextBox? lineFont = isObject ? Number("Maximum line font size (px)", initial.LineMaxFontSize) : null;
        var linePlacement = new ComboBox { ItemsSource = Enum.GetValues<LineLabelPlacement>(), SelectedItem = initial.LinePlacement };
        var labelOrientation = new ComboBox { ItemsSource = Enum.GetValues<LayoutLabelOrientation>(), SelectedItem = initial.LabelOrientation };
        if (isObject) Add("Label orientation", labelOrientation);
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
            SetVisibility(height, show && shapes.SelectedItem is not LayoutShape.Circle);
            ShowEnabled(sidesBox, shapes.SelectedItem is LayoutShape.Polygon);
            ShowEnabled(cornerRadius, shapes.SelectedItem is LayoutShape.RoundedRectangle);
            if (bufferRadius is not null) ShowEnabled(bufferRadius, useBuffer.IsChecked == true);
            static void ShowEnabled(TextBox box, bool enabled)
            {
                box.IsEnabled = enabled;
                box.Opacity = enabled ? 1 : .38;
            }
            if (lineFont is not null)
            {
                SetVisibility(lineFont, !show);
                SetVisibility(linePlacement, !show);
                SetVisibility(lineDirection, !show);
                SetVisibility(labelOrientation, show);
            }
            void SetVisibility(FrameworkElement field, bool visible)
            {
                int index = fields.Children.IndexOf(field);
                field.Visibility = fields.Children[index - 1].Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        shapes.SelectionChanged += (_, _) => UpdateDimensions();
        useBuffer.Click += (_, _) => UpdateDimensions();
        UpdateDimensions();
        Action changed = () => { };
        string fill = initial.Fill, stroke = initial.Stroke;
        Add(isObject ? "Fill color" : "Background color", StyleFields.Swatch(window, "Fill color", fill, color => { fill = color; changed(); }));
        Add("Stroke color", StyleFields.Swatch(window, "Stroke color", stroke, color => { stroke = color; changed(); }));
        var strokeWidth = Number(isObject ? "Inside stroke (px)" : "Outside stroke (px)", initial.StrokeWidth);
        var initialShadow = initial.Shadow ?? new LayoutShadow();
        var useShadow = new CheckBox { Content = "Drop shadow", IsChecked = initial.Shadow is not null };
        string shadowColor = initialShadow.Color;
        TextBox? shadowX = null, shadowY = null, shadowBlur = null;
        if (!isObject)
        {
            fields.Children.Add(useShadow);
            Add("Shadow color", StyleFields.Swatch(window, "Shadow color", shadowColor, color => { shadowColor = color; changed(); }));
            shadowX = Number("Shadow horizontal offset (px)", initialShadow.X);
            shadowY = Number("Shadow vertical offset (px)", initialShadow.Y);
            shadowBlur = Number("Shadow blur (px)", initialShadow.Blur);
        }
        var rotation = isObject ? Number("Rotation (degrees)", initial.Rotation ?? 0) : null;
        var opacity = StyleFields.Range(initial.Opacity * 100, 0, 100);
        Add("Opacity (%)", opacity.Row);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
        fields.Children.Add(message);
        var live = new CheckBox { Content = "Live preview", IsChecked = true, Margin = new Thickness(0, 6, 0, 0) };
        fields.Children.Add(live);
        var session = active!;
        var original = session.Engine.Current!;
        var priorPreview = preview;
        LayoutSettings? result = null;

        LayoutSettings ReadSettings()
        {
            double Parse(TextBox box) => double.Parse(box.Text, CultureInfo.CurrentCulture);
            var shape = (LayoutShape)shapes.SelectedItem;
            var unit = (LayoutUnit)units.SelectedItem;
            bool line = shape == LayoutShape.Line;
            double length = line ? LayoutSettings.ConvertLength(initial.Width, initial.Unit, unit) : Parse(width);
            double breadth = shape == LayoutShape.Circle ? length : line
                ? LayoutSettings.ConvertLength(initial.Height, initial.Unit, unit) : Parse(height);
            var settings = new LayoutSettings(length, breadth, unit,
                fill, stroke, Parse(strokeWidth), opacity.Slider.Value / 100, label.Text,
                shape, sidesBox.IsEnabled ? int.Parse(sidesBox.Text, CultureInfo.CurrentCulture) : initial.Sides,
                shadowX is not null && useShadow.IsChecked == true ? new(shadowColor, Parse(shadowX), Parse(shadowY!), Parse(shadowBlur!)) : null,
                rotation is null ? null : Parse(rotation), line && lineFont is not null ? Parse(lineFont) : initial.LineMaxFontSize,
                (LineLabelPlacement)linePlacement.SelectedItem, (LineLabelDirection)lineDirection.SelectedItem,
                Parse(cornerRadius), isObject && useBuffer.IsChecked == true, bufferRadius is null ? 0 : Parse(bufferRadius), (LayoutLabelOrientation)labelOrientation.SelectedItem);
            settings.Validate();
            return settings;
        }

        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(85) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!ReferenceEquals(active, session) || !ReferenceEquals(session.Engine.Current, original)) return;
            try
            {
                preview = live.IsChecked == true ? session.Engine.Preview(original, edit(ReadSettings())) : priorPreview;
                message.Text = "";
                UpdateCanvas();
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or OverflowException)
            { message.Text = error.Message; }
        };
        changed = () => { timer.Stop(); timer.Start(); };
        fields.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => changed()));
        fields.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => changed()));
        opacity.Slider.ValueChanged += (_, _) => changed();
        live.Click += (_, _) => changed();
        useShadow.Click += (_, _) => changed();
        useBuffer.Click += (_, _) => changed();
        window.Loaded += (_, _) => changed();

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var apply = Button("Apply", () =>
        {
            try
            {
                var settings = ReadSettings();
                _ = session.Engine.Preview(original, edit(settings));
                result = settings;
                window.DialogResult = true;
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or OverflowException)
            { message.Text = error.Message; }
        });
        apply.IsDefault = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(4) });
        fields.Children.Add(buttons);
        try { return window.ShowDialog() == true ? result : null; }
        finally
        {
            timer.Stop();
            preview = priorPreview;
            if (result is null) UpdateCanvas();
        }
    }
}
