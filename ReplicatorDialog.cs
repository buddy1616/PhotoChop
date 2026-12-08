using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private Effect? EditReplicator(Effect effect)
    {
        var layer = ActiveLayer();
        var session = active;
        if (layer is null || session is null) return null;
        var initial = effect.Replication ?? new();
        var panel = new StackPanel { Margin = new Thickness(14) };
        var dialog = new Window { Title = "Replicator", Owner = effectDialog ?? EditorOwner, Width = 358,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Content = panel };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        var horizontal = Axis("Horizontal", ["None", "Left", "Right", "Both"], initial.Horizontal, initial.Columns, initial.HorizontalSpacing);
        var vertical = Axis("Vertical", ["None", "Up", "Down", "Both"], initial.Vertical, initial.Rows, initial.VerticalSpacing);
        var live = new CheckBox { Content = "Live preview", IsChecked = true, Margin = new Thickness(0, 10, 0, 3) };
        panel.Children.Add(live);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(error);
        Effect? result = null;
        Document? draft = null;
        Effect Read()
        {
            var settings = new Replication((ReplicationDirection)horizontal.Direction.SelectedIndex,
                Int(horizontal.Count.Text), Int(horizontal.Gap.Text), (ReplicationDirection)vertical.Direction.SelectedIndex,
                Int(vertical.Count.Text), Int(vertical.Gap.Text));
            settings.Validate();
            return effect with { Replication = settings };
        }
        void UpdatePreview()
        {
            timer.Stop();
            try
            {
                if (live.IsChecked == true)
                {
                    var next = Read();
                    string action = layer.Effects.Any(item => item.Id == effect.Id) ? "effect.update" : "effect.add";
                    preview = draft = session.Engine.Preview(Command.Of(action, next, layer.Id));
                }
                else if (ReferenceEquals(preview, draft)) preview = draft = null;
                error.Text = "";
                UpdateCanvas();
            }
            catch (Exception failure) when (failure is FormatException or OverflowException or System.IO.InvalidDataException)
            { error.Text = failure.Message; }
        }
        timer.Tick += (_, _) => UpdatePreview();
        live.Click += (_, _) => UpdatePreview();
        dialog.Loaded += (_, _) => UpdatePreview();
        dialog.Closed += (_, _) =>
        {
            timer.Stop();
            if (draft is null || !ReferenceEquals(preview, draft)) return;
            preview = null;
            if (result is null) UpdateCanvas();
        };
        var buttons = new WrapPanel();
        buttons.Children.Add(Button("Apply", () => Guard(() => { result = Read(); dialog.DialogResult = true; })));
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true });
        panel.Children.Add(buttons);
        return dialog.ShowDialog() == true ? result : null;

        (ComboBox Direction, TextBox Count, TextBox Gap) Axis(string label, string[] options, ReplicationDirection direction, int count, int gap)
        {
            var choice = new ComboBox { ItemsSource = options, SelectedIndex = (int)direction };
            panel.Children.Add(new Label { Content = label + " direction", Target = choice });
            panel.Children.Add(choice);
            var row = new WrapPanel();
            panel.Children.Add(row);
            TextBox Number(string title, int value, int maximum)
            {
                var input = new TextBox { Text = value.ToString(), Width = 55 };
                NumericWheel.Enable(input, 0, maximum);
                row.Children.Add(new Label { Content = title, Target = input });
                row.Children.Add(input);
                input.TextChanged += (_, _) => { timer.Stop(); timer.Start(); };
                return input;
            }
            var copies = Number("Copies per side", count, 32);
            var spacing = Number("Gap (px)", gap, Format.MaxDimension);
            void Enable() => copies.IsEnabled = spacing.IsEnabled = choice.SelectedIndex != 0;
            Enable();
            choice.SelectionChanged += (_, _) => { Enable(); timer.Stop(); timer.Start(); };
            return (choice, copies, spacing);
        }
    }
}
