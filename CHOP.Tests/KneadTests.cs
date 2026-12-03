using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class KneadTests
{
    [Theory]
    [InlineData(KneadMode.Push, true)]
    [InlineData(KneadMode.Push, false)]
    [InlineData(KneadMode.Pinch, true)]
    [InlineData(KneadMode.Pinch, false)]
    [InlineData(KneadMode.Expand, true)]
    [InlineData(KneadMode.Expand, false)]
    [InlineData(KneadMode.Swirl, true)]
    [InlineData(KneadMode.Swirl, false)]
    public async Task WarpsWithOrWithoutASelectionAndCommitsOnce(KneadMode mode, bool select)
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 48, 48)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Art", LayerKind.Raster)));
        engine.Execute(Command.Of("layer.paintStroke", new StrokeArgs([new(19, 18), new(23, 28)], 6, 1, 1, "#FFF80000", false), "art"));
        var selection = new Area(18, 14, 17, 20);
        if (select) engine.Execute(Command.Of("document.selection", selection));
        var doc = engine.Current!;
        var original = renderer.Composite(doc);
        KneadArgs args = new([new(mode, 12, .9, [new(14, 21), new(24, 24), new(30, 27)])]);
        var preview = engine.Preview(doc, Command.Of("layer.knead", args, "art"));
        Assert.Same(doc, engine.Current);
        await engine.ExecuteKneadAsync(args, "art");
        var result = renderer.Composite(engine.Current!);
        Assert.Equal(renderer.Composite(preview).Rgba, result.Rgba);
        Assert.False(result.Rgba.AsSpan().SequenceEqual(original.Rgba));
        for (int y = 0; y < original.Height; y++)
        for (int x = 0; x < original.Width; x++)
        {
            if (!select || doc.Selected(x, y)) continue;
            int pixel = (y * original.Width + x) * 4;
            Assert.True(original.Rgba.AsSpan(pixel, 4).SequenceEqual(result.Rgba.AsSpan(pixel, 4)));
        }
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Same(doc, engine.Current);
    }
}
