using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class AutoMatrixTests
{
    [Fact]
    public void LinksFollowTimelineAudioAndChainWithoutMutatingTheDocument()
    {
        var source = new Layer("audio", "Audio", LayerKind.Audio) { AudioClip = new(true, 2, 1, 4) };
        var art = new Layer("art", "Art", LayerKind.Rectangle)
        {
            Effects = [new("blur", EffectKind.GaussianBlur, A: 2)]
        };
        var scale = new AutoProperty(art.Id, "Transform.ScaleX");
        var radius = new AutoProperty(art.Id, "A", "blur");
        var doc = new Document("test", 100, 100)
        {
            Layers = [source, art],
            AutoMatrixLinks =
            [
                new("second", radius, scale, 1, 3, 2, 10),
                new("first", scale, new(source.Id, "Bass"), TargetMin: 1, TargetMax: 3)
            ]
        };
        AutoMatrix.Validate(doc.AutoMatrixLinks);
        var frame = AnimationTimeline.WithAudioTime(doc, 2.5);
        var result = AutoMatrix.Evaluate(frame, (layer, _) => layer.AudioTime == 1.5 ? .75 : 0);
        Assert.Equal(2.5, result.Layers[1].Transform.ScaleX);
        Assert.Equal(8, result.Layers[1].Effects.Single().A);
        Assert.Equal(1, art.Transform.ScaleX);
        Assert.Equal(2, art.Effects.Single().A);
        Assert.Throws<InvalidDataException>(() => AutoMatrix.Validate(
            [.. doc.AutoMatrixLinks.Select(link => link.Id == "first" ? link with { Source = radius } : link)]));
    }

    [Fact]
    public void PasteTransformToEveryKeyPreservesOtherAnimationProperties()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 20, 20)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Art", LayerKind.Rectangle)));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 3)));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("layer.opacity", .25, "art"));
        var copy = new TransformClipboard(new Transform(4, 3, Rotation: 20), new Placement());
        engine.Execute(Command.Of("layer.pasteTransformAll", copy, "art"));
        var doc = engine.Current!;
        Assert.Equal(copy.Transform, AnimationTimeline.AtKeyFrame(doc, 0).Layers.Single().Transform);
        Assert.Equal(copy.Transform, AnimationTimeline.AtKeyFrame(doc, 1).Layers.Single().Transform);
        Assert.Equal(1, AnimationTimeline.AtKeyFrame(doc, 0).Layers.Single().Opacity);
        Assert.Equal(.25, AnimationTimeline.AtKeyFrame(doc, 1).Layers.Single().Opacity);
    }
    [Fact]
    public void ApplyingAFreeTransformKeepsTextEditable()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 200, 120)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("text", "Text", LayerKind.Text, Text: "Keep editing")));
        engine.Execute(Command.Of("layer.warpPixels", new WarpArgs(SpatialKind.Rotate, new(0, 0, 80, 30),
            [new(60, 0), new(60, 80), new(30, 80), new(30, 0)]), "text"));
        var layer = engine.Current!.Layers.Single();
        Assert.Equal(LayerKind.Text, layer.Kind);
        Assert.Equal("Keep editing", layer.Text);
        Assert.NotNull(layer.Transform.Warp);
        Assert.Null(layer.Pixels);
    }

    [Theory]
    [InlineData("Transform.ScaleX.Left", 10, 20)]
    [InlineData("Transform.ScaleX.Center", 6, 20)]
    [InlineData("Transform.ScaleX.Right", 2, 20)]
    [InlineData("Transform.ScaleY.Top", 10, 20)]
    [InlineData("Transform.ScaleY.Middle", 10, 17)]
    [InlineData("Transform.ScaleY.Bottom", 10, 14)]
    public void AlignmentAnchorsKeepTheChosenEdgeStationary(string property, double x, double y)
    {
        var art = new Layer("art", "Art", LayerKind.Rectangle)
        {
            Width = 8, Height = 6, Transform = new(10, 20)
        };
        var doc = new Document("test", 40, 40)
        {
            Layers = [art],
            AutoMatrixLinks = [new("scale", new(art.Id, property), new(art.Id, "Opacity"), TargetMin: 1, TargetMax: 2)]
        };
        var actual = AutoMatrix.Evaluate(doc, (_, _) => null).Layers.Single().Transform;
        Assert.Equal(x, actual.X, 9);
        Assert.Equal(y, actual.Y, 9);
    }

    [Fact]
    public void CanvasResizeDoesNotIntroduceMotionBetweenMatchingKeys()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 100, 100)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Art", LayerKind.Rectangle)));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 3)));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("document.resizeCanvas", new ResizeCanvasArgs(120, 130)));
        var doc = engine.Current!;
        for (int i = 0; i <= 4; i++)
        {
            var placement = AnimationTimeline.AtFrame(doc, i).Layers.Single().Placement;
            Assert.Equal(10, placement.X);
            Assert.Equal(15, placement.Y);
        }
    }

}
