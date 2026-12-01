using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class RenderBenchmarkWorkloadTests
{
    [Fact]
    public void RegisteredBenchmarkActionsRenderWithoutMutatingFixture()
    {
        var fixture = RenderBenchmarkWorkload.CreateDocument(256, 192);
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        byte[] original = renderer.Composite(fixture).Rgba;
        Assert.Equal(44, RenderBenchmarkWorkload.Phase4Scenarios.Count);
        foreach (var scenario in RenderBenchmarkWorkload.Scenarios.Concat(RenderBenchmarkWorkload.Phase4Scenarios))
        for (int sample = 0; sample < scenario.Samples; sample++)
        {
            var preview = scenario.Prepare(engine, fixture, sample);
            var result = renderer.Composite(preview);
            Assert.Equal((fixture.Width, fixture.Height), (result.Width, result.Height));
        }
        Assert.Equal(original, renderer.Composite(fixture).Rgba);
        Assert.Null(engine.Current);
    }
    [Fact]
    public void ReportDistinguishesCpuStylesWithinGpuCompositedDocuments()
    {
        var scenario = RenderBenchmarkWorkload.Phase4Scenarios.Single(item => item.Name == "Stacked Layer Styles / initial application");
        var diagnostics = new RenderDiagnostics();
        var before = diagnostics.Snapshot();
        diagnostics.Count("Effect Stroke (CPU)");
        diagnostics.Count("GPU effect fallback · Stroke · no GPU implementation");
        diagnostics.Count("GPU effect · PatternOverlay");
        var executed = EffectBenchmarkReport.Execution(scenario, before, diagnostics.Snapshot(), true, "GPU · Skia OpenGL");
        var stroke = Assert.Single(executed, effect => effect.Effect == EffectKind.Stroke);
        Assert.Equal((1L, 0L), (stroke.CpuEvaluations, stroke.GpuEvaluations));
        Assert.Contains("no GPU implementation", stroke.Detail);
        var pattern = Assert.Single(executed, effect => effect.Effect == EffectKind.PatternOverlay);
        Assert.Equal((0L, 1L), (pattern.CpuEvaluations, pattern.GpuEvaluations));
    }
}
