using System.Windows;
using System.Windows.Media;
using System.Windows.Input;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

[Flags]
internal enum MixerEnvelopes { Volume = 1, Bass = 2, Mid = 4, Treble = 8, Pan = 16 }

internal sealed class TimelineSampleRow(string layerId, int track, double duration, AudioClip clip, AudioSpectrum? spectrum, AudioSample[] samples, Layer? video = null)
    : FrameworkElement
{
    private const double HandleSize = 7;
    private readonly TimelineFilmstrip? filmstrip = video?.Video is { } source && video.VideoData is { } data
        ? new(source, data, clip) : null;
    private readonly HashSet<int> wantedFrames = [];
    private double playhead;
    private IReadOnlyList<(Geometry Curve, Brush Ink)>? envelopes;
    public MixerEnvelopes Envelopes { get; set; }
    public Func<double, AudioMix>? MixAt { get; set; }
    public Action<MixerEnvelopes>? ChangeEnvelopes { get; set; }

    public void ToggleEnvelope(MixerEnvelopes flag)
    {
        Envelopes ^= flag;
        ChangeEnvelopes?.Invoke(Envelopes);
        envelopes = null;
        InvalidateVisual();
    }

    private double hoverTime = -1;
    private double renderedWidth;
    private readonly Dictionary<string, Geometry> silhouettes = new();
    public string LayerId { get; } = layerId;
    public int Track { get; } = track;
    private double viewStart;
    private double Duration { get; } = duration;
    public double VisibleDuration { get; private set; } = duration;
    public void SetView(double start, double length)
    {
        if (viewStart == start && VisibleDuration == length) return;
        viewStart = start;
        VisibleDuration = length;
        silhouettes.Clear();
        envelopes = null;
        InvalidateVisual();
    }
    public AudioSample[] Samples { get; } = samples;
    public Action<KeyEventArgs>? KeyboardShortcut { get; set; }
    public Func<string, bool>? IsSelected { get; set; }
    public AudioSample? Ghost { get; set; }
    public double TimeAt(double x) => Math.Clamp(viewStart + x / Math.Max(1, ActualWidth) * VisibleDuration, 0, Duration);
    private double X(double time) => (time - viewStart) / VisibleDuration * ActualWidth;

    public AudioSample? Hit(Point point) => Samples.LastOrDefault(sample => point.X >= X(sample.Position) && point.X < X(sample.End));

    public (AudioSample Sample, bool In)? HitFade(Point point)
    {
        if (point.Y > 12) return null;
        foreach (var sample in Samples)
        {
            if (sample.FadeIn is { } fadeIn && Math.Abs(point.X - X(sample.Position + fadeIn.Length)) <= HandleSize)
                return (sample, true);
            if (sample.FadeOut is { } fadeOut && Math.Abs(point.X - X(sample.End - fadeOut.Length)) <= HandleSize)
                return (sample, false);
        }
        return null;
    }

    public void SetPlayhead(double time) { playhead = time; InvalidateVisual(); }
    public void SetEditCursor(double time) { hoverTime = time; InvalidateVisual(); }

    protected override void OnRender(DrawingContext context)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        context.PushClip(new RectangleGeometry(bounds));
        context.DrawRectangle(Brushes.DarkSlateGray, null, bounds);
        if (renderedWidth != ActualWidth) { silhouettes.Clear(); envelopes = null; renderedWidth = ActualWidth; }
        wantedFrames.Clear();
        foreach (var sample in Samples) DrawSample(context, sample, false);
        filmstrip?.Request(this, wantedFrames);
        if (MixAt is not null)
        {
            envelopes ??= BuildEnvelopes();
            foreach (var (curve, ink) in envelopes) context.DrawGeometry(null, new Pen(ink, 1), curve);
        }
        if (Ghost is { } ghost) DrawSample(context, ghost, true);
        foreach (var (time, ink) in new[] { (playhead, Brushes.White), (hoverTime, Brushes.Gold) })
            if (time >= 0)
                context.DrawLine(new Pen(ink, 1), new Point(X(time), 0), new Point(X(time), ActualHeight));
        context.Pop();
    }

    private void DrawSample(DrawingContext context, AudioSample sample, bool ghost)
    {
        double left = X(sample.Position), width = sample.Duration / VisibleDuration * ActualWidth;
        if (left >= ActualWidth || left + width <= 0 || width <= 0) return;
        var box = new Rect(left, 1, width, ActualHeight - 2);
        var outline = ghost ? Brushes.Gold : IsSelected?.Invoke(sample.Id) == true ? Brushes.DeepSkyBlue : Brushes.SlateGray;
        context.DrawRectangle(video is not null ? Brushes.DarkSlateBlue : Brushes.MidnightBlue, null, box);
        if (!ghost && filmstrip is not null)
            filmstrip.Draw(context, sample, box, ActualWidth, VisibleDuration, wantedFrames);
        context.DrawRectangle(null, new Pen(outline, 1), box);
        if (spectrum is not null && !ghost)
        {
            if (!silhouettes.TryGetValue(sample.Id, out var geometry))
                silhouettes.Add(sample.Id, geometry = BuildSilhouette(sample));
            context.DrawGeometry(Brushes.LightSkyBlue, null, geometry);
        }
        DrawFade(sample.FadeIn, true);
        DrawFade(sample.FadeOut, false);

        void DrawFade(AudioFade? fade, bool incoming)
        {
            if (fade is null) return;
            double edge = incoming ? sample.Position : sample.End;
            double handle = incoming ? edge + fade.Length : edge - fade.Length;
            var curve = new StreamGeometry();
            using (var path = curve.Open())
            {
                path.BeginFigure(new Point(X(edge), ActualHeight - 3), false, false);
                for (int i = 1; i <= 18; i++)
                {
                    double fraction = i / 18d;
                    path.LineTo(new Point(X(edge + (handle - edge) * fraction),
                        ActualHeight - 3 - (ActualHeight - 8) * fade.Gain(fraction * fade.Length)), true, false);
                }
            }
            if (MixAt is null || !Envelopes.HasFlag(MixerEnvelopes.Volume))
                context.DrawGeometry(null, new Pen(Brushes.Gold, 1), curve);
            context.DrawRectangle(Brushes.Gold, null, new Rect(X(handle) - HandleSize / 2, 2, HandleSize, HandleSize));
        }
    }

    private IReadOnlyList<(Geometry Curve, Brush Ink)> BuildEnvelopes()
    {
        var result = new List<(Geometry, Brush)>();
        var channels = new (MixerEnvelopes Flag, Brush Ink, Func<AudioMix, double> Value)[]
        {
            (MixerEnvelopes.Volume, Brushes.Gold, mix => mix.Mute ? 0 : mix.Volume),
            (MixerEnvelopes.Bass, Brushes.Red, mix => .5 + mix.BassDb / 96),
            (MixerEnvelopes.Mid, Brushes.LimeGreen, mix => .5 + mix.MidDb / 96),
            (MixerEnvelopes.Treble, Brushes.DodgerBlue, mix => .5 + mix.TrebleDb / 96),
            (MixerEnvelopes.Pan, Brushes.White, mix => .5 + mix.Pan / 2)
        };
        foreach (var (flag, ink, value) in channels)
        {
            if (!Envelopes.HasFlag(flag)) continue;
            var curve = new StreamGeometry();
            using (var path = curve.Open())
                foreach (var sample in Samples)
                {
                    double start = Math.Max(viewStart, sample.Position);
                    double end = Math.Min(viewStart + VisibleDuration, sample.End);
                    if (start >= end) continue;
                    int steps = Math.Clamp((int)Math.Ceiling((X(end) - X(start)) / 3), 1, 900);
                    for (int index = 0; index <= steps; index++)
                    {
                        double time = start + (end - start) * index / steps;
                        double level = value(MixAt!(time));
                        if (flag == MixerEnvelopes.Volume)
                            level *= sample.At(Math.Min(time, Math.BitDecrement(sample.End)), clip.TrimStart,
                                clip.End(spectrum?.Duration ?? double.PositiveInfinity))?.Gain ?? 0;
                        var point = new Point(X(time), ActualHeight - 3 - (ActualHeight - 6) * Math.Clamp(level, 0, 1));
                        if (index == 0) path.BeginFigure(point, false, false);
                        else path.LineTo(point, true, false);
                    }
                }
            curve.Freeze();
            result.Add((curve, ink));
        }
        return result;
    }

    private Geometry BuildSilhouette(AudioSample sample)
    {
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            double time = sample.Position, middle = ActualHeight / 2;
            foreach (var span in sample.Spans)
            {
                double length = span.End - span.Start;
                double start = Math.Max(time, viewStart), stop = Math.Min(time + length, viewStart + VisibleDuration);
                double sourceStart = span.Start + start - time;
                time += length;
                if (start >= stop) continue;
                double left = X(start), pixels = X(stop) - left, shown = stop - start;
                int count = Math.Clamp((int)Math.Ceiling(pixels), 1, 1600);
                var peaks = new double[count];
                for (int i = 0; i < count; i++)
                {
                    double from = Math.Max(clip.TrimStart, sourceStart + i * shown / count);
                    double to = Math.Min(clip.End(spectrum!.Duration), sourceStart + (i + 1) * shown / count);
                    peaks[i] = from < to ? Math.Max(.5, spectrum.Peak(from, to) * (middle - 3)) : 0;
                }
                path.BeginFigure(new Point(left, middle), true, true);
                for (int i = 0; i < count; i++)
                    path.LineTo(new Point(left + (i + .5) * pixels / count, middle - peaks[i]), true, false);
                for (int i = count - 1; i >= 0; i--)
                    path.LineTo(new Point(left + (i + .5) * pixels / count, middle + peaks[i]), true, false);
            }
        }
        geometry.Freeze();
        return geometry;
    }
}
