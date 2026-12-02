namespace Chop.Rendering;

public enum RenderBenchmarkProfile { Quick, Targeted, Full }

public sealed record RenderBenchmarkPlan(RenderBenchmarkScenario[] Scenarios, (int Width, int Height)[] Sizes,
    int Runs, int SampleMultiplier);

public static partial class RenderBenchmarkWorkload
{
    public static RenderBenchmarkPlan Plan(RenderBenchmarkProfile profile, bool desktop) => profile switch
    {
        RenderBenchmarkProfile.Quick => new(
            Scenarios.Where(item => item.Name is "Cold render" or "Cached renders" or "Move layer" || desktop && item.ShareViewport)
                .Concat(Phase4Scenarios.Where(item => item.Name == "Gaussian Blur / parameter edits")).ToArray(),
            [desktop ? Sizes[1] : Sizes[0]], 1, 1),
        RenderBenchmarkProfile.Targeted => new(
            Phase4Scenarios.Concat(HardShadowScenarios).Where(item => item.Name.StartsWith("Gaussian Blur /", StringComparison.Ordinal) ||
                item.Name.StartsWith("Drop Shadow /", StringComparison.Ordinal) ||
                item.Name.StartsWith("Hard Drop Shadow /", StringComparison.Ordinal) ||
                item.Name.StartsWith("Stroke /", StringComparison.Ordinal) ||
                item.Name.StartsWith("Inner Shadow /", StringComparison.Ordinal) ||
                item.Name.StartsWith("Inner Glow /", StringComparison.Ordinal) ||
                item.Name.StartsWith("Outer Glow /", StringComparison.Ordinal) ||
                item.Name.StartsWith("Stacked Layer Styles /", StringComparison.Ordinal) ||
                item.Name.StartsWith("Bevel", StringComparison.Ordinal)).Concat(AlternativeScenarios)
                .Concat(Scenarios.Where(item => item.Name is "Paint layer mask" or "Clipping stack and CPU fallback" or "Repeated clipping fallback" or "GPU clipping stack" or "GPU raster mask edits" or "Consecutive raster strokes" or "Consecutive mask strokes" || desktop && item.ShareViewport)).ToArray(),
            [desktop ? Sizes[1] : Sizes[0]], 3, 2),
        RenderBenchmarkProfile.Full => new(Scenarios.Where(item => desktop || !item.ShareViewport).Concat(Phase4Scenarios).Concat(HardShadowScenarios).Concat(AlternativeScenarios).ToArray(), Sizes.ToArray(), 3, 2),
        _ => throw new ArgumentOutOfRangeException(nameof(profile))
    };
}
