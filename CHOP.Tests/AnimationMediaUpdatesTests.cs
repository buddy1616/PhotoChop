using System.Diagnostics;
using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class AnimationMediaUpdatesTests
{
    [Fact]
    public void AssignedTrackKeepsIndependentKeysAndHoldAcrossSave()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("project", 24, 24)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("a", "A", LayerKind.Fill)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("b", "B", LayerKind.Fill)));
        engine.Execute(Command.Of("timeline.configure", AnimationTimeline.EvenlySpaced(2, 10, 11, false)));
        engine.Execute(Command.Of("timeline.trackAdd", "Independent", "track"));
        engine.Execute(Command.Of("timeline.trackAssign", new KeyframeTrackAssignment("track", ["a"])));
        engine.Execute(Command.Of("timeline.trackInsert", new KeyframeTrackEdit("track", 5)));
        engine.SeekTimelineEditFrame(5);
        engine.Execute(Command.Of("layer.opacity", .2, "a"));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("layer.opacity", 0, "b"));
        for (int i = 0; i < 4; i++)
            engine.Execute(Command.Of("timeline.trackInterpolation", new KeyframeTrackEdit("track", 1)));
        var mid = AnimationTimeline.AtFrame(engine.Current!, 4);
        Assert.Equal(1, mid.AllLayers().Single(layer => layer.Id == "a").Opacity);
        Assert.Equal(.6, mid.AllLayers().Single(layer => layer.Id == "b").Opacity, 8);
        var atKey = AnimationTimeline.AtFrame(engine.Current!, 5);
        Assert.Equal(.2, atKey.AllLayers().Single(layer => layer.Id == "a").Opacity);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, engine.Current!);
            var loaded = ProjectFile.Open(path);
            Assert.Equal("track", Assert.Single(loaded.Timeline!.Tracks!).Id);
            Assert.Equal(.2, AnimationTimeline.AtFrame(loaded, 5).AllLayers().Single(layer => layer.Id == "a").Opacity);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReorderingAClippingLayerClearsTheClippingFlag()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        var basis = new Layer("base", "Base", LayerKind.Raster);
        var clipped = new Layer("clip", "Clip", LayerKind.Raster) { Clipped = true };
        var destination = new Layer("group", "Group", LayerKind.Group);
        var document = new Document("test", 32, 32) { Layers = [basis, clipped, destination] };
        var moved = engine.Preview(document, Command.Of("layer.reorder", new ReorderArgs("group", null), "clip"));
        Assert.False(moved.Layers[1].Children.Single().Clipped);
        Assert.True(clipped.Clipped);
    }

    [Fact]
    public void TimelineLayerDragReleasesClippingAcrossEveryFrame()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("project", 24, 24)));
        foreach (string id in new[] { "base", "clip", "upper" })
            engine.Execute(Command.Of("layer.create", new LayerArgs(id, id, LayerKind.Raster)));
        engine.Execute(Command.Of("layer.clipping", true, "clip"));
        engine.Execute(Command.Of("layer.clipping", true, "upper"));
        engine.Execute(Command.Of("timeline.configure", AnimationTimeline.EvenlySpaced(2, 10, 11, false)));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("layers.move", new LayerBatch(["clip"], new ReorderArgs(null, "base"))));
        var doc = engine.Current!;
        foreach (int frame in new[] { 0, 5, 10 })
        {
            var sampled = AnimationTimeline.AtFrame(doc, frame);
            Assert.False(sampled.AllLayers().Single(layer => layer.Id == "clip").Clipped);
            Assert.False(sampled.AllLayers().Single(layer => layer.Id == "upper").Clipped);
        }
        engine.Execute(Command.Of("history.undo", 0));
        Assert.True(engine.Current!.AllLayers().Single(layer => layer.Id == "clip").Clipped);
    }

    [Fact]
    public void AllMixerKeysEditsOnlyTheChangedControlOnTheAssignedTrack()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("project", 24, 24)));
        byte[] wave = [.. "RIFF"u8, 4, 0, 0, 0, .. "WAVE"u8];
        foreach (string id in new[] { "sound", "other" })
            engine.Execute(Command.Of("layer.importAudio", new AudioImport(id, id, Data: wave)));
        engine.Execute(Command.Of("timeline.configure", AnimationTimeline.EvenlySpaced(2, 10, 11, false)));
        engine.Execute(Command.Of("timeline.trackAdd", "Music", "track"));
        engine.Execute(Command.Of("timeline.trackAssign", new KeyframeTrackAssignment("track", ["sound"])));
        engine.SeekTimelineEditFrame(10);
        engine.Execute(Command.Of("audio.mix", new AudioMixEdit(new(.7, .5), 0), "sound"));
        engine.Execute(Command.Of("audio.mix", new AudioMixEdit(new(.3, .5), 0, AllKeyframes: true), "sound"));
        var document = engine.Current!;
        Assert.Equal("sound", Assert.Single(AnimationTimeline.LayersOnTrack(document, "track")).Id);
        Assert.Equal("other", Assert.Single(AnimationTimeline.LayersOnTrack(document, "")).Id);
        AudioMix At(string id, double time) => AnimationTimeline.AudioMixAt(document,
            document.AllLayers().Single(layer => layer.Id == id), 0, time);
        Assert.Equal((.3, 0d), (At("sound", 0).Volume, At("sound", 0).Pan));
        Assert.Equal((.3, .5), (At("sound", 1).Volume, At("sound", 1).Pan));
        Assert.Equal(new AudioMix(), At("other", 1));
        engine.Execute(Command.Of("history.undo", 0));
        var before = engine.Current!;
        var sound = before.Layers.Single(layer => layer.Id == "sound");
        Assert.Equal(.7, AnimationTimeline.AudioMixAt(before, sound, 0, 1).Volume);
        Assert.Equal(1, AnimationTimeline.AudioMixAt(before, sound, 0, 0).Volume);
    }

    [Fact]
    public void NewRasterMaskUsesFeatheredCoverageAndBlackOutside()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("project", 20, 20)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("a", "A", LayerKind.Fill)));
        engine.Execute(Command.Of("document.selection", new Area(4, 4, 12, 12)));
        engine.Execute(Command.Of("selection.feather", 2));
        var selected = engine.Current!;
        engine.Execute(Command.Of("mask.add", 0, "a"));
        var mask = engine.Current!.Layers.Single().Mask!;
        Assert.Equal(0, mask.Outside);
        for (int y = 0; y < selected.Height; y++)
        for (int x = 0; x < selected.Width; x++)
            Assert.Equal(selected.SelectionAmount(x, y), mask.At(x, y));
    }

    [Fact]
    public void RainIsDeterministicAndMovesWithTimelineTime()
    {
        var renderer = new SkiaRenderer();
        var layer = new Layer("art", "Art", LayerKind.Raster) { Pixels = new(3, 3, Enumerable.Repeat((byte)255, 36).ToArray()),
            Effects = [new Effect("rain", EffectKind.Replicator) { Replication =
                new(Type: ReplicationType.ParticleEmitter, Density: 100, Speed: 70, PrefillCanvas: true) }] };
        var document = new Document("test", 96, 64) { Layers = [layer], Color = PixelBuffer.Rgba8 };
        var first = renderer.Composite(AnimationTimeline.WithAudioTime(document, .7));
        Assert.Contains(first.Rgba, value => value != 0);
        Assert.Equal(first.Rgba, renderer.Composite(AnimationTimeline.WithAudioTime(document, .7)).Rgba);
        Assert.False(first.Rgba.SequenceEqual(renderer.Composite(AnimationTimeline.WithAudioTime(document, .9)).Rgba));
        var smaller = layer with { Effects = [layer.Effects[0] with
            { Replication = layer.Effects[0].Replication! with { ParticleSizePercent = 35 } }] };
        var tiny = renderer.Composite(AnimationTimeline.WithAudioTime(document with { Layers = [smaller] }, .7));
        int Coverage(Pixels image) => Enumerable.Range(0, image.Width * image.Height).Count(i => image.Rgba[i * 4 + 3] != 0);
        Assert.InRange(Coverage(tiny), 1, Coverage(first) - 1);
    }

    [Fact]
    public void RainUsesSpriteSizeAndRotatesSeparatelyFromItsTravel()
    {
        var renderer = new SkiaRenderer();
        var settings = new Replication(Type: ReplicationType.ParticleEmitter, Seed: 1, Speed: 100, Density: 1, Depth: 0);
        var sprite = new Layer("art", "Art", LayerKind.Raster)
        {
            Pixels = new(4, 16, Enumerable.Repeat((byte)255, 4 * 16 * 4).ToArray()),
            Effects = [new Effect("rain", EffectKind.Replicator) { Replication = settings }]
        };
        var document = new Document("test", 100, 80) { Color = PixelBuffer.Rgba8 };
        Area Bounds(Replication options, double time, double sourceRotation = 0)
        {
            var layer = sprite with { Transform = new(Rotation: sourceRotation),
                Effects = [sprite.Effects[0] with { Replication = options }] };
            var pixels = renderer.Composite(AnimationTimeline.WithAudioTime(document with { Layers = [layer] }, time));
            var occupied = Enumerable.Range(0, pixels.Width * pixels.Height)
                .Where(i => pixels.Rgba[i * 4 + 3] > 127).ToArray();
            Assert.NotEmpty(occupied);
            int x = occupied.Min(i => i % pixels.Width), y = occupied.Min(i => i / pixels.Width);
            return new(x, y, occupied.Max(i => i % pixels.Width) - x + 1, occupied.Max(i => i / pixels.Width) - y + 1);
        }
        var ordinary = Bounds(settings, .4);
        var rotated = Bounds(settings with { ParticleRotation = 90 }, .4);
        Assert.Equal((4, 16), (ordinary.Width, ordinary.Height));
        Assert.Equal((16, 4), (rotated.Width, rotated.Height));
        Assert.Equal((ordinary.X + ordinary.Width / 2, ordinary.Y + ordinary.Height / 2),
            (rotated.X + rotated.Width / 2, rotated.Y + rotated.Height / 2));
        var wobbled = Bounds(settings with { Wobble = 1 }, .4);
        Assert.NotEqual(ordinary.X, wobbled.X);
        Assert.Equal(ordinary.Y, wobbled.Y);
        var horizontal = Bounds(settings with { RainDirection = 0 }, .4);
        Assert.Equal((4, 16), (horizontal.Width, horizontal.Height));
        var transformed = Bounds(settings, .4, sourceRotation: 90);
        var later = Bounds(settings, .5, sourceRotation: 90);
        Assert.Equal(transformed.X, later.X);
        Assert.Equal(10, later.Y - transformed.Y);
    }

    [Fact]
    public void LoopingEmittersHaveParticlesOnFrameZeroAndRepeatSeamlessly()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 96, 96, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("fire", "Fire", LayerKind.ParticleEmitter,
            Transform: new(44, 75))));
        var emitter = new ParticleEmitterSettings("ember", new(Type: ReplicationType.ParticleEmitter,
            Emitter: ParticleEmitterKind.Flame, Density: 16, Speed: 50, FlameSway: .3));
        engine.Execute(Command.Of("particle.emitter", emitter, "fire"));
        engine.Execute(Command.Of("timeline.configure", AnimationTimeline.EvenlySpaced(2, 16, 32, true)));
        var first = AnimationTimeline.AtFrame(engine.Current!, 0);
        Assert.Equal(2, first.EmitterLoopSeconds);
        var rendered = renderer.Composite(first);
        Assert.Contains(rendered.Rgba.Take(70 * 96 * 4), value => value > 0);
        Assert.All(rendered.Rgba.Skip(84 * 96 * 4), value => Assert.Equal(0, value));
        Assert.Equal(rendered.Rgba, renderer.Composite(first with { TimelineSeconds = 2 }).Rgba);
        Assert.False(rendered.Rgba.SequenceEqual(renderer.Composite(AnimationTimeline.AtFrame(engine.Current!, 1)).Rgba));
        var noFade = first.ReplaceLayer("fire", first.Layers.Single() with
            { Emitter = emitter with { Options = emitter.Options with { FlameFade = 0, FlameFlicker = 0 } } });
        static long Alpha(Pixels pixels) => Enumerable.Range(0, pixels.Width * pixels.Height)
            .Sum(index => (long)pixels.Rgba[index * 4 + 3]);
        Assert.True(Alpha(renderer.Composite(noFade)) > Alpha(rendered));

        var snow = new ParticleEmitterSettings("snowflake", emitter.Options with
            { Emitter = ParticleEmitterKind.Rain, Wobble = .2 });
        engine.Execute(Command.Of("particle.emitter", snow, "fire"));
        first = AnimationTimeline.AtFrame(engine.Current!, 0);
        var snowfall = renderer.Composite(first);
        Assert.True(Alpha(snowfall) > 0);
        Assert.Equal(snowfall.Rgba, renderer.Composite(first with { TimelineSeconds = 2 }).Rgba);
        var preview = first with { EmitterLoopSeconds = null };
        Assert.False(renderer.Composite(preview).Rgba.SequenceEqual(renderer.Composite(preview with { TimelineSeconds = 8 }).Rgba));
    }

    [Fact]
    public void ParticleEmitterUsesSharedEmbeddedSpriteAndShowsParticlesWhenStopped()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("project", 64, 60, Color: PixelBuffer.Rgba8)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("rain", "Rain", LayerKind.ParticleEmitter,
            Transform: new(18, 12), EmitterSeed: 42)));
        var original = engine.Current!;
        var stopped = renderer.Composite(original);
        Assert.Contains(stopped.Rgba, value => value > 0);
        Assert.Equal(stopped.Rgba, renderer.Composite(AnimationTimeline.AtFrame(original, 0)).Rgba);
        Assert.NotNull(renderer.ParticleSprite(ParticleAsset.BuiltIns.Single(asset => asset.Id == "snowflake")));

        byte[] raster = [255, 0, 0, 255, 0, 0, 0, 0, 255, 0, 0, 128, 0, 0, 0, 0];
        byte[] png = renderer.EncodePng(new Pixels(2, 2, raster));
        engine.Execute(Command.Of("particle.import", new ParticleImport("spark", "Spark", png)));
        var webpSource = new Document("particle", 2, 2) { Color = PixelBuffer.Rgba8,
            Layers = [new Layer("image", "Particle image", LayerKind.Raster) { Pixels = new(2, 2, raster) }] };
        byte[] webp = renderer.ExportImage(webpSource, ImageExportFormat.WebP);
        engine.Execute(Command.Of("particle.import", new ParticleImport("glow", "Glow", webp)));
        var settings = engine.Current!.Layers.Single().Emitter! with { AssetId = "spark" };
        engine.Execute(Command.Of("particle.emitter", settings, "rain"));
        engine.Execute(Command.Of("layer.duplicate", "copy", "rain"));
        var current = engine.Current!;
        Assert.All(current.Layers, layer =>
        {
            Assert.Equal(("spark", 2, 2), (layer.Emitter!.AssetId, layer.Width, layer.Height));
            Assert.Equal(42, layer.Emitter.Options.Seed);
        });
        var source = renderer.ParticleSprite(current.ParticleCatalog().Single(item => item.Id == "spark"));
        Assert.Equal(raster, source!.Rgba);
        Assert.Null(renderer.MoveGhost(current, current.Layers[0]));
        Assert.Contains(renderer.Composite(AnimationTimeline.WithAudioTime(current, .5)).Rgba, value => value != 0);

        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, current);
            using (var archive = System.IO.Compression.ZipFile.OpenRead(path))
                Assert.Equal(new[] { "particles/ember.png", "particles/glow.webp", "particles/mist-dot.png", "particles/raindrop.png", "particles/snowflake.png", "particles/spark.png" },
                    archive.Entries.Where(entry => entry.FullName.StartsWith("particles/")).Select(entry => entry.FullName).Order().ToArray());
            var reopened = ProjectFile.Open(path);
            Assert.Equal(png, reopened.ParticleCatalog().Single(item => item.Id == "spark").Data);
            Assert.Equal(webp, reopened.ParticleCatalog().Single(item => item.Id == "glow").Data);
            Assert.Equal(settings, reopened.Layers[0].Emitter);
            Assert.Equal(renderer.Composite(current).Rgba, renderer.Composite(reopened).Rgba);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CurvesAdjustAChosenChannelAndSharpenPreservesAlpha()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        byte[] rgba = [40, 80, 120, 255, 200, 160, 120, 255, 90, 90, 90, 200];
        var layer = new Layer("art", "Art", LayerKind.Raster) { Pixels = new(3, 1, rgba) };
        var document = new Document("test", 3, 1) { Layers = [layer], Color = PixelBuffer.Rgba8 };
        var edit = new CurvesArgs([new(0, 0), new(.5, .8), new(1, 1)], LevelsChannel.Green);
        var curved = engine.Preview(document, Command.Of("layer.curves", edit, layer.Id));
        Assert.Equal((byte)40, curved.Layers[0].Pixels!.Rgba[0]);
        Assert.True(curved.Layers[0].Pixels!.Rgba[1] > 80);
        var sharpened = renderer.RasterizeLayer(document, layer with
            { Effects = [new("sharp", EffectKind.Sharpen, A: 1, B: 1)] });
        Assert.Equal(3, sharpened.Pixels.Width);
        Assert.Equal((byte)200, sharpened.Pixels.Rgba[11]);
        Assert.NotEqual(rgba, sharpened.Pixels.Rgba);
    }

    [Fact]
    public async Task AnimatedMixSupportsWaveAndMp3Export()
    {
        try
        {
            using var probe = Process.Start(new ProcessStartInfo("ffmpeg", "-version") { RedirectStandardOutput = true });
            probe!.StandardOutput.ReadToEnd();
            probe.WaitForExit();
            if (probe.ExitCode != 0) return;
        }
        catch (System.ComponentModel.Win32Exception) { return; }

        var directory = Directory.CreateTempSubdirectory("chop-mix-test-");
        try
        {
            var source = Path.Combine(directory.FullName, "tone.wav");
            using (var generator = Process.Start("ffmpeg", $"-v error -f lavfi -i sine=frequency=440:duration=1 {source}"))
            {
                generator!.WaitForExit();
                Assert.Equal(0, generator.ExitCode);
            }
            var engine = new CommandEngine(new SkiaRenderer());
            engine.Execute(Command.Of("document.create", new NewArgs("test", 32, 32)));
            engine.Execute(Command.Of("layer.importAudio", new AudioImport("sound", "Sound", source)));
            engine.Execute(Command.Of("audio.clip", new AudioClip(true), "sound"));
            engine.Execute(Command.Of("timeline.configure", AnimationTimeline.EvenlySpaced(3, 10, 10, false)));
            engine.SeekKeyFrame(1);
            engine.Execute(Command.Of("audio.mix", new AudioMixEdit(new(.5, .5, 6), 0), "sound"));
            var doc = engine.Current!;
            Assert.Equal(.8, AnimationTimeline.AudioMixAt(doc, doc.Layers.Single(), 0, .2).Volume, 8);
            Assert.Equal(6, AnimationTimeline.AudioMixAt(doc, doc.Layers.Single(), 0, .5).BassDb, 8);
            foreach (var format in new[] { ImageExportFormat.Wave, ImageExportFormat.Mp3 })
            {
                string output = Path.Combine(directory.FullName, format.ToString());
                await engine.ExportMediaAsync(output, format);
                Assert.Equal(format == ImageExportFormat.Wave ? AudioFormat.Wave : AudioFormat.Mp3,
                    AudioLayer.Identify(File.ReadAllBytes(output)));
            }
            var spans = Enumerable.Range(0, 140).Select(i => new AudioSpan(i / 160d, i / 160d + .004)).ToArray();
            engine.Execute(Command.Of("audio.samples", new[] { new AudioSample("many", 0, 0, spans) }, "sound"));
            string longGraphOutput = Path.Combine(directory.FullName, "many-spans.wav");
            await engine.ExportMediaAsync(longGraphOutput, ImageExportFormat.Wave);
            Assert.Equal(AudioFormat.Wave, AudioLayer.Identify(File.ReadAllBytes(longGraphOutput)));
        }
        finally { directory.Delete(recursive: true); }
    }
}
