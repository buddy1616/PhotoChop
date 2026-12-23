using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class DestructiveAdjustmentTests
{
    [Theory]
    [InlineData(EffectKind.BrightnessContrast, .2, .1)]
    [InlineData(EffectKind.HueSaturation, 45, .3)]
    [InlineData(EffectKind.Opacity, .5, 0)]
    [InlineData(EffectKind.Burn, .5, 0)]
    [InlineData(EffectKind.Dodge, .5, 0)]
    public async Task ImageAdjustmentEditsPixelsAndEffectRemainsIndependent(EffectKind kind, double a, double b)
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var source = new Pixels(3, 1, [120, 140, 160, 255, 100, 150, 200, 180, 80, 120, 150, 255]);
        engine.Execute(Command.Of("document.importImage", new ImageImportArgs("photo", "Photo", Data: renderer.EncodePng(source))));
        var effect = new Effect("adjustment", kind, A: a, B: b);
        var before = engine.Current!;
        var expected = renderer.Composite(engine.Preview(before, Command.Of("effect.add", effect, "photo")));
        await engine.ExecuteAdjustmentAsync(effect, "photo");
        var changed = engine.Current!;
        Assert.Empty(changed.Layers.Single().Effects);
        Assert.NotSame(before.Layers.Single().Pixels, changed.Layers.Single().Pixels);
        Assert.Equal(expected.Rgba, renderer.Composite(changed).Rgba);
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Same(before.Layers.Single().Pixels, engine.Current!.Layers.Single().Pixels);
        engine.Execute(Command.Of("effect.add", effect, "photo"));
        Assert.Same(before.Layers.Single().Pixels, engine.Current!.Layers.Single().Pixels);
        Assert.Single(engine.Current.Layers.Single().Effects);
    }

    [Fact]
    public void AdjustmentRespectsFeatheredSelectionAndLayerCoordinates()
    {
        var renderer = new SkiaRenderer();
        var pixels = new Pixels(3, 1, [100, 100, 100, 255, 100, 100, 100, 255, 100, 100, 100, 255]);
        var layer = new Layer("photo", "Photo", LayerKind.Raster) { Pixels = pixels, Transform = new(4, 2) };
        var doc = new Document("test", 12, 6)
        {
            Layers = [layer], Selection = new(4, 2, 3, 1),
            SelectionMask = new(new(4, 2, 3, 1), [255, 128, 0], Soft: true)
        };
        var changed = new CommandEngine(renderer).Preview(doc,
            Command.Of("layer.filter", new Effect("adjustment", EffectKind.Opacity, A: 0), layer.Id));
        var result = changed.Layers.Single().Pixels!;
        Assert.Equal(0, result.Rgba[3]);
        Assert.InRange(result.Rgba[7], 126, 127);
        Assert.Equal(255, result.Rgba[11]);
    }

    [Fact]
    public async Task MaskAdjustmentEditsMaskWithoutAddingAnEffect()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 4, 2)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Art", LayerKind.Raster)));
        engine.Execute(Command.Of("mask.paste", new AlphaMask(2, 1, [100, 200]), "art"));
        await engine.ExecuteAdjustmentAsync(new Effect("adjustment", EffectKind.Opacity, A: .5), "art", mask: true);
        var layer = engine.Current!.Layers.Single();
        Assert.Empty(layer.Effects);
        Assert.Equal(new byte[] { 50, 100 }, layer.Mask!.Alpha);
    }
}
