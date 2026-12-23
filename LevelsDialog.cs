using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private bool CanEditLevels() => active?.Engine.Current is { } doc && ActiveLayer() is { } layer &&
        (layer.Kind == LayerKind.Raster || ActiveRasterMask() is not null) && Editable(doc, layer.Id);

    private async void EditLevels()
    {
        if (!CanEditLevels() || active?.Engine is not { } engine || ActiveLayer() is not { } layer) return;
        var session = active!;
        var snapshot = engine.Current!;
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
            var control = StyleFields.Range(value, min, max);
            control.Slider.SmallChange = min == .01 ? .01 : 1;
            control.Slider.LargeChange = min == .01 ? .1 : 10;
            panel.Children.Add(new Label { Content = label, Target = control.Input });
            panel.Children.Add(control.Row);
            return control.Input;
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
        int version = 0;
        bool closed = false;
        Task? pending = null;
        var previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        async Task PreviewAsync()
        {
            int requested = version;
            if (live.IsChecked != true)
            {
                preview = null;
                status.Text = "";
                UpdateCanvas();
                return;
            }
            try
            {
                var levels = Read();
                levels.Validate();
                var command = Command.Of(action, levels, layer.Id);
                var result = await Task.Run(() => engine.Preview(snapshot, command));
                if (closed || requested != version || !ReferenceEquals(active, session) ||
                    !ReferenceEquals(engine.Current, snapshot)) return;
                preview = result;
                status.Text = "";
                UpdateCanvas();
            }
            catch (Exception error)
            {
                if (closed || requested != version) return;
                preview = null;
                status.Text = error.Message;
                UpdateCanvas();
            }
            finally
            {
                if (!closed && requested != version) { previewTimer.Stop(); previewTimer.Start(); }
            }
        }

        previewTimer.Tick += (_, _) =>
        {
            if (pending is { IsCompleted: false }) return;
            previewTimer.Stop();
            pending = PreviewAsync();
        };
        void QueuePreview()
        {
            version++;
            previewTimer.Stop();
            previewTimer.Start();
        }
        foreach (var input in new[] { inputBlack, gamma, inputWhite, outputBlack, outputWhite })
            input.TextChanged += (_, _) => QueuePreview();
        channels.SelectionChanged += (_, _) => QueuePreview();
        live.Click += (_, _) => QueuePreview();
        dialog.Closed += (_, _) => { closed = true; version++; previewTimer.Stop(); };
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
        if (result is null) { UpdateCanvas(); return; }
        StartWaiting();
        try
        {
            if (pending is not null) await pending;
            if (!ReferenceEquals(active, session) || !ReferenceEquals(engine.Current, snapshot)) return;
            if (!ReferenceEquals(timelinePlaying, session)) SnapTimelineToKey();
            if (interactiveTransform is not null) CancelTransform();
            await engine.ExecuteLevelsAsync(result, layer.Id, mask);
            if (ReferenceEquals(active, session)) Refresh();
        }
        catch (Exception error) { Guard(() => throw error); }
        finally { StopWaiting(); }
    }
}
