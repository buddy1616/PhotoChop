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
    private readonly Dictionary<(string LayerId, int Track), AudioClipPlayer> timelineMixPlayers = [];
    private Layer[] displayedAudioTracks = [];
    private TimelineSettings? displayedAudioSettings;
    private AnimationTimeline? displayedAudioTimeline;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Session, Dictionary<(string, int), MixerEnvelopes>> mixerEnvelopes = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Session, HashSet<(string, int)>> allMixerKeys = new();
    private string? displayedKeyframeTrack;
    private Session? audioSelectionSession;
    private string? audioSelectionLayer;
    private int audioSelectionTrack;
    private readonly HashSet<string> audioSelection = [];
    private readonly List<TimelineSampleRow> sampleRows = [];

    private static Layer[] TimelineAudioLayers(Document? document) => document?.AllLayers()
        .Where(layer => layer.AudioClip?.OnTimeline == true && layer.AudioData is not null).ToArray() ?? [];

    private static bool TimelineAudioScheduleMatches(Document? before, Document after)
    {
        var previous = TimelineAudioLayers(before);
        var next = TimelineAudioLayers(after);
        return previous.Length == next.Length && previous.Zip(next).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.AudioClip == pair.Second.AudioClip &&
            ReferenceEquals(pair.First.AudioData, pair.Second.AudioData) &&
            ReferenceEquals(pair.First.AudioSamples, pair.Second.AudioSamples));
    }

    private void RefreshTimelineAudio(Document? document, TimelineSettings settings, int frame)
    {
        if (!ReferenceEquals(active, audioSelectionSession))
        {
            audioSelectionSession = active;
            audioSelectionLayer = null;
            audioSelection.Clear();
        }
        // Show picture tracks above their companion audio, even in a short dock.
        string keyframeTrack = SelectedKeyframeTrack;
        var tracks = (document is null ? [] : AnimationTimeline.LayersOnTrack(document, keyframeTrack)).Where(layer => layer.AudioClip?.OnTimeline == true &&
            (layer.AudioData is not null || layer.Kind == LayerKind.Video))
            .OrderBy(layer => layer.Kind == LayerKind.Video ? 0 : 1).ToArray();
        double duration = AnimationTimeline.FrameCount(settings) / settings.FramesPerSecond;
        if (keyframeTrack != displayedKeyframeTrack || settings != displayedAudioSettings || !ReferenceEquals(document?.Timeline, displayedAudioTimeline) || tracks.Length != displayedAudioTracks.Length ||
            !tracks.Zip(displayedAudioTracks).All(pair => pair.First.Id == pair.Second.Id && pair.First.Name == pair.Second.Name &&
                pair.First.AudioClip == pair.Second.AudioClip && ReferenceEquals(pair.First.AudioData, pair.Second.AudioData) &&
                ReferenceEquals(pair.First.VideoData, pair.Second.VideoData) &&
                ReferenceEquals(pair.First.AudioSamples, pair.Second.AudioSamples) &&
                ReferenceEquals(pair.First.AudioTrackMixes, pair.Second.AudioTrackMixes)))
        {
            bool restoreFocus = System.Windows.Input.Keyboard.FocusedElement is TimelineSampleRow;
            displayedKeyframeTrack = keyframeTrack;
            displayedAudioTracks = tracks;
            displayedAudioSettings = settings;
            displayedAudioTimeline = document?.Timeline;
            timelineAudioTracks.Children.Clear();
            sampleRows.Clear();
            if (audioSelectionLayer is { } selected && tracks.All(layer => layer.Id != selected))
            {
                audioSelectionLayer = null;
                audioSelection.Clear();
            }
            foreach (var layer in tracks)
                _ = AddTimelineSampleRows(layer, duration, restoreFocus, document);
        }
        foreach (var row in sampleRows) row.SetPlayhead(frame / settings.FramesPerSecond);
    }

    private async Task AddTimelineSampleRows(Layer layer, double duration, bool restoreFocus, Document? document)
    {
        bool video = layer.Kind == LayerKind.Video;
        string title = video ? $"Video · {layer.Name}" : layer.Name;
        var host = new StackPanel();
        timelineAudioTracks.Children.Add(host);
        host.Children.Add(new TextBlock { Text = layer.Name + " · Loading clips…" });
        AudioSpectrum? spectrum = null;
        string? errorText = null;
        try { if (layer.AudioData is { } bytes) spectrum = await Task.Run(() => AudioSpectrum.Read(bytes)); }
        catch (Exception error) when (error is IOException or InvalidDataException) { errorText = error.Message; }
        if (!timelineAudioTracks.Children.Contains(host)) return;
        host.Children.Clear();
        if (errorText is not null)
            host.Children.Add(new TextBlock { Text = layer.Name + " · " + errorText });
        var samples = AudioSample.Resolve(layer, layer.Video?.Duration ?? spectrum?.Duration ?? duration);
        var tracks = samples.Select(item => item.Track).Distinct().Order().ToArray();
        if (tracks.Length == 0) tracks = [0];
        foreach (int track in tracks)
            AddTrack(track, false);
        AddTrack(tracks[^1] + 1, true);

        void AddTrack(int track, bool drop)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
            var label = new TextBlock
            {
                Text = drop ? "Drop for new track" : track == 0 ? title : $"{title} · {track + 1}",
                ToolTip = title, Width = 120, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(label, System.Windows.Controls.Dock.Left);
            if (drop || video) row.Children.Add(label);
            else
            {
                var header = new StackPanel { Width = 120 };
                label.Width = double.NaN;
                header.Children.Add(label);
                var controls = new WrapPanel();
                var mix = layer.AudioTrackMixes?.GetValueOrDefault(track) ?? new AudioMix();
                var allKeys = active is { } mixerSession ? allMixerKeys.GetOrCreateValue(mixerSession) : [];
                var mixerKey = (layer.Id, track);
                bool ApplyToAll() => allKeys.Contains(mixerKey);
                controls.Children.Add(TrackToggle("M", "Mute", mix.Mute,
                    () => ChangeAudioMix(layer.Id, track, current => current with { Mute = !current.Mute }, ApplyToAll())));
                controls.Children.Add(TrackToggle("S", "Solo", mix.Solo,
                    () => ChangeAudioMix(layer.Id, track, current => current with { Solo = !current.Solo }, ApplyToAll())));
                var mixer = Button("Mix…", () => EditAudioMix(layer.Id, track, allKeyframes: ApplyToAll()), "Track volume, pan, and EQ");
                mixer.Margin = new Thickness(1, 0, 0, 0);
                controls.Children.Add(mixer);
                var all = new CheckBox { IsChecked = ApplyToAll(), ToolTip = "All Keyframes", MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0) };
                System.Windows.Automation.AutomationProperties.SetName(all, "All Keyframes");
                all.Click += (_, _) => { if (all.IsChecked == true) allKeys.Add(mixerKey); else allKeys.Remove(mixerKey); };
                controls.Children.Add(all);
                header.Children.Add(controls);
                DockPanel.SetDock(header, System.Windows.Controls.Dock.Left);
                row.Children.Add(header);
            }
            var waveform = new TimelineSampleRow(layer.Id, track, duration, layer.AudioClip!, spectrum,
                samples.Where(item => item.Track == track).ToArray(), video && !drop ? layer : null) { Height = drop ? 22 : 40 };
            if (!video && !drop && document is not null && active is { } session)
            {
                var choices = mixerEnvelopes.GetOrCreateValue(session);
                waveform.Envelopes = choices.GetValueOrDefault((layer.Id, track), MixerEnvelopes.Volume);
                waveform.MixAt = time => AnimationTimeline.AudioMixAt(document, layer, track, time);
                waveform.ChangeEnvelopes = flags => choices[(layer.Id, track)] = flags;
            }
            row.Children.Add(waveform);
            host.Children.Add(row);
            sampleRows.Add(waveform);
            waveform.SetView(timelineScroll.Value, timelineViewLength);
            waveform.SetPlayhead(timelineSlider.Value / (displayedAudioSettings?.FramesPerSecond ?? 24));
            HookSampleRow(waveform, samples);
            if (restoreFocus && audioSelectionLayer == layer.Id && audioSelectionTrack == track)
                waveform.Focus();
        }
    }

    private Task StartTimelineAudio(Document doc)
    {
        StopTimelineAudio();
        var opens = new List<Task>();
        var tracks = AudioPlaybackTracks(doc).ToArray();
        bool anySolo = tracks.Any(track => track.Mix.Solo && !track.Mix.Mute);
        foreach (var (layer, track, schedule, mix) in tracks)
        {
            var player = new AudioClipPlayer(layer.AudioClip!, error => Say($"Audio playback: {error}"), schedule, mix);
            player.SetMix(mix, !mix.Mute && (!anySolo || mix.Solo));
            timelinePlayers.Add(player);
            timelineMixPlayers[(layer.Id, track)] = player;
            opens.Add(OpenAudio(player, layer, error => Say($"Audio playback: {error}")));
        }
        return Task.WhenAll(opens);
    }

    private static IEnumerable<(Layer Layer, int Track, AudioSample[]? Schedule, AudioMix Mix)> AudioPlaybackTracks(Document document)
    {
        foreach (var layer in TimelineAudioLayers(document))
        {
            var layerMix = layer.AudioMix ?? new();
            if (layer.AudioSamples is not { } samples)
            {
                yield return (layer, 0, null, layerMix.WithTrack(layer.AudioTrackMixes?.GetValueOrDefault(0) ?? new()));
                continue;
            }
            foreach (var track in samples.GroupBy(sample => sample.Track))
                yield return (layer, track.Key, track.ToArray(), layerMix.WithTrack(layer.AudioTrackMixes?.GetValueOrDefault(track.Key) ?? new()));
        }
    }

    private void UpdateTimelineMix(Document document, double? time = null)
    {
        var tracks = AudioPlaybackTracks(document).Select(track =>
            (track.Layer, track.Track, Mix: time is { } seconds
                ? AnimationTimeline.AudioMixAt(document, track.Layer, track.Track, seconds) : track.Mix)).ToArray();
        bool solo = tracks.Any(track => track.Mix.Solo && !track.Mix.Mute);
        foreach (var (layer, track, mix) in tracks)
            if (timelineMixPlayers.TryGetValue((layer.Id, track), out var player))
                player.SetMix(mix, !mix.Mute && (!solo || mix.Solo));
    }

    private static async Task OpenAudio(AudioClipPlayer player, Layer layer, Action<string> report)
    {
        try { await player.Open(layer.AudioData!, layer.AudioFormat); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        { report(error.Message); }
    }

    private void StopTimelineAudio()
    {
        foreach (var player in timelinePlayers) player.Dispose();
        timelinePlayers.Clear();
        timelineMixPlayers.Clear();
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
    private double viewStart, viewLength;
    private double trimStart, trimEnd;

    public void SetView(double start, double length)
    {
        viewStart = start;
        viewLength = length;
        silhouette = null;
        InvalidateVisual();
    }

    public double TimeAt(double x) => Math.Clamp(viewStart + x / Math.Max(1, ActualWidth) * VisibleLength, 0, Duration);
    private double VisibleLength => viewLength > 0 ? viewLength : Duration;
    public double At(double time) => (time - viewStart) / VisibleLength * ActualWidth;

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
            double left = Math.Clamp(At(trimStart), 0, width);
            double right = Math.Clamp(At(trimEnd), left, width);
            var shade = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0));
            context.DrawRectangle(shade, null, new Rect(0, 0, left, height));
            context.DrawRectangle(shade, null, new Rect(right, 0, width - right, height));
            var marker = new Pen(Brushes.Gold, 2);
            context.DrawLine(marker, new Point(left, 0), new Point(left, height));
            context.DrawLine(marker, new Point(right, 0), new Point(right, height));
        }
        double cursor = Math.Clamp(At(playhead), 0, width);
        context.DrawLine(new Pen(Brushes.White, 1), new Point(cursor, 0), new Point(cursor, height));
    }
    private Geometry? MakeSilhouette(double width, double height)
    {
        if (spectrum is { } data)
        {
            double start = Math.Max(viewStart, AudioClip.Position);
            double end = Math.Min(viewStart + VisibleLength, AudioClip.Position + AudioClip.End(data.Duration) - AudioClip.TrimStart);
            double length = end - start;
            double x = At(start), extent = length / VisibleLength * width;
            double sourceStart = AudioClip.TrimStart + start - AudioClip.Position;
            if (extent > 0)
            {
                var geometry = new StreamGeometry();
                int columns = Math.Clamp((int)Math.Ceiling(extent), 1, 1800);
                var peaks = new double[columns];
                for (int i = 0; i < columns; i++)
                    peaks[i] = Math.Max(.6, data.Peak(sourceStart + i * length / columns,
                        sourceStart + (i + 1) * length / columns) * (height / 2 - 3));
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
