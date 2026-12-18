using System.Windows;
using System.Windows.Controls;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private async void OpenClouds()
    {
        if (active is not { } session || session.Engine.Current is not { } document ||
            ActiveLayer() is not { Kind: LayerKind.Raster } layer || ActiveRasterMask() is not null ||
            !Editable(document, layer.Id)) return;

        var panel = new StackPanel { Margin = new Thickness(14) };
        var dialog = new Window { Title = "Render Clouds", Owner = EditorOwner, Width = 390,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        var algorithm = new ComboBox { ItemsSource = Enum.GetValues<CloudAlgorithm>(), SelectedItem = CloudAlgorithm.Gradient };
        panel.Children.Add(new Label { Content = "Algorithm", Target = algorithm });
        panel.Children.Add(algorithm);
        var scale = StyleFields.Range(128, 4, 4096);
        panel.Children.Add(new Label { Content = "Scale (px)", Target = scale.Input });
        panel.Children.Add(scale.Row);
        var detail = new TextBox { Text = "4" };
        NumericWheel.Enable(detail, 1, 8);
        panel.Children.Add(new Label { Content = "Detail levels", Target = detail });
        panel.Children.Add(detail);
        var seed = new TextBox { Text = Random.Shared.Next().ToString() };
        NumericWheel.Enable(seed, 0, int.MaxValue);
        panel.Children.Add(new Label { Content = "Seed", Target = seed });
        panel.Children.Add(seed);
        var difference = new CheckBox { Content = "Difference Clouds", Margin = new Thickness(0, 8, 0, 8) };
        panel.Children.Add(difference);

        CloudsArgs? settings = null;
        var buttons = new WrapPanel();
        var apply = Button("Render", () =>
        {
            if (Guard(() =>
            {
                var options = new CloudsArgs(foreground, background, (CloudAlgorithm)algorithm.SelectedItem,
                    Int(seed.Text), scale.Slider.Value, Int(detail.Text), difference.IsChecked == true);
                options.Validate();
                settings = options;
            })) dialog.DialogResult = true;
        });
        apply.IsDefault = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) });
        panel.Children.Add(buttons);
        if (dialog.ShowDialog() != true || settings is null || !ReferenceEquals(session, active)) return;
        StopTimeline();
        SnapTimelineToKey();
        StartWaiting();
        try
        {
            await session.Engine.ExecuteCloudsAsync(settings, layer.Id);
            if (ReferenceEquals(session, active)) Refresh();
        }
        catch (Exception error) { Guard(() => throw error); }
        finally { StopWaiting(); }
    }
}
