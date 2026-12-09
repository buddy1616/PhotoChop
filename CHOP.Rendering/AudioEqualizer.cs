using System.Diagnostics;
using Chop.Core;

namespace Chop.Rendering;

public static class AudioEqualizer
{
    public static string Filter(AudioMix mix) => FormattableString.Invariant(
        $"bass=f=180:g={mix.BassDb},equalizer=f=1000:t=o:w=2:g={mix.MidDb},treble=f=4000:g={mix.TrebleDb}");

    public static async Task WriteWaveAsync(byte[] bytes, AudioFormat? format, AudioMix mix, string path, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-f", format == AudioFormat.Wave ? "wav" : "mp3",
                     "-i", "pipe:0", "-vn", "-af", Filter(mix), "-c:a", "pcm_s16le", "-y", path })
            start.ArgumentList.Add(arg);
        using var decoder = new Process { StartInfo = start };
        try { decoder.Start(); }
        catch (System.ComponentModel.Win32Exception error)
        { throw new InvalidDataException("Audio EQ requires FFmpeg on your PATH.", error); }
        using var registration = cancellation.Register(() =>
        {
            try { if (!decoder.HasExited) decoder.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var stderr = decoder.StandardError.ReadToEndAsync();
        try
        {
            using var input = decoder.StandardInput.BaseStream;
            await input.WriteAsync(bytes, cancellation).ConfigureAwait(false);
        }
        catch (IOException) { }
        await decoder.WaitForExitAsync().ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var diagnostics = await stderr.ConfigureAwait(false);
        if (decoder.ExitCode != 0) throw new InvalidDataException($"Audio EQ failed: {diagnostics.Trim()}");
    }
}
