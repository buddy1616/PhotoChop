using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class RasterMaskEditingTests
{
    [Fact]
    public void PastingImageUsesMaskCoordinatesAndRespectsSelectionAndTransparency()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 12, 8)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Text", LayerKind.Text, Transform: new(3, 2))));
        engine.Execute(Command.Of("mask.paste", new AlphaMask(1, 1, [64]), "art"));
        engine.Execute(Command.Of("document.selection", new Area(4, 2, 2, 1)));
        var image = new Pixels(3, 1, [0, 0, 0, 255, 255, 0, 0, 255, 0, 0, 0, 0]);
        engine.Execute(Command.Of("mask.pasteImage", new MaskImageArgs(renderer.EncodePng(image), 3, 2), "art"));

        var document = engine.Current!;
        var layer = Assert.Single(document.Layers);
        Assert.Equal(LayerKind.Text, layer.Kind);
        Assert.Equal(64, renderer.SampleMask(document, layer, 3, 2));
        Assert.Equal(54, renderer.SampleMask(document, layer, 4, 2));
        Assert.Equal(255, renderer.SampleMask(document, layer, 5, 2));
        Assert.Equal(255, renderer.SampleMask(document, layer, 6, 2));
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Equal(new byte[] { 64 }, engine.Current!.Layers[0].Mask!.Alpha);
    }

    [Fact]
    public void GradientBucketAndShapeChangeMaskWithoutCreatingLayers()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 8, 4)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Fill", LayerKind.Fill)));
        engine.Execute(Command.Of("mask.add", 0, "art"));
        engine.Execute(Command.Of("mask.gradient",
            new GradientArgs(new(2, 0), new(6, 0), "#FF000000", "#FFFFFFFF"), "art"));
        byte[] Alpha() => Assert.Single(engine.Current!.Layers).Mask!.Alpha;
        Assert.Equal(0, Alpha()[0]);
        Assert.Equal(128, Alpha()[4]);
        Assert.Equal(255, Alpha()[7]);

        engine.Execute(Command.Of("mask.bucket", new BucketArgs(new(0, 0), "#FFFFFFFF"), "art"));
        Assert.Equal(255, Alpha()[2]);
        Assert.Equal(64, Alpha()[3]);
        engine.Execute(Command.Of("mask.shape", new MaskShapeArgs(RasterMaskShape.Rectangle,
            new(6, 1, 2, 2), "#FF000000"), "art"));
        Assert.Equal(0, Alpha()[8 + 6]);
        Assert.Equal(255, Alpha()[6]);
    }

    [Fact]
    public void TextTransformBoundsIgnoreCanvasClippingAndOpacity()
    {
        var renderer = new SkiaRenderer();
        var layer = new Layer("text", "Text", LayerKind.Text)
        {
            Pixels = new(3, 1, [0, 0, 0, 0, 255, 255, 255, 255, 0, 0, 0, 0]),
            Transform = new(100, 20), Opacity = 0
        };
        var document = new Document("test", 20, 20) { Layers = [layer] };
        Assert.Equal(new Area(101, 20, 1, 1), renderer.TextTransformBounds(document, layer));
    }
}
