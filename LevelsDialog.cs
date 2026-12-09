using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private bool CanEditLevels() => active?.Engine.Current is { } doc && ActiveLayer() is { } layer &&
        (layer.Kind == LayerKind.Raster || ActiveRasterMask() is not null) && Editable(doc, layer.Id);

    private void EditLevels()
    {
        if (!CanEditLevels() || active?.Engine is not { } engine || ActiveLayer() is not { } layer) return;
        bool mask = ActiveRasterMask() is not null;
        string action = mask ? "mask.levels" : "layer.levels";
        var dialog = new Window
        {
            Owner = EditorOwner, Title = mask ? "Mask Levels" : "Levels", Width = 370,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        dialog.Content = panel;
        var channels = new ComboBox { ItemsSource = Enum.GetValues<LevelsChannel>(), SelectedItem = LevelsChannel.Rgb };
        if (!mask && engine.Current?.Color.Mode == ChannelColorMode.Rgb)
        {
            panel.Children.Add(new Label { Content = "Channel", Target = channels });
            panel.Children.Add(channels);
        }
        TextBox Field(string label, double value, double min, double max)
        {
            var input = new TextBox { Text = value.ToString(CultureInfo.CurrentCulture) };
            NumericWheel.Enable(input, min, max);
            panel.Children.Add(new Label { Content = label, Target = input });
            panel.Children.Add(input);
            return input;
        }
        var inputBlack = Field("Input black", 0, 0, 255);
        var gamma = Field("Midtone gamma", 1, .01, 10);
        var inputWhite = Field("Input white", 255, 0, 255);
        var outputBlack = Field("Output black", 0, 0, 255);
        var outputWhite = Field("Output white", 255, 0, 255);
        var live = new CheckBox { Content = "Live preview", IsChecked = true, Margin = new Thickness(0, 8, 0, 4) };
        panel.Children.Add(live);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(status);

        LevelsArgs Read() => new(Number(inputBlack.Text), Number(gamma.Text), Number(inputWhite.Text),
            Number(outputBlack.Text), Number(outputWhite.Text), (LevelsChannel)channels.SelectedItem);
        void Preview()
        {
            try
            {
                var levels = Read();
                levels.Validate();
                preview = live.IsChecked == true ? engine.Preview(Command.Of(action, levels, layer.Id)) : null;
                status.Text = "";
            }
            catch (Exception error) when (error is InvalidDataException or FormatException or OverflowException)
            {
                preview = null;
                status.Text = error.Message;
            }
            UpdateCanvas();
        }

        foreach (var input in new[] { inputBlack, gamma, inputWhite, outputBlack, outputWhite })
            input.TextChanged += (_, _) => Preview();
        channels.SelectionChanged += (_, _) => Preview();
        live.Click += (_, _) => Preview();
        LevelsArgs? result = null;
        var buttons = new WrapPanel();
        var apply = Button("Apply", () =>
        {
            if (!Guard(() => { var values = Read(); values.Validate(); result = values; })) return;
            dialog.DialogResult = true;
        });
        apply.IsDefault = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) });
        panel.Children.Add(buttons);
        _ = dialog.ShowDialog();
        preview = null;
        if (result is null || !Run(action, result, layer.Id)) UpdateCanvas();
    }
}
