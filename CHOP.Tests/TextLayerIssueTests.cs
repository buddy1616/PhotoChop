using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class TextLayerIssueTests
{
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
