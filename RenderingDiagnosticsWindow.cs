using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private Window? renderingDiagnosticsWindow;

    private void ShowRenderingDiagnostics()
    {
        if (renderingDiagnosticsWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var collector = new RenderDiagnostics();
        renderer.Diagnostics = collector;
        var report = CreateDiagnosticsReport();
        var benchmarkReport = CreateDiagnosticsReport();
        var charts = new RenderDiagnosticsCharts();
        var benchmarkTab = new TabItem { Header = "Benchmark", Content = benchmarkReport };
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Live charts", Content = charts });
        tabs.Items.Add(new TabItem { Header = "Totals", Content = report });
        tabs.Items.Add(benchmarkTab);
        tabs.SelectedIndex = lastRenderingBenchmark is null ? 0 : 2;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        var dialog = new Window
        {
            Owner = this, Title = "Rendering Diagnostics", Content = tabs, Width = 850, Height = 500,
            MinWidth = 460, MinHeight = 320, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        renderingDiagnosticsWindow = dialog;
        dialog.Closed += (_, _) =>
        {
            timer.Stop();
            renderer.Diagnostics = null;
            renderingDiagnosticsWindow = null;
        };

        BenchmarkResult? displayedBenchmark = null;
        benchmarkReport.Text = "Run the rendering benchmark from the Help menu to see results.";

        void RefreshReport()
        {
            var snapshot = collector.Snapshot();
            charts.Sample(snapshot);
            var text = new StringBuilder();
            text.AppendLine($"Backend: {snapshot.Backend ?? "Waiting for a canvas render"}");
            text.AppendLine($"Viewport redraws in the last second: {snapshot.ViewportFramesPerSecond:F0}");
            text.AppendLine($"GPU memory estimates: textures {snapshot.TextureCacheBytes / 1048576d:F1} MiB, Skia {snapshot.SkiaResourceBytes / 1048576d:F1} MiB");
            text.AppendLine("Memory figures may overlap. GPU readback includes queued work and transfer.");
            text.AppendLine("GPU timer samples require OpenGL timer queries. Viewport timings end at WPF drawing.");
            text.AppendLine();
            text.AppendLine($"{"Count",8} {"Mean ms",10} {"Max ms",10} {"Total ms",12} {"Bytes",14}  Metric");
            foreach (var metric in snapshot.Metrics)
                text.AppendLine($"{metric.Count,8} {metric.MeanMilliseconds,10:F2} {metric.MaxMilliseconds,10:F2} {metric.TotalMilliseconds,12:F2} {metric.Bytes,14}  {metric.Name}");
            UpdateDiagnosticsReport(report, text.ToString());

            if (lastRenderingBenchmark is { } benchmark && !ReferenceEquals(benchmark, displayedBenchmark))
            {
                displayedBenchmark = benchmark;
                text.Clear();
                text.AppendLine("Last rendering benchmark · median milliseconds per sample");
                text.AppendLine("Generated documents. The offscreen WPF measurement excludes display presentation.");
                text.AppendLine($"{"Route",-14} {"Canvas",-13} {"Scenario",-32} {"N",2} {"Edit",9} {"Render",9} {"Bitmap",9} {"Viewport",9}  Backend");
                foreach (var row in benchmark.Rows)
                    text.AppendLine($"{row.Route,-14} {row.Size,-13} {row.Scenario,-32} {row.Samples,2} {row.MedianCommand,9:F2} {row.MedianRender,9:F2} {row.MedianBitmap,9:F2} {row.MedianViewport,9:F2}  {row.Backend}");
                AppendBenchmarkMetrics("Benchmark CPU breakdown", benchmark.Cpu);
                AppendBenchmarkMetrics("Benchmark GPU-requested breakdown (includes CPU fallback)", benchmark.Gpu);
                UpdateDiagnosticsReport(benchmarkReport, text.ToString());
                tabs.SelectedItem = benchmarkTab;
            }

            void AppendBenchmarkMetrics(string title, RenderDiagnosticSnapshot snapshot)
            {
                text.AppendLine();
                text.AppendLine(title);
                if (snapshot.PeakTextureCacheBytes > 0 || snapshot.PeakSkiaResourceBytes > 0)
                    text.AppendLine($"Peak sampled GPU memory: textures {snapshot.PeakTextureCacheBytes / 1048576d:F1} MiB, Skia {snapshot.PeakSkiaResourceBytes / 1048576d:F1} MiB");
                text.AppendLine($"{"Count",8} {"Mean ms",10} {"Max ms",10} {"Total ms",12} {"Bytes",14}  Metric");
                foreach (var metric in snapshot.Metrics)
                    text.AppendLine($"{metric.Count,8} {metric.MeanMilliseconds,10:F2} {metric.MaxMilliseconds,10:F2} {metric.TotalMilliseconds,12:F2} {metric.Bytes,14}  {metric.Name}");
            }

        }

        timer.Tick += (_, _) => RefreshReport();
        RefreshReport();
        timer.Start();
        dialog.Show();
    }
    private static TextBox CreateDiagnosticsReport() => new()
    {
        IsReadOnly = true, FontFamily = new FontFamily("Consolas"),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private static void UpdateDiagnosticsReport(TextBox report, string text)
    {
        if (report.Text == text) return;
        double scroll = report.VerticalOffset;
        report.Text = text;
        report.ScrollToVerticalOffset(scroll);
    }
}
