using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class VideoFrameCacheTests
{
    [Fact]
    public void CachedBackdropMatchesFullCompositeAndKeepsClippingStacksTogether()
    {
        var renderer = new SkiaRenderer();
        using var cache = new SkiaRenderer.VideoFrameCache(renderer);
        var background = new Layer("background", "Background", LayerKind.Fill)
            { Width = 16, Height = 16, Color = "#FF183648" };
        var basis = new Layer("basis", "Basis", LayerKind.Ellipse)
            { Width = 12, Height = 12, Color = "#FFE2C17A" };
        var overlay = new Layer("overlay", "Overlay", LayerKind.Rectangle)
            { Width = 6, Height = 6, Color = "#FF7F325E", Clipped = true };
        var adjustment = new Layer("contrast", "Contrast", LayerKind.Effect)
            { Effects = [new("brightness", EffectKind.BrightnessContrast, A: .08)] };
        for (int i = 0; i < 4; i++)
        {
            var fill = i == 3 ? background with { Color = "#FF224040" } : background;
            var frame = new Document("test", 16, 16)
                { Layers = [fill, basis, overlay with { Transform = new(i, 2) }, adjustment] };
            Assert.Equal(renderer.Composite(frame).Rgba, cache.Render(frame));
            Assert.Equal(i is 1 or 2 ? 1 : 0, cache.CachedLayerCount);
        }
    }

    [Fact]
    public void FullStrengthNormalAdjustmentMatchesTheMaskBlendingPath()
    {
        var renderer = new SkiaRenderer();
        var layer = new Layer("art", "Art", LayerKind.Rectangle)
            { Width = 5, Height = 3, Color = "#805F88BA" };
        var adjustment = new Layer("contrast", "Contrast", LayerKind.Effect)
            { Effects = [new("brightness", EffectKind.BrightnessContrast, A: .12, B: .24)] };
        var frame = new Document("test", 8, 6) { Layers = [layer, adjustment] };
        var slow = frame with { Layers = [layer, adjustment with { Mask = new(1, 1, [255]) }] };
        Assert.Equal(renderer.Composite(slow).Rgba, renderer.Composite(frame).Rgba);
    }
}
