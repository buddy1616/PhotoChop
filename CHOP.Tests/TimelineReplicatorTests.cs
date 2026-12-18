using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class TimelineReplicatorTests
{
    [Fact]
    public void DestructiveTransformAntialiasResamplesPixelCoverage()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 8, 8, StarterFillColor: "#FF334455")));
        Assert.Equal("#FF334455", engine.Current!.Layers.Single().Color);

        var layer = new Layer("ink", "Ink", LayerKind.Raster) { Pixels = new(1, 1, [255, 0, 0, 255]) };
        var area = new Area(0, 0, 1, 1);
        var document = new Document("test", 8, 8) { Layers = [layer], Selection = area };
        var move = new Projective(1, 0, .5, 0, 1, 0);
        var hard = renderer.TransformPixels(document, layer, area, move)!.Pixels.Rgba;
        var smooth = renderer.TransformPixels(document, layer, area, move, antialias: true)!.Pixels.Rgba;
        Assert.Equal(new byte[] { 255, 0 }, new[] { hard[3], hard[7] });
        Assert.All(new[] { smooth[3], smooth[7] }, alpha => Assert.InRange(alpha, 127, 128));
        Assert.Equal(255, smooth[0]);
        Assert.Equal(255, smooth[4]);
    }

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
                { Replication = new(ReplicationDirection.Both, 1, 3, ReplicationDirection.Positive, 1, 4) }]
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
    [Fact]
    public void RadialSpokesTurnTheChosenEdgeInward()
    {
        var layer = new Layer("ink", "Ink", LayerKind.Raster)
        {
            Pixels = new(4, 2, Enumerable.Range(0, 8).SelectMany(i => i % 4 < 2
                ? new byte[] { 255, 0, 0, 255 } : new byte[] { 0, 0, 255, 255 }).ToArray()),
            RasterX = 20, RasterY = 10
        };
        var renderer = new SkiaRenderer();
        Pixels Render(ReplicationCenterDirection direction) => renderer.Composite(new Document("test", 44, 26)
        {
            Layers = [layer with { Effects = [new("copy", EffectKind.Replicator)
                { Replication = new(Type: ReplicationType.Radial, Spokes: 2, Radius: 8, CenterDirection: direction) }] }]
        });
        var left = Render(ReplicationCenterDirection.Left);
        Assert.Equal(255, left.Rgba[(10 * 44 + 7) * 4]);
        Assert.Equal(255, left.Rgba[(10 * 44 + 4) * 4 + 2]);
        var right = Render(ReplicationCenterDirection.Right);
        Assert.Equal(255, right.Rgba[(10 * 44 + 36) * 4 + 2]);
        Assert.Equal(255, right.Rgba[(10 * 44 + 39) * 4]);
    }

    [Fact]
    public void KeyedFullTurnRotatesBothSpokesAroundTheSavedPivot()
    {
        var layer = new Layer("art", "Art", LayerKind.Rectangle)
        {
            Width = 4, Height = 2, Transform = new(30, 30), RotationPivot = new(-6, 1),
            Effects = [new("copy", EffectKind.Replicator)
                { Replication = new(Type: ReplicationType.Radial, Spokes: 2, Radius: 8) }]
        };
        var document = new Document("test", 64, 64) { Layers = [layer] };
        var end = document.ReplaceLayer(layer.Id, layer with { Transform = layer.Transform with { Rotation = 360 } });
        document = document with { Timeline = new(new(2, 3),
            [AnimationTimeline.Capture(document), AnimationTimeline.Capture(end)]) };
        var quarter = AnimationTimeline.AtFrame(document, 1);
        Assert.Equal(90, quarter.Layers.Single().Transform.Rotation);
        var image = new SkiaRenderer().Composite(quarter);
        byte Alpha(int x, int y) => image.Rgba[(y * image.Width + x) * 4 + 3];
        Assert.Equal(255, Alpha(24, 38));
        Assert.Equal(255, Alpha(24, 23));
        Assert.Equal(0, Alpha(31, 30));
    }

    [Fact]
    public void LinearUsesOneAxisAndProceduralModesKeepTheirOriginal()
    {
        var renderer = new SkiaRenderer();
        Pixels Render(Replication settings) => renderer.Composite(new Document("test", 64, 64)
        {
            Layers = [new("art", "Art", LayerKind.Rectangle)
            {
                Width = 8, Height = 8, Transform = new(28, 28),
                Effects = [new("copy", EffectKind.Replicator) { Replication = settings }]
            }]
        });
        byte Alpha(Pixels image, int x, int y) => image.Rgba[(y * image.Width + x) * 4 + 3];
        var linear = Render(new(ReplicationDirection.Positive, 1, 10, ReplicationDirection.Positive, 1, 10,
            Type: ReplicationType.Linear, Axis: ReplicationAxis.Vertical));
        Assert.Equal(255, Alpha(linear, 30, 40));
        Assert.Equal(0, Alpha(linear, 40, 30));
        var settings = new Replication(Type: ReplicationType.Random, RandomCopies: 8, RandomSpread: 20, Seed: 23);
        var random = Render(settings);
        Assert.Equal(random.Rgba, Render(settings).Rgba);
        Assert.False(random.Rgba.SequenceEqual(Render(settings with { Seed = 24 }).Rgba));
        Assert.Equal(255, Alpha(random, 32, 32));
        var fractal = Render(new(Type: ReplicationType.Fractal, FractalDepth: 1,
            FractalDistance: 16, FractalScalePercent: 50));
        Assert.Equal(255, Alpha(fractal, 32, 32));
        Assert.Equal(255, Alpha(fractal, 32, 16));
        Assert.Equal(0, Alpha(fractal, 29, 16));
    }

}
