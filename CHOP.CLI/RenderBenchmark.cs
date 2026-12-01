using System.Diagnostics;
using System.Text.Json;
using Chop.Core;
using Chop.Rendering;

internal static class RenderBenchmark
{
    public static void Run()
    {
        // Warm JIT/Skia before sampling, without prewarming the measured renderer caches.
        _ = new SkiaRenderer().Composite(RenderBenchmarkWorkload.CreateDocument(64, 64));
        var results = RenderBenchmarkWorkload.Sizes.Select(size => Measure(size.Item1, size.Item2));
        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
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
