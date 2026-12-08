using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class AudioSampleTests
{
    [Fact]
    public void SliceAndMergePreserveSourceAndFades()
    {
        var sample = new AudioSample("left", 0, 2, [new(4, 6), new(9, 10)], new(2, AudioTaper.Logarithmic), new(1));
        var (left, right) = sample.Slice(3, "right");
        Assert.True(AudioSample.CanMerge([right, left]));
        var merged = AudioSample.Merge([right, left]);
        for (int i = 0; i < 30; i++)
        {
            double time = 2 + i / 10d;
            var expected = sample.At(time, 0, 12)!.Value;
            var sliced = (left.At(time, 0, 12) ?? right.At(time, 0, 12))!.Value;
            var restored = merged.At(time, 0, 12)!.Value;
            Assert.Equal(expected.SourceTime, sliced.SourceTime, 9);
            Assert.Equal(expected.Gain, sliced.Gain, 9);
            Assert.Equal(expected.SourceTime, restored.SourceTime, 9);
            Assert.Equal(expected.Gain, restored.Gain, 9);
        }
        Assert.False(AudioSample.CanMerge([left, right with { Track = 1 }]));
        Assert.False(AudioSample.CanMerge([left, right with { Position = 3.1 }]));
    }

    [Fact]
    public void TimelineSamplesPersistAndDriveVisualizerWithoutEditingSource()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 128, 64)));
        byte[] bytes = [.. "RIFF"u8, 4, 0, 0, 0, .. "WAVE"u8];
        engine.Execute(Command.Of("layer.importAudio", new AudioImport("audio", "Track", Data: bytes)));
        engine.Execute(Command.Of("audio.clip", new AudioClip(true, 0, 1, 9), "audio"));
        engine.Execute(Command.Of("audio.visualizer", new AudioVisualizerEdit(new(AudioVisualizerStyle.Spectrum), .5), "audio"));
        AudioSample first = new("first", 0, 2, [new(4, 5)], new(.25));
        AudioSample second = new("second", 1, 2.5, [new(6, 7)]);
        engine.Execute(Command.Of("audio.samples", new[] { first, second }, "audio"));
        var doc = engine.Current!;
        Assert.Equal(.5, doc.Layers.Single().AudioTime);
        Assert.Equal(4.75, AnimationTimeline.WithAudioTime(doc, 2.75).Layers.Single().AudioTime);
        Assert.Equal(6.75, AnimationTimeline.WithAudioTime(doc, 3.25).Layers.Single().AudioTime);
        Assert.Equal(-1, AnimationTimeline.WithAudioTime(doc, 4).Layers.Single().AudioTime);
        Assert.Throws<InvalidDataException>(() =>
            engine.Execute(Command.Of("audio.samples", new[] { first, second with { Track = 0 } }, "audio")));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, doc);
            var loaded = ProjectFile.Open(path).Layers.Single();
            Assert.Equal(bytes, loaded.AudioData);
            Assert.Equal(first.Spans, loaded.AudioSamples![0].Spans);
            Assert.Equal(first.FadeIn, loaded.AudioSamples[0].FadeIn);
            Assert.Equal(1, loaded.AudioSamples[1].Track);
        }
        finally { File.Delete(path); }
    }
}
