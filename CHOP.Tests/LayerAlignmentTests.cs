using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class LayerAlignmentTests
{
    [Fact]
    public void BatchAlignmentCentersEverySelectedLayer()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 64, 48)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("a", "A", LayerKind.Rectangle, Width: 8, Height: 6)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("b", "B", LayerKind.Rectangle,
            Transform: new(38, 10), Width: 14, Height: 8)));
        engine.Execute(Command.Of("layers.align", new LayerAlignmentBatch(["a", "b"], LayerAlignment.Center)));
        foreach (var id in new[] { "a", "b" })
        {
            var bounds = renderer.RenderedLayerBounds(engine.Current!, id)!.Value;
            Assert.Equal(64, 2 * bounds.X + bounds.Width);
        }
    }

    [Fact]
    public void AlignmentUsesRenderedBoundsEvenWhenAnEffectExtendsPastTheCanvas()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 64, 48)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Art", LayerKind.Rectangle,
            Transform: new(-3, 0), Width: 12, Height: 8)));
        var stroke = new Effect("stroke", EffectKind.Stroke, A: 4, Alignment: StrokeAlignment.Outside);
        engine.Execute(Command.Of("effect.add", stroke, "art"));
        var viewport = new Area(10, 12, 34, 28);
        engine.Execute(Command.Of("document.selection", viewport));
        engine.Execute(Command.Of("layer.align", LayerAlignment.Right, "art"));
        engine.Execute(Command.Of("layer.align", LayerAlignment.Bottom, "art"));
        var result = engine.Current!;
        var bounds = renderer.RenderedLayerBounds(result, "art")!.Value;
        Assert.Equal(viewport.X + viewport.Width, bounds.X + bounds.Width);
        Assert.Equal(viewport.Y + viewport.Height, bounds.Y + bounds.Height);
        Assert.Equal(LayerKind.Rectangle, result.Layers.Single().Kind);
        Assert.Equal(stroke, result.Layers.Single().Effects.Single());
        Assert.Equal(viewport, result.Selection);
    }

    [Fact]
    public void RasterHandlesFitPixelsAcrossCanvasResizesAndKeepOffCanvasArtwork()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 80, 60)));
        var bytes = new byte[80 * 60 * 4];
        bytes[(15 * 80 + 15) * 4 + 3] = 255;
        engine.Execute(Command.Of("layer.importPng", new ImportArgs("art", "Art", renderer.EncodePng(new(80, 60, bytes)))));
        engine.Execute(Command.Of("document.resizeCanvas", new ResizeCanvasArgs(50, 40, 0, 0)));
        var doc = engine.Current!;
        Assert.Equal(new Area(15, 15, 1, 1), renderer.RasterTransformBounds(doc, doc.Layers.Single()));
        Assert.Equal((50, 40), (doc.Layers.Single().Pixels!.Width, doc.Layers.Single().Pixels!.Height));
        engine.Execute(Command.Of("document.resizeImage", new ResizeImageArgs(100, 80)));
        doc = engine.Current!;
        Assert.Equal(new Area(30, 30, 2, 2), renderer.RasterTransformBounds(doc, doc.Layers.Single()));
        Assert.InRange(renderer.RenderedLayerBounds(doc, "art")!.Value.X, 29, 30);

        bytes[(58 * 80 + 78) * 4 + 3] = 255;
        var outside = new Document("test", 50, 40)
        {
            Layers = [new("art", "Art", LayerKind.Raster) { Pixels = new(80, 60, bytes) }]
        };
        Assert.Equal(new Area(15, 15, 64, 44), renderer.RasterTransformBounds(outside, outside.Layers.Single()));
        Assert.Equal(new Area(15, 15, 1, 1),
            renderer.RasterTransformBounds(outside with { Selection = new Area(10, 10, 20, 20) }, outside.Layers.Single()));
        Assert.Null(renderer.RasterTransformBounds(outside with { Selection = new Area(0, 0, 8, 8) }, outside.Layers.Single()));
        Assert.Same(outside, renderer.TrimCanvasPadding(outside));
    }
}
