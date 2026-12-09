using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class RepeatedRowEffectsTests
{
    [Fact]
    public void HorizontalMotionBlurMatchesTheUnpackedPath()
    {
        const int width = 48, height = 32;
        byte[] source = new byte[width * height * 4];
        byte[] varied = new byte[source.Length];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = (y * width + x) * 4;
            source[offset] = (byte)(180 + (x * 9 + y / 8 * 7) % 63);
            source[offset + 1] = (byte)(x * 7 % 197);
            source[offset + 2] = (byte)(y / 8 * 31);
            source[offset + 3] = (byte)(63 + x * 7 % 191);
            source.AsSpan(offset, 4).CopyTo(varied.AsSpan(offset, 4));
            if (y % 2 == 1) varied[offset + 2] = (byte)(y + x % 2);
        }
        var renderer = new SkiaRenderer();
        Pixels Render(byte[] bytes) => renderer.Composite(new Document("test", width + 48, height)
        {
            Layers = [new("ink", "Ink", LayerKind.Raster)
            {
                Pixels = new(width, height, bytes), RasterX = 24,
                Effects = [new("blur", EffectKind.MotionBlur, A: 35.949)]
            }]
        });
        var compact = Render(source);
        var reference = Render(varied);
        int stride = compact.Width * 4;
        for (int y = 0; y < height; y += 2)
            Assert.True(reference.Rgba.AsSpan(y * stride, stride).SequenceEqual(compact.Rgba.AsSpan(y * stride, stride)));
    }

    [Fact]
    public void ReturningToAColorReusesItsExactFillVariant()
    {
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var fill = new Layer("fill", "Fill", LayerKind.Fill)
        {
            Width = 512, Height = 512, Color = "#B5000000",
            Effects = [new("noise", EffectKind.Noise, A: .09, Size: 7), new("blur", EffectKind.MotionBlur, A: 35.949)]
        };
        var document = new Document("test", 512, 512) { Layers = [fill] };
        var first = renderer.Composite(document);
        var alternate = renderer.Composite(document with { Layers = [fill with { Color = "#92000000" }] });
        Assert.False(first.Rgba.SequenceEqual(alternate.Rgba));
        Assert.Equal(first.Rgba, renderer.Composite(document).Rgba);
        Assert.Contains(renderer.Diagnostics.Snapshot().Metrics, metric => metric.Name == "Animated fill compact cache hit");
    }

    [Theory]
    [InlineData(NoiseType.Monochromatic)]
    [InlineData(NoiseType.Color)]
    [InlineData(NoiseType.FilmGrain)]
    public void SolidNoiseMatchesGeneralPathOutsideTheModifiedCell(NoiseType type)
    {
        const int width = 15, height = 15;
        var uniform = Enumerable.Repeat(new byte[] { 48, 100, 150, 188 }, width * height).SelectMany(value => value).ToArray();
        var varied = (byte[])uniform.Clone();
        varied[^4] = 49;
        var renderer = new SkiaRenderer();
        Pixels Render(byte[] rgba) => renderer.Composite(new Document("test", width, height)
        {
            Layers = [new("ink", "Ink", LayerKind.Raster)
            {
                Pixels = new(width, height, rgba), Effects = [new("noise", EffectKind.Noise, A: .2, B: 42, Size: 7, NoiseType: type)]
            }]
        });
        Assert.True(Render(uniform).Rgba.AsSpan(0, uniform.Length - 4).SequenceEqual(Render(varied).Rgba.AsSpan(0, varied.Length - 4)));
    }
}
