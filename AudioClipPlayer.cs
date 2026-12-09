using System.IO;
using System.Windows.Media;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

internal sealed class AudioClipPlayer : IDisposable
{
    private MediaPlayer? player;
    private readonly AudioClip clip;
    private readonly AudioSample[]? samples;
    private readonly Action<string> report;
    private AudioMix mix;
    private CancellationTokenSource? loading;
    private byte[]? bytes;
    private AudioFormat? format;
    private double? previousSource, timelineTime;
    private string? file;
    private bool disposed, playing, audible = true;
    public bool Finished { get; private set; }
    public event Action? Ready;

    public AudioClipPlayer(AudioClip clip, Action<string> report, AudioSample[]? samples = null, AudioMix? mix = null)
    {
        this.clip = clip;
        this.samples = samples;
        this.report = report;
        this.mix = mix ?? new();
    }

    public Task Open(byte[] bytes, AudioFormat? format)
    {
        this.bytes = bytes;
        this.format = format;
        return ReplaceSource();
    }

    public void SetMix(AudioMix next, bool allow = true)
    {
        if (disposed || next == mix && audible == allow) return;
        bool eqChanged = (mix.BassDb, mix.MidDb, mix.TrebleDb) != (next.BassDb, next.MidDb, next.TrebleDb);
        mix = next;
        audible = allow;
        if (player is not null) player.Balance = mix.Pan;
        Sync(timelineTime);
        if (eqChanged && bytes is not null) _ = ReplaceSource();
    }

    private async Task ReplaceSource()
    {
        loading?.Cancel();
        using var replacement = new CancellationTokenSource();
        loading = replacement;
        var settings = mix;
        string path = Path.Combine(Path.GetTempPath(), $"photochop-audio-{Guid.NewGuid():N}.{(settings.HasEq || format == AudioFormat.Wave ? "wav" : "mp3")}");
        MediaPlayer? pending = null;
        try
        {
            if (settings.HasEq) await AudioEqualizer.WriteWaveAsync(bytes!, format, settings, path, replacement.Token);
            else await File.WriteAllBytesAsync(path, bytes!, replacement.Token);
            replacement.Token.ThrowIfCancellationRequested();

            var next = pending = new MediaPlayer { Volume = 0 };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            next.MediaOpened += (_, _) => ready.TrySetResult();
            next.MediaFailed += (_, error) => ready.TrySetException(error.ErrorException);
            next.MediaEnded += (_, _) => { if (ReferenceEquals(player, next)) { playing = false; Finished = true; } };
            next.Open(new Uri(path));
            await ready.Task.WaitAsync(replacement.Token);
            replacement.Token.ThrowIfCancellationRequested();
            var previous = player;
            var previousFile = file;
            player = next;
            pending = null;
            file = path;
            playing = false;
            Finished = false;
            player.Balance = mix.Pan;
            Sync(timelineTime, seek: true);
            previous?.Close();
            if (previousFile is not null) Delete(previousFile);
            if (previous is null) Ready?.Invoke();
        }
        catch (OperationCanceledException) when (replacement.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed) report(error.Message);
            if (player is null) Finished = true;
        }
        finally
        {
            if (ReferenceEquals(loading, replacement)) loading = null;
            pending?.Close();
            if (file != path) Delete(path);
        }
    }

    public void Sync(double? time, bool seek = false)
    {
        var previousTime = timelineTime;
        timelineTime = time;
        if (disposed || player is not { NaturalDuration.HasTimeSpan: true }) return;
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
            player.Volume = audible ? current.Gain * mix.Volume : 0;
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
        loading?.Cancel();
        player?.Close();
        if (file is not null) Delete(file);
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
