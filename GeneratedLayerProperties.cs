using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Chop.Core;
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
        if (Run("layer.create", new LayerArgs(id, NextLayerName("QR Code"), LayerKind.QrCode,
            Transform: new((document.Width - size * scale) / 2, (document.Height - size * scale) / 2, scale, scale),
            Width: size, Height: size), selectId: id))
            Rename();
    }

    private void AddQrProperties(Window dialog, Layer layer, StackPanel panel)
    {
        var settings = layer.QrCode ?? new();
        var content = new TextBox { Text = settings.Content, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 58, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(new Label { Content = "QR content", Target = content });
        panel.Children.Add(content);
        var center = new CheckBox { Content = "Leave center blank for an image", IsChecked = settings.BlankCenter, Margin = new Thickness(0, 5, 0, 0) };
        panel.Children.Add(center);
        var session = active!;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        var live = new CheckBox { Content = "Live preview", IsChecked = true, Margin = new Thickness(0, 5, 0, 0) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(live);
        panel.Children.Add(status);
        Document? draft = null;
        QrCodeSettings Read() => new(content.Text, center.IsChecked == true);
        void ClearPreview()
        {
            timer.Stop();
            if (draft is null || !ReferenceEquals(draft, preview)) return;
            preview = draft = null;
            UpdateCanvas();
        }
        void Request()
        {
            if (live.IsChecked == true) timer.Start();
        }
        timer.Tick += (_, _) =>
        {
            if (rendering) return;
            timer.Stop();
            if (!ReferenceEquals(active, session) || live.IsChecked != true) return;
            try
            {
                draft = preview = session.Engine.Preview(Command.Of("qr.settings", Read(), layer.Id));
                status.Text = "";
                UpdateCanvas();
            }
            catch (InvalidDataException error) { status.Text = error.Message; }
        };
        content.TextChanged += (_, _) => Request();
        center.Click += (_, _) => Request();
        live.Click += (_, _) => { if (live.IsChecked == true) Request(); else ClearPreview(); };
        dialog.Closed += (_, _) => ClearPreview();
        panel.Children.Add(Button("Apply QR Settings", () => Guard(() =>
        {
            var change = Read();
            change.Validate();
            timer.Stop();
            if (ReferenceEquals(draft, preview)) preview = null;
            draft = null;
            status.Text = "";
            Run("qr.settings", change, layer.Id);
        })));
    }

    private void AddAudioProperties(Window dialog, Layer layer, StackPanel panel)
    {
        if (layer.AudioData is not { } audio) return;
        var settings = layer.Visualizer ?? new();
        var style = new ComboBox { ItemsSource = Enum.GetValues<AudioVisualizerStyle>(), SelectedItem = settings.Style };
        var time = StyleFields.Range(layer.AudioTime, 0, Math.Max(1, layer.AudioTime));
        time.Slider.IsEnabled = time.Input.IsEnabled = false;
        var status = new TextBlock { Text = "Analyzing audio…", TextWrapping = TextWrapping.Wrap };
        var live = new CheckBox { Content = "Live preview", IsChecked = true };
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
        var sides = new WrapPanel();
        var upper = new CheckBox { Content = "Upper", IsChecked = settings.Upper, Margin = new Thickness(0, 4, 8, 4) };
        var lower = new CheckBox { Content = "Lower", IsChecked = settings.Lower, Margin = new Thickness(0, 4, 8, 4) };
        sides.Children.Add(upper);
        sides.Children.Add(lower);
        sides.Children.Add(live);
        panel.Children.Add(sides);
        var colors = settings.FrequencyColors ?? DefaultRamp("#FF37DBEF", "#FFFF5C91");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        var session = active!;
        Document? draft = null;
        bool ready = false;
        bool closed = false;
        AudioVisualizerEdit Read()
        {
            var visualizer = new AudioVisualizer((AudioVisualizerStyle)style.SelectedItem,
                int.Parse(bands.Text, CultureInfo.CurrentCulture), int.Parse(values.Text, CultureInfo.CurrentCulture),
                upper.IsChecked == true, lower.IsChecked == true, colors);
            visualizer.Validate();
            return new(visualizer, ready ? time.Slider.Value : null);
        }
        void ClearPreview()
        {
            if (draft is not null && ReferenceEquals(preview, draft))
            {
                preview = null;
                UpdateCanvas();
            }
            draft = null;
        }
        void Request()
        {
            if (ready && live.IsChecked == true) timer.Start();
        }
        timer.Tick += (_, _) =>
        {
            if (rendering) return;
            timer.Stop();
            if (!ReferenceEquals(active, session) || live.IsChecked != true) return;
            try
            {
                preview = draft = session.Engine.Preview(Command.Of("audio.visualizer", Read(), layer.Id));
                UpdateCanvas();
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or OverflowException) { }
        };
        var buttons = new WrapPanel();
        buttons.Children.Add(Button("Frequency Colors…", () => { colors = EditGradientStops(dialog, colors) ?? colors; Request(); }));
        buttons.Children.Add(Button("Apply Audio Settings", () => Guard(() =>
        {
            var edit = Read();
            timer.Stop();
            if (ReferenceEquals(draft, preview)) preview = null;
            draft = null;
            Run("audio.visualizer", edit, layer.Id);
        })));
        panel.Children.Add(buttons);
        style.SelectionChanged += (_, _) => Request();
        bands.TextChanged += (_, _) => Request();
        values.TextChanged += (_, _) => Request();
        upper.Click += (_, _) => Request();
        lower.Click += (_, _) => Request();
        live.Click += (_, _) => { if (live.IsChecked == true) Request(); else ClearPreview(); };
        dialog.Closed += (_, _) => { closed = true; timer.Stop(); ClearPreview(); };
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                var spectrum = await Task.Run(() => AudioSpectrum.Read(audio));
                if (closed) return;
                time = StyleFields.Range(Math.Min(layer.AudioTime, spectrum.Duration), 0, spectrum.Duration);
                timeHost.Content = time.Row;
                time.Slider.ValueChanged += (_, _) => Request();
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
