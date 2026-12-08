using System.Windows;
using System.Windows.Media;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

internal sealed class TimelineSampleRow(string layerId, int track, double duration, AudioClip clip, AudioSpectrum? spectrum, AudioSample[] samples)
    : FrameworkElement
{
    private const double HandleSize = 7;
    private double playhead;
    private double hoverTime = -1;
    private double renderedWidth;
    private readonly Dictionary<string, Geometry> silhouettes = new();
    public string LayerId { get; } = layerId;
    public int Track { get; } = track;
    public double Duration { get; } = duration;
    public AudioSample[] Samples { get; } = samples;
    public Func<string, bool>? IsSelected { get; set; }
    public AudioSample? Ghost { get; set; }
    public double TimeAt(double x) => Math.Clamp(x / Math.Max(1, ActualWidth) * Duration, 0, Duration);
    private double X(double time) => time / Duration * ActualWidth;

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
        if (renderedWidth != ActualWidth) { silhouettes.Clear(); renderedWidth = ActualWidth; }
        foreach (var sample in Samples) DrawSample(context, sample, false);
        if (Ghost is { } ghost) DrawSample(context, ghost, true);
        foreach (var (time, ink) in new[] { (playhead, Brushes.White), (hoverTime, Brushes.Gold) })
            if (time >= 0)
                context.DrawLine(new Pen(ink, 1), new Point(X(time), 0), new Point(X(time), ActualHeight));
        context.Pop();
    }

    private void DrawSample(DrawingContext context, AudioSample sample, bool ghost)
    {
        double left = X(sample.Position), width = X(sample.Duration);
        if (left >= ActualWidth || width <= 0) return;
        var box = new Rect(left, 1, width, ActualHeight - 2);
        var outline = ghost ? Brushes.Gold : IsSelected?.Invoke(sample.Id) == true ? Brushes.DeepSkyBlue : Brushes.SlateGray;
        context.DrawRectangle(Brushes.MidnightBlue, new Pen(outline, 1), box);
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
            context.DrawGeometry(null, new Pen(Brushes.Gold, 1), curve);
            context.DrawRectangle(Brushes.Gold, null, new Rect(X(handle) - HandleSize / 2, 2, HandleSize, HandleSize));
        }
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
                double pixels = X(length), left = X(time);
                time += length;
                if (left >= ActualWidth) break;
                int count = Math.Clamp((int)Math.Ceiling(Math.Min(ActualWidth - left, pixels)), 1, 1600);
                double visible = Math.Min(1, (ActualWidth - left) / pixels);
                var peaks = new double[count];
                for (int i = 0; i < count; i++)
                {
                    double from = Math.Max(clip.TrimStart, span.Start + i * length * visible / count);
                    double to = Math.Min(clip.End(spectrum!.Duration), span.Start + (i + 1) * length * visible / count);
                    peaks[i] = from < to ? Math.Max(.5, spectrum.Peak(from, to) * (middle - 3)) : 0;
                }
                path.BeginFigure(new Point(left, middle), true, true);
                for (int i = 0; i < count; i++)
                    path.LineTo(new Point(left + (i + .5) * pixels * visible / count, middle - peaks[i]), true, false);
                for (int i = count - 1; i >= 0; i--)
                    path.LineTo(new Point(left + (i + .5) * pixels * visible / count, middle + peaks[i]), true, false);
            }
        }
        geometry.Freeze();
        return geometry;
    }
}
