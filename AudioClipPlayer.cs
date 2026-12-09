using System.IO;
using System.Windows.Media;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

internal sealed class AudioClipPlayer : IDisposable
{
    private readonly MediaPlayer player = new();
    private readonly AudioClip clip;
    private readonly AudioMix mix;
    private readonly CancellationTokenSource opening = new();
    private readonly AudioSample[]? samples;
    private double? previousSource;
    private string? file;
    private bool disposed, opened, playing;
    private readonly TaskCompletionSource mediaReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private double? timelineTime;
    public bool Finished { get; private set; }
    public event Action? Ready;

    public AudioClipPlayer(AudioClip clip, Action<string> report, AudioSample[]? samples = null, AudioMix? mix = null)
    {
        this.clip = clip;
        this.samples = samples;
        this.mix = mix ?? new();
        player.Balance = this.mix.Pan;
        player.MediaOpened += (_, _) =>
        {
            opened = true;
            Sync(timelineTime, seek: true);
            Ready?.Invoke();
            mediaReady.TrySetResult();
        };
        player.MediaFailed += (_, error) =>
        {
            Finished = true;
            if (!disposed) report(error.ErrorException.Message);
            mediaReady.TrySetResult();
        };
        player.MediaEnded += (_, _) => { playing = false; Finished = true; };
    }

    public async Task Open(byte[] bytes, AudioFormat? format)
    {
        string path = Path.Combine(Path.GetTempPath(), $"photochop-audio-{Guid.NewGuid():N}.{(mix.HasEq || format == AudioFormat.Wave ? "wav" : "mp3")}");
        try
        {
            if (mix.HasEq) await AudioEqualizer.WriteWaveAsync(bytes, format, mix, path, opening.Token);
            else await File.WriteAllBytesAsync(path, bytes, opening.Token);
            if (disposed) { File.Delete(path); return; }
            file = path;
            player.Open(new Uri(path));
            await mediaReady.Task;
        }
        catch (OperationCanceledException) when (disposed) { Delete(path); }
        catch
        {
            Delete(path);
            throw;
        }
    }

    public void Sync(double? time, bool seek = false)
    {
        var previousTime = timelineTime;
        timelineTime = time;
        if (!opened || disposed || !player.NaturalDuration.HasTimeSpan) return;
        double duration = player.NaturalDuration.TimeSpan.TotalSeconds;
        (double SourceTime, double Gain)? point = null;
        if (time is { } seconds)
        {
            if (samples is null)
            {
                if (clip.SourceTime(seconds, duration) is { } source) point = (source, 1);
            }
            else
                foreach (var sample in samples)
                {
                    point = sample.At(seconds, clip.TrimStart, clip.End(duration));
                    if (point is not null) break;
                }
        }
        if (point is { } current && time is { } now)
        {
            bool jumped = previousSource is { } lastSource && previousTime is { } lastTime &&
                Math.Abs(current.SourceTime - lastSource - (now - lastTime)) > .001;
            if (seek || jumped || !playing || Math.Abs(player.Position.TotalSeconds - current.SourceTime) > .25)
                player.Position = TimeSpan.FromSeconds(current.SourceTime);
            player.Volume = current.Gain * mix.Volume;
            previousSource = current.SourceTime;
            if (!playing) { player.Play(); playing = true; }
        }
        else if (playing)
        {
            player.Pause();
            previousSource = null;
            playing = false;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        opening.Cancel();
        opening.Dispose();
        player.Close();
        mediaReady.TrySetResult();
        if (file is not null) Delete(file);
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
