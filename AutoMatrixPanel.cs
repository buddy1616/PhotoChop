using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private const string AutoMatrixPaneName = "AutoMatrix";
    private readonly ListBox matrixEntries = new();
    private Button? addMatrixLink;
    private sealed record MatrixRow(AutoMatrixLink Link, string Label)
    {
        public override string ToString() => Label;
    }

    private FrameworkElement BuildAutoMatrixPane()
    {
        var dock = new DockPanel { Margin = new Thickness(6) };
        var actions = new WrapPanel();
        addMatrixLink = Button("Add Property Control", () => EditMatrixLink(null));
        actions.Children.Add(addMatrixLink);
        actions.Children.Add(Button("Edit", () =>
        {
            if (matrixEntries.SelectedItem is MatrixRow row) EditMatrixLink(row.Link);
        }));
        actions.Children.Add(Button("Remove", () =>
        {
            if (matrixEntries.SelectedItem is MatrixRow row && active?.Engine.Current is { } doc)
                Run("automatrix.set", doc.AutoMatrixLinks.Where(link => link.Id != row.Link.Id).ToArray());
        }));
        DockPanel.SetDock(actions, System.Windows.Controls.Dock.Top);
        dock.Children.Add(actions);
        dock.Children.Add(matrixEntries);
        matrixEntries.MouseDoubleClick += (_, _) =>
        {
            if (matrixEntries.SelectedItem is MatrixRow row) EditMatrixLink(row.Link);
        };
        return dock;
    }

    private void RefreshAutoMatrix()
    {
        string? selected = (matrixEntries.SelectedItem as MatrixRow)?.Link.Id;
        var doc = active?.Engine.Current;
        if (addMatrixLink is not null) addMatrixLink.IsEnabled = doc?.Layers.Length > 0;
        var layers = doc?.AllLayers().ToDictionary(layer => layer.Id) ?? [];
        string Name(AutoProperty property, bool source) => layers.TryGetValue(property.LayerId, out var layer)
            ? layer.Name + " · " + (AutoMatrix.Options(layer, source).FirstOrDefault(option => option.Property == property)?.Label ?? property.Path)
            : "Missing layer · " + property.Path;
        var rows = (doc?.AutoMatrixLinks ?? []).Select(link =>
            new MatrixRow(link, $"{(link.Enabled ? "" : "(Disabled) ")}{Name(link.Source, true)} → {Name(link.Target, false)}")).ToArray();
        if (matrixEntries.ItemsSource is MatrixRow[] old && old.SequenceEqual(rows)) return;
        matrixEntries.ItemsSource = rows;
        matrixEntries.SelectedItem = rows.FirstOrDefault(row => row.Link.Id == selected);
    }

    private void EditMatrixLink(AutoMatrixLink? original)
    {
        if (active?.Engine.Current is not { } doc || doc.Layers.Length == 0) return;
        var layers = doc.AllLayers().ToArray();
        var panel = new StackPanel { Margin = new Thickness(12) };
        var dialog = new Window { Owner = EditorOwner, Title = "AutoMatrix Property Control", Width = 440,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Content = panel };
        ComboBox Endpoint(string heading, AutoProperty? saved, bool source)
        {
            var layer = new ComboBox { ItemsSource = layers, DisplayMemberPath = nameof(Layer.Name),
                SelectedItem = layers.FirstOrDefault(item => item.Id == saved?.LayerId) ?? layers[0] };
            var choices = new ComboBox { DisplayMemberPath = nameof(AutoPropertyOption.Label) };
            panel.Children.Add(new Label { Content = heading + " object", Target = layer });
            panel.Children.Add(layer);
            panel.Children.Add(new Label { Content = heading + " property", Target = choices });
            panel.Children.Add(choices);
            void Populate(AutoProperty? preferred)
            {
                if (layer.SelectedItem is not Layer item) return;
                var options = AutoMatrix.Options(item, source).ToArray();
                if (!source && preferred is { EffectId: null, Path: "Transform.ScaleX" or "Transform.ScaleY" } &&
                    AutoMatrix.Options(item, true).FirstOrDefault(option => option.Property == preferred) is { } legacy)
                    options = [legacy, .. options];
                choices.ItemsSource = options;
                choices.SelectedItem = preferred is null ? options.FirstOrDefault()
                    : options.FirstOrDefault(option => option.Property == preferred);
            }
            layer.SelectionChanged += (_, _) => Populate(null);
            Populate(saved);
            return choices;
        }
        var target = Endpoint("Target", original?.Target, false);
        var source = Endpoint("Source", original?.Source, true);
        TextBox Number(WrapPanel row, string label, double value)
        {
            var field = new TextBox { Width = 68, Text = value.ToString(CultureInfo.CurrentCulture) };
            NumericWheel.Enable(field);
            row.Children.Add(new Label { Content = label, Target = field });
            row.Children.Add(field);
            return field;
        }
        var input = new WrapPanel();
        var output = new WrapPanel();
        panel.Children.Add(input);
        panel.Children.Add(output);
        var inputMin = Number(input, "Source min", original?.SourceMin ?? 0);
        var inputMax = Number(input, "Source max", original?.SourceMax ?? 1);
        var outputMin = Number(output, "Target min", original?.TargetMin ?? 0);
        var outputMax = Number(output, "Target max", original?.TargetMax ?? 1);
        var factorRow = new WrapPanel();
        panel.Children.Add(factorRow);
        var factor = Number(factorRow, "Factor", original?.Factor ?? 1);
        factor.ToolTip = "Multiplier on the mapped change from Target min. 1 is full strength, 0 holds Target min.";
        var enabled = new CheckBox { Content = "Enabled", IsChecked = original?.Enabled ?? true, Margin = new Thickness(0, 8, 0, 4) };
        panel.Children.Add(enabled);
        if (original is null)
        {
            void Defaults()
            {
                if (target.SelectedItem is not AutoPropertyOption option) return;
                bool opacity = option.Property.Path is "Opacity" or "FillOpacity" || option.Property.Path.StartsWith("Color.", StringComparison.Ordinal);
                outputMin.Text = (opacity ? 0 : option.Value).ToString(CultureInfo.CurrentCulture);
                outputMax.Text = (opacity ? 1 : option.Value + Math.Max(1, Math.Abs(option.Value) * .25)).ToString(CultureInfo.CurrentCulture);
            }
            target.SelectionChanged += (_, _) => Defaults();
            Defaults();
        }
        var buttons = new WrapPanel();
        var apply = Button("Apply", () => Guard(() =>
        {
            if (source.SelectedItem is not AutoPropertyOption from || target.SelectedItem is not AutoPropertyOption to) return;
            var link = new AutoMatrixLink(original?.Id ?? Format.Id(), to.Property, from.Property,
                double.Parse(inputMin.Text, CultureInfo.CurrentCulture), double.Parse(inputMax.Text, CultureInfo.CurrentCulture),
                double.Parse(outputMin.Text, CultureInfo.CurrentCulture), double.Parse(outputMax.Text, CultureInfo.CurrentCulture),
                enabled.IsChecked == true, double.Parse(factor.Text, CultureInfo.CurrentCulture));
            var links = original is null ? [.. doc.AutoMatrixLinks, link] : doc.AutoMatrixLinks
                .Select(item => item.Id == original.Id ? link : item).ToArray();
            if (Run("automatrix.set", links)) dialog.DialogResult = true;
        }));
        apply.IsDefault = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true });
        panel.Children.Add(buttons);
        dialog.ShowDialog();
    }
}
