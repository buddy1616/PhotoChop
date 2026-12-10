using System.Diagnostics;
using System.Globalization;
using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public void ExportTimelineMedia(Document document, Stream output, ImageExportFormat format, bool loop, IProgress<ExportFrameProgress>? progress = null, CancellationToken cancellation = default,
        Func<Document, VideoFrameRender>? renderVideoFrame = null)
    {
        if (format is ImageExportFormat.Mp3 or ImageExportFormat.Wave)
        {
            ExportAudioMixdown(document, output, format, cancellation);
            return;
        }
        document = ResolveFloating(document);
        var settings = document.Timeline?.Settings ?? new();
        AnimationTimeline.ValidateSettings(settings);
        bool video = format is ImageExportFormat.Mp4 or ImageExportFormat.WebM;
        bool still = format == ImageExportFormat.Gif;
        int count = still ? 1 : AnimationTimeline.FrameCount(settings);
        double fps = settings.FramesPerSecond;
        var audio = video ? AnimationTimeline.AtKeyFrame(document, 0).AllLayers()
            .Where(layer => layer.Kind == LayerKind.Audio && layer.Visible && layer.AudioData is not null).ToArray() : [];
        var temporary = audio.Length == 0 ? null : Directory.CreateTempSubdirectory("chop-audio-");
        try { EncodeTimeline(document, output, loop, video, format == ImageExportFormat.WebM, still, count, fps, audio, temporary?.FullName, progress, cancellation, renderVideoFrame); }
        finally { temporary?.Delete(recursive: true); }
    }

    private void EncodeTimeline(Document document, Stream output, bool loop, bool video, bool webm, bool still, int count,
        double fps, Layer[] audio, string? audioDirectory, IProgress<ExportFrameProgress>? progress, CancellationToken cancellation,
        Func<Document, VideoFrameRender>? renderVideoFrame)
    {
        var codecs = webm ? ReadWebmEncoders(cancellation) : null;
        var start = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        void Args(params string[] arguments) { foreach (var argument in arguments) start.ArgumentList.Add(argument); }
        Args("-hide_banner", "-loglevel", "error", "-filter_threads", "1", "-filter_complex_threads", "1",
            "-f", "rawvideo", "-pixel_format", "rgba", "-video_size", $"{document.Width}x{document.Height}",
            "-framerate", fps.ToString("G", CultureInfo.InvariantCulture), "-i", "pipe:0");
        if (video)
        {
            for (int i = 0; i < audio.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                string name = Path.Combine(audioDirectory!, $"{i}.{(audio[i].AudioFormat == AudioFormat.Wave ? "wav" : "mp3")}");
                File.WriteAllBytes(name, audio[i].AudioData!);
                Args("-i", name);
            }
            if (BuildAudioFilter(document, audio, count / fps) is not { } mix) Args("-an");
            else
            {
                string filterPath = Path.Combine(audioDirectory!, "timeline-filters.txt");
                File.WriteAllText(filterPath, mix);
                string audioCodec = !webm ? "aac" : codecs!.Contains("libopus") ? "libopus" :
                    codecs.Contains("libvorbis") ? "libvorbis" :
                    throw new InvalidDataException("This FFmpeg build needs an Opus or Vorbis encoder to export WebM audio.");
                Args("-filter_complex_script", filterPath, "-map", "0:v", "-map", "[audio]", "-c:a", audioCodec);
            }
            Args("-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2", "-pix_fmt", "yuv420p");
            if (webm)
            {
                if (codecs!.Contains("libvpx-vp9"))
                    Args("-c:v", "libvpx-vp9", "-crf", "30", "-b:v", "0");
                else if (codecs.Contains("libvpx"))
                    Args("-c:v", "libvpx", "-crf", "12", "-b:v", "3M");
                else throw new InvalidDataException("This FFmpeg build needs the VP9 or VP8 encoder (libvpx) to export WebM.");
                Args("-deadline", "good", "-cpu-used", "4", "-threads", "4", "-f", "webm", "pipe:1");
            }
            else
                Args("-c:v", "libx264", "-preset", "veryfast", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", "pipe:1");
        }
        else
        {
            string filter = fps > 100 && !still ? "fps=100," : "";
            Args("-an", "-filter_complex", $"[0:v]{filter}split[a][b];[a]palettegen=stats_mode=single[p];[b][p]paletteuse=new=1",
                "-gifflags", "0", "-loop", !still && loop ? "0" : "-1", "-f", "gif", "pipe:1");
        }

        cancellation.ThrowIfCancellationRequested();
        using var encoder = new Process { StartInfo = start };
        try { encoder.Start(); }
        catch (System.ComponentModel.Win32Exception error)
        { throw new InvalidDataException("GIF and video export require FFmpeg on your PATH.", error); }

        using var cancelEncoder = cancellation.Register(() => StopTimelineEncoder(encoder));
        var diagnostics = encoder.StandardError.ReadToEndAsync();
        var copy = encoder.StandardOutput.BaseStream.CopyToAsync(output);
        _ = copy.ContinueWith(_ => StopTimelineEncoder(encoder), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            using (var input = encoder.StandardInput.BaseStream)
            {
                using var cache = video ? new VideoFrameCache(this) : null;
                var bake = count > 1 ? new ExportLayerBakePlan(this, document) : null;
                Document? previousFrame = null;
                byte[]? rgba = null;
                string? frameBackend = null;
                long lastUpdate = Stopwatch.GetTimestamp();
                double renderMs = 0, encodeMs = 0;
                double? readbackMs = null;
                for (int index = 0; index < count; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    long frameStart = Stopwatch.GetTimestamp();
                    var frame = still ? document : ApplyAutoMatrix(AnimationTimeline.AtFrame(document, index));
                    if (rgba is null || previousFrame is null || !SameComposite(frame, previousFrame, ignoreNonVisualAudioTime: true))
                    {
                        var renderedFrame = bake?.Apply(frame) ?? frame;
                        if (video && renderVideoFrame is not null)
                        {
                            var rendered = renderVideoFrame(renderedFrame);
                            frameBackend = rendered.Backend;
                            if (rendered.ReadbackMilliseconds is { } measured) readbackMs = (readbackMs ?? 0) + measured;
                            rgba = rendered.Pixels is { } pixels
                                ? rendered.Premultiplied ? pixels.Rgba : FlattenVideoAlpha(pixels.Rgba, copy: true)
                                : CompositeMp4Frame(renderedFrame, cache!);
                        }
                        else rgba = video ? CompositeMp4Frame(renderedFrame, cache!) : Composite(renderedFrame).Rgba;
                        previousFrame = frame;
                    }
                    cancellation.ThrowIfCancellationRequested();
                    long writeStart = Stopwatch.GetTimestamp();
                    input.Write(rgba);
                    renderMs += Stopwatch.GetElapsedTime(frameStart, writeStart).TotalMilliseconds;
                    encodeMs += Stopwatch.GetElapsedTime(writeStart).TotalMilliseconds;
                    if (progress is not null && (index == 0 || index + 1 == count ||
                        Stopwatch.GetElapsedTime(lastUpdate) >= TimeSpan.FromMilliseconds(100)))
                    {
                        progress.Report(new(index + 1, count, frameBackend, renderMs / (index + 1), encodeMs / (index + 1), readbackMs / (index + 1)));
                        lastUpdate = Stopwatch.GetTimestamp();
                    }
                }
            }
            copy.GetAwaiter().GetResult();
            encoder.WaitForExit();
            cancellation.ThrowIfCancellationRequested();
            if (encoder.ExitCode != 0) throw new InvalidDataException($"FFmpeg export failed: {diagnostics.GetAwaiter().GetResult().Trim()}");
        }
        catch (IOException error)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!encoder.WaitForExit(2000)) StopTimelineEncoder(encoder);
            encoder.WaitForExit();
            string details = diagnostics.GetAwaiter().GetResult().Trim();
            throw new InvalidDataException(details.Length == 0
                ? $"FFmpeg could not write the animation. {error.Message}"
                : $"FFmpeg export failed: {details}", error);
        }
        finally
        {
            StopTimelineEncoder(encoder);
            encoder.WaitForExit();
            try { copy.GetAwaiter().GetResult(); } catch (IOException) { }
        }
    }
    private static HashSet<string> ReadWebmEncoders(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var probe = new Process { StartInfo = new("ffmpeg", "-hide_banner -encoders") {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } };
        try { probe.Start(); }
        catch (System.ComponentModel.Win32Exception error)
        { throw new InvalidDataException("WebM export requires FFmpeg on your PATH.", error); }
        using var stop = cancellation.Register(() => StopTimelineEncoder(probe));
        var errors = probe.StandardError.ReadToEndAsync();
        string output = probe.StandardOutput.ReadToEnd();
        probe.WaitForExit();
        cancellation.ThrowIfCancellationRequested();
        if (probe.ExitCode != 0)
            throw new InvalidDataException($"Could not read FFmpeg encoders: {errors.GetAwaiter().GetResult().Trim()}");
        return output.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(columns => columns.Length >= 2 && columns[0].Length == 6 && columns[0][0] is 'V' or 'A')
            .Select(columns => columns[1]).ToHashSet(StringComparer.Ordinal);
    }

    private static void StopTimelineEncoder(Process encoder)
    {
        try { if (!encoder.HasExited) encoder.Kill(); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private byte[] CompositeMp4Frame(Document frame, VideoFrameCache cache)
    {
        if (frame.Color.Mode == ChannelColorMode.Rgb && frame.IccProfile is null)
            return cache.Render(frame);
        return FlattenVideoAlpha(Composite(frame).Rgba, copy: false);
    }

    private static byte[] FlattenVideoAlpha(byte[] pixels, bool copy)
    {
        var rgba = copy ? (byte[])pixels.Clone() : pixels;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            for (int channel = 0; channel < 3; channel++)
                rgba[i + channel] = (byte)((rgba[i + channel] * alpha + 127) / 255);
        }
        return rgba;
    }
}
