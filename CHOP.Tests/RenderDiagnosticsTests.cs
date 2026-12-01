using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class RenderDiagnosticsTests
{
    [Fact]
    public void DiagnosticsMeasureColdAndCachedRendersWithoutChangingPixels()
    {
        var layer = new Layer("paint", "Paint", LayerKind.Raster)
        {
            Pixels = new(1, 1, [50, 100, 150, 255]), Width = 1, Height = 1,
            Effects = [new("invert-look", EffectKind.ColorOverlay, Ink: "#FFE03010")]
        };
        var document = new Document("test", 4, 4) { Layers = [layer] };
        var expected = new SkiaRenderer().Composite(document);
        var diagnostics = new RenderDiagnostics();
        var renderer = new SkiaRenderer { Diagnostics = diagnostics };

        Assert.Equal(expected.Rgba, renderer.Composite(document).Rgba);
        Assert.Equal(expected.Rgba, renderer.Composite(document).Rgba);
        var results = diagnostics.Snapshot().Metrics.ToDictionary(metric => metric.Name);
        Assert.Equal(2, results["CPU document composite"].Count);
        Assert.Equal(1, results["Effect ColorOverlay (CPU)"].Count);
        Assert.Equal(1, results["Rendered effect cache miss"].Count);
        Assert.Equal(1, results["Rendered effect cache hit"].Count);
        Assert.Equal(1, results["CPU frame image cache hit"].Count);
        Assert.Equal(2, results.Single(pair => pair.Key.StartsWith("Layer Paint")).Value.Count);

        renderer.Diagnostics = null;
        renderer.Composite(document);
        Assert.Equal(2, diagnostics.Snapshot().Metrics.Single(metric => metric.Name == "CPU document composite").Count);
    }
}
