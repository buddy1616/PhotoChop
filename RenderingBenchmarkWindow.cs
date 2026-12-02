using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private sealed record BenchmarkRow(string Route, string Size, string Scenario, string Backend,
        string ShaderState, int Samples, double MedianCommand, double MedianRender, double P95Render, double MaxRender, double MedianBitmap, double MedianViewport,
        EffectBenchmarkExecution[] Effects, EffectBenchmarkFidelity? Fidelity);

    private sealed record BenchmarkResult(BenchmarkRow[] Rows, RenderDiagnosticSnapshot Cpu, RenderDiagnosticSnapshot Gpu, string Configuration);

    private Window? renderingBenchmarkWindow;
    private BenchmarkResult? lastRenderingBenchmark;

    private async void RunRenderingBenchmark(RenderBenchmarkProfile profile)
    {
        if (renderingBenchmarkWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var plan = RenderBenchmarkWorkload.Plan(profile, desktop: true);
        var settings = Form($"{profile} benchmark settings", ("Warm-up iterations per scenario (0–10)", "1"),
            ("Independent runs (1–5)", plan.Runs.ToString()), ("Sample multiplier (1–10)", plan.SampleMultiplier.ToString()));
        if (settings is null) return;
        if (!int.TryParse(settings[0], out int warmups) || warmups is < 0 or > 10 ||
            !int.TryParse(settings[1], out int runs) || runs is < 1 or > 5 ||
            !int.TryParse(settings[2], out int multiplier) || multiplier is < 1 or > 10)
        {
            MessageBox.Show(this, "Enter whole numbers within the displayed ranges.", "Rendering Benchmark");
            return;
        }

        var scenarios = plan.Scenarios;
        int WarmupCount(RenderBenchmarkScenario item) => item.Cold || item.Name == "Cold render" ? 0 :
            item.Name.EndsWith(" / cached render", StringComparison.Ordinal) ? Math.Max(1, warmups) : warmups;
        int SampleCount(RenderBenchmarkScenario item) => item.Cold || item.Name == "Cold render" ? 1 : multiplier * item.Samples;

        var label = new TextBlock { Text = "Preparing benchmark…", Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var progress = new ProgressBar
        {
            Height = 14, Maximum = 2 * runs * plan.Sizes.Length *
                scenarios.Sum(item => WarmupCount(item) + SampleCount(item))
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(label);
        panel.Children.Add(progress);
        var dialog = new Window
        {
            Owner = this, Title = "Rendering Benchmark", Content = panel, Width = 470,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        using var cancellation = new CancellationTokenSource();
        bool closed = false;
        dialog.Closed += (_, _) => { closed = true; cancellation.Cancel(); };
        renderingBenchmarkWindow = dialog;
        dialog.Show();
        var dispatcher = Dispatcher;
        int textureBudget = preferences.GpuTextureCacheMiB, resourceBudget = preferences.GpuResourceCacheMiB;
        var disabledEffects = preferences.CpuOnlyGpuEffects ?? [];
        var approximateEffects = preferences.ApproximateGpuEffects ?? [];
        var effectOptions = new GpuEffectOptions(disabledEffects, preferences.CpuOnlyOuterGlow, approximateEffects);

        try
        {
            lastRenderingBenchmark = await Task.Run(Measure);
            dialog.Close();
            ShowRenderingDiagnostics();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closed) MessageBox.Show(dialog, error.Message, "Rendering Benchmark", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!closed) dialog.Close();
            renderingBenchmarkWindow = null;
        }

        async Task<BenchmarkResult> Measure()
        {
            var rows = new List<BenchmarkRow>();
            var cpu = new RenderDiagnostics();
            var gpuMetrics = new RenderDiagnostics();
            var token = cancellation.Token;
            for (int run = 1; run <= runs; run++)
            foreach (bool tryGpu in new[] { false, true })
            {
                string route = tryGpu ? "GPU requested" : "CPU";
                if (runs > 1) route += $" #{run}";
                var diagnostics = tryGpu ? gpuMetrics : cpu;
                _ = new SkiaRenderer().Composite(RenderBenchmarkWorkload.CreateDocument(64, 64));
                foreach (var (width, height) in plan.Sizes)
                {
                    token.ThrowIfCancellationRequested();
                    string size = $"{width} × {height}";
                    var document = RenderBenchmarkWorkload.CreateDocument(width, height);
                    var benchmarkRenderer = new SkiaRenderer { Diagnostics = diagnostics };
                    var engine = new CommandEngine(benchmarkRenderer);
                    using var gpuBenchmark = tryGpu ? new WindowsGpuCompositor(textureBudget, resourceBudget, effectOptions) : null;
                    var gpuResources = new WindowsGpuCompositor.DocumentResources();
                    var reference = tryGpu ? new SkiaRenderer() : null;
                    foreach (var scenario in scenarios)
                    {
                        var samples = new List<(double Command, double Render, double Bitmap, double Viewport)>();
                        var backends = new HashSet<string>();
                        string shaderBefore = tryGpu ? SkiaRenderer.GpuRuntimeEffectStatus : "—";
                        int unmeasured = WarmupCount(scenario);
                        int measured = SampleCount(scenario);
                        RenderDiagnosticSnapshot? before = null;
                        EffectBenchmarkFidelity? fidelity = null;
                        var current = scenario.Start?.Invoke(engine, document) ?? document;
                        if (scenario.Start is not null)
                        {
                            var setup = tryGpu ? gpuBenchmark!.TryComposite(benchmarkRenderer, current, gpuResources).Pixels : null;
                            _ = setup ?? benchmarkRenderer.Composite(current);
                        }
                        for (int sample = -unmeasured; sample < measured; sample++)
                        {
                            token.ThrowIfCancellationRequested();
                            string status = sample < 0 ? $"{route} · {size} · Warm up {scenario.Name}" :
                                $"{route} · {size} · {scenario.Name} ({sample + 1}/{measured})";
                            await dispatcher.InvokeAsync(() => label.Text = status, DispatcherPriority.Background, token);

                            if (sample == 0 && scenario.ExpectedEffects is not null)
                                before = diagnostics.Snapshot();
                            long start = Stopwatch.GetTimestamp();
                            int index = scenario.ExpectedEffects is null ? Math.Max(sample, 0) % scenario.Samples : sample + 1;
                            var target = scenario.Prepare(engine, current, Math.Max(index, 0));
                            if (scenario.Start is not null) current = target;
                            double command = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                            start = Stopwatch.GetTimestamp();
                            WindowsGpuCompositor.Result? viewportResult = null;
                            if (tryGpu && scenario.ShareViewport)
                            {
                                var presented = gpuBenchmark!.TryRender(benchmarkRenderer, target, gpuResources, shareViewport: true);
                                if (presented.Shared is null)
                                    viewportResult = presented;
                                else if (presented.Shared is { } shared)
                                {
                                    using (shared)
                                    {
                                        double sharedRender = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                                        var attached = await dispatcher.InvokeAsync(() =>
                                        {
                                            using var image = new SharedViewportImage();
                                            long begin = Stopwatch.GetTimestamp();
                                            bool success;
                                            try { success = image.Attach(shared, width, height); }
                                            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
                                            { success = false; }
                                            diagnostics.RecordElapsed("Benchmark shared WPF surface attachment (CPU)", begin);
                                            if (success) progress.Value++;
                                            return (success, Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
                                        }, DispatcherPriority.Background, token);
                                        if (attached.success)
                                        {
                                            if (sample >= 0)
                                            {
                                                backends.Add(presented.Backend);
                                                diagnostics.Backend(presented.Backend);
                                                samples.Add((command, sharedRender, 0, attached.Item2));
                                            }
                                            continue;
                                        }
                                        diagnostics.Count("Benchmark shared WPF surface attachment fallback");
                                    }
                                }
                            }
                            var (accelerated, backend) = viewportResult is { } tried ? (tried.Pixels, tried.Backend) : tryGpu
                                ? scenario.ForceCpu ? ((Pixels?)null, "CPU · historical benchmark route") :
                                    SkiaRenderer.GpuIneligibilityReason(target) is { } reason
                                    ? ((Pixels?)null, $"CPU · {reason}") : gpuBenchmark!.TryComposite(benchmarkRenderer, target, gpuResources)
                                : ((Pixels?)null, "CPU");
                            var pixels = accelerated ?? benchmarkRenderer.Composite(target);
                            double render = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                            if (sample < 0)
                            {
                                await dispatcher.InvokeAsync(() => { progress.Value++; }, DispatcherPriority.Background, token);
                                continue;
                            }
                            backends.Add(backend);
                            diagnostics.Backend(backend);
                            diagnostics.Count($"Backend · {backend}");

                            start = Stopwatch.GetTimestamp();
                            var bitmap = EditorCanvas.Bitmap(pixels);
                            double conversion = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                            diagnostics.RecordElapsed("Benchmark bitmap conversion (CPU)", start);
                            double viewport = await dispatcher.InvokeAsync(() =>
                            {
                                long draw = Stopwatch.GetTimestamp();
                                DrawBenchmarkViewport(bitmap, target);
                                double elapsed = Stopwatch.GetElapsedTime(draw).TotalMilliseconds;
                                diagnostics.RecordElapsed("Benchmark offscreen WPF viewport", draw);
                                progress.Value++;
                                return elapsed;
                            }, DispatcherPriority.Background, token);
                            samples.Add((command, render, conversion, viewport));
                            if (fidelity is null && accelerated is not null && scenario.ExpectedEffects is not null)
                                fidelity = EffectBenchmarkReport.Compare(reference!.Composite(target), pixels);
                        }
                        string backendSummary = string.Join(", ", backends);
                        var effects = before is null ? [] :
                            EffectBenchmarkReport.Execution(scenario, before, diagnostics.Snapshot(), tryGpu, backendSummary);
                        rows.Add(new(route, size, scenario.Name, backendSummary, shaderBefore, samples.Count,
                            Median(samples.Select(sample => sample.Command)), Median(samples.Select(sample => sample.Render)),
                            samples.Select(sample => sample.Render).Order().ElementAt((int)Math.Ceiling(.95 * samples.Count) - 1),
                            samples.Max(sample => sample.Render),
                            Median(samples.Select(sample => sample.Bitmap)), Median(samples.Select(sample => sample.Viewport)), effects, fidelity));
                    }
                    if (gpuBenchmark is not null) await gpuBenchmark.ReleaseDocument(gpuResources);
                }
            }

            return new(rows.ToArray(), cpu.Snapshot(), gpuMetrics.Snapshot(),
                $"Profile: {profile} · Warm-ups: {warmups} · Runs: {runs} · Sample multiplier: {multiplier} · Requested cache MiB: textures {textureBudget}, Skia {resourceBudget} (0 = automatic). CPU-only effect preferences: {(disabledEffects.Length == 0 ? "none" : string.Join(", ", disabledEffects))}. Outer Glow GPU enabled: {effectOptions.AllowsOuterGlow}. GPU alternatives enabled: {(approximateEffects.Length == 0 ? "none" : string.Join(", ", approximateEffects))}.");
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private static void DrawBenchmarkViewport(BitmapSource bitmap, Document document)
    {
        const int width = 800, height = 600;
        var size = new Size(width, height);
        var canvas = new EditorCanvas
        {
            Frame = bitmap, ImageWidth = document.Width, ImageHeight = document.Height,
            Zoom = Math.Min(width / (double)document.Width, height / (double)document.Height)
        };
        canvas.Measure(size);
        canvas.Arrange(new Rect(size));
        canvas.UpdateLayout();
        var surface = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        surface.Render(canvas);
    }
}
