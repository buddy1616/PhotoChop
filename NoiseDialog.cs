using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private Effect? EditNoiseEffect(Effect effect, bool mask)
    {
        if (active?.Engine is not { } engine || ActiveLayer() is not { } layer) return null;
        var dialog = new Window { Owner = effectDialog ?? EditorOwner, Title = "Noise", Width = 380,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var controls = new StackPanel { Margin = new Thickness(12) };
        dialog.Content = controls;
        var type = new ComboBox { ItemsSource = new[] { "Monochromatic", "Color", "Film Grain" }, SelectedIndex = (int)effect.NoiseType };
        controls.Children.Add(new Label { Content = "Type", Target = type });
        controls.Children.Add(type);
        var amount = StyleFields.Range(effect.A * 100, 0, 100);
        controls.Children.Add(new Label { Content = "Amount (%)", Target = amount.Input });
        controls.Children.Add(amount.Row);
        var size = new TextBox { Text = Math.Max(1, effect.Size).ToString("0", CultureInfo.CurrentCulture) };
        NumericWheel.Enable(size, 1, 512);
        controls.Children.Add(new Label { Content = "Noise size (px)", Target = size });
        controls.Children.Add(size);
        var seed = new TextBox { Text = effect.B.ToString("0", CultureInfo.CurrentCulture) };
        NumericWheel.Enable(seed, 0, int.MaxValue);
        controls.Children.Add(new Label { Content = "Seed", Target = seed });
        controls.Children.Add(seed);
        var live = new CheckBox { Content = "Live preview", IsChecked = true, Margin = new Thickness(0, 7, 0, 7) };
        controls.Children.Add(live);
        Effect? result = null;
        Effect Read() => effect with { NoiseType = (NoiseType)type.SelectedIndex, A = amount.Slider.Value / 100,
            B = int.Parse(seed.Text, CultureInfo.CurrentCulture), Size = int.Parse(size.Text, CultureInfo.CurrentCulture) };
        Command PreviewCommand(Effect change) => Command.Of(mask ? "mask.filter" : layer.Effects.Any(existing => existing.Id == effect.Id)
            ? "effect.update" : "effect.add", change, layer.Id);
        void Preview()
        {
            try { preview = live.IsChecked == true ? engine.Preview(PreviewCommand(Read())) : null; }
            catch (Exception error) when (error is FormatException or OverflowException or System.IO.InvalidDataException) { return; }
            UpdateCanvas();
        }
        type.SelectionChanged += (_, _) => Preview();
        amount.Slider.ValueChanged += (_, _) => Preview();
        size.TextChanged += (_, _) => Preview();
        seed.TextChanged += (_, _) => Preview();
        live.Click += (_, _) => Preview();
        dialog.Loaded += (_, _) => Preview();
        dialog.Closed += (_, _) =>
        {
            bool restore = result is null && preview is not null;
            preview = null;
            if (restore) UpdateCanvas();
        };
        var buttons = new WrapPanel();
        var apply = Button("Apply", () => Guard(() =>
        {
            var change = Read();
            _ = engine.Preview(PreviewCommand(change));
            result = change;
            dialog.DialogResult = true;
        }));
        apply.IsDefault = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) });
        controls.Children.Add(buttons);
        return dialog.ShowDialog() == true ? result : null;
    }
}
