using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class TextLayerIssueTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScaledGroupWithColorOverlayExportsTextAtOutputResolution(bool imagePlacement)
    {
        var renderer = new SkiaRenderer();
        var style = new CharacterStyle(Font: "Arial", Size: 14, Color: "#FFFFFFFF");
        var text = new Layer("text", "Text", LayerKind.Text)
        {
            Text = "S", Font = style.Font, Size = style.Size, Color = style.Color,
            Typography = new([new([new("S", style)], new())])
        };
        var group = new Layer("group", "Group", LayerKind.Group)
        {
            Children = [text], Effects = [new("tint", EffectKind.ColorOverlay, Ink: "#FF431201")],
            Placement = imagePlacement ? new() : new(ScaleX: 4, ScaleY: 4),
            ImagePlacement = imagePlacement ? new(4, 0, 0, 0, 4, 0, 0, 0, 1) : null
        };
        var doc = new Document("test", 100, 100) { Color = new(Depth: ChannelDepth.Bit16) };
        var direct = renderer.Composite(doc with { Layers = [text with { Placement = new(ScaleX: 4, ScaleY: 4) }] });
        var encoded = renderer.ExportImage(doc with { Layers = [group] }, ImageExportFormat.Png);
        var actual = renderer.DecodePng(encoded);
        Assert.Equal(direct.Rgba.Where((_, i) => i % 4 == 3), actual.Rgba.Where((_, i) => i % 4 == 3));
        int solid = Enumerable.Range(0, actual.Width * actual.Height).First(i => actual.Rgba[i * 4 + 3] == 255) * 4 + 3;
        Assert.Equal(new byte[] { 0x43, 0x12, 0x01 }, actual.Rgba.AsSpan(solid - 3, 3).ToArray());
    }

    [Fact]
    public void EditingUpdatesTheAutomaticTitleAndPreservesCustomTitles()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 200, 120)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("text", "Text", LayerKind.Text)));
        engine.Execute(Command.Of("layer.text", new TextArgs("\n  Initial title  \nSecond line", "Arial", 12, "#FF000000"), "text"));
        Assert.Equal("Initial title", engine.Current!.Layers.Single().Name);
        engine.Execute(Command.Of("layer.text", new TextArgs(new string('a', 60), "Arial", 12, "#FF000000"), "text"));
        Assert.Equal(new string('a', 35) + "…", engine.Current!.Layers.Single().Name);
        engine.Execute(Command.Of("layer.rename", "Custom title", "text"));
        engine.Execute(Command.Of("layer.text", new TextArgs("Replacement", "Arial", 12, "#FF000000"), "text"));
        Assert.Equal("Custom title", engine.Current!.Layers.Single().Name);
    }

    [Fact]
    public void ScalingPlainOrRichTextDrawsAtOutputResolution()
    {
        var renderer = new SkiaRenderer();
        var style = new CharacterStyle(Font: "Arial", Size: 14);
        var plain = new Layer("text", "Text", LayerKind.Text) { Text = "S", Font = style.Font, Size = style.Size };
        var doc = new Document("test", 100, 100);
        foreach (var editable in new[] { plain, plain with { Typography = new([new([new("S", style)], new())]) } })
        {
            var original = renderer.Composite(doc with { Layers = [editable] });
            var scale = new Transform(ScaleX: 4, ScaleY: 4);
            var baked = new Layer("baked", "Baked", LayerKind.Raster) { Pixels = original, Transform = scale };
            var vectorResult = renderer.Composite(doc with { Layers = [editable with { Transform = scale }] });
            var scaledRaster = renderer.Composite(doc with { Layers = [baked] });
            Assert.Contains(byte.MaxValue, vectorResult.Rgba.Where((_, index) => index % 4 == 3));
            Assert.False(vectorResult.Rgba.SequenceEqual(scaledRaster.Rgba));
        }
    }
}
