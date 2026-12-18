using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class InteractiveMoveTests
{
    [Theory]
    [InlineData("layer.warp")]
    [InlineData("layer.warpPixels")]
    public void GroupTransformPreservesNestedLayersAndRendersTheirTransformedContents(string command)
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var raster = new Layer("red", "Red", LayerKind.Raster)
        {
            Pixels = new(2, 2, [255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255]),
            RasterX = -4, RasterY = 2
        };
        var text = new Layer("text", "Editable", LayerKind.Text) { Text = "Editable", Visible = false };
        var inner = new Layer("inner", "Inner", LayerKind.Group) { Children = [raster, text] };
        var group = new Layer("outer", "Outer", LayerKind.Group) { Children = [inner] };
        var doc = new Document("test", 32, 32) { Layers = [group], Selection = new Area(0, 0, 2, 2) };
        var moved = engine.Preview(doc, Command.Of(command, new WarpArgs(SpatialKind.FreeTransform, new(0, 0, 16, 16),
            [new(8, 4), new(24, 4), new(24, 20), new(8, 20)]), group.Id));
        var transformed = Assert.Single(moved.Layers);
        Assert.Equal(LayerKind.Group, transformed.Kind);
        Assert.Same(inner, Assert.Single(transformed.Children));
        Assert.Same(raster, transformed.Children[0].Children[0]);
        Assert.Same(text, transformed.Children[0].Children[1]);
        Assert.Equal(doc.Selection, moved.Selection);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, renderer.Composite(moved).Rgba.AsSpan((6 * 32 + 4) * 4, 4).ToArray());
    }

    [Fact]
    public void PreparingSparseRasterForTransformUsesCompactPixels()
    {
        var renderer = new SkiaRenderer();
        byte[] rgba = new byte[32 * 32 * 4];
        rgba[(8 * 32 + 10) * 4 + 3] = 255;
        var layer = new Layer("art", "Art", LayerKind.Raster)
        {
            Pixels = new(32, 32, rgba), Transform = new(ScaleX: 2, ScaleY: 2)
        };
        var doc = new Document("test", 128, 128) { Layers = [layer] };
        var compact = renderer.PrepareRasterEditing(doc, layer, compact: true);
        Assert.InRange(compact.Pixels!.Width, 2, 6);
        Assert.InRange(compact.Pixels.Height, 2, 6);
        var full = renderer.PrepareRasterEditing(doc, layer);
        Assert.Equal(renderer.Composite(doc with { Layers = [full] }).Rgba,
            renderer.Composite(doc with { Layers = [compact] }).Rgba);
    }

    [Fact]
    public void MovingAnAffineRasterReusesTheSourceAndLeavesTheLayerTransformEditable()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var pixels = new Pixels(1, 1, [255, 0, 0, 255]);
        var layer = new Layer("art", "Art", LayerKind.Raster)
        {
            Pixels = pixels, Transform = new(2, 3, ScaleX: 4, ScaleY: 3)
        };
        var doc = new Document("test", 32, 32) { Layers = [layer] };
        var moved = engine.Preview(doc, Command.Of("layer.moveContent", new PointD(5, 7), layer.Id));
        Assert.Same(pixels, moved.Layers.Single().Pixels);
        Assert.Equal(layer.Transform, moved.Layers.Single().Transform);
        var frame = renderer.Composite(moved);
        Assert.Equal(0, frame.Rgba[(4 * 32 + 4) * 4 + 3]);
        Assert.Equal(255, frame.Rgba[(11 * 32 + 8) * 4 + 3]);
    }

    [Fact]
    public void MovingSelectionOutlinesPartialAlphaAndLeavesTransparentHolesUnselected()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var layer = new Layer("art", "Art", LayerKind.Raster)
        {
            Pixels = new(3, 1, [255, 0, 0, 255, 0, 0, 0, 0, 255, 0, 0, 128])
        };
        var doc = new Document("test", 12, 8) { Layers = [layer], Selection = new Area(0, 0, 5, 4) };
        var moved = engine.Preview(doc, Command.Of("layer.moveSelection", new PointD(4, 2), layer.Id));
        Assert.Equal(new Area(4, 2, 3, 1), moved.Selection);
        Assert.Equal(255, moved.SelectionAmount(4, 2));
        Assert.Equal(0, moved.SelectionAmount(5, 2));
        Assert.Equal(128, moved.SelectionAmount(6, 2));
        var committed = renderer.Composite(renderer.ResolveFloating(moved));
        Assert.Equal(0, committed.Rgba[3]);
        Assert.Equal(128, committed.Rgba[(2 * 12 + 6) * 4 + 3]);
    }

    [Fact]
    public void NewLayerCanBeInsertedAboveTheSelectedSibling()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 32, 32)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("group", "Group", LayerKind.Group)));
        foreach (string id in new[] { "selected", "top" })
            engine.Execute(Command.Of("layer.create", new LayerArgs(id, id, LayerKind.Raster, Parent: "group")));
        engine.Execute(Command.Of("layer.create", new LayerArgs("new-layer", "New", LayerKind.Raster,
            Parent: "group", Before: "top")));
        Assert.Equal(new[] { "selected", "new-layer", "top" }, engine.Current!.Layers[0].Children.Select(layer => layer.Id));
    }

    [Fact]
    public void SharedTransformUsesCanvasCoordinatesAndSkipsChildrenOfSelectedGroups()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var pixels = new Pixels(1, 1, [255, 0, 0, 255]);
        var child = new Layer("child", "Child", LayerKind.Raster) { Pixels = pixels };
        var other = new Layer("other", "Other", LayerKind.Raster) { Pixels = pixels };
        var group = new Layer("group", "Group", LayerKind.Group) { Children = [child], Transform = new(5, 10) };
        var parent = new Layer("parent", "Parent", LayerKind.Group)
        { Children = [other], Transform = new(20, 12, 2, 2) };
        var doc = new Document("test", 96, 96) { Layers = [group, parent], Selection = new Area(1, 2, 4, 6) };
        var warp = new WarpArgs(SpatialKind.FreeTransform, new(0, 0, 32, 32),
            [new(4, 8), new(68, 8), new(68, 72), new(4, 72)]);
        var moved = engine.Preview(doc, Command.Of("layers.warp", new LayerWarpBatch(["group", "child", "other"], warp)));
        Assert.Same(child, moved.Layers[0].Children[0]);
        Assert.Same(pixels, moved.Layers[1].Children[0].Pixels);
        Assert.Equal(doc.Selection, moved.Selection);
        foreach (string id in new[] { "child", "other" })
        {
            var before = SkiaRenderer.WorldMatrix(doc.Layers, id, SkiaSharp.SKMatrix.Identity)!.Value.MapPoint(0, 0);
            var after = SkiaRenderer.WorldMatrix(moved.Layers, id, SkiaSharp.SKMatrix.Identity)!.Value.MapPoint(0, 0);
            Assert.Equal(4 + 2 * before.X, after.X, 5);
            Assert.Equal(8 + 2 * before.Y, after.Y, 5);
        }
    }

    [Fact]
    public void CloudsAreSeededSelectionAwareAndSupportDifference()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        var raster = new Layer("source", "Source", LayerKind.Raster)
        { Pixels = new(16, 16, Enumerable.Repeat(byte.MaxValue, 16 * 16 * 4).ToArray()) };
        var doc = new Document("test", 16, 16)
        { Color = PixelBuffer.Rgba8, Layers = [raster], Selection = new Area(2, 2, 10, 10) };
        var options = new CloudsArgs("#FFFFFFFF", "#FF000000", CloudAlgorithm.Gradient, 42, 8, 3);
        byte[] Render(CloudsArgs args) => renderer.Composite(engine.Preview(doc, Command.Of("layer.clouds", args, raster.Id))).Rgba;
        var normal = Render(options);
        Assert.Equal(normal, Render(options));
        Assert.False(normal.SequenceEqual(Render(options with { Algorithm = CloudAlgorithm.Value })));
        var difference = Render(options with { Difference = true });
        int selected = (3 * 16 + 3) * 4;
        Assert.InRange(normal[selected] + difference[selected], 254, 256);
        Assert.Equal(255, normal[0]);
        Assert.Equal(255, difference[0]);
    }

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
        Assert.Same(doc.SelectionMask!.Bits, moved.Floating!.Mask!.Bits);
        Assert.NotNull(moved.SelectionMask);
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
