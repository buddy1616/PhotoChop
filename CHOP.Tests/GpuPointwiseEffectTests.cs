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
        AssertShaderParity(pixels, effects);
    }

    [Theory]
    [InlineData(0, GradientOverlayShape.Linear)]
    [InlineData(43, GradientOverlayShape.Linear)]
    [InlineData(192, GradientOverlayShape.Linear)]
    [InlineData(0, GradientOverlayShape.Radial)]
    public void GradientOverlayPreservesStopAlphaAndDirection(double angle, GradientOverlayShape shape)
    {
        var pixels = new Pixels(8, 6, Enumerable.Range(0, 8 * 6 * 4).Select(index =>
            (byte)(80 + index * 17 % 176)).ToArray());
        var gradient = new Effect("gradient", EffectKind.GradientOverlay, A: angle, Mode: Blend.Overlay, Opacity: .8,
            Stops: [new(0, "#FF4050C0"), new(.33, "#40FFAA55"), new(1, "#FF6010E0")], GradientShape: shape);
        AssertShaderParity(pixels, [gradient, new("gray", EffectKind.Grayscale)]);
    }

    [Theory]
    [InlineData(false, TexturePreset.Checker, .5)]
    [InlineData(false, TexturePreset.Weave, 1.5)]
    [InlineData(false, TexturePreset.Grain, .125)]
    [InlineData(true, TexturePreset.Checker, 2)]
    public void PatternOverlayMatchesCpuForProceduralAndTransparentBitmapTiles(bool useBitmap, TexturePreset preset, double scale)
    {
        var renderer = new SkiaRenderer();
        var pixels = new Pixels(39, 29, Enumerable.Range(0, 39 * 29 * 4)
            .Select(index => (byte)(45 + index * 19 % 211)).ToArray());
        byte[]? png = useBitmap ? renderer.EncodePng(new Pixels(3, 2,
            [90, 50, 20, 180, 255, 40, 210, 255, 0, 0, 0, 0, 75, 201, 60, 64, 255, 255, 255, 255, 5, 5, 5, 200])) : null;
        Effect[] effects = [new("pattern", EffectKind.PatternOverlay, Mode: Blend.SoftLight, Opacity: .73,
            Texture: new LayerTexture(preset, png, Scale: scale)), new("brightness", EffectKind.BrightnessContrast, A: .08)];
        var shader = renderer.EvaluatePatternShader(pixels, effects);
        Assert.NotNull(shader);
        AssertShaderParity(pixels, effects, shader);
    }

    private static void AssertShaderParity(Pixels pixels, Effect[] effects, Pixels? evaluated = null)
    {
        var document = new Document("test", pixels.Width, pixels.Height)
        {
            Layers = [new Layer("source", "Source", LayerKind.Raster) { Pixels = pixels, Effects = effects }]
        };
        var cpu = new SkiaRenderer().Composite(document);
        var shader = evaluated ?? SkiaRenderer.EvaluatePointwiseShader(pixels, effects);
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
