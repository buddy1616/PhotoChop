using System.Diagnostics;
using Chop.Core;
using Chop.Rendering;
using Xunit;
using ZXing;
using ZXing.Common;

namespace Chop.Tests;

public sealed class GeneratedLayerTests
{
    private static string? Scan(Pixels pixels)
    {
        var bytes = (byte[])pixels.Rgba.Clone();
        for (int i = 0; i < bytes.Length; i += 4)
            if (bytes[i + 3] == 0) bytes[i] = bytes[i + 1] = bytes[i + 2] = 255;
        var image = new RGBLuminanceSource(bytes, pixels.Width, pixels.Height, RGBLuminanceSource.BitmapFormat.RGBA32);
        return new MultiFormatReader().decode(new BinaryBitmap(new HybridBinarizer(image)))?.Text;
    }

    [Fact]
    public void QrLayerRoundTripsAndScansWithCenterOpening()
    {
        const string content = "PhotoChop 1.2 — generated QR";
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 256, 256)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("qr", "QR", LayerKind.QrCode)));
        engine.Execute(Command.Of("qr.settings", new QrCodeSettings(content, true), "qr"));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, engine.Current!);
            var reopened = ProjectFile.Open(path);
            var pixels = renderer.Composite(reopened);
            Assert.Equal(content, Scan(pixels));
            Assert.Equal(new byte[] { 255, 255, 255, 255 }, pixels.Rgba.AsSpan((128 * 256 + 128) * 4, 4).ToArray());
            Assert.True(CommandEngine.SupportsEffect(reopened.Layers.Single(layer => layer.Id == "qr"), EffectKind.ColorOverlay));
            Assert.Equal("Photoshop Sucks", Scan(SkiaRenderer.QrIcon()));
            engine.Execute(Command.Of("layer.moveContent", new PointD(10, 10), "qr"));
            Assert.Equal(content, engine.Current!.Layers.Single(layer => layer.Id == "qr").QrCode!.Content);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DottedQrWithRoundedColoredFrameStillScans()
    {
        const string content = "Rounded dots";
        var settings = new QrCodeSettings(content, true, QrModuleShape.Dot, 32, 8, "#FFFFEEBB", "#FF182738");
        var pixels = SkiaRenderer.RenderQrCode(settings, 256);
        Assert.Equal(content, Scan(pixels));
        Assert.Equal(0, pixels.Rgba[3]);
        Assert.Equal(new byte[] { 255, 238, 187, 255 }, pixels.Rgba.AsSpan((128 * 256 + 128) * 4, 4).ToArray());
        int topMiddle = 128 * 4;
        Assert.Equal(new byte[] { 255, 238, 187, 255 }, pixels.Rgba[topMiddle..(topMiddle + 4)]);
        Assert.False(SkiaRenderer.RenderQrCode(settings with { ModuleShape = QrModuleShape.Square }, 256).Rgba
            .SequenceEqual(pixels.Rgba));
        Assert.Throws<InvalidDataException>(() => (settings with { Padding = 0 }).Validate());
        Assert.Throws<InvalidDataException>(() => (settings with { CenterPercent = 41 }).Validate());
        var larger = SkiaRenderer.RenderQrCode(settings with { CenterPercent = 40 }, 256);
        Assert.True(larger.Rgba.Where((_, i) => i % 4 == 0).Count(red => red == 24) <
            pixels.Rgba.Where((_, i) => i % 4 == 0).Count(red => red == 24));
    }

    [Fact]
    public void AudioTimeIsKeyedAndDurationIsSetInSeconds()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 128, 64)));
        engine.Execute(Command.Of("layer.importAudio", new AudioImport("audio", "Track",
            Data: [.. "RIFF"u8, 4, 0, 0, 0, .. "WAVE"u8])));
        engine.Execute(Command.Of("timeline.duration", 3.25));
        var settings = engine.Current!.Timeline!.Settings;
        Assert.Equal(3.25, AnimationTimeline.FrameCount(settings) / settings.FramesPerSecond, 8);
        engine.Execute(Command.Of("audio.time", .25, "audio"));
        engine.SeekKeyFrame(1);
        engine.Execute(Command.Of("audio.visualizer",
            new AudioVisualizerEdit(new(AudioVisualizerStyle.Spectrum, Upper: false, Lower: true), 2.25), "audio"));
        var document = engine.Current!;
        Assert.Equal(.25, AnimationTimeline.AtKeyFrame(document, 0).Layers.Single(layer => layer.Id == "audio").AudioTime);
        Assert.Equal(2.25, AnimationTimeline.AtKeyFrame(document, 1).Layers.Single(layer => layer.Id == "audio").AudioTime);
        Assert.InRange(AnimationTimeline.AtFrame(document, 1).Layers.Single(layer => layer.Id == "audio").AudioTime, .251, .5);
    }

    [Fact]
    public void AudioClipTrimmingAndPlacementRoundTrip()
    {
        var renderer = new SkiaRenderer();
        var engine = new CommandEngine(renderer);
        engine.Execute(Command.Of("document.create", new NewArgs("test", 128, 64)));
        engine.Execute(Command.Of("layer.importAudio", new AudioImport("audio", "Track",
            Data: [.. "RIFF"u8, 4, 0, 0, 0, .. "WAVE"u8])));
        var clip = new AudioClip(true, 2, 1, 3);
        engine.Execute(Command.Of("audio.clip", clip, "audio"));
        Assert.Null(clip.SourceTime(1.99, 6));
        Assert.Equal(1, clip.SourceTime(2, 6));
        Assert.Equal(2, clip.SourceTime(3, 6));
        Assert.Null(clip.SourceTime(4, 6));
        Assert.Null(clip.SourceTime(3, 2));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".chop");
        try
        {
            ProjectFile.Save(path, engine.Current!);
            Assert.Equal(clip, ProjectFile.Open(path).AllLayers().Single(layer => layer.Id == "audio").AudioClip);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SpectrumRespondsToAudioTimeAndAcceptsEffects()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("ffmpeg", "-version")
                { RedirectStandardOutput = true, UseShellExecute = false });
            _ = process?.StandardOutput.ReadToEnd();
            process?.WaitForExit();
        }
        catch (System.ComponentModel.Win32Exception) { return; }

        const int rate = 24000;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + rate * 2); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate);
        writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(rate * 2);
        for (int i = 0; i < rate; i++)
            writer.Write(i < rate / 2 ? (short)0 : (short)(24_000 * Math.Sin(2 * Math.PI * 440 * i / rate)));
        byte[] audio = stream.ToArray();
        var layer = new Layer("audio", "Track", LayerKind.Audio)
        {
            AudioData = audio, AudioFormat = AudioFormat.Wave, Visualizer = new(AudioVisualizerStyle.Spectrum),
            Width = 128, Height = 48,
        };
        var renderer = new SkiaRenderer();
        var document = new Document("test", 128, 48) { Layers = [layer] };
        var spectrum = AudioSpectrum.Read(audio);
        Assert.Equal(1, spectrum.Duration, 6);
        Assert.Equal(0, spectrum.Peak(.1, .2));
        Assert.InRange(spectrum.Peak(.7, .8), .7, .8);
        Assert.All(renderer.Composite(document with { Layers = [layer with { AudioTime = .2 }] }).Rgba, b => Assert.Equal(0, b));
        var active = document with { Layers = [layer with { AudioTime = .75 }] };
        var visible = renderer.Composite(active);
        var recolored = renderer.Composite(active with
        {
            Layers = [active.Layers[0] with { Effects = [new("ink", EffectKind.ColorOverlay, Ink: "#FFFF0000")] }]
        });
        Assert.Contains(Enumerable.Range(0, 128 * 48), i => visible.Rgba[i * 4 + 3] > 0);
        Assert.NotEqual(visible.Rgba, recolored.Rgba);
        Assert.True(spectrum.Value(.75, 0, 1, 350, 550) > .8);
        Assert.True(spectrum.Value(.75, 0, 1, 2000, 3500) < .05);
        var repeat = new Effect("repeat", EffectKind.Replicator)
            { Replication = new(ReplicationDirection.Positive, 1, 199, ReplicationDirection.Positive, 1, 63) };
        var repeated = active.Layers[0] with { Effects = [repeat] };
        var loud = renderer.RasterizeLayer(active, repeated);
        var silent = renderer.RasterizeLayer(active, repeated with { AudioTime = .2 });
        Assert.Equal(391, loud.Pixels.Width);
        Assert.Equal(123, loud.Pixels.Height);
        Assert.Equal((loud.X, loud.Y, loud.Pixels.Width, loud.Pixels.Height),
            (silent.X, silent.Y, silent.Pixels.Width, silent.Pixels.Height));
        var narrower = repeated with { Visualizer = repeated.Visualizer! with
            { Bands = 24, ValueSteps = 15, HighPassHz = 350, LowPassHz = 550, Lower = true } };
        var changed = renderer.RasterizeLayer(active, narrower);
        Assert.Equal((199, 183), (changed.Pixels.Width, changed.Pixels.Height));
        var plot = active.Layers[0] with { Visualizer = layer.Visualizer! with { Style = AudioVisualizerStyle.Line } };
        var curve = renderer.RasterizeLayer(active, plot);
        var angular = renderer.RasterizeLayer(active, plot with { Visualizer = plot.Visualizer! with { LineStyle = AudioLineStyle.HardLine } });
        Assert.Contains(curve.Pixels.Rgba, sample => sample > 0);
        Assert.False(curve.Pixels.Rgba.SequenceEqual(angular.Pixels.Rgba));
        var waveform = renderer.RasterizeLayer(active, plot with { Visualizer = plot.Visualizer! with { Style = AudioVisualizerStyle.Waveform } });
        Assert.Contains(waveform.Pixels.Rgba, sample => sample > 0);
        foreach (var style in new[] { AudioVisualizerStyle.CircularSpectrum, AudioVisualizerStyle.CircularLine, AudioVisualizerStyle.CircularWaveform })
        {
            var ring = renderer.RasterizeLayer(active, plot with { Visualizer = plot.Visualizer! with
                { Style = style, Radius = 24, Excursion = 12, Thickness = 3 } });
            Assert.Equal((80, 80), (ring.Pixels.Width, ring.Pixels.Height));
            Assert.Contains(ring.Pixels.Rgba, sample => sample > 0);
            Assert.Equal(0, ring.Pixels.Rgba[(40 * 80 + 40) * 4 + 3]);
        }
        var edge = renderer.RasterizeLayer(active, plot with { Visualizer = plot.Visualizer! with
            { Style = AudioVisualizerStyle.RadialVignette, Coverage = .5 } });
        Assert.Equal(0, edge.Pixels.Rgba[((edge.Pixels.Height / 2) * edge.Pixels.Width + edge.Pixels.Width / 2) * 4 + 3]);
        Assert.Contains(edge.Pixels.Rgba, sample => sample > 0);
        var signalSource = active.Layers[0];
        var shape = new Layer("monitor", "Monitor", LayerKind.Rectangle);
        var mapped = renderer.ApplyAutoMatrix(active with
        {
            Layers = [signalSource, shape],
            AutoMatrixLinks = [new("drive", new(shape.Id, "Opacity"), new(signalSource.Id, "Mids"))]
        });
        Assert.InRange(mapped.Layers[1].Opacity, .8, 1);
        Assert.Throws<InvalidDataException>(() => new AudioVisualizer(HighPassHz: 1800, LowPassHz: 900).Validate());
    }
}
