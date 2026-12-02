using Chop.Core;
using Chop.Rendering;
using SkiaSharp;
using Xunit;

namespace Chop.Tests;

public sealed class AnimatedWebPExportTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, -1)]
    public void ExportDecodesEveryTimelineFrameWithCorrectTimingAndTransparency(bool loop, int repetitions)
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 12, 10, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("shape", "Shape", LayerKind.Rectangle,
            Color: "#FFE34912", Width: 9, Height: 8)));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 1, 24)));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("layer.opacity", .5, "shape"));
        engine.Execute(Command.Of("layer.visibility", false, "shape"));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".webp");
        try
        {
            engine.Execute(Command.Of("document.export", new ExportArgs(path, ImageExportFormat.AnimatedWebP, Loop: loop)));
            using var data = SKData.CreateCopy(File.ReadAllBytes(path));
            using var codec = SKCodec.Create(data);
            Assert.NotNull(codec);
            Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);
            Assert.Equal((12, 10), (codec.Info.Width, codec.Info.Height));
            Assert.Equal(3, codec.FrameCount);
            Assert.Equal(repetitions, codec.RepetitionCount);
            Assert.Equal(new[] { 42, 41, 42 }, codec.FrameInfo.Select(frame => frame.Duration));

            var first = DecodePixel(codec, 0);
            Assert.Equal(new SKColor(227, 73, 18, 255), first);
            Assert.InRange(DecodePixel(codec, 1).Alpha, 190, 192);
            Assert.Equal(0, DecodePixel(codec, 2).Alpha);
            Assert.Equal(1, engine.KeyFrame);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FailedWebPExportLeavesExistingDestinationIntact()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 16384, 1)));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".webp");
        try
        {
            File.WriteAllText(path, "original");
            Assert.Throws<InvalidDataException>(() =>
                engine.Execute(Command.Of("document.export", new ExportArgs(path, ImageExportFormat.AnimatedWebP))));
            Assert.Equal("original", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    private static SKColor DecodePixel(SKCodec codec, int frame)
    {
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(info, bitmap.GetPixels(), new SKCodecOptions(frame)));
        return bitmap.GetPixel(3, 3);
    }
}
