using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private Button LayerDataButton(Window owner, string id) => Button("Data Objects…", () =>
    {
        if (active?.Engine.Current?.AllLayers().FirstOrDefault(layer => layer.Id == id) is { } layer)
            EditLayerData(owner, layer);
    });

    private void EditLayerData(Window owner, Layer layer)
    {
        var dialog = DataWindow(owner, "Data Objects", 480, 390);
        var shell = new DockPanel { Margin = new Thickness(12) };
        var actions = new WrapPanel();
        DockPanel.SetDock(actions, System.Windows.Controls.Dock.Bottom);
        shell.Children.Add(actions);
        var items = (layer.DataObjects ?? []).ToList();
        var list = new ListBox { DisplayMemberPath = nameof(LayerDataObject.Name) };
        shell.Children.Add(list);
        void Refresh(int index)
        {
            list.ItemsSource = items.ToArray();
            list.SelectedIndex = index;
        }

        void Edit(bool create)
        {
            int index = list.SelectedIndex;
            if (!create && index < 0) return;
            var previous = create ? new LayerDataObject("Ticket Number") : items[index];
            if (EditDataObject(dialog, previous, candidate =>
            {
                var next = items.ToList();
                if (create) next.Add(candidate);
                else next[index] = candidate;
                LayerDataObject.Check(next.ToArray());
            }) is not { } changed) return;
            if (create) { index = items.Count; items.Add(changed); }
            else items[index] = changed;
            Refresh(index);
        }

        var edit = Button("Edit…", () => Edit(false));
        var remove = Button("Remove", () =>
        {
            int index = list.SelectedIndex;
            if (index < 0) return;
            items.RemoveAt(index);
            Refresh(Math.Min(index, items.Count - 1));
        });
        var copy = Button("Copy Code", () =>
        {
            if (list.SelectedItem is LayerDataObject selected) Guard(() => Clipboard.SetText(selected.Code));
        });
        list.SelectionChanged += (_, _) => edit.IsEnabled = remove.IsEnabled = copy.IsEnabled = list.SelectedIndex >= 0;
        list.MouseDoubleClick += (_, _) => Edit(false);
        actions.Children.Add(Button("Add…", () => Edit(true)));
        actions.Children.Add(edit);
        actions.Children.Add(remove);
        actions.Children.Add(copy);
        actions.Children.Add(Button("Browse Properties…", () => BrowseLayerData(dialog, layer with { DataObjects = items.ToArray() })));
        actions.Children.Add(Button("Apply", () =>
        {
            if (items.SequenceEqual(layer.DataObjects ?? []) || Run("layer.dataObjects", items.ToArray(), layer.Id))
                dialog.DialogResult = true;
        }));
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) });
        Refresh(items.Count == 0 ? -1 : 0);
        edit.IsEnabled = remove.IsEnabled = copy.IsEnabled = list.SelectedIndex >= 0;
        dialog.Content = shell;
        dialog.ShowDialog();
    }

    private LayerDataObject? EditDataObject(Window owner, LayerDataObject existing, Action<LayerDataObject> validate)
    {
        var dialog = DataWindow(owner, "Data Object", 370, 460);
        var fields = new StackPanel { Margin = new Thickness(12) };
        void Field(string label, Control control)
        {
            fields.Children.Add(new Label { Content = label, Target = control });
            fields.Children.Add(control);
        }

        var name = new TextBox { Text = existing.Name, MaxLength = 80 };
        var start = new TextBox { Text = existing.Start.ToString(CultureInfo.InvariantCulture) };
        var step = new TextBox { Text = existing.Step.ToString(CultureInfo.InvariantCulture) };
        var character = new TextBox { Text = existing.Character.ToString(), MaxLength = 1 };
        var digits = new TextBox { Text = existing.Digits.ToString(CultureInfo.InvariantCulture), MaxLength = 2 };
        var padding = new ComboBox { ItemsSource = Enum.GetValues<DataPadding>(), SelectedItem = existing.Padding };
        padding.SelectionChanged += (_, _) => character.IsEnabled = digits.IsEnabled = padding.SelectedItem is not DataPadding.None;
        character.IsEnabled = digits.IsEnabled = existing.Padding != DataPadding.None;
        Field("Name", name);
        Field("Type", new ComboBox { ItemsSource = new[] { "Incremental Integer" }, SelectedIndex = 0 });
        Field("Start Number", start);
        Field("Step", step);
        Field("Padding", padding);
        Field("Character", character);
        Field("Digits", digits);
        Field("Increment on", new ComboBox { ItemsSource = new[] { "Replicator Index" }, SelectedIndex = 0 });
        LayerDataObject? answer = null;
        var save = Button("OK", () =>
        {
            try
            {
                if (!long.TryParse(start.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long initial) ||
                    !long.TryParse(step.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long increment) ||
                    !int.TryParse(digits.Text, out int width) ||
                    (padding.SelectedItem is not DataPadding.None && character.Text.Length != 1))
                    throw new InvalidDataException("Enter whole numbers and one padding character.");
                var candidate = new LayerDataObject(name.Text.Trim(), initial, increment,
                    (DataPadding)padding.SelectedItem, character.Text.FirstOrDefault('0'), width);
                validate(candidate);
                answer = candidate;
                dialog.DialogResult = true;
            }
            catch (InvalidDataException error) { MessageBox.Show(dialog, error.Message, "Data Object"); }
        });
        save.IsDefault = true;
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        actions.Children.Add(save);
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) });
        fields.Children.Add(actions);
        dialog.Content = new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dialog.ShowDialog();
        return answer;
    }

    private void BrowseLayerData(Window owner, Layer layer)
    {
        var layers = active?.Engine.Current?.AllLayers().ToArray() ?? [];
        var scopes = new List<Layer> { layer };
        for (Layer? current = layer; current is not null;)
        {
            string id = current.Id;
            current = layers.FirstOrDefault(candidate => candidate.Children.Any(child => child.Id == id));
            if (current is not null) scopes.Add(current);
        }
        var replicator = scopes.Where(scope => scope.TransformsEnabled).SelectMany(scope => scope.Effects)
            .FirstOrDefault(effect => effect.Enabled && effect.Kind == EffectKind.Replicator &&
                effect.Replication?.Type != ReplicationType.ParticleEmitter);
        ReplicationType? replicationType = replicator is null ? null : replicator.Replication?.Type ?? ReplicationType.Grid;
        var properties = LayerData.Properties(layer, replicationType).Concat(scopes.Skip(1).SelectMany(scope =>
            (scope.DataObjects ?? []).Select(item => $"DataObjects.{item.Key}.Value"))).Distinct();
        var dialog = DataWindow(owner, "Layer Properties for Text", 540, 400);
        var rows = new StackPanel { Margin = new Thickness(10) };
        foreach (string property in properties)
        {
            string code = $"<<Layer.{property}>>";
            var row = new DockPanel();
            var copy = Button("Copy", () => Guard(() => Clipboard.SetText(code)));
            DockPanel.SetDock(copy, System.Windows.Controls.Dock.Right);
            row.Children.Add(copy);
            row.Children.Add(new TextBlock { Text = code, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) });
            rows.Children.Add(row);
        }
        dialog.Content = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dialog.ShowDialog();
    }

    private static Window DataWindow(Window owner, string title, double width, double height) => new()
    {
        Owner = owner, Title = title, Width = width, Height = height, ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner
    };
}
