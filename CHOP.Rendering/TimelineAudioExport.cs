using System.Globalization;
using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static string? BuildAudioFilter(Document document, Layer[] audio, double outputDuration)
    {
        if (audio.Length == 0) return null;
        bool scheduled = audio.Any(layer => layer.AudioClip?.OnTimeline == true) ||
            document.AllLayers().Any(layer => layer.Kind == LayerKind.Video && layer.AudioClip?.OnTimeline == true);
        if (!scheduled)
        {
            string tracks = string.Concat(Enumerable.Range(1, audio.Length).Select(i => $"[{i}:a]"));
            return audio.Length == 1 ? "[1:a]apad[audio]" : $"{tracks}amix=inputs={audio.Length},apad[audio]";
        }

        var segments = new List<(int Input, double Start, double End, double Position, double Offset, AudioSample Sample, AudioMix Mix)>();
        var activeTracks = audio.Where(layer => layer.AudioClip?.OnTimeline == true)
            .SelectMany(layer => (layer.AudioSamples?.Select(sample => sample.Track).Distinct() ?? [0])
                .Select(track => (Layer: layer, Mix: (layer.AudioMix ?? new()).WithTrack(layer.AudioTrackMixes?.GetValueOrDefault(track) ?? new()))))
            .ToArray();
        bool solo = activeTracks.Any(track => track.Mix.Solo && !track.Mix.Mute);
        for (int i = 0; i < audio.Length; i++)
        {
            var layer = audio[i];
            if (layer.AudioClip is not { OnTimeline: true } clip) continue;
            double duration = AudioSpectrum.Read(layer.AudioData!).Duration;
            foreach (var sample in AudioSample.Resolve(layer, duration))
            {
                var mix = (layer.AudioMix ?? new()).WithTrack(layer.AudioTrackMixes?.GetValueOrDefault(sample.Track) ?? new());
                if (mix.Mute || solo && !mix.Solo || mix.Volume == 0 || sample.Position >= outputDuration) continue;
                double offset = 0;
                foreach (var span in sample.Spans)
                {
                    double start = Math.Max(span.Start, clip.TrimStart), end = Math.Min(span.End, clip.End(duration));
                    double sampleOffset = offset + start - span.Start;
                    double position = sample.Position + sampleOffset;
                    end = Math.Min(end, start + outputDuration - position);
                    if (end > start) segments.Add((i + 1, start, end, position, sampleOffset, sample, mix));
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
            var (input, start, end, position, offset, sample, mix) = segments[i];
            string clock = $"(t+{N(offset)})";
            var gain = new List<string> { N(mix.Volume) };
            if (sample.FadeIn is { } fadeIn) gain.Add(Fade(fadeIn, clock));
            if (sample.FadeOut is { } fadeOut) gain.Add(Fade(fadeOut, $"{N(sample.Duration)}-{clock}"));
            foreach (var envelope in sample.Envelopes ?? [])
                gain.Add($"if(between({clock},{N(envelope.From)},{N(envelope.To)}),{Fade(envelope.Fade,
                    envelope.Reverse ? $"{N(envelope.Origin)}-{clock}" : $"{clock}-{N(envelope.Origin)}")},1)");
            string source = inputUses[input].Skip(1).Any() ? $"[in{i}]" : $"[{input}:a]";
            string channel = mix.Pan == 0 ? "" :
                $",pan=stereo|c0={N(1 - Math.Max(0, mix.Pan))}*c0|c1={N(1 + Math.Min(0, mix.Pan))}*c1";
            string eq = (mix.BassDb != 0 ? $",equalizer=f=120:g={N(mix.BassDb)}" : "") +
                (mix.MidDb != 0 ? $",equalizer=f=1000:g={N(mix.MidDb)}" : "") +
                (mix.TrebleDb != 0 ? $",equalizer=f=6000:g={N(mix.TrebleDb)}" : "");
            filters.Add($"{source}atrim=start={N(start)}:end={N(end)},asetpts=PTS-STARTPTS," +
                $"aformat=sample_rates=48000:channel_layouts=stereo{channel}{eq}," +
                $"volume='{string.Join("*", gain.Select(value => $"({value})"))}':eval=frame," +
                $"adelay={Math.Round(position * 48000).ToString(CultureInfo.InvariantCulture)}S:all=1[clip{i}]");
        }
        string clips = string.Concat(Enumerable.Range(0, segments.Count).Select(i => $"[clip{i}]"));
        filters.Add(segments.Count == 1 ? $"{clips}apad[audio]" : $"{clips}amix=inputs={segments.Count}:normalize=0,apad[audio]");
        return string.Join(";", filters);
    }
}
