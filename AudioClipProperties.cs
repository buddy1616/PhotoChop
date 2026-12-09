using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private void AddAudioClipProperties(Window dialog, Layer layer, StackPanel panel, Func<AudioSpectrum?> analysis, Func<double> sourceTime)
    {
        var clip = layer.AudioClip ?? new();
        var add = new CheckBox { Content = "Add to timeline", IsChecked = clip.OnTimeline };
        var position = new TextBox { Width = 68, Text = clip.Position.ToString(CultureInfo.CurrentCulture) };
        NumericWheel.Enable(position, 0);
        position.IsEnabled = layer.AudioSamples is null;
        var fields = new WrapPanel();
        fields.Children.Add(add);
        fields.Children.Add(new Label { Content = "Timeline start (seconds)", Target = position });
        fields.Children.Add(position);
        panel.Children.Add(fields);

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var session = active;
        AudioClip Current() => session?.Engine.Current?.AllLayers().FirstOrDefault(item => item.Id == layer.Id)?.AudioClip ?? new();
        var save = new PropertyAutoSave(dialog, status, () =>
        {
            if (!ReferenceEquals(active, session)) return;
            var current = Current();
            var next = current with { OnTimeline = add.IsChecked == true, Position = double.Parse(position.Text, CultureInfo.CurrentCulture) };
            next.Validate();
            if (next == current || !Run("audio.clip", next, layer.Id)) return;
            if (next.OnTimeline && !current.OnTimeline)
            {
                ShowTimeline(true);
                if (session is not null) _ = InitializeAudioTimeline(session, layer);
            }
        });
        save.Watch(add, position);

        var controls = new WrapPanel();
        var preview = new AudioAudition(layer, error => status.Text = error, mix: () => CurrentAudioMix(layer.Id, null));
        controls.Children.Add(Button("Play Sample", () =>
        {
            var current = Current();
            double source = Math.Max(sourceTime(), current.TrimStart);
            double? stop = analysis() is { } spectrum ? current.End(spectrum.Duration) : current.TrimEnd;
            preview.Play(stop is { } last && source >= last ? current.TrimStart : source, stop);
        }));
        controls.Children.Add(Button("Stop", preview.Stop));
        controls.Children.Add(Button("Audio Mix…", () =>
        {
            preview.Stop();
            EditAudioMix(layer.Id, owner: dialog);
        }));
        controls.Children.Add(Button("Chop…", () =>
        {
            if (analysis() is not { } spectrum) { status.Text = "Audio analysis must finish before trimming."; return; }
            save.Flush();
            preview.Stop();
            EditAudioTrim(dialog, layer, Current(), spectrum);
        }));
        panel.Children.Add(controls);
        panel.Children.Add(status);
        dialog.Closed += (_, _) => preview.Stop();
    }

    private async Task InitializeAudioTimeline(Session session, Layer layer)
    {
        try
        {
            if ((session.Engine.Current?.Timeline?.Settings.KeyFrames ?? 1) > 1) return;
            var source = await Task.Run(() => AudioSpectrum.Read(layer.AudioData!));
            if (!ReferenceEquals(active, session) || session.Engine.Current is not { } document ||
                (document.Timeline?.Settings.KeyFrames ?? 1) > 1) return;
            if (document.AllLayers().FirstOrDefault(item => item.Id == layer.Id)?.AudioClip is not { OnTimeline: true } clip) return;
            double duration = clip.Position + clip.End(source.Duration) - clip.TrimStart;
            if (duration >= 2d / 240 && duration <= 1002)
                Run("timeline.duration", duration);
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException) { }
    }

    private void EditAudioTrim(Window owner, Layer layer, AudioClip clip, AudioSpectrum spectrum)
    {
        var dialog = new Window { Owner = owner, Title = "Chop Audio Sample", Width = 610,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var panel = new StackPanel { Margin = new Thickness(14) };
        dialog.Content = panel;
        double duration = spectrum.Duration;
        var wave = new AudioWaveform { Duration = duration, TrimEditor = true, Height = 94 };
        wave.SetSpectrum(spectrum);
        panel.Children.Add(wave);
        double viewLength = duration;
        var scroll = new ScrollBar { Orientation = Orientation.Horizontal, Minimum = 0, Maximum = 0, ViewportSize = duration };
        panel.Children.Add(scroll);
        scroll.ValueChanged += (_, _) => wave.SetView(scroll.Value, viewLength);
        void Zoom(double factor, double anchor)
        {
            double time = scroll.Value + viewLength * anchor;
            viewLength = Math.Clamp(viewLength * factor, Math.Min(duration, .02), duration);
            scroll.Maximum = duration - viewLength;
            scroll.ViewportSize = viewLength;
            scroll.SmallChange = viewLength / 16;
            scroll.LargeChange = viewLength * .8;
            scroll.Value = Math.Clamp(time - viewLength * anchor, 0, scroll.Maximum);
            wave.SetView(scroll.Value, viewLength);
        }
        var zoom = new WrapPanel();
        zoom.Children.Add(Button("Zoom In", () => Zoom(.5, .5)));
        zoom.Children.Add(Button("Zoom Out", () => Zoom(2, .5)));
        zoom.Children.Add(Button("Fit", () => Zoom(duration / viewLength, .5)));
        panel.Children.Add(zoom);
        wave.PreviewMouseWheel += (_, e) =>
        {
            Zoom(Math.Pow(.8, e.Delta / 120d), Math.Clamp(e.GetPosition(wave).X / Math.Max(1, wave.ActualWidth), 0, 1));
            e.Handled = true;
        };
        var start = StyleFields.Range(Math.Min(clip.TrimStart, duration), 0, duration);
        var end = StyleFields.Range(clip.End(duration), 0, duration);
        panel.Children.Add(new Label { Content = "Start (seconds)", Target = start.Input });
        panel.Children.Add(start.Row);
        panel.Children.Add(new Label { Content = "End (seconds)", Target = end.Input });
        panel.Children.Add(end.Row);
        Slider? marker = null;
        void MoveMarker(double x)
        {
            if (marker == start.Slider) marker.Value = Math.Min(wave.TimeAt(x), Math.Max(0, end.Slider.Value - .0001));
            if (marker == end.Slider) marker.Value = Math.Max(wave.TimeAt(x), Math.Min(duration, start.Slider.Value + .0001));
        }
        wave.MouseLeftButtonDown += (_, e) =>
        {
            double x = e.GetPosition(wave).X;
            marker = Math.Abs(x - wave.At(start.Slider.Value)) <= Math.Abs(x - wave.At(end.Slider.Value)) ? start.Slider : end.Slider;
            wave.CaptureMouse();
            MoveMarker(x);
        };
        wave.MouseMove += (_, e) => { if (wave.IsMouseCaptured) MoveMarker(e.GetPosition(wave).X); };
        wave.MouseLeftButtonUp += (_, _) => { marker = null; wave.ReleaseMouseCapture(); };
        wave.LostMouseCapture += (_, _) => marker = null;
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var audition = new AudioAudition(layer, error => status.Text = error, wave.SetPlayhead, () => CurrentAudioMix(layer.Id, null));
        var session = active;
        var save = new PropertyAutoSave(dialog, status, () =>
        {
            var current = session?.Engine.Current?.AllLayers().FirstOrDefault(item => item.Id == layer.Id)?.AudioClip ?? new();
            var next = current with { TrimStart = start.Slider.Value, TrimEnd = end.Slider.Value < duration ? end.Slider.Value : null };
            if (start.Slider.Value >= end.Slider.Value)
                throw new System.IO.InvalidDataException("The end must be after the start.");
            next.Validate();
            if (ReferenceEquals(active, session) && current != next) Run("audio.clip", next, layer.Id);
        });
        save.Watch(start.Slider, end.Slider);
        void Mark()
        {
            wave.SetTrim(start.Slider.Value, end.Slider.Value);
            wave.SetPlayhead(start.Slider.Value);
        }
        start.Slider.ValueChanged += (_, _) => { audition.Stop(); Mark(); };
        end.Slider.ValueChanged += (_, _) => { audition.Stop(); Mark(); };
        Mark();
        var actions = new WrapPanel();
        actions.Children.Add(Button("Play", () =>
        {
            if (end.Slider.Value > start.Slider.Value) audition.Play(start.Slider.Value, end.Slider.Value);
        }));
        actions.Children.Add(Button("Stop", audition.Stop));
        actions.Children.Add(Button("Close", dialog.Close));
        panel.Children.Add(actions);
        panel.Children.Add(status);
        dialog.Closed += (_, _) => audition.Stop();
        dialog.ShowDialog();
    }

    private sealed class AudioAudition
    {
        private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
        private AudioClipPlayer? player;
        private long clock;
        private double start;
        private double? end;

        private readonly Func<AudioMix>? mix;

        public AudioAudition(Layer layer, Action<string> report, Action<double>? cursor = null, Func<AudioMix>? mix = null)
        {
            Layer = layer;
            this.mix = mix;
            Report = report;
            timer.Tick += (_, _) =>
            {
                double elapsed = Stopwatch.GetElapsedTime(clock).TotalSeconds;
                if (end is { } last && start + elapsed >= last || player?.Finished == true) { Stop(); return; }
                player?.Sync(elapsed);
                cursor?.Invoke(start + elapsed);
            };
        }

        private Layer Layer { get; }
        private Action<string> Report { get; }

        public void Play(double source, double? stop)
        {
            Stop();
            if (stop is { } last && source >= last) return;
            start = source;
            end = stop;
            var opened = new AudioClipPlayer(new(TrimStart: source, TrimEnd: stop), Report, mix: mix?.Invoke());
            player = opened;
            opened.Ready += () =>
            {
                if (!ReferenceEquals(player, opened)) return;
                clock = Stopwatch.GetTimestamp();
                opened.Sync(0);
                timer.Start();
            };
            _ = OpenAudio(opened, Layer, Report);
        }

        public void Stop()
        {
            timer.Stop();
            player?.Dispose();
            player = null;
        }
    }
}
