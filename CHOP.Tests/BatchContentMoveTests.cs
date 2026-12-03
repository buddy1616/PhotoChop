using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class BatchContentMoveTests
{
    [Fact]
    public void MovesMultipleRastersInOneUndoableOperation()
    {
        var engine = CreateDocument();
        AddRaster(engine, "a");
        AddRaster(engine, "b");
        var before = engine.Current!;
        engine.Execute(Command.Of("layers.moveContent", new ContentMove(["a", "b"], new(1, -1))));
        var after = engine.Current!;
        Assert.All(after.Layers, layer =>
        {
            var original = before.Layers.Single(item => item.Id == layer.Id);
            Assert.Same(original.Pixels, layer.Pixels);
            Assert.Equal(original.RasterX + 1, layer.RasterX);
            Assert.Equal(original.RasterY - 1, layer.RasterY);
        });
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Same(before, engine.Current);
    }

    [Fact]
    public void ASelectedGroupMovesItsSelectedChildrenExactlyOnce()
    {
        var engine = CreateDocument();
        engine.Execute(Command.Of("layer.create", new LayerArgs("group", "Group", LayerKind.Group)));
        AddRaster(engine, "child", "group");
        var before = engine.Current!.Layers.Single();
        engine.Execute(Command.Of("layers.moveContent", new ContentMove(["group", "child"], new(2, 4))));
        var after = engine.Current!.Layers.Single();
        Assert.Equal(LayerKind.Group, after.Kind);
        Assert.Same(before.Children.Single(), after.Children.Single());
        Assert.Equal(new Placement(2, 4), after.Placement);
    }

    [Fact]
    public void ASelectedPuppetParentMovesItsSelectedJointOnlyOnce()
    {
        var engine = PuppetTests.Assembly(new SkiaRenderer());
        var before = engine.Current!.AllLayers().Single(layer => layer.Id == "hand").PuppetPart!;
        engine.Execute(Command.Of("layers.moveContent", new ContentMove(["arm", "hand"], new(1, 0))));
        var puppet = engine.Current!.AllLayers().Single(layer => layer.Id == "rig");
        Assert.Equal(new PointD(1, 0), puppet.Children.Single(layer => layer.Id == "arm").PuppetPart!.Joint.Position);
        Assert.Equal(before.Joint, puppet.Children.Single(layer => layer.Id == "hand").PuppetPart!.Joint);
    }

    [Fact]
    public void ABlockedLayerPreventsPartialMovement()
    {
        var engine = CreateDocument();
        AddRaster(engine, "a");
        AddRaster(engine, "b");
        engine.Execute(Command.Of("layer.lock", true, "b"));
        var before = engine.Current!;
        Assert.Throws<InvalidDataException>(() => engine.Execute(Command.Of("layers.moveContent",
            new ContentMove(["a", "b"], new(10, 0)))));
        Assert.Same(before, engine.Current);
    }

    private static CommandEngine CreateDocument()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 30, 30, Color: PixelBuffer.Rgba8)));
        return engine;
    }

    private static void AddRaster(CommandEngine engine, string id, string? parent = null)
    {
        engine.Execute(Command.Of("layer.create", new LayerArgs(id, id, LayerKind.Raster, parent)));
        engine.Execute(Command.Of("layer.paintStroke", new StrokeArgs([new(10, 12)], 3, 1, 1, "#FFFF0000", false), id));
    }
}
