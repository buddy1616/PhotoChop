using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Chop.Core;
using Chop.Rendering;
using Microsoft.Win32;

namespace PhotoChop;

public partial class MainWindow
{
    private async void ImportVideoLayer()
    {
        if (active is not { } session) return;
        var picker = new OpenFileDialog { Filter = "MP4 video (*.mp4)|*.mp4" };
        if (picker.ShowDialog(EditorOwner) != true) return;
        var position = NewLayerPosition();
        StartWaiting();
        try
        {
            var media = await Task.Run(() => VideoMedia.Import(picker.FileName, Format.Id(), Format.Id()));
            if (ReferenceEquals(active, session)) Run("layer.importVideo", media with { Order = position }, selectId: media.Id);
        }
        catch (Exception error) { Guard(() => throw error); }
        finally { StopWaiting(); }
    }

    private void SetVideoTimeline(Layer layer, AudioClip clip)
    {
        if (!Run("audio.clip", clip, layer.Id) || !clip.OnTimeline) return;
        ShowTimeline(true);
        if ((active?.Engine.Current?.Timeline?.Settings.KeyFrames ?? 1) <= 1 && layer.Video is { } video)
        {
            var duration = clip.Position + clip.End(video.Duration) - clip.TrimStart;
            if (duration >= 2d / 240 && duration <= 1002) Run("timeline.duration", duration);
        }
        var session = active;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(active, session))
                sampleRows.FirstOrDefault(row => row.LayerId == layer.Id)?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void AddVideoProperties(Window dialog, Layer layer, StackPanel panel)
    {
        if (layer.Video is not { } video) return;
        var session = active;
        var clip = layer.AudioClip ?? new();
        var timeline = new CheckBox { Content = "Add to timeline", IsChecked = clip.OnTimeline };
        var position = new TextBox { Text = clip.Position.ToString(), Width = 80, IsEnabled = layer.AudioSamples is null };
        NumericWheel.Enable(position, 0);
        var time = StyleFields.Range(Math.Clamp(layer.AudioTime, 0, video.Duration), 0, video.Duration);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(timeline);
        panel.Children.Add(new Label { Content = "Timeline start (seconds)", Target = position });
        panel.Children.Add(position);
        panel.Children.Add(new Label { Content = "Source time (seconds)", Target = time.Input });
        panel.Children.Add(time.Row);
        var thumbnail = new Image { Height = 126, Stretch = Stretch.Uniform };
        panel.Children.Add(thumbnail);
        BindVideoPreview(dialog, layer, time.Slider, thumbnail, status);
        var save = new PropertyAutoSave(dialog, status, () =>
        {
            if (!ReferenceEquals(active, session) ||
                session?.Engine.Current?.AllLayers().FirstOrDefault(item => item.Id == layer.Id) is not { } current) return;
            var existing = current.AudioClip ?? new();
            var updated = existing with { OnTimeline = timeline.IsChecked == true, Position = Number(position.Text) };
            updated.Validate();
            if (updated != existing) SetVideoTimeline(current, updated);
            if (current.AudioTime != time.Slider.Value) Run("audio.time", time.Slider.Value, layer.Id);
        });
        save.Watch(timeline, position, time.Slider);
        panel.Children.Add(Button("Chop…", () =>
        {
            save.Flush();
            if (session?.Engine.Current?.AllLayers().FirstOrDefault(item => item.Id == layer.Id) is { } current)
                EditVideoTrim(dialog, current, video);
        }));
        panel.Children.Add(status);
    }

    private void EditVideoTrim(Window owner, Layer layer, VideoSource video)
    {
        var dialog = new Window { Owner = owner, Title = "Chop Video Clip", Width = 560,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var panel = new StackPanel { Margin = new Thickness(14) };
        dialog.Content = panel;
        var image = new Image { Height = 225, Stretch = Stretch.Uniform };
        panel.Children.Add(image);
        var clip = layer.AudioClip ?? new();
        var start = StyleFields.Range(Math.Min(clip.TrimStart, video.Duration), 0, video.Duration);
        var end = StyleFields.Range(clip.End(video.Duration), 0, video.Duration);
        var cursor = StyleFields.Range(start.Slider.Value, 0, video.Duration);
        var strip = new AudioWaveform { Duration = video.Duration, TrimEditor = true, Height = 34 };
        var scroll = new ScrollBar { Orientation = Orientation.Horizontal, ViewportSize = video.Duration, Maximum = 0 };
        panel.Children.Add(strip);
        panel.Children.Add(scroll);
        double visible = video.Duration;
        scroll.ValueChanged += (_, _) => strip.SetView(scroll.Value, visible);
        void Zoom(double factor, double anchor)
        {
            double center = scroll.Value + visible * anchor;
            visible = Math.Clamp(visible * factor, Math.Min(video.Duration, 2 / video.FramesPerSecond), video.Duration);
            scroll.Maximum = video.Duration - visible;
            scroll.ViewportSize = visible;
            scroll.SmallChange = visible / 16;
            scroll.LargeChange = visible * .8;
            scroll.Value = Math.Clamp(center - visible * anchor, 0, scroll.Maximum);
            strip.SetView(scroll.Value, visible);
        }
        strip.PreviewMouseWheel += (_, e) =>
        {
            Zoom(Math.Pow(.8, e.Delta / 120d), Math.Clamp(e.GetPosition(strip).X / Math.Max(1, strip.ActualWidth), 0, 1));
            e.Handled = true;
        };
        var zoom = new WrapPanel();
        zoom.Children.Add(Button("Zoom In", () => Zoom(.5, .5)));
        zoom.Children.Add(Button("Zoom Out", () => Zoom(2, .5)));
        zoom.Children.Add(Button("Fit", () => Zoom(video.Duration / visible, .5)));
        panel.Children.Add(zoom);
        Slider? moving = null;
        void Drag(double x)
        {
            if (moving == start.Slider) moving.Value = Math.Min(strip.TimeAt(x), Math.Max(0, end.Slider.Value - .0001));
            else if (moving == end.Slider) moving.Value = Math.Max(strip.TimeAt(x), Math.Min(video.Duration, start.Slider.Value + .0001));
            else cursor.Slider.Value = strip.TimeAt(x);
        }
        strip.MouseLeftButtonDown += (_, e) =>
        {
            double x = e.GetPosition(strip).X;
            double fromStart = Math.Abs(x - strip.At(start.Slider.Value)), fromEnd = Math.Abs(x - strip.At(end.Slider.Value));
            moving = Math.Min(fromStart, fromEnd) > 9 ? cursor.Slider : fromStart <= fromEnd ? start.Slider : end.Slider;
            strip.CaptureMouse();
            Drag(x);
        };
        strip.MouseMove += (_, e) => { if (strip.IsMouseCaptured) Drag(e.GetPosition(strip).X); };
        strip.MouseLeftButtonUp += (_, _) => strip.ReleaseMouseCapture();
        strip.LostMouseCapture += (_, _) => moving = null;
        void Mark() => strip.SetTrim(start.Slider.Value, end.Slider.Value);
        Mark();
        strip.SetPlayhead(cursor.Slider.Value);
        cursor.Slider.ValueChanged += (_, _) => strip.SetPlayhead(cursor.Slider.Value);
        start.Slider.ValueChanged += (_, _) => Mark();
        end.Slider.ValueChanged += (_, _) => Mark();

        void Add(string title, FrameworkElement row)
        {
            panel.Children.Add(new Label { Content = title });
            panel.Children.Add(row);
        }
        Add("Preview time (seconds)", cursor.Row);
        Add("Trim start (seconds)", start.Row);
        Add("Trim end (seconds)", end.Row);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(status);
        var playback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000 / Math.Min(30, video.FramesPerSecond)) };
        var isDecoding = BindVideoPreview(dialog, layer, cursor.Slider, image, status);
        start.Slider.ValueChanged += (_, _) => { playback.Stop(); cursor.Slider.Value = start.Slider.Value; };
        end.Slider.ValueChanged += (_, _) => { playback.Stop(); cursor.Slider.Value = end.Slider.Value; };
        playback.Tick += (_, _) =>
        {
            double time = cursor.Slider.Value + playback.Interval.TotalSeconds;
            if (time >= end.Slider.Value) playback.Stop();
            else if (!isDecoding()) cursor.Slider.Value = time;
        };
        var controls = new WrapPanel();
        controls.Children.Add(Button("Play", () => { cursor.Slider.Value = start.Slider.Value; playback.Start(); }));
        controls.Children.Add(Button("Stop", playback.Stop));
        var apply = Button("Apply", () =>
        {
            if (end.Slider.Value <= start.Slider.Value) { status.Text = "The end must be after the start."; return; }
            var next = clip with { TrimStart = start.Slider.Value, TrimEnd = end.Slider.Value };
            if (Run("audio.clip", next, layer.Id)) dialog.DialogResult = true;
        });
        apply.IsDefault = true;
        controls.Children.Add(apply);
        controls.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) });
        panel.Children.Add(controls);
        dialog.Closed += (_, _) => playback.Stop();
        dialog.ShowDialog();
    }

    private static Func<bool> BindVideoPreview(Window dialog, Layer layer, Slider slider, Image image, TextBlock status)
    {
        bool closed = false, decoding = false, pending = false;
        async void Preview()
        {
            pending = true;
            if (decoding) return;
            decoding = true;
            try
            {
                while (pending && !closed)
                {
                    pending = false;
                    double time = slider.Value;
                    var frame = await Task.Run(() => VideoMedia.Preview(layer, time));
                    if (!closed && !pending && frame is not null) image.Source = EditorCanvas.Bitmap(frame);
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or OverflowException)
            { if (!closed) status.Text = error.Message; }
            finally { decoding = false; }
        }
        slider.ValueChanged += (_, _) => Preview();
        dialog.Loaded += (_, _) => Preview();
        dialog.Closed += (_, _) => closed = true;
        return () => decoding;
    }
}
