using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Chop.Core;

namespace Chop.Rendering;

public static class VideoMedia
{
    private static readonly ConditionalWeakTable<byte[], Decoder> decoders = new();

    public static VideoImport Import(string path, string id, string audioId)
    {
        var (media, hasAudio) = Read(path);
        string[] audioInput = hasAudio ? ["-i", path, "-map", "0:a:0"] :
            ["-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo", "-t", Number(media.Source.Duration)];
        byte[] audio = ReadProcess("ffmpeg", AudioLayer.MaxBytes,
            ["-v", "error", .. audioInput, "-vn", "-c:a", "libmp3lame", "-b:a", "192k", "-f", "mp3", "pipe:1"]);
        return new(id, audioId, Path.GetFileNameWithoutExtension(path), media.Source, media.Data, audio);
    }

    public static VideoReplacement ReadSource(string path) => Read(path).Media;

    private static (VideoReplacement Media, bool HasAudio) Read(string path)
    {
        using var source = File.OpenRead(path);
        if (source.Length is < 12 or > VideoSource.MaxBytes)
            throw new InvalidDataException("Choose an MP4 video up to 256 MiB.");
        var video = new byte[(int)source.Length];
        source.ReadExactly(video);
        VideoSource.ValidateData(video);

        using var probe = JsonDocument.Parse(ReadProcess("ffprobe", 1024 * 1024,
            "-v", "error", "-show_streams", "-show_format", "-of", "json", path));
        var streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var track = streams.FirstOrDefault(item => item.GetProperty("codec_type").GetString() == "video" &&
            (!item.TryGetProperty("disposition", out var flags) || flags.GetProperty("attached_pic").GetInt32() == 0));
        if (track.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("The MP4 has no video track.");
        double duration = MetadataNumber(track, "duration");
        if (!(duration > 0)) duration = MetadataNumber(probe.RootElement.GetProperty("format"), "duration");
        string[] rate = (track.GetProperty("avg_frame_rate").GetString() ?? "").Split('/');
        double fps = rate.Length == 2 && double.TryParse(rate[0], CultureInfo.InvariantCulture, out double numerator) &&
            double.TryParse(rate[1], CultureInfo.InvariantCulture, out double denominator) && denominator > 0 ? numerator / denominator : 0;
        if (!(fps > 0)) fps = 30;
        int width = track.GetProperty("width").GetInt32(), height = track.GetProperty("height").GetInt32();
        if (track.TryGetProperty("side_data_list", out var sideData) &&
            sideData.EnumerateArray().Any(entry => entry.TryGetProperty("rotation", out var rotation) &&
                rotation.TryGetDouble(out double angle) && Math.Abs(angle % 180) == 90))
            (width, height) = (height, width);
        var info = new VideoSource(width, height, duration, Math.Min(fps, 240));
        info.Validate();
        bool hasAudio = streams.Any(item => item.GetProperty("codec_type").GetString() == "audio");
        return (new(info, video), hasAudio);
    }

    internal static Pixels? Frame(Layer layer) => layer.AudioTime < 0 ||
        layer.Video is not { } info || layer.VideoData is not { } data
        ? null : decoders.GetValue(data, bytes => new Decoder(bytes)).Read(info, layer.AudioTime);

    public static Pixels? Preview(Layer layer, double seconds) => Frame(layer with { AudioTime = seconds });

    // Decode small timeline frames without seeking or locking the interactive playback stream.
    public static Pixels? Thumbnail(VideoSource source, byte[] data, int frame)
    {
        const int maxWidth = 144, maxHeight = 72;
        double scale = Math.Min(maxWidth / (double)source.Width, maxHeight / (double)source.Height);
        int width = Math.Max(1, (int)Math.Round(source.Width * scale));
        int height = Math.Max(1, (int)Math.Round(source.Height * scale));
        var decoder = decoders.GetValue(data, bytes => new Decoder(bytes));
        int size = width * height * 4;
        byte[] rgba = ReadProcess("ffmpeg", size, "-nostdin", "-v", "error", "-threads", "1",
            "-ss", Number(frame / source.FramesPerSecond), "-i", decoder.PathOnDisk, "-map", "0:V:0",
            "-an", "-frames:v", "1", "-vf", $"scale={width}:{height}", "-threads", "1",
            "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1");
        GC.KeepAlive(decoder);
        return rgba.Length == size ? new(width, height, rgba) : null;
    }

    private static string Number(double value) => value.ToString("G17", CultureInfo.InvariantCulture);

    private static double MetadataNumber(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && double.TryParse(value.ToString(), CultureInfo.InvariantCulture, out double result) ? result : 0;

    private static Process Start(string name, params string[] args)
    {
        var start = new ProcessStartInfo(name)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        try { return Process.Start(start) ?? throw new InvalidDataException("The media process could not start."); }
        catch (System.ComponentModel.Win32Exception error)
        { throw new InvalidDataException("MP4 layers require FFmpeg and FFprobe on your PATH.", error); }
    }

    private static byte[] ReadProcess(string name, int limit, params string[] args)
    {
        using var process = Start(name, args);
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            using var output = new MemoryStream();
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = process.StandardOutput.BaseStream.Read(buffer)) != 0)
            {
                if (output.Length + read > limit) throw new InvalidDataException("The extracted media exceeds the supported size.");
                output.Write(buffer, 0, read);
            }
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidDataException(errors.GetAwaiter().GetResult().Trim());
            return output.ToArray();
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private sealed class Decoder
    {
        private readonly object gate = new();
        private readonly string path = Path.Combine(Path.GetTempPath(), $"photochop-video-{Guid.NewGuid():N}.mp4");
        public string PathOnDisk => path;
        private readonly Timer idle;
        private Process? process;
        private Task<string>? errors;
        private Pixels? current;
        private int index = -1;

        public Decoder(byte[] data)
        {
            File.WriteAllBytes(path, data);
            var weak = new WeakReference<Decoder>(this);
            idle = new Timer(_ =>
            {
                if (weak.TryGetTarget(out var decoder))
                    lock (decoder.gate) decoder.CloseProcess();
            });
        }

        public Pixels Read(VideoSource source, double time)
        {
            int desired = Math.Clamp((int)Math.Floor(time * source.FramesPerSecond), 0,
                Math.Max(0, (int)Math.Ceiling(source.Duration * source.FramesPerSecond) - 1));
            lock (gate)
            {
                if (desired == index && current is not null) return current;
                if (process is null || desired < index || desired - index > 16)
                {
                    CloseProcess();
                    process = Start("ffmpeg", "-nostdin", "-v", "error", "-ss", Number(desired / source.FramesPerSecond),
                        "-i", path, "-map", "0:V:0", "-an", "-vf",
                        $"fps={Number(source.FramesPerSecond)},scale={source.Width}:{source.Height}", "-threads", "1",
                        "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1");
                    errors = process.StandardError.ReadToEndAsync();
                    index = desired - 1;
                    current = null;
                }

                while (index < desired)
                {
                    var rgba = GC.AllocateUninitializedArray<byte>(checked(source.Width * source.Height * 4));
                    try { process.StandardOutput.BaseStream.ReadExactly(rgba); }
                    catch (EndOfStreamException error)
                    {
                        process.WaitForExit();
                        string details = errors!.GetAwaiter().GetResult().Trim();
                        CloseProcess();
                        if (current is not null && details.Length == 0) return current;
                        throw new InvalidDataException(details.Length == 0 ? "Could not decode the selected video frame." : details, error);
                    }
                    current = new(source.Width, source.Height, rgba);
                    index++;
                }
                idle.Change(TimeSpan.FromSeconds(4), Timeout.InfiniteTimeSpan);
                return current!;
            }
        }

        private void CloseProcess()
        {
            if (process is null) return;
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally { process.Dispose(); process = null; }
        }

        ~Decoder()
        {
            idle?.Dispose();
            CloseProcess();
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
