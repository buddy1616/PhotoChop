using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class TransformClipboardTests
{
    [Fact]
    public void PastingALayerTransformReplacesTransformAndPlacementAndCanBeUndone()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 120, 120)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("source", "Source", LayerKind.Raster)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("target", "Target", LayerKind.Raster)));
        engine.Execute(Command.Of("layer.transform", new Transform(8, 5, 2, .5, 42), "source"));
        engine.Execute(Command.Of("layer.move", new PointD(10, 12), "source"));
        engine.Execute(Command.Of("effect.add", new Effect("mono", EffectKind.Grayscale), "target"));
        var source = engine.Current!.AllLayers().Single(layer => layer.Id == "source");
        var original = engine.Current.AllLayers().Single(layer => layer.Id == "target");
        engine.Execute(Command.Of("layer.pasteTransform", TransformClipboard.Capture(source), original.Id));
        var pasted = engine.Current!.AllLayers().Single(layer => layer.Id == original.Id);
        Assert.Equal(source.Transform, pasted.Transform);
        Assert.Equal(source.Placement, pasted.Placement);
        Assert.Same(original.Effects, pasted.Effects);
        Assert.Same(original.Pixels, pasted.Pixels);
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Same(original, engine.Current!.AllLayers().Single(layer => layer.Id == original.Id));
    }

    [Fact]
    public void PastingAJointUsesTheDestinationRigAndKeyframeAndRespectsLimits()
    {
        var engine = PuppetTests.Assembly(new SkiaRenderer());
        var original = engine.Current!.AllLayers().Single(layer => layer.Id == "hand").PuppetPart!;
        engine.Execute(Command.Of("puppet.configure", original with { LockPosition = true, Maximum = 35 }, "hand"));
        engine.Execute(Command.Of("puppet.joint", new PuppetJoint(new(5, 7), 80, 2, 2), "arm"));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2)));
        engine.SeekKeyFrame(1);
        var source = engine.Current!.AllLayers().Single(layer => layer.Id == "arm");
        var copied = TransformClipboard.Capture(source);
        Assert.Throws<InvalidDataException>(() => engine.Execute(Command.Of("layer.pasteTransform", copied, "hand-art")));
        engine.Execute(Command.Of("layer.pasteTransform", copied, "hand"));
        var pasted = engine.Current!.AllLayers().Single(layer => layer.Id == "hand").PuppetPart!;
        Assert.Equal(35, pasted.Joint.Rotation);
        Assert.Equal(2, pasted.Joint.ScaleX);
        Assert.Equal(original.Joint.Position, pasted.Joint.Position);
        Assert.Equal(original.ParentId, pasted.ParentId);
        Assert.Equal(original.Pivot, pasted.Pivot);
        Assert.Equal(original.Attachment, pasted.Attachment);
        Assert.Equal(original.ActiveVariant, pasted.ActiveVariant);
        engine.SeekKeyFrame(0);
        Assert.Equal(original.Joint, engine.Current!.AllLayers().Single(layer => layer.Id == "hand").PuppetPart!.Joint);
    }
}
