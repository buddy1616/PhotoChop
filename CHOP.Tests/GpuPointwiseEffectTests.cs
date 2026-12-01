using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class GpuPointwiseEffectTests
{
    public static TheoryData<Blend> BlendModes => new(Enum.GetValues<Blend>());

    [Theory]
    [MemberData(nameof(BlendModes))]
    public void SkiaShaderMatchesCpuPointwiseChain(Blend blend)
    {
        var pixels = new Pixels(4, 2, [255, 215, 53, 255, 20, 90, 150, 200, 245, 10, 177, 128, 128, 128, 128, 255,
            0, 255, 0, 32, 0, 0, 0, 255, 255, 255, 255, 255, 200, 88, 150, 0]);
        Effect[] effects =
        [
            new("contrast", EffectKind.BrightnessContrast, A: .12, B: .21),
            new("overlay", EffectKind.ColorOverlay, Mode: blend, Ink: "#AEFF8050", Opacity: .62),
            new("hue", EffectKind.HueSaturation, A: 18, B: -.2)
        ];
        var document = new Document("test", pixels.Width, pixels.Height)
        {
            Layers = [new Layer("source", "Source", LayerKind.Raster) { Pixels = pixels, Effects = effects }]
        };
        var cpu = new SkiaRenderer().Composite(document);
        var shader = SkiaRenderer.EvaluatePointwiseShader(pixels, effects);
        Assert.NotNull(shader);
        for (int i = 0; i < cpu.Rgba.Length; i += 4)
        {
            Assert.InRange(Math.Abs(cpu.Rgba[i + 3] - shader.Rgba[i + 3]), 0, 1);
            for (int channel = 0; channel < 3; channel++)
            {
                int expected = cpu.Rgba[i + channel] * cpu.Rgba[i + 3];
                int actual = shader.Rgba[i + channel] * shader.Rgba[i + 3];
                Assert.InRange(Math.Abs(expected - actual) / 255d, 0, 2.5);
            }
        }
    }
}
