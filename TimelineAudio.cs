using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private readonly StackPanel timelineAudioTracks = new();
    private readonly List<AudioClipPlayer> timelinePlayers = [];
    private Layer[] displayedAudioTracks = [];
    private TimelineSettings? displayedAudioSettings;

    private static Layer[] TimelineAudioLayers(Document? document) => document?.AllLayers()
        .Where(layer => layer.AudioClip?.OnTimeline == true && layer.AudioData is not null).ToArray() ?? [];

    private void RefreshTimelineAudio(Document? document, TimelineSettings settings, int frame)
    {
        var tracks = TimelineAudioLayers(document);
        double duration = AnimationTimeline.FrameCount(settings) / settings.FramesPerSecond;
        if (settings != displayedAudioSettings || tracks.Length != displayedAudioTracks.Length ||
            !tracks.Zip(displayedAudioTracks).All(pair => pair.First.Id == pair.Second.Id && pair.First.Name == pair.Second.Name &&
                pair.First.AudioClip == pair.Second.AudioClip && ReferenceEquals(pair.First.AudioData, pair.Second.AudioData)))
        {
            displayedAudioTracks = tracks;
            displayedAudioSettings = settings;
            timelineAudioTracks.Children.Clear();
            foreach (var layer in tracks)
            {
                var waveform = new AudioWaveform { Height = 34, Duration = duration, AudioClip = layer.AudioClip! };
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
                var label = new TextBlock { Text = layer.Name, ToolTip = layer.Name, Width = 120, TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(label, System.Windows.Controls.Dock.Left);
                row.Children.Add(label);
                row.Children.Add(waveform);
                waveform.MouseLeftButtonDown += (_, e) =>
                {
                    if (waveform.ActualWidth > 0)
                        timelineSlider.Value = Math.Clamp(Math.Floor(e.GetPosition(waveform).X / waveform.ActualWidth *
                            AnimationTimeline.FrameCount(settings)), 0, timelineSlider.Maximum);
                };
                timelineAudioTracks.Children.Add(row);
                _ = LoadTrackWaveform(waveform, layer.AudioData!);
            }
        }
        foreach (DockPanel row in timelineAudioTracks.Children)
            if (row.Children[1] is AudioWaveform waveform) waveform.SetPlayhead(frame / settings.FramesPerSecond);
    }

    private static async Task LoadTrackWaveform(AudioWaveform waveform, byte[] bytes)
    {
        try { waveform.SetSpectrum(await Task.Run(() => AudioSpectrum.Read(bytes))); }
        catch (Exception error) when (error is IOException or InvalidDataException) { waveform.ToolTip = error.Message; }
    }

    private Task StartTimelineAudio(Document doc)
    {
        StopTimelineAudio();
        var opens = new List<Task>();
        foreach (var layer in TimelineAudioLayers(doc))
        {
            var player = new AudioClipPlayer(layer.AudioClip!, error => Say($"Audio playback: {error}"));
            timelinePlayers.Add(player);
            opens.Add(OpenAudio(player, layer, error => Say($"Audio playback: {error}")));
        }
        return Task.WhenAll(opens);
    }

    private static async Task OpenAudio(AudioClipPlayer player, Layer layer, Action<string> report)
    {
        try { await player.Open(layer.AudioData!, layer.AudioFormat); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { report(error.Message); }
    }

    private void StopTimelineAudio()
    {
        foreach (var player in timelinePlayers) player.Dispose();
        timelinePlayers.Clear();
    }
}

internal sealed class AudioWaveform : FrameworkElement
{
    public double Duration { get; init; }
    public AudioClip AudioClip { get; init; } = new();
    public bool TrimEditor { get; init; }
    private AudioSpectrum? spectrum;
    private Geometry? silhouette;
    private Size silhouetteSize;
    private double playhead;
    private double trimStart, trimEnd;

    public void SetSpectrum(AudioSpectrum data) { spectrum = data; silhouette = null; InvalidateVisual(); }
    public void SetPlayhead(double time) { playhead = time; InvalidateVisual(); }
    public void SetTrim(double start, double end) { trimStart = start; trimEnd = end; InvalidateVisual(); }

    protected override void OnRender(DrawingContext context)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0 || Duration <= 0) return;
        context.DrawRectangle(Brushes.DarkSlateGray, null, new Rect(0, 0, width, height));
        var size = new Size(width, height);
        if (silhouette is null || size != silhouetteSize)
        {
            silhouette = MakeSilhouette(width, height);
            silhouetteSize = size;
        }
        if (silhouette is not null) context.DrawGeometry(Brushes.LightSkyBlue, null, silhouette);
        if (TrimEditor)
        {
            double left = Math.Clamp(trimStart / Duration * width, 0, width);
            double right = Math.Clamp(trimEnd / Duration * width, left, width);
            var shade = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0));
            context.DrawRectangle(shade, null, new Rect(0, 0, left, height));
            context.DrawRectangle(shade, null, new Rect(right, 0, width - right, height));
            var marker = new Pen(Brushes.Gold, 2);
            context.DrawLine(marker, new Point(left, 0), new Point(left, height));
            context.DrawLine(marker, new Point(right, 0), new Point(right, height));
        }
        double cursor = Math.Clamp(playhead / Duration * width, 0, width);
        context.DrawLine(new Pen(Brushes.White, 1), new Point(cursor, 0), new Point(cursor, height));
    }
    private Geometry? MakeSilhouette(double width, double height)
    {
        double start = Math.Clamp(AudioClip.Position, 0, Duration);

        if (spectrum is { } data)
        {
            double length = Math.Clamp(AudioClip.End(data.Duration) - AudioClip.TrimStart, 0, Duration - start);
            double x = start / Duration * width;
            double extent = length / Duration * width;
            if (extent > 0)
            {
                var geometry = new StreamGeometry();
                int columns = Math.Clamp((int)Math.Ceiling(extent), 1, 1800);
                var peaks = new double[columns];
                for (int i = 0; i < columns; i++)
                    peaks[i] = Math.Max(.6, data.Peak(AudioClip.TrimStart + i * length / columns,
                        AudioClip.TrimStart + (i + 1) * length / columns) * (height / 2 - 3));
                using (var path = geometry.Open())
                {
                    double middle = height / 2;
                    path.BeginFigure(new Point(x, middle), true, true);
                    for (int i = 0; i < columns; i++)
                        path.LineTo(new Point(x + (i + .5) * extent / columns, middle - peaks[i]), true, false);
                    for (int i = columns - 1; i >= 0; i--)
                        path.LineTo(new Point(x + (i + .5) * extent / columns, middle + peaks[i]), true, false);
                }
                geometry.Freeze();
                return geometry;
            }
        }
        return null;
    }

}
