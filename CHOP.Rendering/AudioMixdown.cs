using System.Diagnostics;
using System.Globalization;
using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static void ExportAudioMixdown(Document document, Stream output, ImageExportFormat format, CancellationToken cancellation)
    {
        var sources = document.AllLayers().Where(layer => layer.AudioData is not null).ToArray();
        if (sources.Length == 0) throw new InvalidDataException("Add an audio source before exporting a mixdown.");
        var settings = document.Timeline?.Settings ?? new();
        double duration = AnimationTimeline.FrameCount(settings) > 1
            ? AnimationTimeline.FrameCount(settings) / settings.FramesPerSecond
            : sources.Max(layer => AudioSpectrum.Read(layer.AudioData!).Duration);
        var temp = Directory.CreateTempSubdirectory("chop-mixdown-");
        try
        {
            var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            void Args(params string[] args) { foreach (string arg in args) info.ArgumentList.Add(arg); }
            Args("-nostdin", "-v", "error");
            for (int i = 0; i < sources.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                string path = Path.Combine(temp.FullName, i + (sources[i].AudioFormat == AudioFormat.Wave ? ".wav" : ".mp3"));
                File.WriteAllBytes(path, sources[i].AudioData!);
                Args("-i", path);
            }
            if (BuildAudioFilter(document, sources, duration, firstInput: 0) is { } filter)
            {
                string script = Path.Combine(temp.FullName, "mix.txt");
                File.WriteAllText(script, filter);
                Args("-filter_complex_script", script, "-map", "[audio]");
            }
            else Args("-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo", "-map", $"{sources.Length}:a");
            string result = Path.Combine(temp.FullName, format == ImageExportFormat.Mp3 ? "mix.mp3" : "mix.wav");
            Args("-t", duration.ToString("G17", CultureInfo.InvariantCulture), "-c:a",
                format == ImageExportFormat.Mp3 ? "libmp3lame" : "pcm_s16le", result);
            cancellation.ThrowIfCancellationRequested();
            using var process = new Process { StartInfo = info };
            try { process.Start(); }
            catch (System.ComponentModel.Win32Exception error)
            { throw new InvalidDataException("Audio export requires FFmpeg on your PATH.", error); }
            using var stop = cancellation.Register(() => StopTimelineEncoder(process));
            var errors = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            cancellation.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new InvalidDataException(errors.GetAwaiter().GetResult().Trim());
            using var encoded = File.OpenRead(result);
            encoded.CopyToAsync(output, cancellation).GetAwaiter().GetResult();
        }
        finally { temp.Delete(recursive: true); }
    }
}
