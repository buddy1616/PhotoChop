using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class LayoutLayerTests
{
    [Fact]
    public void LayoutUsesCommonPhysicalScaleAndConstrainsMovesAndRotations()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("layout", 404, 304, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layout.createGroup", new LayoutLayerArgs("room", "Room", new(20, 15))));
        engine.Execute(Command.Of("layout.createObject", new LayoutLayerArgs("desk", "Desk",
            new(60, 30, LayoutUnit.Inches, Label: "Standing desk"), "room")));
        var original = engine.Current!.Layers.Single(layer => layer.Id == "room");
        Assert.Equal((400, 300), (original.Width, original.Height));
        Assert.Equal((100, 50), (original.Children[0].Width, original.Children[0].Height));

        engine.Execute(Command.Of("layer.move", new PointD(1000, 1000), "desk"));
        var moved = engine.Current!.AllLayers().Single(layer => layer.Id == "desk");
        Assert.Equal((300, 250), (moved.Transform.X, moved.Transform.Y));
        engine.Execute(Command.Of("layer.transform", moved.Transform with { Rotation = 90 }, "desk"));
        var rotated = engine.Current!.AllLayers().Single(layer => layer.Id == "desk");
        Assert.Equal(200, rotated.Transform.Y, 6);
        Assert.Equal(90, rotated.Transform.Rotation);
        Assert.Throws<InvalidDataException>(() => engine.Execute(Command.Of("layer.create",
            new LayerArgs("raster", "Raster", LayerKind.Raster, Parent: "room"))));
        Assert.Throws<InvalidDataException>(() => engine.Execute(Command.Of("layout.createObject",
            new LayoutLayerArgs("oversize", "Oversize", new(200, 100), "room"))));
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Equal(moved, engine.Current!.AllLayers().Single(layer => layer.Id == "desk"));
    }

    [Fact]
    public void InteractiveWarpCommandRotatesLayoutObjectsAroundTheChosenOrigin()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("layout", 404, 304, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layout.createGroup", new LayoutLayerArgs("room", "Room", new(20, 15))));
        engine.Execute(Command.Of("layout.createObject", new LayoutLayerArgs("desk", "Desk", new(4, 2), "room")));
        engine.Execute(Command.Of("layer.move", new PointD(100, 100), "desk"));
        var room = engine.Current!.Layers.Single(item => item.Id == "room");
        var desk = room.Children[0];
        int left = (int)(room.Transform.X + desk.Transform.X), top = (int)(room.Transform.Y + desk.Transform.Y);
        int width = desk.Width, height = desk.Height;
        double cx = left + width / 2d, cy = top + height / 2d;
        double angle = 5 * Math.PI / 180;
        PointD Rotate(double x, double y) => new(cx + (x - cx) * Math.Cos(angle) - (y - cy) * Math.Sin(angle),
            cy + (x - cx) * Math.Sin(angle) + (y - cy) * Math.Cos(angle));
        engine.Execute(Command.Of("layer.warp", new WarpArgs(SpatialKind.Rotate, new(left, top, width, height),
            [Rotate(left, top), Rotate(left + width, top), Rotate(left + width, top + height), Rotate(left, top + height)]), "desk"));
        var transformed = engine.Current!.AllLayers().Single(item => item.Id == "desk").Transform;
        Assert.Equal(5, transformed.Rotation, 6);
        Assert.NotEqual(desk.Transform.X, transformed.X);
    }

    [Fact]
    public void LayoutAppearanceAndMembershipRoundTrip()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("layout", 204, 154, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layout.createGroup", new LayoutLayerArgs("room", "Room",
            new(20, 15, Fill: "#FF123456", Stroke: "#FF000000"))));
        engine.Execute(Command.Of("layout.createObject", new LayoutLayerArgs("table", "Table",
            new(5, 5, Fill: "#FFAABBCC", Label: "Table", Shape: LayoutShape.Circle), "room")));
        var document = engine.Current!;
        var pixels = renderer.Composite(document);
        Assert.Equal(new byte[] { 0x12, 0x34, 0x56, 0xff }, pixels.Rgba.AsSpan((100 * pixels.Width + 100) * 4, 4).ToArray());
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, document);
            var restored = ProjectFile.Open(path);
            var table = restored.AllLayers().Single(layer => layer.Id == "table");
            Assert.True(table.IsLayoutObject);
            Assert.Equal(LayoutShape.Circle, table.Layout!.Shape);
            Assert.Equal("Table", table.Layout.Label);
            Assert.Equal(pixels.Rgba, renderer.Composite(restored).Rgba);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MoveGhostPreservesSourceBoundsWhenDownsampled()
    {
        var renderer = new SkiaRenderer();
        byte[] pixels = new byte[1024 * 32 * 4];
        pixels[(8 * 1024 + 31) * 4 + 3] = 255;
        pixels[(18 * 1024 + 991) * 4 + 3] = 255;
        var layer = new Layer("art", "Art", LayerKind.Raster) { Pixels = new(1024, 32, pixels), Transform = new(5, 11) };
        var document = new Document("move", 1100, 60) { Layers = [layer] };
        var ghost = renderer.MoveGhost(document, layer)!.Value;
        Assert.Equal(768, ghost.Pixels.Width);
        Assert.Equal(36, ghost.Bounds.Left);
        Assert.Equal(997, ghost.Bounds.Right);
        Assert.Equal(19, ghost.Bounds.Top);
        Assert.Equal(30, ghost.Bounds.Bottom);
    }
}
