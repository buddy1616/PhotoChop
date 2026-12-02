using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class DirtyRegionRenderingTests
{
    [Fact]
    public void DirtyRasterEditMatchesFullCompositeAndRejectsEffects()
    {
        var renderer = new SkiaRenderer();
        var raster = new Layer("art", "Art", LayerKind.Raster)
            { Pixels = new(24, 17, new byte[24 * 17 * 4]), RasterX = 3, RasterY = 5 };
        var prior = new Document("test", 32, 32)
        {
            Layers = [new Layer("background", "Background", LayerKind.Fill) { Color = "#FF283A56" }, raster]
        };
        var brush = new StrokeArgs([new(9, 10), new(13, 12)], 4, .75, .5, "#B0F03590", false);
        var target = prior.ReplaceLayer(raster.Id, raster with { Pixels = renderer.Stroke(prior, raster, brush) });
        var before = renderer.Composite(prior);
        Assert.Equal(renderer.Composite(target).Rgba, renderer.TryCompositeDirtyStroke(prior, target, before)?.Rgba);
        var filtered = target.ReplaceLayer(raster.Id, target.Layers[1] with
            { Effects = [new("blur", EffectKind.GaussianBlur, A: 2)] });
        Assert.Null(renderer.TryCompositeDirtyStroke(prior, filtered, before));
    }

    [Fact]
    public void OffsetMaskEditMatchesFullCompositeAndUndoCanRebuild()
    {
        var renderer = new SkiaRenderer();
        var mask = new AlphaMask(10, 10, Enumerable.Repeat((byte)255, 100).ToArray(), 6, 7);
        var layer = new Layer("art", "Art", LayerKind.Raster)
        {
            Pixels = new(16, 16, Enumerable.Repeat((byte)255, 16 * 16 * 4).ToArray()),
            RasterX = 4, RasterY = 5, Mask = mask
        };
        var prior = new Document("test", 24, 24) { Layers = [layer] };
        var brush = new StrokeArgs([new(8, 9), new(11, 11)], 3, .8, .5, "#FF000000", false);
        var target = prior.ReplaceLayer(layer.Id, layer with { Mask = renderer.PaintMask(prior, layer, brush) });
        var before = renderer.Composite(prior);
        var composed = renderer.Composite(target);
        Assert.NotEqual(before.Rgba, composed.Rgba);
        Assert.Equal(composed.Rgba, renderer.TryCompositeDirtyStroke(prior, target, before)?.Rgba);
        Assert.Null(renderer.TryCompositeDirtyStroke(target, prior, composed));
        Assert.Equal(before.Rgba, renderer.Composite(prior).Rgba);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MaskBrushMatchesRgbCoverageWithoutExpandingEntireMask(bool erase)
    {
        var renderer = new SkiaRenderer();
        byte[] original = Enumerable.Range(0, 20 * 20).Select(index => (byte)(index * 13 % 256)).ToArray();
        var mask = new AlphaMask(20, 20, original, 2, 3, 123);
        var layer = new Layer("raster", "Raster", LayerKind.Raster) { Mask = mask };
        var doc = new Document("test", 24, 24) { Layers = [layer] };
        var stroke = new StrokeArgs([new(6, 10), new(11, 8)], 5, .3, .65, "#DDA37E31", erase);
        var referenceBytes = original.SelectMany(value => new byte[] { value, value, value, 255 }).ToArray();
        var referenceLayer = layer with { Pixels = new(20, 20, referenceBytes), RasterX = 2, RasterY = 3 };
        var reference = renderer.Stroke(doc, referenceLayer,
            erase ? stroke with { Color = "#FF000000", Erase = false } : stroke);
        var expected = Enumerable.Range(0, original.Length).Select(i =>
            (byte)((54 * reference.Rgba[4 * i] + 183 * reference.Rgba[4 * i + 1] + 19 * reference.Rgba[4 * i + 2] + 128) / 256));
        var actual = renderer.PaintMask(doc, layer, stroke);
        Assert.Equal(expected, actual.Alpha);
        Assert.Equal(mask.Outside, actual.Outside);
        Assert.Equal(original, mask.Alpha);
    }
}
