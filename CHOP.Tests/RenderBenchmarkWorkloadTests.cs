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
        foreach (var scenario in RenderBenchmarkWorkload.Scenarios)
        for (int sample = 0; sample < scenario.Samples; sample++)
        {
            var preview = scenario.Prepare(engine, fixture, sample);
            var result = renderer.Composite(preview);
            Assert.Equal((fixture.Width, fixture.Height), (result.Width, result.Height));
        }
        Assert.Equal(original, renderer.Composite(fixture).Rgba);
        Assert.Null(engine.Current);
    }
}
