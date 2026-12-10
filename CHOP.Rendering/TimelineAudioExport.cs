using System.Diagnostics;
using System.Globalization;
using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static void AddAudioFilterGraph(ProcessStartInfo arguments, string graph, string directory, CancellationToken cancellation)
    {
        // The inline option works across FFmpeg versions. Keep large graphs below Windows' command-line limit.
        int commandSize = arguments.ArgumentList.Sum(argument => argument.Length + 3);
        if (graph.Length + commandSize < 24000)
        {
            arguments.ArgumentList.Add("-filter_complex");
            arguments.ArgumentList.Add(graph);
            return;
        }

        cancellation.ThrowIfCancellationRequested();
        using var probe = new Process { StartInfo = new(arguments.FileName, "-hide_banner -h full")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        }};
        try { probe.Start(); }
        catch (System.ComponentModel.Win32Exception error)
        { throw new InvalidDataException("Media export requires FFmpeg on your PATH.", error); }
        using var stop = cancellation.Register(() => StopTimelineEncoder(probe));
        var errors = probe.StandardError.ReadToEndAsync();
        string help = probe.StandardOutput.ReadToEnd();
        probe.WaitForExit();
        cancellation.ThrowIfCancellationRequested();
        if (probe.ExitCode != 0) throw new InvalidDataException(errors.GetAwaiter().GetResult().Trim());
        string path = Path.Combine(directory, "audio-filtergraph.txt");
        File.WriteAllText(path, graph);
        arguments.ArgumentList.Add(!help.Contains("-/filter_complex", StringComparison.Ordinal) &&
            help.Contains("-filter_complex_script ", StringComparison.Ordinal) ? "-filter_complex_script" : "-/filter_complex");
        arguments.ArgumentList.Add(path);
    }

    private static string? BuildAudioFilter(Document document, Layer[] audio, double outputDuration, int firstInput = 1)
    {
        if (audio.Length == 0) return null;
        bool scheduled = audio.Any(layer => layer.AudioClip?.OnTimeline == true) ||
            document.AllLayers().Any(layer => layer.Kind == LayerKind.Video && layer.AudioClip?.OnTimeline == true);
        if (!scheduled) audio = audio.Select(layer => layer with { AudioClip = new(true) }).ToArray();

        var segments = new List<(int Input, double Start, double End, double Position, double Offset, AudioSample Sample)>();
        var tracks = audio.Where(layer => layer.AudioClip?.OnTimeline == true)
            .SelectMany(layer => (layer.AudioSamples?.Select(sample => sample.Track).Distinct() ?? [0])
                .Select(track => (Layer: layer, Track: track))).ToArray();
        double[] KeyTimes(Layer layer)
        {
            if (document.Timeline is not { } timeline) return [];
            var settings = timeline.Tracks?.FirstOrDefault(track => track.LayerIds.Contains(layer.Id))?.Settings ?? timeline.Settings;
            return Enumerable.Range(0, settings.KeyFrames)
                .Select(key => AnimationTimeline.KeyPosition(settings, key) / settings.FramesPerSecond).ToArray();
        }
        var mixerKeys = tracks.SelectMany(track => KeyTimes(track.Layer)).Distinct().Order().ToArray();
        for (int i = 0; i < audio.Length; i++)
        {
            var layer = audio[i];
            if (layer.AudioClip is not { OnTimeline: true } clip) continue;
            double duration = AudioSpectrum.Read(layer.AudioData!).Duration;
            foreach (var sample in AudioSample.Resolve(layer, duration))
            {
                if (sample.Position >= outputDuration) continue;
                double offset = 0;
                foreach (var span in sample.Spans)
                {
                    double start = Math.Max(span.Start, clip.TrimStart), end = Math.Min(span.End, clip.End(duration));
                    double sampleOffset = offset + start - span.Start;
                    double position = sample.Position + sampleOffset;
                    end = Math.Min(end, start + outputDuration - position);
                    if (end > start) segments.Add((i + firstInput, start, end, position, sampleOffset, sample));
                    offset += span.End - span.Start;
                }
            }
        }
        if (segments.Count == 0) return null;
        static string N(double value) => value.ToString("G17", CultureInfo.InvariantCulture);
        static string Fade(AudioFade fade, string progress)
        {
            string fraction = $"clip(({progress})/{N(fade.Length)},0,1)";
            return fade.Taper switch
            {
                AudioTaper.Logarithmic => $"log(1+9*{fraction})/log(10)",
                AudioTaper.Exponential => $"pow({fraction},2)",
                _ => fraction
            };
        }

        var filters = new List<string>();
        var inputUses = segments.Select((segment, index) => (segment.Input, Index: index)).ToLookup(item => item.Input);
        foreach (var group in inputUses)
        {
            var uses = group.ToArray();
            if (uses.Length > 1)
                filters.Add($"[{group.Key}:a]asplit={uses.Length}{string.Concat(uses.Select(item => $"[in{item.Index}]"))}");
        }
        for (int i = 0; i < segments.Count; i++)
        {
            var (input, start, end, position, offset, sample) = segments[i];
            var layer = audio[input - firstInput];
            string clock = $"(t+{N(offset)})";
            var keys = KeyTimes(layer);
            double stop = position + end - start;
            var cuts = new[] { position }.Concat(mixerKeys.Where(key => key > position && key < stop)).Append(stop).ToArray();
            AudioMix Mix(double time) => AnimationTimeline.AudioMixAt(document, layer, sample.Track, time);
            double VolumeAt(double time)
            {
                var mixAt = Mix(time);
                bool solo = tracks.Any(track =>
                    AnimationTimeline.AudioMixAt(document, track.Layer, track.Track, time) is { Solo: true, Mute: false });
                return mixAt.Mute || solo && !mixAt.Solo ? 0 : mixAt.Volume;
            }

            // Sample the easing curve within each key interval. Preserve discontinuities at Hold and mute/solo keys.
            string Envelope(Func<double, double> value)
            {
                var pieces = new List<(double Start, double End, double A, double B)>();
                for (int j = 0; j + 1 < cuts.Length; j++)
                {
                    double left = cuts[j], right = cuts[j + 1];
                    double a = value(left), b = value(Math.BitDecrement(right));
                    if (Math.Abs(a - b) < 1e-8 && Math.Abs(value(left + (right - left) / 2) - a) < 1e-8)
                    {
                        pieces.Add((left - position, right - position, a, a));
                        continue;
                    }
                    for (int step = 0; step < 12; step++)
                    {
                        double p = left + (right - left) * step / 12, q = left + (right - left) * (step + 1) / 12;
                        pieces.Add((p - position, q - position, value(p), value(Math.BitDecrement(q))));
                    }
                }
                if (pieces.Count == 0) return N(value(position));
                if (pieces.All(piece => piece.A == pieces[0].A && piece.B == piece.A)) return N(pieces[0].A);
                return Expression(0, pieces.Count);
                string Expression(int lo, int hi)
                {
                    if (hi - lo == 1)
                    {
                        var (p, q, a, b) = pieces[lo];
                        return Math.Abs(b - a) < 1e-8 ? N(a) : $"({N(a)}+({N(b - a)})*clip((t-{N(p)})/{N(q - p)},0,1))";
                    }
                    int mid = (lo + hi) / 2;
                    return $"if(lt(t,{N(pieces[mid].Start)}),{Expression(lo, mid)},{Expression(mid, hi)})";
                }
            }
            var gain = new List<string> { Envelope(VolumeAt) };
            if (sample.FadeIn is { } fadeIn) gain.Add(Fade(fadeIn, clock));
            if (sample.FadeOut is { } fadeOut) gain.Add(Fade(fadeOut, $"{N(sample.Duration)}-{clock}"));
            foreach (var envelope in sample.Envelopes ?? [])
                gain.Add($"if(between({clock},{N(envelope.From)},{N(envelope.To)}),{Fade(envelope.Fade,
                    envelope.Reverse ? $"{N(envelope.Origin)}-{clock}" : $"{clock}-{N(envelope.Origin)}")},1)");
            string source = inputUses[input].Skip(1).Any() ? $"[in{i}]" : $"[{input}:a]";
            string leftPan = Envelope(time => 1 - Math.Max(0, Mix(time).Pan));
            string rightPan = Envelope(time => 1 + Math.Min(0, Mix(time).Pan));
            string channel = leftPan == "1" && rightPan == "1" ? "" :
                $",aeval=exprs='val(0)*({leftPan})|val(1)*({rightPan})':c=stereo";
            var commands = new List<string>();
            var bands = new List<string>();
            foreach (var (frequency, band) in new (int Frequency, Func<AudioMix, double> Gain)[]
                { (120, mix => mix.BassDb), (1000, mix => mix.MidDb), (6000, mix => mix.TrebleDb) })
            {
                string name = $"equalizer@eq{i}_{frequency}";
                double previous = band(Mix(position)), initial = previous;
                bool changes = false;
                foreach (double key in keys.Where(key => key > position && key < stop))
                {
                    double next = band(Mix(Math.BitIncrement(key)));
                    if (next == previous) continue;
                    commands.Add($"{N(key - position)} {name} gain {N(next)}");
                    previous = next;
                    changes = true;
                }
                if (initial != 0 || changes) bands.Add($"{name}=f={frequency}:g={N(initial)}");
            }
            string eq = commands.Count == 0 ? "" : $",asendcmd=c='{string.Join(";", commands.OrderBy(command =>
                double.Parse(command.Split(' ')[0], CultureInfo.InvariantCulture)))}'";
            if (bands.Count != 0) eq += "," + string.Join(",", bands);
            filters.Add($"{source}atrim=start={N(start)}:end={N(end)},asetpts=PTS-STARTPTS," +
                $"aformat=sample_rates=48000:channel_layouts=stereo{channel}{eq}," +
                $"volume='{string.Join("*", gain.Select(value => $"({value})"))}':eval=frame," +
                $"adelay={Math.Round(position * 48000).ToString(CultureInfo.InvariantCulture)}S:all=1[clip{i}]");
        }
        string clips = string.Concat(Enumerable.Range(0, segments.Count).Select(i => $"[clip{i}]"));
        string length = Math.Round(outputDuration * 48000).ToString(CultureInfo.InvariantCulture);
        string trim = $"apad=whole_len={length},atrim=end_sample={length},asetpts=N/SR/TB[audio]";
        filters.Add(segments.Count == 1 ? $"{clips}{trim}" : $"{clips}amix=inputs={segments.Count}:normalize=0,{trim}");
        return string.Join(";", filters);
    }
}
