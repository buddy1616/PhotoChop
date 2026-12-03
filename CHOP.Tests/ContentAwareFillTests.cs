using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class ContentAwareFillTests
{
    [Fact]
    public async Task PaintedSamplesFillOnlySelectedPixelsAndCreateOneUndoableLayer()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 16, 12, Color: PixelBuffer.Rgba8)));
        var pixels = new Pixels(16, 12, new byte[16 * 12 * 4]);
        for (int i = 0; i < 16 * 12; i++)
        {
            pixels.Rgba[i * 4 + (i % 16 < 6 ? 2 : 0)] = 255;
            pixels.Rgba[i * 4 + 3] = 255;
        }
        engine.Execute(Command.Of("layer.importImage", new ImageImportArgs("base", "Base", Data: renderer.EncodePng(pixels))));
        engine.Execute(Command.Of("layer.create", new LayerArgs("above", "Above", LayerKind.Raster)));
        engine.Execute(Command.Of("selection.rectangle", new RectangleSelection(new Area(8, 4, 3, 3), SelectionMode.Replace)));
        engine.Execute(Command.Of("selection.rectangle", new RectangleSelection(new Area(9, 5, 1, 1), SelectionMode.Subtract)));
        var before = engine.Current!;
        var options = new ContentAwareFillArgs("fill", SampleAll: false, Strokes:
            [new([new(2.5, 2.5), new(2.5, 9.5)], 2, true)]);
        var command = Command.Of("layer.contentAwareFill", options, "base");
        var draft = engine.Preview(before, command);
        int history = engine.History.Count;
        await engine.ExecuteContentAwareFillAsync(options, "base");
        var after = engine.Current!;
        Assert.Equal(new[] { "base", "fill", "above" }, after.Layers.Select(layer => layer.Id));
        Assert.Same(before.Layers[0], after.Layers[0]);
        Assert.Equal(history + 1, engine.History.Count);
        var filled = after.Layers[1].Pixels!;
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, filled.Rgba[..4]);
        Assert.Equal((byte)0, filled.Rgba[4 * 4 + 3]);
        Assert.Equal(renderer.Composite(draft).Rgba, renderer.Composite(after).Rgba);
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Same(before, engine.Current);
    }

    [Fact]
    public void ExemplarFillContinuesAnAlternatingTextureUsingOnlySourceColors()
    {
        const int width = 20, height = 12;
        var pixels = new Pixels(width, height, new byte[width * height * 4]);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = (y * width + x) * 4;
            pixels.Rgba[offset + ((x + y) % 2 == 0 ? 0 : 2)] = 255;
            pixels.Rgba[offset + 3] = 255;
        }
        var area = new Area(8, 4, 4, 4);
        var doc = new Document("test", width, height) { Selection = area };
        var result = ContentAwareFill.Synthesize(doc, pixels, new("fill")).Pixels;
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            int original = ((area.Y + y) * width + area.X + x) * 4;
            int filled = (y * area.Width + x) * 4;
            Assert.Equal(pixels.Rgba.AsSpan(original, 4).ToArray(), result.Rgba.AsSpan(filled, 4).ToArray());
        }
    }

    [Fact]
    public async Task GeneratedLayerPreservesFeatheredSelectionCoverage()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 20, 16, "#FF203040", Color: PixelBuffer.Rgba8, StarterLayers: true)));
        engine.Execute(Command.Of("selection.rectangle", new RectangleSelection(new Area(7, 5, 6, 6), SelectionMode.Replace)));
        engine.Execute(Command.Of("selection.feather", 2));
        var selection = engine.Current!;
        var mask = Assert.IsType<PixelSelection>(selection.SelectionMask);
        Assert.True(mask.Soft);
        Assert.Contains(mask.Bits, value => value is > 0 and < 255);

        await engine.ExecuteContentAwareFillAsync(new("feathered"), "test-layer");
        var generated = engine.Current!.AllLayers().Single(layer => layer.Id == "feathered").Pixels!;
        Assert.Equal((mask.Bounds.Width, mask.Bounds.Height), (generated.Width, generated.Height));
        for (int i = 0; i < mask.Bits.Length; i++)
            Assert.Equal(mask.Bits[i], generated.Rgba[i * 4 + 3]);
    }

    [Fact]
    public void RemovingPaintedSourcesRejectsAnEmptySamplingArea()
    {
        var source = new Pixels(3, 1, [ 20, 30, 40, 255, 20, 30, 40, 255, 20, 30, 40, 255 ]);
        var doc = new Document("test", 3, 1) { Selection = new Area(1, 0, 1, 1) };
        Assert.Throws<InvalidDataException>(() => ContentAwareFill.Synthesize(doc, source,
            new("fill", Strokes: [new([new(1.5, .5)], 3, false)])));
    }
}
