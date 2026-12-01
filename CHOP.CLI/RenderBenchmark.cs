using System.Diagnostics;
using System.Text.Json;
using Chop.Core;
using Chop.Rendering;

internal static class RenderBenchmark
{
    public static void Run(bool phase4)
    {
        // Warm JIT/Skia before sampling, without prewarming the measured renderer caches.
        _ = new SkiaRenderer().Composite(RenderBenchmarkWorkload.CreateDocument(64, 64));
        var results = phase4 ? Enumerable.Range(1, 3).Select(MeasurePhase4) :
            RenderBenchmarkWorkload.Sizes.Select(size => Measure(size.Item1, size.Item2));
        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static object MeasurePhase4(int run)
    {
        const int width = 512, height = 384;
        var document = RenderBenchmarkWorkload.CreateDocument(width, height);
        var diagnostics = new RenderDiagnostics();
        var renderer = new SkiaRenderer { Diagnostics = diagnostics };
        var engine = new CommandEngine(renderer);
        var scenarios = RenderBenchmarkWorkload.Phase4Scenarios.Select(scenario =>
        {
            int count = scenario.Cold ? 1 : scenario.Samples * 2;
            if (!scenario.Cold) _ = renderer.Composite(scenario.Prepare(engine, document, 0));
            var before = diagnostics.Snapshot();
            var times = new double[count];
            for (int sample = 0; sample < count; sample++)
            {
                var stage = scenario.Prepare(engine, document, sample + 1);
                long start = Stopwatch.GetTimestamp();
                _ = renderer.Composite(stage);
                times[sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Array.Sort(times);
            return new { scenario.Name, samples = count, cold = scenario.Cold,
                medianMs = (times[(count - 1) / 2] + times[count / 2]) / 2,
                p95Ms = times[(int)Math.Ceiling(.95 * count) - 1], maxMs = times[^1],
                effects = EffectBenchmarkReport.Execution(scenario, before, diagnostics.Snapshot(), false, "CPU") };
        }).ToArray();
        return new { run, width, height, scenarios };
    }

    private static object Measure(int width, int height)
    {
        var document = RenderBenchmarkWorkload.CreateDocument(width, height);
        var renderer = new SkiaRenderer { Diagnostics = new RenderDiagnostics() };
        var engine = new CommandEngine(renderer);
        var scenarios = RenderBenchmarkWorkload.Scenarios.Select(scenario =>
        {
            var times = new List<double>();
            for (int sample = 0; sample < scenario.Samples; sample++)
            {
                var target = scenario.Prepare(engine, document, sample);
                long start = Stopwatch.GetTimestamp();
                _ = renderer.Composite(target);
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            times.Sort();
            double medianMs = (times[(times.Count - 1) / 2] + times[times.Count / 2]) / 2;
            return new { scenario.Name, scenario.Samples, medianMs,
                p95Ms = times[(int)Math.Ceiling(.95 * times.Count) - 1], maxMs = times[^1] };
        }).ToArray();
        return new { width, height, layers = document.Layers.Length, scenarios,
            coldMs = scenarios.Single(row => row.Name == "Cold render").medianMs, medianWarmMs = scenarios.Single(row => row.Name == "Cached renders").medianMs, medianEffectEditMs = scenarios.Single(row => row.Name == "Adjust layer effect").medianMs,
            diagnostics = renderer.Diagnostics!.Snapshot().Metrics };
    }
}
