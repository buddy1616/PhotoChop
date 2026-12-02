using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class LayoutShapesAndMoveTests
{
    [Fact]
    public void MovingRasterContentKeepsTransformAndAllowsPaintingAtOriginalLocation()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("d", 80, 64, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("r", "Art", LayerKind.Raster)));
        engine.Execute(Command.Of("layer.paintStroke", new StrokeArgs([new(8, 10), new(12, 10)], 4, 1, 1, "#FFFF0000", false), "r"));
        var before = engine.Current!.Layers.Single();
        engine.Execute(Command.Of("layer.moveContent", new PointD(16, 9), "r"));
        var moved = engine.Current!.Layers.Single();
        Assert.Same(before.Pixels, moved.Pixels);
        Assert.Equal(before.Transform, moved.Transform);
        Assert.Equal(before.Placement, moved.Placement);
        Assert.Equal(before.RasterX + 16, moved.RasterX);
        Assert.Equal(before.RasterY + 9, moved.RasterY);
        engine.Execute(Command.Of("layer.paintStroke", new StrokeArgs([new(8, 10), new(12, 10)], 4, 1, 1, "#FF00FF00", false), "r"));
        var rgba = renderer.Composite(engine.Current!).Rgba;
        Assert.Equal(255, rgba[(10 * 80 + 10) * 4 + 1]);
        Assert.Equal(255, rgba[(19 * 80 + 26) * 4]);
    }

    [Fact]
    public void RoundedShapesAndLayoutBuffersRenderOnBothSidesOfTheLayerBoundary()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("d", 204, 204, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layout.createGroup", new LayoutLayerArgs("layout", "Layout",
            new(20, 20, Fill: "#00000000", StrokeWidth: 0, Shape: LayoutShape.Circle))));
        engine.Execute(Command.Of("layout.createObject", new LayoutLayerArgs("sofa", "Sofa",
            new(4, 4, Fill: "#FFFF0000", StrokeWidth: 0, Shape: LayoutShape.RoundedRectangle, CornerRadius: 1,
                BufferEnabled: true, BufferRadius: 1), "layout")));
        engine.Execute(Command.Of("layer.move", new PointD(70, 70), "sofa"));
        var doc = engine.Current!;
        var group = doc.Layers.Single(layer => layer.Id == "layout");
        var item = group.Children.Single();
        int x = (int)(group.Transform.X + item.Transform.X);
        int y = (int)(group.Transform.Y + item.Transform.Y);
        var pixels = renderer.Composite(doc);
        byte Alpha(int px, int py) => pixels.Rgba[(py * pixels.Width + px) * 4 + 3];
        Assert.Equal(255, Alpha(x + item.Width / 2, y + item.Height / 2));
        Assert.InRange(Alpha(x - 5, y + item.Height / 2), 126, 129);
        var saved = item.Layout! with { BufferEnabled = false };
        engine.Execute(Command.Of("layout.update", saved, item.Id));
        pixels = renderer.Composite(engine.Current!);
        Assert.Equal(0, Alpha(x - 5, y + item.Height / 2));
        Assert.Equal(0, Alpha(x, y));
        Assert.Equal(24, LayoutSettings.ConvertLength(2, LayoutUnit.Feet, LayoutUnit.Inches));
    }

    [Fact]
    public void RegularRoundedRectangleRetainsRadiusInLayerState()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("d", 80, 64, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("r", "Track", LayerKind.Rectangle, Width: 40, Height: 18, CornerRadius: 8)));
        Assert.Equal(8, engine.Current!.Layers.Single().CornerRadius);
    }
}
