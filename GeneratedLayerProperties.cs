using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Chop.Core;
using Microsoft.Win32;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private static readonly Lazy<BitmapSource> qrLayerIcon = new(() =>
        EditorCanvas.Bitmap(SkiaRenderer.QrIcon()));

    private void CreateQrLayer()
    {
        if (active?.Engine.Current is not { } document) return;
        const int size = 256;
        double scale = Math.Min(1, Math.Min(document.Width, document.Height) / (double)size);
        string id = Format.Id();
        var position = NewLayerPosition();
        if (Run("layer.create", new LayerArgs(id, NextLayerName("QR Code"), LayerKind.QrCode,
            Transform: new((document.Width - size * scale) / 2, (document.Height - size * scale) / 2, scale, scale),
            Width: size, Height: size, Parent: position.Parent, Before: position.Before), selectId: id))
            Rename();
    }

    private void AddQrProperties(Window dialog, Layer layer, StackPanel panel)
    {
        var settings = layer.QrCode ?? new();
        var content = new TextBox { Text = settings.Content, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 58, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(new Label { Content = "QR content", Target = content });
        panel.Children.Add(content);
        var center = new CheckBox { Content = "Leave center blank with background", IsChecked = settings.BlankCenter, Margin = new Thickness(0, 5, 0, 0) };
        var centerRow = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
        centerRow.Children.Add(center);
        panel.Children.Add(centerRow);
        var shape = new ComboBox { ItemsSource = Enum.GetValues<QrModuleShape>(), SelectedItem = settings.ModuleShape };
        panel.Children.Add(new Label { Content = "Module shape", Target = shape });
        panel.Children.Add(shape);
        var dimensions = new WrapPanel();
        TextBox Number(WrapPanel row, string label, double value, double min, double max)
        {
            var box = new TextBox { Width = 54, Text = value.ToString(CultureInfo.CurrentCulture) };
            NumericWheel.Enable(box, min, max);
            row.Children.Add(new Label { Content = label, Target = box });
            row.Children.Add(box);
            return box;
        }
        var radius = Number(dimensions, "Corner radius", settings.CornerRadius, 0, 128);
        var padding = Number(dimensions, "Padding (modules)", settings.Padding, 4, 24);
        var centerSize = Number(centerRow, "Width (%)", settings.CenterPercent, 10, 40);
        centerSize.IsEnabled = center.IsChecked == true;
        center.Click += (_, _) => centerSize.IsEnabled = center.IsChecked == true;
        panel.Children.Add(dimensions);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var session = active;
        string background = settings.Background, ink = settings.Ink;
        byte[]? centerImage = settings.CenterImage;
        var imageRow = new WrapPanel();
        var imageScale = Number(imageRow, "Image scale (%)", settings.CenterImageScale, 1, 100);
        panel.Children.Add(imageRow);
        var autosave = new PropertyAutoSave(dialog, status, () =>
        {
            if (!ReferenceEquals(active, session)) return;
            var change = new QrCodeSettings(content.Text, center.IsChecked == true, (QrModuleShape)shape.SelectedItem,
                double.Parse(radius.Text, CultureInfo.CurrentCulture), int.Parse(padding.Text, CultureInfo.CurrentCulture), background, ink,
                int.Parse(centerSize.Text, CultureInfo.CurrentCulture), centerImage,
                double.Parse(imageScale.Text, CultureInfo.CurrentCulture));
            change.Validate();
            if (session?.Engine.Current?.AllLayers().FirstOrDefault(item => item.Id == layer.Id)?.QrCode != change)
                Run("qr.settings", change, layer.Id);
        });
        imageRow.Children.Add(Button("Load image…", () =>
        {
            var picker = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.webp;*.ico;*.heic;*.heif;*.avif;*.bmp;*.tif;*.tiff;*.gif" };
            if (picker.ShowDialog(dialog) != true) return;
            Guard(() =>
            {
                centerImage = renderer.EncodePng(renderer.DecodeImage(File.ReadAllBytes(picker.FileName)));
                center.IsChecked = true;
                centerSize.IsEnabled = true;
                autosave.Queue();
            });
        }));
        imageRow.Children.Add(Button("Remove image", () => { centerImage = null; autosave.Queue(); }));
        var colors = new WrapPanel();
        colors.Children.Add(new Label { Content = "Background" });
        colors.Children.Add(StyleFields.Swatch(dialog, "QR background", background, value => { background = value; autosave.Queue(); }));
        colors.Children.Add(new Label { Content = "Code color" });
        colors.Children.Add(StyleFields.Swatch(dialog, "QR code color", ink, value => { ink = value; autosave.Queue(); }));
        panel.Children.Add(colors);
        panel.Children.Add(status);
        autosave.Watch(content, center, shape, radius, padding, centerSize, imageScale);
    }

    private void AddAudioProperties(Window dialog, Layer layer, StackPanel panel)
    {
        if (layer.AudioData is not { } audio) return;
        var settings = layer.Visualizer ?? new();
        var style = new ComboBox { ItemsSource = Enum.GetValues<AudioVisualizerStyle>(), SelectedItem = settings.Style };
        var time = StyleFields.Range(layer.AudioTime, 0, Math.Max(1, layer.AudioTime));
        time.Slider.IsEnabled = time.Input.IsEnabled = false;
        var status = new TextBlock { Text = "Analyzing audio…", TextWrapping = TextWrapping.Wrap };
        var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(new Label { Content = "Visualizer style", Target = style });
        panel.Children.Add(style);
        panel.Children.Add(new Label { Content = "Audio time (seconds)", Target = time.Input });
        var timeHost = new ContentControl { Content = time.Row, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        panel.Children.Add(timeHost);
        panel.Children.Add(status);
        var metrics = new WrapPanel();
        var bands = new TextBox { Width = 44, Text = settings.Bands.ToString(CultureInfo.CurrentCulture) };
        var values = new TextBox { Width = 44, Text = settings.ValueSteps.ToString(CultureInfo.CurrentCulture) };
        NumericWheel.Enable(bands, 4, 128);
        NumericWheel.Enable(values, 1, 128);
        metrics.Children.Add(new Label { Content = "Frequency bands", Target = bands });
        metrics.Children.Add(bands);
        metrics.Children.Add(new Label { Content = "Value steps", Target = values });
        metrics.Children.Add(values);
        panel.Children.Add(metrics);
        TextBox AudioNumber(WrapPanel row, string label, int value, int min, int max)
        {
            var field = new TextBox { Width = 58, Text = value.ToString(CultureInfo.CurrentCulture) };
            NumericWheel.Enable(field, min, max);
            row.Children.Add(new Label { Content = label, Target = field });
            row.Children.Add(field);
            return field;
        }
        var frequency = new WrapPanel();
        var highPass = AudioNumber(frequency, "High-pass (Hz)", settings.HighPassHz, 0, 11999);
        var lowPass = AudioNumber(frequency, "Low-pass (Hz)", settings.LowPassHz, 1, 12000);
        panel.Children.Add(frequency);
        var sides = new WrapPanel();
        var upper = new CheckBox { Content = "Upper", IsChecked = settings.Upper, Margin = new Thickness(0, 4, 8, 4) };
        var lower = new CheckBox { Content = "Lower", IsChecked = settings.Lower, Margin = new Thickness(0, 4, 8, 4) };
        sides.Children.Add(upper);
        sides.Children.Add(lower);

        panel.Children.Add(sides);
        var line = new ComboBox { ItemsSource = Enum.GetValues<AudioLineStyle>(), SelectedItem = settings.LineStyle };
        var linePanel = new StackPanel();
        linePanel.Children.Add(new Label { Content = "Line interpolation", Target = line });
        linePanel.Children.Add(line);
        panel.Children.Add(linePanel);
        var thickness = AudioNumber(frequency, "Thickness (px, 0 = auto)", (int)Math.Round(settings.Thickness), 0, 64);
        var ring = new WrapPanel();
        var radius = AudioNumber(ring, "Radius (px)", (int)Math.Round(settings.Radius), 1, 2048);
        var excursion = AudioNumber(ring, "Excursion (px)", (int)Math.Round(settings.Excursion), 1, 1024);
        panel.Children.Add(ring);
        var vignette = new StackPanel();
        var direction = new ComboBox { ItemsSource = Enum.GetValues<VignetteDirection>(), SelectedItem = settings.Direction };
        var coverage = StyleFields.Range(settings.Coverage * 100, 0, 100);
        vignette.Children.Add(new Label { Content = "Vignette direction", Target = direction });
        vignette.Children.Add(direction);
        vignette.Children.Add(new Label { Content = "Edge coverage (%)", Target = coverage.Input });
        vignette.Children.Add(coverage.Row);
        panel.Children.Add(vignette);
        void Options()
        {
            var selected = (AudioVisualizerStyle)style.SelectedItem;
            linePanel.Visibility = selected is AudioVisualizerStyle.Line or AudioVisualizerStyle.Waveform or
                AudioVisualizerStyle.CircularLine or AudioVisualizerStyle.CircularWaveform ? Visibility.Visible : Visibility.Collapsed;
            ring.Visibility = selected is AudioVisualizerStyle.CircularSpectrum or AudioVisualizerStyle.CircularLine or
                AudioVisualizerStyle.CircularWaveform ? Visibility.Visible : Visibility.Collapsed;
            vignette.Visibility = selected == AudioVisualizerStyle.RadialVignette ? Visibility.Visible : Visibility.Collapsed;
            sides.Visibility = selected == AudioVisualizerStyle.RadialVignette ? Visibility.Collapsed : Visibility.Visible;
        }
        style.SelectionChanged += (_, _) => Options();
        Options();
        var colors = settings.FrequencyColors ?? DefaultRamp("#FF37DBEF", "#FFFF5C91");
        var session = active;
        AudioSpectrum? analysis = null;
        bool ready = false, closed = false, timeChanged = false;
        AddAudioClipProperties(dialog, layer, panel, () => analysis, () => time.Slider.Value);
        var autosave = new PropertyAutoSave(dialog, validation, () =>
        {
            if (!ReferenceEquals(active, session)) return;
            var visualizer = new AudioVisualizer((AudioVisualizerStyle)style.SelectedItem,
                int.Parse(bands.Text, CultureInfo.CurrentCulture), int.Parse(values.Text, CultureInfo.CurrentCulture),
                upper.IsChecked == true, lower.IsChecked == true, colors,
                Int(highPass.Text), Int(lowPass.Text), (AudioLineStyle)line.SelectedItem,
                (VignetteDirection)direction.SelectedItem, coverage.Slider.Value / 100,
                Int(thickness.Text), Int(radius.Text), Int(excursion.Text));
            visualizer.Validate();
            if (Run("audio.visualizer", new AudioVisualizerEdit(visualizer,
                ready && timeChanged ? time.Slider.Value : null), layer.Id))
                timeChanged = false;
        });
        panel.Children.Add(Button("Visualizer Colors…", () =>
        {
            if (EditGradientStops(dialog, colors) is not { } next) return;
            colors = next;
            autosave.Queue();
        }));
        panel.Children.Add(validation);
        autosave.Watch(style, bands, values, upper, lower, highPass, lowPass, line, direction, coverage.Slider, thickness, radius, excursion);
        dialog.Closed += (_, _) => closed = true;
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                var spectrum = await Task.Run(() => AudioSpectrum.Read(audio));
                if (closed) return;
                analysis = spectrum;
                time = StyleFields.Range(Math.Min(layer.AudioTime, spectrum.Duration), 0, spectrum.Duration);
                timeHost.Content = time.Row;
                time.Slider.ValueChanged += (_, _) => { timeChanged = true; autosave.Queue(); };
                status.Text = $"Track length {TimeSpan.FromSeconds(spectrum.Duration):g}";
                ready = true;
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                if (!closed) status.Text = error.Message;
            }
        };
    }
}
