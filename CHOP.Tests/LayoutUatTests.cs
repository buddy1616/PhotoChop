using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class LayoutUatTests
{
    private static CommandEngine Room(SkiaRenderer renderer)
    {
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("layout", 404, 304, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layout.createGroup", new LayoutLayerArgs("room", "Layout",
            new(20, 15, StrokeWidth: 2, Shadow: new(X: 11, Y: -7, Blur: 4)))));
        return engine;
    }

    [Fact]
    public void CropIncludesOutsideStrokeAndRejectsDistortedScaling()
    {
        var engine = Room(new());
        var room = engine.Current!.Layers.Single(item => item.Id == "room");
        Assert.Throws<InvalidDataException>(() => engine.Execute(Command.Of("layer.scale", new ScaleArgs(1, 2), room.Id)));
        engine.Execute(Command.Of("layout.crop", 0, room.Id));
        var cropped = engine.Current!;
        double stroke = room.Layout!.StrokeWidth;
        Assert.Equal((int)Math.Ceiling(room.Transform.X + room.Width + stroke) - (int)Math.Floor(room.Transform.X - stroke), cropped.Width);
        Assert.Equal((int)Math.Ceiling(room.Transform.Y + room.Height + stroke) - (int)Math.Floor(room.Transform.Y - stroke), cropped.Height);
        Assert.True(cropped.Layers.Single(item => item.Id == room.Id).IsLayoutGroup);
    }

    [Fact]
    public void LineHandlesAndLabelChangesAreScriptable()
    {
        var engine = Room(new());
        engine.Execute(Command.Of("layout.createObject", new LayoutLayerArgs("line", "Line",
            new(3, 1, Shape: LayoutShape.Line, Label: "Wall"), "room")));
        engine.Execute(Command.Of("layout.line", new LayoutLineArgs(new(60, 50), new(150, 70)), "line"));
        var line = engine.Current!.AllLayers().Single(item => item.Id == "line");
        var centerLine = line.Transform.NativeMatrix();
        var start = centerLine.Map(0, line.Height / 2d);
        var end = centerLine.Map(line.Width, line.Height / 2d);
        Assert.Equal(60, start.X, 6);
        Assert.Equal(50, start.Y, 6);
        Assert.Equal(150, end.X, 6);
        Assert.Equal(70, end.Y, 6);
        engine.Execute(Command.Of("layer.rename", "Partition", "line"));
        var renamed = engine.Current!.AllLayers().Single(item => item.Id == "line");
        Assert.Equal("Partition", renamed.Layout!.Label);
        engine.Execute(Command.Of("layout.update", renamed.Layout with { Label = "Screen" }, "line"));
        Assert.Equal("Screen", engine.Current!.AllLayers().Single(item => item.Id == "line").Name);
    }

    [Fact]
    public void BakeNewKeepsOriginalsAndInsertsAboveHighestSelectedSibling()
    {
        var engine = Room(new());
        engine.Execute(Command.Of("layer.create", new LayerArgs("upper", "Upper", LayerKind.Rectangle)));
        engine.Execute(Command.Of("layer.bakeNew", new BakeNewArgs("baked", ["room"])));
        var layers = engine.Current!.Layers;
        int room = Array.FindIndex(layers, item => item.Id == "room");
        Assert.True(layers[room].IsLayoutGroup);
        Assert.Equal("baked", layers[room + 1].Id);
        Assert.NotNull(layers[room + 1].Pixels);
        Assert.Equal("upper", layers[room + 2].Id);
    }
}
