using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class GpuGaussianTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(2.35)]
    [InlineData(7)]
    [InlineData(16)]
    public void GaussianShaderMatchesCpuRasterBlur(double sigma)
    {
        var source = new Pixels(35, 23, Enumerable.Range(0, 35 * 23 * 4)
            .Select(i => (byte)(i * 29 % 256)).ToArray());
        int pad = (int)Math.Ceiling(3 * sigma);
        var layer = new Layer("shape", "Shape", LayerKind.Raster) { Pixels = source, RasterX = pad, RasterY = pad,
            Effects = [new("blur", EffectKind.GaussianBlur, A: sigma)] };
        var doc = new Document("test", source.Width + 2 * pad, source.Height + 2 * pad) { Layers = [layer] };
        var actual = SkiaRenderer.EvaluateGaussianShader(source, sigma);
        Assert.NotNull(actual);
        var parity = EffectBenchmarkReport.Compare(new SkiaRenderer().Composite(doc), actual);
        Assert.InRange(parity.MaxAlphaDelta, 0, 1);
        Assert.InRange(parity.MaxPremultipliedColorDelta, 0, 2.1);
    }

    [Fact]
    public void GpuEffectSwitchesAreIndependentAndSnapshotThePreference()
    {
        EffectKind[] disabled = [EffectKind.GaussianBlur, EffectKind.Glow];
        var policy = new GpuEffectOptions(disabled);
        disabled[0] = EffectKind.Stroke;
        Assert.False(policy.Allows(EffectKind.GaussianBlur));
        Assert.False(policy.Allows(EffectKind.Glow));
        Assert.True(policy.Allows(EffectKind.Stroke));
        Assert.True(policy.AllowsOuterGlow);
        var outerOnly = new GpuEffectOptions(disableOuterGlow: true);
        Assert.False(outerOnly.AllowsOuterGlow);
        Assert.True(outerOnly.Allows(EffectKind.Glow));
    }
    [Fact]
    public void ApproximatePathIsOptInAndHonorsTheIndividualCpuSwitch()
    {
        Assert.False(new GpuEffectOptions().AllowsApproximation(GpuApproximateEffect.GaussianBlur));
        var options = new GpuEffectOptions([EffectKind.Glow], approximate:
            [GpuApproximateEffect.GaussianBlur, GpuApproximateEffect.InnerGlow, GpuApproximateEffect.OuterGlow]);
        Assert.True(options.AllowsApproximation(GpuApproximateEffect.GaussianBlur));
        Assert.False(options.AllowsApproximation(GpuApproximateEffect.InnerGlow));
        Assert.True(options.AllowsApproximation(GpuApproximateEffect.OuterGlow));
        Assert.False(options.AllowsApproximation(GpuApproximateEffect.DropShadow));
    }
}
