using System.IO.Compression;
using System.Text.Json.Nodes;
using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class AnimationTimelineTests
{
    [Fact]
    public async Task KeyframeChangesReplayAndUndoWithoutEditingTheOtherFrames()
    {
        var engine = PuppetTests.Assembly(new SkiaRenderer());
        engine.Execute(Command.Of("effect.add", new Effect("grey", EffectKind.Grayscale), "hand-art"));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 1, 12)));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("layer.opacity", .2, "hand"));
        engine.Execute(Command.Of("layer.visibility", false, "arm-art"));
        engine.Execute(Command.Of("effect.update", new Effect("grey", EffectKind.Grayscale, Enabled: false), "hand-art"));
        engine.Execute(Command.Of("puppet.joint", new PuppetJoint(new(20, 0), 90), "arm"));
        await engine.ExecuteTransformAsync(Command.Of("layer.warp", new WarpArgs(SpatialKind.FreeTransform,
            new Area(0, 0, 100, 100), [new(20, 0), new(120, 0), new(120, 100), new(20, 100)]), "rig"));
        var doc = engine.Current!;
        var middle = AnimationTimeline.AtFrame(doc, 1);
        Assert.Equal(.6, LayerAt(middle, "hand").Opacity, 8);
        Assert.True(LayerAt(middle, "arm-art").Visible);
        Assert.True(LayerAt(middle, "hand-art").Effects.Single().Enabled);
        Assert.Equal(45, LayerAt(middle, "arm").PuppetPart!.Joint.Rotation, 8);
        Assert.Equal(10, LayerAt(middle, "rig").Transform.Warp!.Value.C, 8);
        Assert.False(LayerAt(doc, "arm-art").Visible);
        Assert.Same(LayerAt(doc, "hand-art").Pixels, LayerAt(middle, "hand-art").Pixels);
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Null(LayerAt(engine.Current!, "rig").Transform.Warp);
        engine.Execute(Command.Of("history.redo", 0));
        Assert.Equal(20, LayerAt(engine.Current!, "rig").Transform.Warp!.Value.C, 8);

        engine.SeekKeyFrame(0);
        Assert.Equal(1, LayerAt(engine.Current!, "hand").Opacity);
        Assert.True(LayerAt(engine.Current!, "arm-art").Visible);
        Assert.Equal(default, LayerAt(engine.Current!, "arm").PuppetPart!.Joint.Position);
        var replay = new CommandEngine(new SkiaRenderer());
        replay.Execute(Command.Of("document.create", new NewArgs("doc", 120, 120, Color: PixelBuffer.Rgba8)));
        foreach (var entry in engine.History.Skip(1)) replay.Execute(entry.Command!);
        Assert.Equal(engine.Current!.Timeline!.KeyFrames[1].Layers.Length, replay.Current!.Timeline!.KeyFrames[1].Layers.Length);
        Assert.Equal(.2, LayerAt(replay.Current, "hand").Opacity, 8);
        Assert.Equal(90, LayerAt(replay.Current, "arm").PuppetPart!.Joint.Rotation, 8);
    }

    [Fact]
    public void OldProjectsGainOneKeyframeWhenSavedAndAnimatedProjectsAlwaysOpenAtTheFirstKey()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            var engine = PuppetTests.Assembly(new SkiaRenderer());
            ProjectFile.Save(path, engine.Current!);
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                var entry = archive.GetEntry("manifest.json")!;
                JsonObject data;
                using (var input = entry.Open()) data = JsonNode.Parse(input)!.AsObject();
                data["version"] = 14;
                data["document"]!.AsObject().Remove("timeline");
                entry.Delete();
                using var output = new StreamWriter(archive.CreateEntry("manifest.json").Open());
                output.Write(data.ToJsonString());
            }
            engine.Execute(Command.Of("document.open", new OpenArgs(path)));
            Assert.Null(engine.Current!.Timeline);
            engine.Execute(Command.Of("document.save", new PathArgs(path)));
            Assert.Single(ProjectFile.Open(path).Timeline!.KeyFrames);
            Assert.False(engine.Dirty);

            engine.Execute(Command.Of("timeline.configure", new TimelineSettings(3, 2, 15)));
            engine.SeekKeyFrame(2);
            engine.Execute(Command.Of("layer.opacity", .4, "arm"));
            engine.Execute(Command.Of("document.save", new PathArgs(path)));
            Assert.False(engine.Dirty);
            engine.SeekKeyFrame(1);
            Assert.False(engine.Dirty);
            var restored = ProjectFile.Open(path);
            Assert.Equal(new TimelineSettings(3, 2, 15), restored.Timeline!.Settings);
            Assert.Equal(1, LayerAt(restored, "arm").Opacity);
            Assert.Equal(.4, LayerAt(AnimationTimeline.AtKeyFrame(restored, 2), "arm").Opacity, 8);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SharedArtworkEditsAreAvailableOnAllKeys()
    {
        var engine = PuppetTests.Assembly(new SkiaRenderer());
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2)));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("layer.paintStroke", new StrokeArgs([new(60, 60)], 3, 1, 1, "#FFFF0000", false), "arm-art"));
        var changed = LayerAt(engine.Current!, "arm-art").Pixels;
        engine.SeekKeyFrame(0);
        Assert.Same(changed, LayerAt(engine.Current!, "arm-art").Pixels);
    }

    [Fact]
    public void PuppetArtworkSwitchesAtTheNextKeyframe()
    {
        var engine = PuppetTests.Assembly(new SkiaRenderer());
        engine.Execute(Command.Of("layer.create", new LayerArgs("glove", "Glove", LayerKind.Rectangle)));
        engine.Execute(Command.Of("puppet.addVariant", "glove", "hand"));
        engine.Execute(Command.Of("puppet.variant", "hand-art", "hand"));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 2)));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("puppet.variant", "glove", "hand"));
        var timeline = engine.Current!;
        Assert.True(LayerAt(timeline, "glove").Visible);
        Assert.False(LayerAt(timeline, "hand-art").Visible);
        var transition = AnimationTimeline.AtFrame(timeline, 2);
        Assert.True(LayerAt(transition, "hand-art").Visible);
        Assert.False(LayerAt(transition, "glove").Visible);
        Assert.True(LayerAt(AnimationTimeline.AtFrame(timeline, 3), "glove").Visible);
    }

    private static Layer LayerAt(Document doc, string id) => doc.AllLayers().Single(layer => layer.Id == id);
}
