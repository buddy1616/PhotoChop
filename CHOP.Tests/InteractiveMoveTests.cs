using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class InteractiveMoveTests
{
    [Fact]
    public void MovingSelectedPixelsTightensTheMarqueeBeforeTranslation()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        byte[] rgba = [255, 0, 0, 255, 255, 0, 0, 255];
        var layer = new Layer("art", "Art", LayerKind.Raster)
            { Pixels = new(2, 1, rgba), RasterX = 4, RasterY = 5 };
        var doc = new Document("test", 32, 32) { Layers = [layer], Selection = new Area(1, 1, 20, 20) };
        var moved = engine.Preview(doc, Command.Of("layer.moveSelection", new PointD(3, 2), layer.Id));
        Assert.Equal(new Area(4, 5, 2, 1), moved.Floating!.Source);
        Assert.Equal(new Area(7, 7, 2, 1), moved.Selection);
        var nudged = engine.Preview(moved, Command.Of("layer.moveSelection", new PointD(1, 0), layer.Id));
        Assert.Equal(new Area(8, 7, 2, 1), nudged.Selection);
        Assert.Equal(rgba, renderer.Composite(nudged).Rgba.AsSpan((7 * 32 + 8) * 4, 8).ToArray());
    }

    [Theory]
    [InlineData("layer.moveContent", "base")]
    [InlineData("layer.moveContent", "clip")]
    [InlineData("mask.move", "base")]
    [InlineData("mask.move", "clip")]
    public void MovingLayersOrMasksReleasesAffectedClipping(string command, string id)
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        Layer Make(string layerId, bool clipped = false) => new(layerId, layerId, LayerKind.Raster)
        {
            Pixels = new(2, 2, Enumerable.Repeat(byte.MaxValue, 16).ToArray()),
            Mask = new(2, 2, [255, 255, 255, 255]), Clipped = clipped
        };
        var doc = new Document("test", 16, 16)
        {
            Layers = [Make("base"), Make("clip", true), Make("upper", true), Make("other"), Make("unrelated", true)]
        };
        var moved = engine.Preview(doc, Command.Of(command, new PointD(1, 1), id));
        Assert.False(moved.Layers[1].Clipped);
        Assert.False(moved.Layers[2].Clipped);
        Assert.True(moved.Layers[4].Clipped);
        Assert.True(doc.Layers[1].Clipped);
    }

    [Fact]
    public void MovingAndTransformingTextPreservesEditingAndEffects()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 64, 64)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Text", LayerKind.Text)));
        engine.Execute(Command.Of("layer.text", new TextArgs("Editable", "Arial", 12, "#FFFFFFFF"), "art"));
        engine.Execute(Command.Of("effect.add", new Effect("ink", EffectKind.ColorOverlay, Ink: "#FFFF0000"), "art"));
        engine.Execute(Command.Of("layer.moveContent", new PointD(5, 7), "art"));
        var moved = engine.Current!.Layers.Single();
        Assert.Equal(new Placement(5, 7), moved.Placement);
        engine.Execute(Command.Of("layer.warpPixels", new WarpArgs(SpatialKind.Rotate, new(0, 0, 32, 16),
            [new(16, 0), new(16, 32), new(0, 32), new(0, 0)]), "art"));
        var transformed = engine.Current!.Layers.Single();
        Assert.Equal(LayerKind.Text, transformed.Kind);
        Assert.NotNull(transformed.Transform.Warp);
        Assert.Null(transformed.Pixels);
        Assert.Equal("Editable", transformed.Text);
        Assert.Equal(moved.Effects, transformed.Effects);
    }

    [Fact]
    public void DraggingIrregularFloatingPixelsKeepsSourceAndMatchesTraditionalMoveOnCommit()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var original = RenderBenchmarkWorkload.CreateDocument(96, 80);
        var layer = original.Layers[1] with { Effects = [] };
        var doc = original with { Layers = [original.Layers[0], layer] };
        doc = engine.Preview(doc, Command.Of("selection.lasso", new LassoArgs([new(10, 9), new(36, 10),
            new(23, 39), new(10, 26)], SelectionMode.Replace)));
        var cut = Assert.IsType<FloatingMovePreview>(renderer.PrepareFloatingMove(doc, layer.Id));
        var moved = engine.Preview(doc, Command.Of("layer.moveSelection", new PointD(14, 5), layer.Id));
        Assert.Same(doc.SelectionMask!.Bits, moved.SelectionMask!.Bits);
        var again = engine.Preview(moved, Command.Of("layer.moveSelection", new PointD(-2, 7), layer.Id));
        Assert.Same(doc.Layers, again.Layers);
        Assert.Same(cut.Content, renderer.PrepareFloatingMove(again, layer.Id)!.Content);
        var expected = renderer.MoveSelection(doc, layer, doc.Selection!.Value, 12, 12)!;
        var committed = renderer.ResolveFloating(again);
        Assert.Null(committed.Floating);
        Assert.Equal(renderer.Composite(doc.ReplaceLayer(layer.Id, expected)).Rgba, renderer.Composite(committed).Rgba);
    }

    [Fact]
    public void RasterTransformKeepsOriginalTransformAndLayerCanPaintBeyondScaledArtwork()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 64, 64, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Art", LayerKind.Raster)));
        engine.Execute(Command.Of("layer.paintStroke", new StrokeArgs([new(15, 15), new(39, 39)], 8, 1, 1, "#FFFF0000", false), "art"));
        engine.Execute(Command.Of("layer.warpPixels", new WarpArgs(SpatialKind.Scale, new(0, 0, 64, 64),
            [new(0, 0), new(32, 0), new(32, 32), new(0, 32)]), "art"));
        Assert.Equal(new Transform(), engine.Current!.Layers.Single(layer => layer.Id == "art").Transform);
        engine.Execute(Command.Of("layer.paintStroke", new StrokeArgs([new(52, 52), new(56, 56)], 6, 1, 1, "#FF00FF00", false), "art"));
        var composed = renderer.Composite(engine.Current!);
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, composed.Rgba.AsSpan((53 * 64 + 53) * 4, 4).ToArray());
    }
}
