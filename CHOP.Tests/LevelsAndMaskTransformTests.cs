using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class LevelsAndMaskTransformTests
{
    [Fact]
    public async Task LevelsAsyncCommitsSelected16BitPixelsAndSupportsUndo()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var source = new Pixels(2, 1, [100, 100, 100, 128, 100, 100, 100, 255]);
        engine.Execute(Command.Of("document.importImage", new ImageImportArgs("photo", "Photo", Data: renderer.EncodePng(source))));
        engine.Execute(Command.Of("document.selection", new Area(0, 0, 1, 1)));
        var before = engine.Current!.Layers.Single().Pixels!;
        await engine.ExecuteLevelsAsync(new LevelsArgs(InputBlack: 50, InputWhite: 150, Channel: LevelsChannel.Red), "photo");
        var result = engine.Current!.Layers.Single().Pixels!;
        Assert.Equal(new byte[] { 128, 100, 100, 128, 100, 100, 100, 255 }, result.Rgba);
        Assert.Equal(ChannelDepth.Bit16, result.Native!.Settings.Depth);
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Same(before, engine.Current!.Layers.Single().Pixels);
    }

    [Fact]
    public void LevelsUpdatesSelectedChannelAndPreservesAlphaAndUnselectedPixels()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("levels", 2, 1)));
        var image = new Pixels(2, 1, [100, 100, 100, 128, 100, 100, 100, 255]);
        engine.Execute(Command.Of("layer.pastePixels", new PastePixelsArgs("ink", "Ink", renderer.EncodePng(image))));
        engine.Execute(Command.Of("document.selection", new Area(0, 0, 1, 1)));
        engine.Execute(Command.Of("layer.levels",
            new LevelsArgs(InputBlack: 50, InputWhite: 150, Channel: LevelsChannel.Red), "ink"));
        Assert.Equal(new byte[] { 128, 100, 100, 128, 100, 100, 100, 255 }, engine.Current!.Layers.Single().Pixels!.Rgba);
    }

    [Fact]
    public async Task MaskWarpMovesSelectedPixelsAndLevelsAdjustsTheMovedMask()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("mask", 8, 4)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("ink", "Editable Text", LayerKind.Text, Transform: new(1, 0))));
        engine.Execute(Command.Of("mask.paste", new AlphaMask(3, 1, [0, 128, 255]), "ink"));
        engine.Execute(Command.Of("document.selection", new Area(1, 0, 1, 1)));
        var before = engine.Current!.Layers.Single();
        await engine.ExecuteTransformAsync(Command.Of("mask.warp", new WarpArgs(SpatialKind.FreeTransform,
            new(1, 0, 1, 1), [new(4, 0), new(5, 0), new(5, 1), new(4, 1)]), "ink"));

        var doc = engine.Current!;
        var layer = doc.Layers.Single();
        Assert.Equal(before, layer with { Mask = before.Mask });
        Assert.Equal(new Area(4, 0, 1, 1), doc.Selection);
        Assert.Equal(255, renderer.SampleMask(doc, layer, 1, 0));
        Assert.Equal(128, renderer.SampleMask(doc, layer, 2, 0));
        Assert.Equal(0, renderer.SampleMask(doc, layer, 4, 0));

        engine.Execute(Command.Of("mask.levels", new LevelsArgs(OutputBlack: 64), "ink"));
        doc = engine.Current!;
        Assert.Equal(64, renderer.SampleMask(doc, doc.Layers.Single(), 4, 0));
        Assert.Equal(128, renderer.SampleMask(doc, doc.Layers.Single(), 2, 0));
    }
}
