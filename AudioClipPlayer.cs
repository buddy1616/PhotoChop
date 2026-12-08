using System.IO;
using System.Windows.Media;
using Chop.Core;

namespace PhotoChop;

internal sealed class AudioClipPlayer : IDisposable
{
    private readonly MediaPlayer player = new();
    private readonly AudioClip clip;
    private string? file;
    private bool disposed, opened, playing;
    private readonly TaskCompletionSource mediaReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private double? timelineTime;
    public bool Finished { get; private set; }
    public event Action? Ready;

    public AudioClipPlayer(AudioClip clip, Action<string> report)
    {
        this.clip = clip;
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
        string path = Path.Combine(Path.GetTempPath(), $"photochop-audio-{Guid.NewGuid():N}.{(format == AudioFormat.Wave ? "wav" : "mp3")}");
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            if (disposed) { File.Delete(path); return; }
            file = path;
            player.Open(new Uri(path));
            await mediaReady.Task;
        }
        catch
        {
            Delete(path);
            throw;
        }
    }

    public void Sync(double? time, bool seek = false)
    {
        timelineTime = time;
        if (!opened || disposed || !player.NaturalDuration.HasTimeSpan) return;
        double duration = player.NaturalDuration.TimeSpan.TotalSeconds;
        if (time is { } seconds && clip.SourceTime(seconds, duration) is { } source)
        {
            if (seek || !playing || Math.Abs(player.Position.TotalSeconds - source) > .25)
                player.Position = TimeSpan.FromSeconds(source);
            if (!playing) { player.Play(); playing = true; }
        }
        else if (playing)
        {
            player.Pause();
            playing = false;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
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
