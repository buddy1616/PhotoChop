using System.Diagnostics;
using Chop.Core;
using Chop.Rendering;
using Xunit;
using Xunit.Abstractions;

namespace Chop.Tests;

public sealed class PuppetTests(ITestOutputHelper output)
{
    internal static CommandEngine Assembly(SkiaRenderer renderer, int size = 120)
    {
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("doc", size, size, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("puppet.create", new PuppetCreate("rig", "Rig")));
        Add(engine, "arm", 20, "#FFFF0000");
        Add(engine, "hand", 40, "#FF0000FF");
        engine.Execute(Command.Of("puppet.reparent", new PuppetReparent("arm"), "hand"));
        return engine;
    }

    internal static void Add(CommandEngine engine, string part, int x, string color)
    {
        string art = part + "-art";
        engine.Execute(Command.Of("layer.create", new LayerArgs(art, art, LayerKind.Raster)));
        engine.Execute(Command.Of("layer.paintStroke", new StrokeArgs([new(x, 30)], 8, 1, 1, color, false), art));
        engine.Execute(Command.Of("puppet.wrap", new PuppetWrap(part, "rig", CanvasPivot: new(x, 30)), art));
    }

    [Fact]
    public void ParentRotationMovesTheChildAndPreservesRasterIdentity()
    {
        var renderer = new SkiaRenderer();
        var engine = Assembly(renderer);
        var starting = engine.Current!;
        engine.Execute(Command.Of("puppet.joint", new PuppetJoint(Rotation: 90), "arm"));
        var result = engine.Current!;
        var raster = LayerAt(result, "hand-art");
        Assert.Same(LayerAt(starting, raster.Id).Pixels, raster.Pixels);
        var rendered = renderer.Composite(result);
        Assert.Equal(rendered.Rgba, renderer.TryCompositeDirtyStroke(starting, result, renderer.Composite(starting))?.Rgba);
        Assert.Equal(255, rendered.Rgba[(50 * rendered.Width + 20) * 4 + 2]);
        Assert.Equal(0, rendered.Rgba[(30 * rendered.Width + 40) * 4 + 3]);
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Same(starting, engine.Current);
        engine.Execute(Command.Of("history.redo", 0));
        Assert.Same(result, engine.Current);
    }

    [Fact]
    public async Task FreeTransformUsesJointSpaceAndPreservesDescendantsAndRotationLimits()
    {
        var engine = Assembly(new SkiaRenderer());
        var before = engine.Current!;
        var arm = LayerAt(before, "arm");
        var hand = LayerAt(before, "hand");
        var originalHand = hand.PuppetPart!.LocalMatrix.Map(40, 30);
        var source = new Area(10, 20, 20, 20);
        var corners = new PointD[] { new(30, 20), new(30, 40), new(10, 40), new(10, 20) };
        var warp = new WarpArgs(SpatialKind.Rotate, source, corners);
        await engine.ExecuteTransformAsync(Command.Of("layer.warp", warp, arm.Id));
        var after = engine.Current!;
        var posed = LayerAt(after, "arm").PuppetPart!;
        Assert.Equal(90, posed.Joint.Rotation, 8);
        Assert.Same(arm.Children, LayerAt(after, "arm").Children);
        var movement = PuppetRig.Matrices(LayerAt(after, "rig"))["hand"].Map(40, 30);
        Assert.Equal(20, movement.X, 8);
        Assert.Equal(originalHand.X + 10, movement.Y, 8);

        engine.Execute(Command.Of("puppet.configure", posed with { LockRotation = true }, arm.Id));
        await engine.ExecuteTransformAsync(Command.Of("layer.warp", warp, arm.Id));
        Assert.Equal(90, LayerAt(engine.Current!, arm.Id).PuppetPart!.Joint.Rotation, 8);
    }

    [Fact]
    public void ReparentAndPivotChangesPreserveAppearanceAndRejectCycles()
    {
        var renderer = new SkiaRenderer();
        var engine = Assembly(renderer);
        engine.Execute(Command.Of("puppet.joint", new PuppetJoint(new(10, 0), Rotation: 30), "arm"));
        var original = renderer.Composite(engine.Current!).Rgba;
        engine.Execute(Command.Of("puppet.reparent", new PuppetReparent(null), "hand"));
        Assert.Equal(original, renderer.Composite(engine.Current!).Rgba);
        var settings = LayerAt(engine.Current!, "hand").PuppetPart!;
        engine.Execute(Command.Of("puppet.configure", settings with { Pivot = new(45, 36) }, "hand"));
        Assert.Equal(original, renderer.Composite(engine.Current!).Rgba);
        engine.Execute(Command.Of("puppet.reparent", new PuppetReparent("arm"), "hand"));
        Assert.Throws<InvalidDataException>(() => engine.Execute(Command.Of("puppet.reparent", new PuppetReparent("hand"), "arm")));
        var arm = LayerAt(engine.Current!, "arm").PuppetPart!;
        engine.Execute(Command.Of("puppet.configure", arm with { Minimum = -40, Maximum = 45, LockScale = true }, "arm"));
        engine.Execute(Command.Of("puppet.joint", new PuppetJoint(Rotation: 150, ScaleX: 2), "arm"));
        Assert.Equal(45, LayerAt(engine.Current!, "arm").PuppetPart!.Joint.Rotation);
        Assert.Equal(1, LayerAt(engine.Current!, "arm").PuppetPart!.Joint.ScaleX);
    }

    [Fact]
    public void ReopenedRigInTimelineOnlyClampsJointsWithSavedLimits()
    {
        var renderer = new SkiaRenderer();
        var engine = Assembly(renderer);
        var hand = LayerAt(engine.Current!, "hand").PuppetPart!;
        engine.Execute(Command.Of("puppet.configure", hand with { Minimum = -20, Maximum = 30 }, "hand"));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(3, 5, 12)));

        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, engine.Current!);
            engine.Execute(Command.Of("document.open", new OpenArgs(path)));
            Assert.Equal(PuppetMode.Rig, LayerAt(engine.Current!, "rig").Puppet!.Mode);
            var loadedArm = LayerAt(engine.Current!, "arm").PuppetPart!;
            Assert.Null(loadedArm.Minimum);
            Assert.Null(loadedArm.Maximum);
            engine.SeekKeyFrame(1);
            engine.Execute(Command.Of("puppet.joint", loadedArm.Joint with { Rotation = 75 }, "arm"));
            engine.Execute(Command.Of("puppet.joint", hand.Joint with { Rotation = 75 }, "hand"));
            Assert.Equal(75, LayerAt(engine.Current!, "arm").PuppetPart!.Joint.Rotation);
            Assert.Equal(30, LayerAt(engine.Current!, "hand").PuppetPart!.Joint.Rotation);
            engine.SeekKeyFrame(0);
            Assert.Equal(0, LayerAt(engine.Current!, "arm").PuppetPart!.Joint.Rotation);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SavedPosesRestoreVariantsAndStackingAndSurviveDuplicationAndReopen()
    {
        var renderer = new SkiaRenderer();
        var engine = Assembly(renderer);
        engine.Execute(Command.Of("layer.create", new LayerArgs("spare", "Spare", LayerKind.Rectangle)));
        engine.Execute(Command.Of("puppet.addVariant", "spare", "hand"));
        engine.Execute(Command.Of("puppet.pose", new PuppetPoseAction("setRest"), "rig"));
        engine.Execute(Command.Of("puppet.pose", new PuppetPoseAction("save", "Wave"), "rig"));
        engine.Execute(Command.Of("puppet.variant", "hand-art", "hand"));
        engine.Execute(Command.Of("layers.move", new LayerBatch(["hand"], new("rig", "arm"))));
        engine.Execute(Command.Of("layer.opacity", .2, "hand"));
        engine.Execute(Command.Of("puppet.pose", new PuppetPoseAction("recall", "Wave"), "rig"));
        var group = LayerAt(engine.Current!, "rig");
        Assert.Equal(new[] { "arm", "hand" }, group.Children.Select(layer => layer.Id));
        Assert.Equal("arm", group.Children[1].PuppetPart!.ParentId);
        Assert.Equal("spare", group.Children[1].PuppetPart!.ActiveVariant);
        Assert.Equal(1, group.Children[1].Opacity);
        Assert.Single(group.Children[1].Children, layer => layer.Visible);
        engine.Execute(Command.Of("layer.duplicate", "copy", "rig"));
        var copy = LayerAt(engine.Current!, "copy");
        Assert.Equal(copy.Children[0].Id, copy.Children[1].PuppetPart!.ParentId);
        Assert.Contains(copy.Children[1].Children, art => art.Id == copy.Puppet!.Poses!["Wave"].Parts[1].Variant);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, engine.Current!);
            var opened = ProjectFile.Open(path);
            Assert.Equal(copy.Children[1].PuppetPart, LayerAt(opened, copy.Children[1].Id).PuppetPart);
            Assert.Equal(renderer.Composite(engine.Current!).Rgba, renderer.Composite(opened).Rgba);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RepeatedJointPreviewsReuseArtworkInAnArticulatedAssembly()
    {
        var renderer = new SkiaRenderer();
        var engine = Assembly(renderer, 512);
        for (int i = 0; i < 12; i++)
        {
            string id = $"link-{i}";
            Add(engine, id, 50 + i * 10, "#FF404040");
            engine.Execute(Command.Of("puppet.reparent", new PuppetReparent(i == 0 ? "hand" : $"link-{i - 1}"), id));
        }
        var basis = engine.Current!;
        var source = LayerAt(basis, "link-11-art").Pixels;
        var prior = basis;
        var frame = renderer.Composite(basis);
        var editing = new List<double>();
        var rendering = new List<double>();
        for (int angle = 2; angle <= 48; angle += 2)
        {
            var start = Stopwatch.GetTimestamp();
            var draft = engine.Preview(basis, Command.Of("puppet.joint", new PuppetJoint(Rotation: angle), "arm"));
            editing.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Assert.Same(source, LayerAt(draft, "link-11-art").Pixels);
            start = Stopwatch.GetTimestamp();
            frame = renderer.TryCompositeDirtyStroke(prior, draft, frame) ?? renderer.Composite(draft);
            rendering.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            prior = draft;
        }
        output.WriteLine($"14 parts, 24 samples. Median joint edit {editing.Order().ElementAt(12):F2} ms, CPU render {rendering.Order().ElementAt(12):F2} ms.");
        Assert.Same(basis, engine.Current);
    }

    private static Layer LayerAt(Document doc, string id) => doc.AllLayers().Single(item => item.Id == id);
}
