using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Chop.Rendering;

namespace PhotoChop;

internal sealed class RenderDiagnosticsCharts : DockPanel
{
    private sealed record MetricChoice(string Label, Func<RenderDiagnosticSnapshot, double?>? Gauge = null)
    {
        public override string ToString() => Label;
    }

    private sealed record SampleAt(double Seconds, IReadOnlyDictionary<string, RenderMetric> Metrics,
        RenderDiagnosticSnapshot Snapshot);

    private const int HistorySeconds = 120;
    private const double MiB = 1024 * 1024;
    private readonly long start = Stopwatch.GetTimestamp();
    private readonly Queue<SampleAt> samples = new();
    private readonly HashSet<string> registered = new(StringComparer.Ordinal);
    private readonly ComboBox metric = new() { MaxWidth = 510, MinWidth = 125 };
    private readonly ComboBox statistic = new()
    {
        ItemsSource = new[] { "Interval mean (ms)", "Samples per second", "MiB per second",
            "Interval work (ms)", "Total work (ms)", "Peak (ms)", "Total samples", "Total MiB" },
        SelectedIndex = 0
    };
    private readonly TextBlock current = new() { Margin = new Thickness(4), TextWrapping = TextWrapping.Wrap };
    private readonly Plot plot = new();

    public RenderDiagnosticsCharts()
    {
        Margin = new Thickness(10);
        var controls = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        AutomationName(metric, "Metric");
        AutomationName(statistic, "Statistic");
        controls.Children.Add(metric);
        statistic.Margin = new Thickness(8, 0, 0, 0);
        controls.Children.Add(statistic);

        SetDock(controls, Dock.Top);
        SetDock(current, Dock.Top);
        Children.Add(controls);
        Children.Add(current);
        Children.Add(plot);
        metric.SelectionChanged += (_, _) =>
        {
            if (metric.SelectedItem is MetricChoice { Gauge: null } selected && samples.LastOrDefault() is { } latest &&
                latest.Metrics.TryGetValue(selected.Label, out var measurement))
                statistic.SelectedIndex = measurement.TotalMilliseconds > 0 ? 0 : 1;
            Refresh();
        };
        statistic.SelectionChanged += (_, _) => Refresh();

        metric.Items.Add(new MetricChoice("Viewport redraws per second", snapshot => snapshot.ViewportFramesPerSecond));
        metric.Items.Add(new MetricChoice("GPU texture cache (MiB)", snapshot => snapshot.TextureCacheBytes / MiB));
        metric.Items.Add(new MetricChoice("Skia GPU resources (MiB)", snapshot => snapshot.SkiaResourceBytes / MiB));
        metric.Items.Add(new MetricChoice("Peak GPU texture cache (MiB)", snapshot => snapshot.PeakTextureCacheBytes / MiB));
        metric.Items.Add(new MetricChoice("Peak Skia GPU resources (MiB)", snapshot => snapshot.PeakSkiaResourceBytes / MiB));
        metric.SelectedIndex = 0;

        static void AutomationName(DependencyObject element, string name) =>
            System.Windows.Automation.AutomationProperties.SetName(element, name);
    }

    public void Sample(RenderDiagnosticSnapshot snapshot)
    {
        double now = Stopwatch.GetElapsedTime(start).TotalSeconds;
        samples.Enqueue(new(now, snapshot.Metrics.ToDictionary(item => item.Name, StringComparer.Ordinal), snapshot));
        while (samples.Count > HistorySeconds + 1 ||
            samples.TryPeek(out var oldest) && now - oldest.Seconds > HistorySeconds + 1)
            samples.Dequeue();
        foreach (var item in snapshot.Metrics)
            if (registered.Add(item.Name)) metric.Items.Add(new MetricChoice(item.Name));
        Refresh();
    }

    private void Refresh()
    {
        if (metric.SelectedItem is not MetricChoice choice) return;
        statistic.IsEnabled = choice.Gauge is null;
        var points = new List<(double Seconds, double? Value)>();
        SampleAt? previous = null;
        foreach (var sample in samples)
        {
            double? value = choice.Gauge is { } gauge ? gauge(sample.Snapshot) : Value(choice.Label, sample, previous);
            points.Add((sample.Seconds, value));
            previous = sample;
        }
        string unit = choice.Gauge is not null ? choice.Label :
            (string?)statistic.SelectedItem ?? "";
        string latest = points.LastOrDefault().Value is { } number ? number.ToString("0.##", CultureInfo.CurrentCulture) : "—";
        current.Text = $"{unit}   ·   Latest: {latest}   ·   {previous?.Snapshot.Backend ?? "Waiting for a canvas render"}";
        plot.SetPoints(points);
    }

    private double? Value(string name, SampleAt entry, SampleAt? previous)
    {
        if (!entry.Metrics.TryGetValue(name, out var value)) return null;
        var prior = previous?.Metrics.GetValueOrDefault(name);
        long count = value.Count - (prior?.Count ?? 0);
        double duration = value.TotalMilliseconds - (prior?.TotalMilliseconds ?? 0);
        double elapsed = previous is null ? 0 : entry.Seconds - previous.Seconds;
        return statistic.SelectedIndex switch
        {
            0 => elapsed > 0 && count > 0 && value.TotalMilliseconds > 0 ? duration / count : null,
            1 => elapsed > 0 ? count / elapsed : null,
            2 => elapsed > 0 ? (value.Bytes - (prior?.Bytes ?? 0)) / MiB / elapsed : null,
            3 => elapsed > 0 ? duration : null,
            4 => value.TotalMilliseconds,
            5 => value.MaxMilliseconds,
            6 => value.Count,
            7 => value.Bytes / MiB,
            _ => null
        };
    }

    private sealed class Plot : FrameworkElement
    {
        private List<(double Seconds, double? Value)> points = [];
        private static readonly Brush ChartBackground = new SolidColorBrush(Color.FromRgb(25, 28, 34));
        private static readonly Pen GridLine = new(Brushes.DimGray, 1);
        private static readonly Pen Trace = new(Brushes.DeepSkyBlue, 2);

        public void SetPoints(List<(double Seconds, double? Value)> values)
        {
            points = values;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(ChartBackground, null, new Rect(RenderSize));
            if (ActualWidth < 90 || ActualHeight < 65) return;
            var area = new Rect(65, 14, ActualWidth - 82, ActualHeight - 43);
            double end = points.LastOrDefault().Seconds;
            double max = points.Select(point => point.Value ?? 0).DefaultIfEmpty().Max();
            if (max <= 0) max = 1;
            for (int i = 0; i <= 4; i++)
            {
                double y = area.Bottom - i * area.Height / 4;
                dc.DrawLine(GridLine, new(area.Left, y), new(area.Right, y));
                Label((max * i / 4).ToString("G3"), new(6, y - 8));
            }
            Label($"−{HistorySeconds} s", new(area.Left, area.Bottom + 5));
            Label("Now", new(area.Right - 26, area.Bottom + 5));

            dc.PushClip(new RectangleGeometry(new Rect(area.Left - 3, area.Top - 3, area.Width + 6, area.Height + 6)));
            Point? prior = null;
            foreach (var sample in points)
            {
                if (sample.Value is not { } value || end - sample.Seconds > HistorySeconds)
                {
                    prior = null;
                    continue;
                }
                var point = new Point(area.Right - (end - sample.Seconds) * area.Width / HistorySeconds,
                    area.Bottom - value / max * area.Height);
                if (prior is { } previous) dc.DrawLine(Trace, previous, point);
                else dc.DrawEllipse(Brushes.DeepSkyBlue, null, point, 2.5, 2.5);
                prior = point;
            }
            dc.Pop();
            if (!points.Any(point => point.Value.HasValue))
                Label("Waiting for samples", new(area.Left + 12, area.Top + 9));

            void Label(string label, Point position) => dc.DrawText(new FormattedText(label,
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, Brushes.Gainsboro,
                VisualTreeHelper.GetDpi(this).PixelsPerDip), position);
        }
    }
}
