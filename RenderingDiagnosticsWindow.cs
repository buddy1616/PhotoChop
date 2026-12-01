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
        var report = new TextBox
        {
            IsReadOnly = true, FontFamily = new FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        var dialog = new Window
        {
            Owner = this, Title = "Rendering Diagnostics", Content = report, Width = 850, Height = 500,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        renderingDiagnosticsWindow = dialog;
        dialog.Closed += (_, _) =>
        {
            timer.Stop();
            renderer.Diagnostics = null;
            renderingDiagnosticsWindow = null;
        };

        void RefreshReport()
        {
            var snapshot = collector.Snapshot();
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
            double scroll = report.VerticalOffset;
            report.Text = text.ToString();
            report.ScrollToVerticalOffset(scroll);
        }

        timer.Tick += (_, _) => RefreshReport();
        RefreshReport();
        timer.Start();
        dialog.Show();
    }
}
