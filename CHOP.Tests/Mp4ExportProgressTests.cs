using System.Diagnostics;
using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class Mp4ExportProgressTests
{
    [Fact]
    public void EstimateWaitsForEnoughFramesAndExcludesStartup()
    {
        var estimate = new ExportTimeEstimate();
        Assert.Null(estimate.Remaining(new(1, 4487), TimeSpan.FromSeconds(18)));
        Assert.Null(estimate.Remaining(new(5, 4487), TimeSpan.FromSeconds(20)));
        Assert.Equal(TimeSpan.FromSeconds(892.4), estimate.Remaining(new(25, 4487), TimeSpan.FromSeconds(22.8)));
    }

    [Fact]
    public async Task Mp4ExportReportsFramesAndWritesTheFinishedFile()
    {
        if (!HasMp4Encoder()) return;

        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 16, 16)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("text", "Text", LayerKind.Text)));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 2, 24)));
        var progress = new RecordedProgress();
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp4");
        try
        {
            int renders = 0;
            await engine.ExportMediaAsync(path, ImageExportFormat.Mp4, progress, renderVideoFrame: frame =>
            {
                Assert.Equal(LayerKind.Raster, Assert.Single(frame.Layers).Kind);
                Assert.Equal(LayerKind.Text, Assert.Single(engine.Current!.Layers).Kind);
                renders++;
                return new(null, "CPU fallback");
            });
            Assert.Equal(1, renders);
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8));
            Assert.Equal(1, progress.Frames.First().Completed);
            Assert.Equal(4, progress.Frames.Last().Completed);
            Assert.All(progress.Frames, frame =>
            {
                Assert.Equal(4, frame.Total);
                Assert.Equal("CPU fallback", frame.Backend);
                Assert.True(frame.RenderMillisecondsPerFrame > 0);
                Assert.True(frame.EncoderMillisecondsPerFrame > 0);
            });
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CancelingMp4ExportPreservesExistingDestination()
    {
        if (!HasMp4Encoder()) return;
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 16, 16)));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 20, 24)));
        using var cancellation = new CancellationTokenSource();
        var directory = Directory.CreateTempSubdirectory();
        string path = Path.Combine(directory.FullName, "existing.mp4");
        try
        {
            File.WriteAllText(path, "original");
            var progress = new RecordedProgress(() => cancellation.Cancel());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                engine.ExportMediaAsync(path, ImageExportFormat.Mp4, progress, cancellation.Token));
            Assert.NotEmpty(progress.Frames);
            Assert.Equal("original", File.ReadAllText(path));
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static bool HasMp4Encoder()
    {
        try
        {
            using var encoder = Process.Start(new ProcessStartInfo("ffmpeg", "-hide_banner -encoders")
                { RedirectStandardOutput = true, UseShellExecute = false });
            if (encoder is null || !encoder.StandardOutput.ReadToEnd().Contains("libx264", StringComparison.Ordinal)) return false;
            encoder.WaitForExit();
        }
        catch (System.ComponentModel.Win32Exception) { return false; }

        return true;
    }

    private sealed class RecordedProgress(Action? onReport = null) : IProgress<ExportFrameProgress>
    {
        public List<ExportFrameProgress> Frames { get; } = [];
        public void Report(ExportFrameProgress value)
        {
            Frames.Add(value);
            onReport?.Invoke();
        }
    }
}
