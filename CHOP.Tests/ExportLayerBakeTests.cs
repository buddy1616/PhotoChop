using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class ExportLayerBakeTests
{
    [Fact]
    public void MovingTextKeepsOneBakedImageAndMatchesLiveComposition()
    {
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var fill = new Layer("fill", "Backdrop", LayerKind.Fill)
        {
            Width = 128, Height = 96, Placement = new(4, 12), Transform = new(Warp: new(1, 0, 50, 0, 1, 60)),
            Color = "#FF355076",
            Effects = [new("gradient", EffectKind.GradientOverlay, Stops: [new(0, "#FF102030"), new(1, "#FF6589BC")])]
        };
        var text = new Layer("text", "Text", LayerKind.Text)
        {
            Text = "Scroll", Size = 14, Transform = new(9, 15), RotationPivot = new(15, 7), FillOpacity = .8, Blend = Blend.Screen,
            Effects = [new("shadow", EffectKind.DropShadow, A: 30, B: 3, Size: 2)]
        };
        var group = new Layer("group", "Group", LayerKind.Group)
        {
            Placement = new(5, 7), Children = [text],
            Mask = new(120, 80, Enumerable.Repeat((byte)180, 120 * 80).ToArray(), Outside: 0)
        };
        var start = new Document("doc", 128, 96) { Layers = [fill, group] };
        var target = text with { Transform = new(20, 40, 1.2, 1.2, 30), Opacity = .65 };
        var end = start.ReplaceLayer(text.Id, target);
        var document = start with { Timeline = new(new(2, 2), [AnimationTimeline.Capture(start), AnimationTimeline.Capture(end)]) };
        var plan = new SkiaRenderer.ExportLayerBakePlan(renderer, document);
        Pixels? originalBake = null;
        for (int i = 0; i < 4; i++)
        {
            var live = AnimationTimeline.AtFrame(document, i);
            var snapshot = plan.Apply(live);
            var baked = snapshot.Layers[1].Children.Single();
            Assert.Equal(LayerKind.Raster, baked.Kind);
            Assert.Equal(LayerKind.Text, live.Layers[1].Children.Single().Kind);
            Assert.Equal(live.Layers[1].Children.Single().Transform, baked.Transform);
            Assert.Equal(live.Layers[1].Children.Single().Opacity, baked.Opacity);
            if (originalBake is not null) Assert.Same(originalBake, baked.Pixels);
            originalBake = baked.Pixels;
            Assert.Equal(LayerKind.Raster, snapshot.Layers[0].Kind);
            Assert.Equal(renderer.Composite(live).Rgba, renderer.Composite(snapshot).Rgba);
        }
        var metrics = renderer.Diagnostics.Snapshot().Metrics;
        Assert.Contains(metrics, metric => metric.Name == "Export baked layer" && metric.Count == 2);
        Assert.Contains(metrics, metric => metric.Name == "Export baked layer reuse" && metric.Count == 6);
    }

    [Fact]
    public void PixelAutomationAndKeyedEffectTogglesStayLive()
    {
        var renderer = new SkiaRenderer();
        var text = new Layer("text", "Changing size", LayerKind.Text) { Text = "Layers" };
        var shape = new Layer("shape", "Keyed effect", LayerKind.Rectangle)
            { Effects = [new("noise", EffectKind.Noise, A: .4)] };
        var fill = new Layer("fill", "Animated color", LayerKind.Fill);
        var audio = new Layer("audio", "Audio visualizer", LayerKind.Audio)
            { Visualizer = new(AudioVisualizerStyle.Waveform), AudioClip = new(OnTimeline: true) };
        var start = new Document("doc", 128, 96) { Layers = [fill, text, shape, audio] };
        var end = start.ReplaceLayer(shape.Id, shape with { Effects = [shape.Effects[0] with { Enabled = false }] });
        var document = start with
        {
            Timeline = new(new(2), [AnimationTimeline.Capture(start), AnimationTimeline.Capture(end)]),
            AutoMatrixLinks =
            [
                new("text-size", new(text.Id, "Size"), new(audio.Id, "Bass")),
                new("fill-alpha", new(fill.Id, "Color.Alpha"), new(audio.Id, "Bass"))
            ]
        };
        var frame = AnimationTimeline.AtFrame(document, 0);
        Assert.Same(frame, new SkiaRenderer.ExportLayerBakePlan(renderer, document).Apply(frame));
    }
}
