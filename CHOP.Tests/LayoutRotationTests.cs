using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class LayoutRotationTests
{
    [Fact]
    public void RotationUsesObjectCenter()
    {
        var layer = new Layer("object", "Desk", LayerKind.Rectangle)
        {
            Layout = new(3, 2), Width = 30, Height = 20, Transform = new(20, 30, Rotation: 18)
        };
        var before = layer.Transform.NativeMatrix().Map(15, 10);
        var rotated = LayoutGeometry.RotateAroundCenter(layer, 45);
        var after = rotated.NativeMatrix().Map(15, 10);
        Assert.Equal(63, rotated.Rotation);
        Assert.Equal(before.X, after.X, 8);
        Assert.Equal(before.Y, after.Y, 8);
    }

    [Fact]
    public void SnappingFindsTheMiddleOfAnAngledEdge()
    {
        PointD[] stationary = [new(0, 0), new(10, 10), new(0, 20), new(-10, 10)];
        PointD[] moving = [new(7, 5), new(8, 5), new(8, 4), new(7, 4)];
        var correction = LayoutGeometry.SnapEdges(moving, stationary, 2);
        Assert.Equal(-1, correction.X, 8);
        Assert.Equal(1, correction.Y, 8);
        Assert.Equal(default, LayoutGeometry.SnapEdges(moving, stationary, 1));
    }

    [Fact]
    public void LabelRemainsUprightWhenObjectRotatesAndCanFaceLeft()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 208, 208, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layout.createGroup", new LayoutLayerArgs("room", "Room", new(20, 20, Fill: "#00000000", StrokeWidth: 0))));
        engine.Execute(Command.Of("layout.createObject", new LayoutLayerArgs("label", "Layout Label",
            new(10, 10, Fill: "#00000000", StrokeWidth: 0, Label: "DESKLABEL"), "room")));
        engine.Execute(Command.Of("layer.move", new PointD(42, 42), "label"));
        var item = engine.Current!.AllLayers().Single(layer => layer.Id == "label");
        var upright = AlphaBounds(renderer.Composite(engine.Current!));
        engine.Execute(Command.Of("layer.transform", LayoutGeometry.RotateAroundCenter(item, 90), "label"));
        var rotated = AlphaBounds(renderer.Composite(engine.Current!));
        Assert.True(upright.Width > upright.Height * 2);
        Assert.True(rotated.Width > rotated.Height * 2);
        engine.Execute(Command.Of("layout.update", item.Layout! with { LabelOrientation = LayoutLabelOrientation.Left }, "label"));
        var left = AlphaBounds(renderer.Composite(engine.Current!));
        Assert.True(left.Height > left.Width * 2);
    }

    [Fact]
    public void FasterWholeRasterRotationMatchesGeneralPixelTransform()
    {
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var source = new byte[32 * 20 * 4];
        var generator = new Random(42);
        generator.NextBytes(source);
        var layer = new Layer("a", "Art", LayerKind.Raster) { Pixels = new(32, 20, source), RasterX = 8, RasterY = 14 };
        var bounds = new Area(8, 14, 32, 20);
        var document = new Document("d", 80, 80) { Layers = [layer], Color = PixelBuffer.Rgba8, Selection = bounds };
        double angle = 32 * Math.PI / 180, c = Math.Cos(angle), s = Math.Sin(angle);
        var transform = new Projective(c, -s, 20, s, c, 1);
        var fast = renderer.TransformPixels(document, layer, bounds, transform)!;
        var general = renderer.TransformPixels(document with
        {
            SelectionMask = new(bounds, Enumerable.Repeat((byte)255, bounds.Width * bounds.Height).ToArray())
        }, layer, bounds, transform)!;
        Assert.Equal((general.X, general.Y), (fast.X, fast.Y));
        Assert.Equal(general.Pixels.Rgba, fast.Pixels.Rgba);
        Assert.Contains(renderer.Diagnostics.Snapshot().Metrics, metric => metric.Name == "Whole raster pixel transform");
    }

    [Fact]
    public async Task FreeTransformScalesLayoutWithoutBakingItsObjects()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 200, 150)));
        engine.Execute(Command.Of("layout.createGroup", new LayoutLayerArgs("room", "Room", new(20, 15))));
        engine.Execute(Command.Of("layout.createObject", new LayoutLayerArgs("desk", "Desk", new(4, 2), "room")));
        var room = engine.Current!.AllLayers().Single(layer => layer.Id == "room");
        var source = new Area(0, 0, 200, 150);
        WarpArgs warp = new(SpatialKind.FreeTransform, source, [new(10, 20), new(110, 20), new(110, 95), new(10, 95)]);
        var command = Command.Of("layer.warp", warp, room.Id);

        var draft = engine.Preview(command);
        Assert.Same(room, engine.Current.AllLayers().Single(layer => layer.Id == room.Id));
        await engine.ExecuteTransformAsync(command);
        var transformed = engine.Current.AllLayers().Single(layer => layer.Id == room.Id);
        Assert.True(transformed.IsLayoutGroup);
        Assert.Same(room.Children, transformed.Children);
        Assert.Equal(draft.AllLayers().Single(layer => layer.Id == room.Id).Transform, transformed.Transform);
        Assert.Equal(new Projective(.5, 0, 10, 0, .5, 20), transformed.Transform.Warp);

        var stretched = warp with { Corners = [new(10, 20), new(110, 20), new(110, 120), new(10, 120)] };
        Assert.Throws<InvalidDataException>(() => engine.Preview(Command.Of("layer.warp", stretched, room.Id)));
    }

    [Fact]
    public void CompositedRotationPreviewClearsTheOriginalPosition()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 64, 48, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Art", LayerKind.Raster)));
        engine.Execute(Command.Of("layer.paintStroke",
            new StrokeArgs([new(8, 8), new(14, 8)], 4, 1, 1, "#FFFF0000", false), "art"));
        engine.Execute(Command.Of("layer.create", new LayerArgs("above", "Above", LayerKind.Raster)));
        var doc = engine.Current!;
        var source = new Area(0, 0, 20, 20);
        Assert.Null(renderer.PrepareFloatingMove(doc with { Selection = source }, "art"));
        WarpArgs args = new(SpatialKind.Rotate, source, [new(40, 15), new(40, 35), new(20, 35), new(20, 15)]);
        var preview = engine.Preview(doc, Command.Of("layer.warpPixels", args, "art"));
        var rendered = renderer.Composite(preview);
        byte AlphaAt(int x, int y) => rendered.Rgba[(y * rendered.Width + x) * 4 + 3];
        Assert.Equal(0, AlphaAt(8, 8));
        Assert.Equal(255, AlphaAt(31, 23));
        Assert.Same(doc, engine.Current);
    }

    private static Area AlphaBounds(Pixels pixels)
    {
        int left = pixels.Width, top = pixels.Height, right = -1, bottom = -1;
        for (int y = 0; y < pixels.Height; y++)
        for (int x = 0; x < pixels.Width; x++)
        {
            if (pixels.Rgba[(y * pixels.Width + x) * 4 + 3] < 128) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
        }
        return new(left, top, right - left + 1, bottom - top + 1);
    }
}
