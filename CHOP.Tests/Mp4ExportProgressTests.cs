using System.Diagnostics;
using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class Mp4ExportProgressTests
{
    [Fact]
    public async Task Mp4ExportReportsFramesAndWritesTheFinishedFile()
    {
        try
        {
            using var encoder = Process.Start(new ProcessStartInfo("ffmpeg", "-hide_banner -encoders")
                { RedirectStandardOutput = true, UseShellExecute = false });
            if (encoder is null || !encoder.StandardOutput.ReadToEnd().Contains("libx264", StringComparison.Ordinal)) return;
            encoder.WaitForExit();
        }
        catch (System.ComponentModel.Win32Exception) { return; }

        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("test", 16, 16)));
        engine.Execute(Command.Of("timeline.configure", new TimelineSettings(2, 2, 24)));
        var progress = new RecordedProgress();
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp4");
        try
        {
            await engine.ExportMediaAsync(path, ImageExportFormat.Mp4, progress);
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8));
            Assert.Equal(new ExportFrameProgress(1, 4), progress.Frames.First());
            Assert.Equal(new ExportFrameProgress(4, 4), progress.Frames.Last());
        }
        finally { File.Delete(path); }
    }

    private sealed class RecordedProgress : IProgress<ExportFrameProgress>
    {
        public List<ExportFrameProgress> Frames { get; } = [];
        public void Report(ExportFrameProgress value) => Frames.Add(value);
    }
}
