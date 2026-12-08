using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class TimelineReplicatorTests
{
    [Fact]
    public void InsertAndDeleteKeyframesWithoutMovingOtherKeysOrChangingDuration()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 16, 16)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("shape", "Shape", LayerKind.Rectangle)));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 7)));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("layer.opacity", 0d, "shape"));
        engine.Execute(Command.Of("timeline.insertKey", 2));
        var document = engine.Current!;
        var settings = document.Timeline!.Settings;
        Assert.Equal(new[] { 0, 2, 8 }, settings.KeyPositions);
        Assert.Equal(9, AnimationTimeline.FrameCount(settings));
        Assert.Equal(.75, AnimationTimeline.AtKeyFrame(document, 1).Layers.Single().Opacity, 9);
        engine.Execute(Command.Of("timeline.deleteKey", 0));
        Assert.Equal(new[] { 2, 8 }, engine.Current!.Timeline!.Settings.KeyPositions);
        engine.Execute(Command.Of("timeline.insertKey", 1));
        Assert.Equal(new[] { 1, 2, 8 }, engine.Current!.Timeline!.Settings.KeyPositions);
        Assert.Equal(9, AnimationTimeline.FrameCount(engine.Current!.Timeline!.Settings));
    }

    [Fact]
    public void PasteKeepsRelativeSpacingAndUsesAnotherTrackWhenBlocked()
    {
        var first = new AudioSample("first", 0, 0, [new(1, 2)], new(.25));
        var second = new AudioSample("second", 0, 2, [new(4, 5)]);
        var pasted = AudioSample.Paste([first, second], [first, second], 0, first.End, ["copy1", "copy2"]);
        Assert.Equal(new[] { 1d, 3d }, pasted.Select(item => item.Position));
        Assert.All(pasted, item => Assert.Equal(0, item.Track));
        var blocking = second with { Position = 1.5 };
        pasted = AudioSample.Paste([first], [first, blocking], 0, first.End, ["copy1"]);
        Assert.Equal(1, pasted[0].Track);
        Assert.Equal(1, pasted[0].Position);
        Assert.Equal(first.FadeIn, pasted[0].FadeIn);
    }

    [Fact]
    public void ReplicatorUsesBothAxesAndKeepsTheOriginal()
    {
        var layer = new Layer("shape", "Shape", LayerKind.Rectangle)
        {
            Width = 2, Height = 2, Transform = new(5, 5), Color = "#FFFF0000",
            Effects = [new Effect("repeat", EffectKind.Replicator)
                { Replication = new(ReplicationDirection.Both, 1, 1, ReplicationDirection.Positive, 1, 2) }]
        };
        var image = new SkiaRenderer().Composite(new Document("test", 16, 16) { Layers = [layer] });
        byte Alpha(int x, int y) => image.Rgba[(y * image.Width + x) * 4 + 3];
        foreach (int x in new[] { 2, 5, 8 })
        foreach (int y in new[] { 5, 9 })
            Assert.Equal(255, Alpha(x, y));
        Assert.Equal(0, Alpha(4, 5));
        Assert.Equal(0, Alpha(5, 7));
        Assert.Equal(0, Alpha(5, 1));
    }
}
