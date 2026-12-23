using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class PhotoOverlayTests
{
    [Fact]
    public void LargeNativeOverlayKeepsPrecisionAndAlpha()
    {
        var renderer = new SkiaRenderer();
        var samples = new PixelBuffer(512, 512, new(ChannelColorMode.Rgb, ChannelDepth.Bit16));
        for (int i = 0; i < 512 * 512; i++) samples.Set(i, new(.7, .5, .3, .6));
        var layer = new Layer("photo", "Photo", LayerKind.Raster)
        {
            Pixels = samples.Finish(),
            Effects = [new("tint", EffectKind.ColorOverlay, Mode: Blend.Multiply, Ink: "#FFFF0000")]
        };
        var image = renderer.CompositeForStorage(new Document("photo", 512, 512)
        {
            Color = new(ChannelColorMode.Rgb, ChannelDepth.Bit16), Layers = [layer]
        });
        var pixel = PixelBuffer.Get(image, 12345);
        Assert.InRange(pixel.R, .69, .71);
        Assert.InRange(pixel.G, 0, .001);
        Assert.InRange(pixel.B, 0, .001);
        Assert.InRange(pixel.A, .59, .61);
    }

    [Theory]
    [InlineData(Blend.Normal)]
    [InlineData(Blend.Multiply)]
    [InlineData(Blend.Color)]
    public void ImportedPhotoRespondsToColorOverlay(Blend mode)
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var pixels = new Pixels(2, 1, [180, 140, 100, 255, 100, 180, 220, 255]);
        engine.Execute(Command.Of("document.importImage", new ImageImportArgs("photo", "Photo", Data: renderer.EncodePng(pixels))));
        var original = renderer.Composite(engine.Current!).Rgba;
        var effect = new Effect("tint", EffectKind.ColorOverlay, Mode: mode, Ink: "#FFFF0000");
        var preview = engine.Preview(Command.Of("effect.add", effect, "photo"));
        Assert.False(original.SequenceEqual(renderer.Composite(preview).Rgba));
        engine.Execute(Command.Of("effect.add", effect, "photo"));
        var composed = renderer.Composite(engine.Current!).Rgba;
        Assert.False(original.SequenceEqual(composed));
        if (mode is Blend.Normal or Blend.Multiply)
        {
            Assert.InRange(composed[0], 175, 255);
            Assert.InRange(composed[1], 0, 2);
            Assert.InRange(composed[2], 0, 2);
        }
        Assert.False(original.SequenceEqual(renderer.CompositeForStorage(engine.Current!).Rgba));
    }
}
