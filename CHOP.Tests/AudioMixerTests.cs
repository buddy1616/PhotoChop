using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class AudioMixerTests
{
    [Fact]
    public void MixCommandsPreserveIndependentTracksAndRoundTrip()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 20, 20)));
        engine.Execute(Command.Of("layer.importAudio", new AudioImport("audio", "Track",
            Data: [.. "RIFF"u8, 4, 0, 0, 0, .. "WAVE"u8])));
        var layerMix = new AudioMix(.8, -.3, 6, -2, 1);
        var trackMix = new AudioMix(.5, .6, -4, 0, 2, Solo: true);
        engine.Execute(Command.Of("audio.mix", new AudioMixEdit(layerMix), "audio"));
        engine.Execute(Command.Of("audio.mix", new AudioMixEdit(trackMix, 1), "audio"));
        engine.Execute(Command.Of("audio.mix", new AudioMixEdit(new(Mute: true), 2), "audio"));
        var effective = layerMix.WithTrack(trackMix);
        Assert.Equal(.4, effective.Volume, 8);
        Assert.Equal(.3, effective.Pan, 8);
        Assert.Equal(2, effective.BassDb);
        Assert.True(effective.Solo);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, engine.Current!);
            var reopened = ProjectFile.Open(path).Layers.Single();
            Assert.Equal(layerMix, reopened.AudioMix);
            Assert.Equal(trackMix, reopened.AudioTrackMixes![1]);
            Assert.True(reopened.AudioTrackMixes[2].Mute);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FillRgbaChannelsAndLinkFactorsCanBeControlledIndependently()
    {
        var layer = new Layer("fill", "Fill", LayerKind.Fill) { Color = "#FF102030", Opacity = .5 };
        var options = AutoMatrix.Options(layer, source: false).Where(option => option.Property.Path.StartsWith("Color.")).ToArray();
        Assert.Equal(new[] { "Color.Red", "Color.Green", "Color.Blue", "Color.Alpha" }, options.Select(option => option.Property.Path));
        var source = new AutoProperty(layer.Id, "Opacity");
        var document = new Document("test", 20, 20)
        {
            Layers = [layer],
            AutoMatrixLinks =
            [
                new("red", new(layer.Id, "Color.Red"), source, Factor: .5),
                new("green", new(layer.Id, "Color.Green"), source),
                new("blue", new(layer.Id, "Color.Blue"), source, TargetMin: .25, Factor: 0),
                new("alpha", new(layer.Id, "Color.Alpha"), source, Factor: 2)
            ]
        };
        AutoMatrix.Validate(document.AutoMatrixLinks);
        var result = AutoMatrix.Evaluate(document, (_, _) => null).Layers.Single();
        Assert.Equal("#FF408040", result.Color);
        Assert.Equal("#FF102030", layer.Color);
    }
}
