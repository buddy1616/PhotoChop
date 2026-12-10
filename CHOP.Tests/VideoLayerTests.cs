using System.Diagnostics;
using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class VideoLayerTests
{
    [Fact]
    public async Task Mp4PairPersistsAndEditedTimelineRendersAndExports()
    {
        if (!Available("ffmpeg") || !Available("ffprobe")) return;
        var directory = Directory.CreateTempSubdirectory("chop-video-test-");
        string source = Path.Combine(directory.FullName, "source.mp4");
        string saved = Path.Combine(directory.FullName, "project.chop");
        string output = Path.Combine(directory.FullName, "output.mp4");
        try
        {
            Run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=red:s=32x24:r=8:d=0.5",
                "-f", "lavfi", "-i", "color=blue:s=32x24:r=8:d=0.5", "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
                "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]", "-map", "[v]", "-map", "2:a",
                "-c:v", "libx264", "-threads", "1", "-c:a", "aac", source);
            var imported = VideoMedia.Import(source, "video", "sound");
            var renderer = new SkiaRenderer();
            var engine = new CommandEngine(renderer);
            engine.Execute(Command.Of("document.create", new NewArgs("test", 32, 24)));
            engine.Execute(Command.Of("layer.importVideo", imported));
            Assert.Equal(new[] { LayerKind.Audio, LayerKind.Video }, engine.Current!.Layers.Select(layer => layer.Kind));
            Assert.Equal(AudioFormat.Mp3, engine.Current.Layers[0].AudioFormat);
            Assert.True(renderer.Composite(engine.Current).Rgba[0] > 200);
            engine.Execute(Command.Of("audio.time", .75, "video"));
            Assert.True(renderer.Composite(engine.Current!).Rgba[2] > 200);
            var earlyThumbnail = Assert.IsType<Pixels>(VideoMedia.Thumbnail(imported.Source, imported.Video, 1));
            var lateThumbnail = Assert.IsType<Pixels>(VideoMedia.Thumbnail(imported.Source, imported.Video, 6));
            Assert.True(earlyThumbnail.Rgba[0] > 200);
            Assert.True(lateThumbnail.Rgba[2] > 200);
            Assert.True(renderer.Composite(engine.Current!).Rgba[2] > 200);

            engine.Execute(Command.Of("mask.add", 0, "video"));
            engine.Execute(Command.Of("effect.add", new Effect("gray", EffectKind.Grayscale), "video"));
            engine.Execute(Command.Of("layer.warpPixels", new WarpArgs(SpatialKind.FreeTransform,
                new(0, 0, 32, 24), [new(2, 0), new(34, 0), new(34, 24), new(2, 24)]), "video"));
            Assert.Equal(LayerKind.Video, engine.Current!.Layers[^1].Kind);
            engine.Execute(Command.Of("audio.clip", new AudioClip(true), "video"));
            Assert.True(engine.Current!.Layers[0].AudioClip!.OnTimeline);
            engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 6, 8)));

            var initial = new AudioSample("source", 0, 0, [new(0, 1)]);
            var (left, right) = initial.Slice(.5, "right");
            var sliced = engine.Preview(engine.Current!, Command.Of("timeline.sliceAll",
                new Dictionary<string, AudioSample[]> { ["video"] = [left, right], ["sound"] = [left, right] }));
            Assert.All(sliced.Layers, layer => Assert.Equal(new[] { .5, .5 }, layer.AudioSamples!.Select(sample => sample.Duration)));
            engine.Execute(Command.Of("audio.samples", new[] { right with { Position = 0, FadeIn = new(.25) },
                left with { Position = .5, Track = 1 } }, "video"));
            engine.Execute(Command.Of("audio.samples", new[] { right with { Position = .25 }, left with { Position = .75 } }, "sound"));

            ProjectFile.Save(saved, engine.Current!);
            File.Delete(source);
            var restored = ProjectFile.Open(saved);
            var video = restored.Layers.Single(layer => layer.Kind == LayerKind.Video);
            Assert.Equal(imported.Video, video.VideoData);
            Assert.NotNull(video.Mask);
            Assert.Single(video.Effects);
            var earlier = AnimationTimeline.AtFrame(restored, 1).Layers[^1];
            Assert.InRange(earlier.AudioTime, .624, .626);
            Assert.InRange(earlier.VideoGain, .499, .501);
            Assert.Equal(.125, AnimationTimeline.AtFrame(restored, 5).Layers[^1].AudioTime, 6);

            var export = new CommandEngine(renderer);
            export.Execute(Command.Of("document.open", new OpenArgs(saved, File.ReadAllBytes(saved))));
            await export.ExportMediaAsync(output, ImageExportFormat.Mp4);
            string streams = Run("ffprobe", "-v", "error", "-show_entries", "stream=codec_type", "-of", "csv=p=0", output);
            Assert.Contains("video", streams);
            Assert.Contains("audio", streams);
            string webm = Path.Combine(directory.FullName, "output.webm");
            await export.ExportMediaAsync(webm, ImageExportFormat.WebM);
            string webmStreams = Run("ffprobe", "-v", "error", "-show_entries", "stream=codec_name", "-of", "csv=p=0", webm);
            Assert.True(webmStreams.Contains("vp9") || webmStreams.Contains("vp8"), webmStreams);
            Assert.True(webmStreams.Contains("opus") || webmStreams.Contains("vorbis"), webmStreams);
            string frames = Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-count_frames",
                "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", webm);
            Assert.Equal(AnimationTimeline.FrameCount(restored.Timeline!.Settings).ToString(), frames.Trim());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void ReplacingSourcesPreservesTimelineAndLayerSettings()
    {
        if (!Available("ffmpeg") || !Available("ffprobe")) return;
        var directory = Directory.CreateTempSubdirectory("chop-replace-media-test-");
        try
        {
            string oldPath = Path.Combine(directory.FullName, "old.mp4");
            string nextPath = Path.Combine(directory.FullName, "next.mp4");
            string wavePath = Path.Combine(directory.FullName, "next.wav");
            Run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=red:s=32x24:r=8:d=1",
                "-c:v", "libx264", "-threads", "1", oldPath);
            Run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=blue:s=48x32:r=8:d=0.5",
                "-c:v", "libx264", "-threads", "1", nextPath);
            Run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "sine=frequency=880:duration=0.5", wavePath);
            var original = VideoMedia.Import(oldPath, "video", "sound");
            var replacement = VideoMedia.ReadSource(nextPath);
            byte[] wave = AudioLayer.Read(wavePath);
            var renderer = new SkiaRenderer();
            var engine = new CommandEngine(renderer);
            engine.Execute(Command.Of("document.create", new NewArgs("test", 48, 32)));
            engine.Execute(Command.Of("layer.importVideo", original));
            engine.Execute(Command.Of("mask.add", 0, "video"));
            engine.Execute(Command.Of("effect.add", new Effect("gray", EffectKind.Grayscale), "video"));
            engine.Execute(Command.Of("audio.clip", new AudioClip(true), "video"));
            engine.Execute(Command.Of("audio.samples", new[] { new AudioSample("slice", 1, .25, [new(0, 1)]) }, "video"));
            engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 6, 8)));
            engine.SeekKeyFrame(1);
            var initial = engine.Current!.Layers[^1];

            engine.Execute(Command.Of("video.replaceSource", replacement, "video"));
            var updated = engine.Current!.Layers[^1];
            Assert.Equal("video", updated.Id);
            Assert.Equal(initial.Transform, updated.Transform);
            Assert.Same(initial.Mask, updated.Mask);
            Assert.Equal(initial.Effects, updated.Effects);
            Assert.Equal(initial.AudioSamples, updated.AudioSamples);
            Assert.Equal(48, updated.Width);
            Assert.Equal(original.Audio, engine.Current!.Layers[0].AudioData);
            Assert.True(VideoMedia.Preview(updated, 0)!.Rgba[2] > 200);
            Assert.Equal(-1, AnimationTimeline.AtFrame(engine.Current!, 6).Layers[^1].AudioTime);
            engine.Execute(Command.Of("history.undo", 0));
            Assert.Equal(original.Video, engine.Current!.Layers[^1].VideoData);
            engine.Execute(Command.Of("history.redo", 0));

            engine.Execute(Command.Of("audio.replaceSource", wave, "sound"));
            var saved = Path.Combine(directory.FullName, "saved.chop");
            ProjectFile.Save(saved, engine.Current!);
            File.Delete(nextPath);
            File.Delete(wavePath);
            var restored = ProjectFile.Open(saved);
            Assert.Equal(replacement.Data, restored.Layers[^1].VideoData);
            Assert.Equal(wave, restored.Layers[0].AudioData);
            Assert.Equal(AudioFormat.Wave, restored.Layers[0].AudioFormat);
            Assert.True(restored.Layers[0].AudioClip!.OnTimeline);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static bool Available(string tool)
    {
        try { Run(tool, "-version"); return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static string Run(string tool, params string[] args)
    {
        var info = new ProcessStartInfo(tool)
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors.GetAwaiter().GetResult());
        return output;
    }
}
