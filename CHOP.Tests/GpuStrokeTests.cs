using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class GpuStrokeTests
{
    [Theory]
    [InlineData(StrokeAlignment.Inside, 3)]
    [InlineData(StrokeAlignment.Center, 6)]
    [InlineData(StrokeAlignment.Outside, 7)]
    public void StrokeSharesCpuCoverageAndAlpha(StrokeAlignment alignment, int width)
    {
        const int size = 17;
        var source = new Pixels(size, size, Enumerable.Range(0, size * size * 4)
            .Select(index => (byte)(index * 29 % 255)).ToArray());
        var effect = new Effect("outline", EffectKind.Stroke, A: width, Alignment: alignment,
            Ink: "#AABA8050", Opacity: .63);
        int padding = alignment == StrokeAlignment.Outside ? width : alignment == StrokeAlignment.Center ? width / 2 : 0;
        var layer = new Layer("shape", "Shape", LayerKind.Raster)
            { Pixels = source, RasterX = padding, RasterY = padding, Effects = [effect] };
        var document = new Document("test", size + 2 * padding, size + 2 * padding) { Layers = [layer] };
        var expected = new SkiaRenderer().Composite(document);
        var actual = SkiaRenderer.EvaluateStrokeShader(source, effect);
        Assert.NotNull(actual);
        var parity = EffectBenchmarkReport.Compare(expected, actual);
        Assert.InRange(parity.MaxAlphaDelta, 0, 1);
        Assert.InRange(parity.MaxPremultipliedColorDelta, 0, 2.1);
    }
    [Theory]
    [InlineData(42, StyleContour.Linear)]
    [InlineData(225, StyleContour.Rounded)]
    [InlineData(300, StyleContour.Ring)]
    public void HardShadowMatchesCpuCoverageContourAndOffset(double angle, StyleContour contour)
    {
        var source = new Pixels(13, 11, Enumerable.Range(0, 13 * 11 * 4)
            .Select(index => (byte)(index * 19 % 255)).ToArray());
        var effect = new Effect("shadow", EffectKind.DropShadow, A: angle, B: 9, Size: 5,
            Ink: "#AABA8050", Opacity: .63, Spread: 100, Contour: contour);
        var (actual, bounds) = SkiaRenderer.EvaluateHardShadowShader(source, effect);
        Assert.NotNull(actual);
        var layer = new Layer("shape", "Shape", LayerKind.Raster)
            { Pixels = source, RasterX = -bounds.X, RasterY = -bounds.Y, Effects = [effect] };
        var document = new Document("test", bounds.Width, bounds.Height) { Layers = [layer] };
        var parity = EffectBenchmarkReport.Compare(new SkiaRenderer().Composite(document), actual);
        Assert.InRange(parity.MaxAlphaDelta, 0, 1);
        Assert.InRange(parity.MaxPremultipliedColorDelta, 0, 2.1);
    }
}
