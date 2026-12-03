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
    [Fact]
    public void RawPreviewUsesIncrementalUpdatesAndNeverShowsEffectsOrOtherLayers()
    {
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 128, 96, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Art", LayerKind.Raster)));
        engine.Execute(Command.Of("layer.paintStroke", new StrokeArgs([new(18, 18)], 10, 1, 1, "#FFFF0000", false), "art"));
        engine.Execute(Command.Of("effect.add", new Effect("overlay", EffectKind.ColorOverlay, Ink: "#FF0000FF"), "art"));
        engine.Execute(Command.Of("layer.create", new LayerArgs("other", "Other", LayerKind.Rectangle,
            Transform: new(95, 60), Width: 20, Height: 20, Color: "#FF00FF00")));
        var doc = engine.Current!;
        var preview = renderer.CreateKneadPreview(doc, "art");
        var initial = preview.Render([], null, live: true)!;
        Assert.Equal(new Area(0, 0, 128, 96), initial.Area);
        int ColorOffset(int x, int y) => (y * doc.Width + x) * 4;
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, initial.Bgra.AsSpan(ColorOffset(18, 18), 4).ToArray());
        Assert.Equal(0, initial.Bgra[ColorOffset(100, 70) + 3]);
        var frame = initial.Bgra.ToArray();
        void Update(KneadPreviewUpdate update)
        {
            for (int y = 0; y < update.Area.Height; y++)
                update.Bgra.AsSpan(y * update.Area.Width * 4, update.Area.Width * 4)
                    .CopyTo(frame.AsSpan(ColorOffset(update.Area.X, update.Area.Y + y), update.Area.Width * 4));
        }
        KneadStroke first = new(KneadMode.Push, 12, 1, [new(18, 18), new(23, 18)]);
        KneadStroke second = new(KneadMode.Push, 12, 1, [new(23, 18), new(32, 18)]);
        Update(preview.Render([], first, live: true)!);
        var patch = preview.Render([first], second, live: true)!;
        Assert.True(patch.Area.Width < doc.Width && patch.Area.Height < doc.Height);
        Update(patch);
        var exact = engine.Preview(doc, Command.Of("layer.knead", new KneadArgs([first, second]), "art"));
        var exactRaw = renderer.CreateKneadPreview(exact, "art").Render([], null, live: true)!;
        Assert.Equal(exactRaw.Bgra, frame);
        Assert.DoesNotContain(renderer.Diagnostics.Snapshot().Metrics, metric => metric.Name.StartsWith("Effect Color Overlay"));
        Update(preview.Render([first], null, live: false)!);
        Assert.Equal(initial.Bgra, frame);
        Update(preview.Render([first], null, live: true)!);
        Assert.False(initial.Bgra.AsSpan().SequenceEqual(frame));
        Update(preview.Render([], null, live: true)!);
        Assert.Equal(initial.Bgra, frame);
    }

}
