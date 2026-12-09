using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class AnimationProductionTests
{
    [Fact]
    public void SavedLoopAndEmbeddedAudioRoundTripWithoutChangingTheImage()
    {
        var renderer = new SkiaRenderer();
        var engine = PuppetTests.Assembly(renderer);
        var before = renderer.Composite(engine.Current!);
        byte[] wave = [.. "RIFF"u8, 4, 0, 0, 0, .. "WAVE"u8];
        engine.Execute(Command.Of("layer.importAudio", new AudioImport("audio", "Track", Data: wave)));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 1, 12, Loop: true)));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, engine.Current!);
            var reopened = ProjectFile.Open(path);
            Assert.True(reopened.Timeline!.Settings.Loop);
            Assert.Equal(wave, reopened.Layers.Single(layer => layer.Kind == LayerKind.Audio).AudioData);
            Assert.Equal(before.Rgba, renderer.Composite(reopened).Rgba);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PointLightCastsOppositeShadowsAcrossTheCanvas()
    {
        var effect = new Effect("shadow", EffectKind.DropShadow, UseGlobalLight: true, B: 10);
        var document = new Document("lighting", 100, 100)
        {
            Lighting = new(GlobalLightKind.Point),
            Layers = [new("left", "Left", LayerKind.Rectangle) { Width = 20, Height = 20, Transform = new(5, 40), Effects = [effect] },
                new("right", "Right", LayerKind.Rectangle) { Width = 20, Height = 20, Transform = new(75, 40), Effects = [effect] }]
        };
        var adjusted = SkiaRenderer.ResolveDocumentLighting(document);
        Assert.Equal(180, adjusted.Layers[0].Effects[0].A, 6);
        Assert.Equal(0, adjusted.Layers[1].Effects[0].A, 6);
        Assert.Same(effect, document.Layers[0].Effects[0]);
    }

    [Fact]
    public void NoiseIsDeterministicAndExtrusionExtendsTheLayer()
    {
        var renderer = new SkiaRenderer();
        var document = new Document("styles", 40, 40)
        {
            Layers = [new("source", "Source", LayerKind.Rectangle) { Width = 12, Height = 12, Transform = new(5, 5), Color = "#FF999999" }]
        };
        var layer = document.Layers[0];
        var noise = document.ReplaceLayer(layer.Id, layer with { Effects = [new("noise", EffectKind.MonochromeNoise, A: .4, B: 42)] });
        var before = renderer.Composite(document);
        var noisy = renderer.Composite(noise);
        Assert.Equal(noisy.Rgba, renderer.Composite(noise).Rgba);
        Assert.False(noisy.Rgba.AsSpan().SequenceEqual(before.Rgba));
        var extruded = renderer.Composite(document.ReplaceLayer(layer.Id, layer with
        { Effects = [new("extrude", EffectKind.Extrude, B: 8, Ink: "#FF909090")] }));
        int side = (10 * 40 + 20) * 4 + 3;
        Assert.Equal(0, before.Rgba[side]);
        Assert.Equal(255, extruded.Rgba[side]);
    }

    [Fact]
    public void InverseKinematicsReachesATargetWithoutMovingTheRootPivot()
    {
        var engine = PuppetTests.Assembly(new SkiaRenderer());
        var arm = engine.Current!.AllLayers().Single(layer => layer.Id == "arm");
        engine.Execute(Command.Of("puppet.ik", new PuppetIkArgs(new(40, 30), new(20, 50)), "hand"));
        var rig = engine.Current!.AllLayers().Single(layer => layer.Id == "rig");
        var matrices = PuppetRig.Matrices(rig);
        var end = matrices["hand"].Map(40, 30);
        Assert.InRange(end.X, 19.95, 20.05);
        Assert.InRange(end.Y, 49.95, 50.05);
        var pivot = arm.PuppetPart!.Pivot;
        var root = matrices["arm"].Map(pivot.X, pivot.Y);
        Assert.Equal(pivot.X, root.X, 7);
        Assert.Equal(pivot.Y, root.Y, 7);
    }

    [Fact]
    public void MeshDeformationMovesTheRenderedArtworkAndInterpolatesAcrossKeys()
    {
        var renderer = new SkiaRenderer();
        var engine = PuppetTests.Assembly(renderer);
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 1)));
        var first = engine.Current!;
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("puppet.mesh", new PuppetMesh(Enumerable.Repeat(new PointD(1, 0), 9).ToArray()), "hand"));
        var last = engine.Current!;
        var middle = AnimationTimeline.AtFrame(last, 1);
        Assert.All(middle.AllLayers().Single(layer => layer.Id == "hand").PuppetPart!.Mesh!.Offsets,
            offset => Assert.Equal(.5, offset.X));
        Assert.Same(first.AllLayers().Single(layer => layer.Id == "hand-art").Pixels,
            last.AllLayers().Single(layer => layer.Id == "hand-art").Pixels);
        var oldFrame = renderer.Composite(first);
        var newFrame = renderer.Composite(last);
        Assert.Equal(255, oldFrame.Rgba[(30 * oldFrame.Width + 40) * 4 + 2]);
        Assert.Equal(0, newFrame.Rgba[(30 * newFrame.Width + 40) * 4 + 3]);
        Assert.Contains(newFrame.Rgba, channel => channel == 255);
    }
    [Fact]
    public void LegacyNoiseCommandsBecomeOneEffectAndRemovingEffectsIsUndoable()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 40, 40)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("art", "Artwork", LayerKind.Rectangle)));
        engine.Execute(Command.Of("effect.add", new Effect("noise", EffectKind.FilmGrain, A: .4, B: 42), "art"));
        var before = engine.Current!;
        var noise = Assert.Single(before.Layers[0].Effects);
        Assert.Equal(EffectKind.Noise, noise.Kind);
        Assert.Equal(NoiseType.FilmGrain, noise.NoiseType);
        Assert.Equal(42, noise.B);
        engine.Execute(Command.Of("effects.removeAll", 0, "art"));
        Assert.Empty(engine.Current!.Layers[0].Effects);
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Same(before, engine.Current);
    }

    [Fact]
    public void NoiseSizeGroupsPixelsAndPreservesLegacyPixelGrain()
    {
        var renderer = new SkiaRenderer();
        var source = new Pixels(4, 4, Enumerable.Repeat(new byte[] { 128, 128, 128, 255 }, 16).SelectMany(pixel => pixel).ToArray());
        byte[] Render(double size) => renderer.Composite(new Document("test", 4, 4)
        {
            Layers = [new("ink", "Ink", LayerKind.Raster)
                { Pixels = source, Effects = [new("noise", EffectKind.Noise, A: .4, B: 42, Size: size)] }]
        }).Rgba;
        var coarse = Render(2);
        Assert.Equal(coarse[0], coarse[4]);
        Assert.Equal(coarse[0], coarse[16]);
        Assert.Equal(coarse[0], coarse[20]);
        Assert.NotEqual(coarse[0], coarse[8]);
        Assert.Equal(Render(0), Render(1));
    }

    [Fact]
    public void SparseExtrudeMatchesCompactArtworkWithTheSameOrigin()
    {
        var renderer = new SkiaRenderer();
        var sparse = new byte[100 * 80 * 4];
        var compact = new byte[5 * 5 * 4];
        for (int i = 0; i < 25; i++) new byte[] { 64, 50, 100, 255 }.CopyTo(compact, i * 4);
        for (int y = 0; y < 5; y++) compact.AsSpan(y * 20, 20).CopyTo(sparse.AsSpan(((20 + y) * 100 + 30) * 4));
        var layer = new Layer("art", "Artwork", LayerKind.Raster)
        { Pixels = new(100, 80, sparse), Effects = [new("extrude", EffectKind.Extrude, A: 40, B: 12, Ink: "#FF888888")] };
        var doc = new Document("doc", 100, 80) { Layers = [layer], Color = PixelBuffer.Rgba8 };
        var tight = layer with { Pixels = new(5, 5, compact), RasterX = 30, RasterY = 20 };
        Assert.Equal(renderer.Composite(doc).Rgba, renderer.Composite(doc with { Layers = [tight] }).Rgba);
    }

}
