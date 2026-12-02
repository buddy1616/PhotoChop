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

    public static void RunProfile(RenderBenchmarkProfile profile)
    {
        var plan = RenderBenchmarkWorkload.Plan(profile, desktop: false);
        _ = new SkiaRenderer().Composite(RenderBenchmarkWorkload.CreateDocument(64, 64));
        var results = Enumerable.Range(1, plan.Runs).SelectMany(run => plan.Sizes.Select(size =>
            MeasureProfile(run, size.Width, size.Height, plan.Scenarios, plan.SampleMultiplier)));
        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static object MeasurePhase4(int run) =>
        MeasureProfile(run, 512, 384, RenderBenchmarkWorkload.Phase4Scenarios, 2);

    private static object MeasureProfile(int run, int width, int height,
        IReadOnlyList<RenderBenchmarkScenario> workload, int multiplier)
    {
        var document = RenderBenchmarkWorkload.CreateDocument(width, height);
        var diagnostics = new RenderDiagnostics();
        var renderer = new SkiaRenderer { Diagnostics = diagnostics };
        var engine = new CommandEngine(renderer);
        var scenarios = workload.Select(scenario =>
        {
            bool cold = scenario.Cold || scenario.Name == "Cold render";
            int count = cold ? 1 : scenario.Samples * multiplier;
            var current = scenario.Start?.Invoke(engine, document) ?? document;
            if (!cold)
            {
                if (scenario.Start is not null) current = scenario.Prepare(engine, current, 0);
                _ = renderer.Composite(scenario.Start is null ? scenario.Prepare(engine, document, 0) : current);
            }
            var before = diagnostics.Snapshot();
            var times = new double[count];
            for (int sample = 0; sample < count; sample++)
            {
                var stage = scenario.Prepare(engine, current,
                    scenario.ExpectedEffects is null ? sample % scenario.Samples : sample + 1);
                long start = Stopwatch.GetTimestamp();
                _ = renderer.Composite(stage);
                times[sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (scenario.Start is not null) current = stage;
            }
            Array.Sort(times);
            return new { scenario.Name, samples = count, cold,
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
            var current = scenario.Start?.Invoke(engine, document) ?? document;
            for (int sample = 0; sample < scenario.Samples; sample++)
            {
                var target = scenario.Prepare(engine, current, sample);
                if (scenario.Start is not null) current = target;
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
