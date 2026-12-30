using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class QrImageAndEffectBakeTests
{
    [Fact]
    public void CenterImageUsesBackgroundAndSurvivesSave()
    {
        var renderer = new SkiaRenderer();
        var rgba = new byte[8 * 8 * 4];
        for (int y = 2; y < 6; y++)
        for (int x = 2; x < 6; x++)
        {
            int offset = (y * 8 + x) * 4;
            rgba[offset] = 255;
            rgba[offset + 3] = 255;
        }
        var image = renderer.EncodePng(new(8, 8, rgba));
        var options = new QrCodeSettings("ticket", BlankCenter: false, Background: "#FF80A0C0",
            CenterPercent: 40, CenterImage: image, CenterImageScale: 75);
        var qr = SkiaRenderer.RenderQrCode(options, 256);
        var background = SkiaRenderer.RenderQrCode(options with { CenterImage = null, BlankCenter = true }, 256);
        Assert.Contains(Enumerable.Range(0, qr.Width * qr.Height), i =>
            qr.Rgba[i * 4] > 245 && qr.Rgba[i * 4 + 1] < 10 && qr.Rgba[i * 4 + 3] == 255);
        Assert.Contains(Enumerable.Range(0, qr.Width * qr.Height), i =>
            qr.Rgba.AsSpan(i * 4, 4).SequenceEqual(new byte[] { 128, 160, 192, 255 }) &&
            background.Rgba.AsSpan(i * 4, 4).SequenceEqual(new byte[] { 128, 160, 192, 255 }));
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.chop");
        try
        {
            ProjectFile.Save(path, new Document("test", 256, 256)
            {
                Layers = [new Layer("qr", "QR", LayerKind.QrCode) { Width = 256, Height = 256, QrCode = options }]
            });
            var reopened = ProjectFile.Open(path).Layers.Single().QrCode!;
            Assert.Equal(image, reopened.CenterImage);
            Assert.Equal(75, reopened.CenterImageScale);
            Assert.Equal(qr.Rgba, SkiaRenderer.RenderQrCode(reopened, 256).Rgba);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void BakeSingleEffectPreservesRemainingEffectsAndUndo()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var source = new Pixels(2, 1, [100, 150, 200, 255, 40, 80, 120, 128]);
        engine.Execute(Command.Of("document.importImage", new ImageImportArgs("art", "Art", Data: renderer.EncodePng(source))));
        var first = new Effect("gray", EffectKind.Grayscale);
        var second = new Effect("opacity", EffectKind.Opacity, A: .5);
        engine.Execute(Command.Of("effect.add", first, "art"));
        engine.Execute(Command.Of("effect.add", second, "art"));
        var before = engine.Current!;
        Assert.True(CommandEngine.CanBakeEffect(before.Layers.Single(), "gray"));
        Assert.False(CommandEngine.CanBakeEffect(before.Layers.Single(), "opacity"));
        Assert.Throws<InvalidDataException>(() => engine.Preview(Command.Of("effect.bake", "opacity", "art")));
        var expected = renderer.Composite(before);
        engine.Execute(Command.Of("effect.bake", "gray", "art"));
        var baked = engine.Current!.Layers.Single();
        Assert.Equal(second, Assert.Single(baked.Effects));
        Assert.NotSame(before.Layers.Single().Pixels, baked.Pixels);
        Assert.Equal(expected.Rgba, renderer.Composite(engine.Current!).Rgba);
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Same(before.Layers.Single().Pixels, engine.Current!.Layers.Single().Pixels);
        Assert.Equal(2, engine.Current.Layers.Single().Effects.Length);
    }
}
