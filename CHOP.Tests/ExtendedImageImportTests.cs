using Chop.Core;
using Chop.Rendering;
using ImageMagick;
using Xunit;

namespace Chop.Tests;

public sealed class ExtendedImageImportTests
{
    [Theory]
    [InlineData(MagickFormat.Bmp)]
    [InlineData(MagickFormat.Gif)]
    [InlineData(MagickFormat.Tiff)]
    [InlineData(MagickFormat.Avif)]
    public void StillImagesOpenAndImportAsRasterLayers(MagickFormat format)
    {
        using var image = new MagickImage(MagickColors.Red, 4, 3);
        byte[] data = image.ToByteArray(format);
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.importImage", new ImageImportArgs("base", "Base", Data: data)));
        Assert.Equal((4, 3), (engine.Current!.Width, engine.Current.Height));
        engine.Execute(Command.Of("layer.importImage", new ImageImportArgs("art", "Art", Data: data)));
        var pixels = engine.Current!.Layers.Single(layer => layer.Id == "art").Pixels!;
        Assert.Equal((4, 3), (pixels.Width, pixels.Height));
        Assert.InRange(pixels.Rgba[0], 220, 255);
        Assert.InRange(pixels.Rgba[1], 0, 30);
        Assert.Equal(255, pixels.Rgba[3]);
    }

    [Fact]
    public void InvalidHeifReportsImageError()
    {
        byte[] invalid = [0, 0, 0, 20, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
            (byte)'h', (byte)'e', (byte)'i', (byte)'c'];
        Assert.Throws<InvalidDataException>(() => new SkiaRenderer().DecodeImage(invalid));
    }
}
