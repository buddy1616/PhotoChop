namespace Chop.Core;

public enum AudioTaper { Linear, Logarithmic, Exponential }

public sealed record AudioFade(double Length, AudioTaper Taper = AudioTaper.Linear)
{
    public double Gain(double progress)
    {
        double fraction = Math.Clamp(progress / Length, 0, 1);
        return Taper switch
        {
            AudioTaper.Logarithmic => Math.Log10(1 + 9 * fraction),
            AudioTaper.Exponential => fraction * fraction,
            _ => fraction
        };
    }

    internal void Validate()
    {
        if (!Enum.IsDefined(Taper) || !double.IsFinite(Length) || Length <= 0)
            throw new InvalidDataException("Invalid audio fade.");
    }
}

public sealed record AudioSpan(double Start, double End)
{
    internal double Length => End - Start;
}

// Retains the sound of fades through a splice, including a cut inside an existing fade.
public sealed record AudioEnvelope(double From, double To, double Origin, bool Reverse, AudioFade Fade);

public sealed record AudioSample(string Id, int Track, double Position, AudioSpan[] Spans,
    AudioFade? FadeIn = null, AudioFade? FadeOut = null, AudioEnvelope[]? Envelopes = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public double Duration => Spans.Sum(span => span.Length);
    [System.Text.Json.Serialization.JsonIgnore]
    public double End => Position + Duration;

    public (double SourceTime, double Gain)? At(double time, double trimStart, double trimEnd)
    {
        double offset = time - Position;
        if (offset < 0 || offset >= Duration) return null;
        double gain = (FadeIn?.Gain(offset) ?? 1) * (FadeOut?.Gain(Duration - offset) ?? 1);
        if (Envelopes is { } envelopes)
            foreach (var item in envelopes)
                if (offset >= item.From && offset < item.To)
                    gain *= item.Fade.Gain(item.Reverse ? item.Origin - offset : offset - item.Origin);
        foreach (var span in Spans)
        {
            if (offset < span.Length)
            {
                double source = span.Start + offset;
                return source >= trimStart && source < trimEnd ? (source, gain) : null;
            }
            offset -= span.Length;
        }
        return null;
    }

    private IEnumerable<AudioEnvelope> AllEnvelopes(bool keepIn = false, bool keepOut = false)
    {
        foreach (var envelope in Envelopes ?? []) yield return envelope;
        if (!keepIn && FadeIn is { } fadeIn) yield return new(0, Duration, 0, false, fadeIn);
        if (!keepOut && FadeOut is { } fadeOut) yield return new(0, Duration, Duration, true, fadeOut);
    }

    public (AudioSample Left, AudioSample Right) Slice(double time, string rightId)
    {
        double offset = time - Position;
        if (offset <= .000001 || offset >= Duration - .000001)
            throw new InvalidDataException("Place the cursor inside the sample to slice it.");
        AudioSample Portion(double start, double end, string id)
        {
            double head = 0;
            var spans = new List<AudioSpan>();
            foreach (var span in Spans)
            {
                double first = Math.Max(start, head), last = Math.Min(end, head + span.Length);
                if (first < last) spans.Add(new(span.Start + first - head, span.Start + last - head));
                head += span.Length;
            }
            bool keepIn = start == 0 && FadeIn is { } fadeIn && fadeIn.Length <= end;
            bool keepOut = end == Duration && FadeOut is { } fadeOut && fadeOut.Length <= end - start;
            var envelopes = AllEnvelopes(keepIn, keepOut).Where(item => item.From < end && item.To > start)
                .Select(item => item with { From = Math.Max(start, item.From) - start,
                    To = Math.Min(end, item.To) - start, Origin = item.Origin - start }).ToArray();
            return new(id, Track, Position + start, spans.ToArray(), keepIn ? FadeIn : null, keepOut ? FadeOut : null,
                envelopes.Length == 0 ? null : envelopes);
        }
        return (Portion(0, offset, Id), Portion(offset, Duration, rightId));
    }

    public static bool CanMerge(AudioSample[] samples) => samples.Length > 1 &&
        samples.Select(sample => sample.Track).Distinct().Count() == 1 &&
        samples.OrderBy(sample => sample.Position).Zip(samples.OrderBy(sample => sample.Position).Skip(1),
            (left, right) => Math.Abs(right.Position - left.End) <= .000001).All(touching => touching);

    public static AudioSample Merge(AudioSample[] samples)
    {
        if (!CanMerge(samples)) throw new InvalidDataException("Select contiguous samples on the same track.");
        var ordered = samples.OrderBy(sample => sample.Position).ToArray();
        double offset = 0;
        var envelopes = new List<AudioEnvelope>();
        for (int i = 0; i < ordered.Length; i++)
        {
            var sample = ordered[i];
            envelopes.AddRange(sample.AllEnvelopes(keepIn: i == 0, keepOut: i == ordered.Length - 1).Select(item => item with
                { From = item.From + offset, To = item.To + offset, Origin = item.Origin + offset }));
            offset += sample.Duration;
        }
        return new(ordered[0].Id, ordered[0].Track, ordered[0].Position, ordered.SelectMany(item => item.Spans).ToArray(),
            ordered[0].FadeIn, ordered[^1].FadeOut, envelopes.Count == 0 ? null : envelopes.ToArray());
    }

    public static AudioSample[] Paste(AudioSample[] source, AudioSample[] existing, int track, double position, string[] ids)
    {
        if (source.Length == 0 || source.Length != ids.Length)
            throw new InvalidDataException("Copy samples before pasting.");
        double start = source.Min(item => item.Position);
        var result = source.Select((item, index) => item with
            { Id = ids[index], Position = position + (item.Position - start), Track = track }).ToArray();
        if (result.Any(item => existing.Any(other => other.Track == track &&
            other.Position < item.End - .000001 && other.End > item.Position + .000001)))
        {
            int newTrack = existing.Max(item => item.Track) + 1;
            result = result.Select(item => item with { Track = newTrack }).ToArray();
        }
        Validate([.. existing, .. result]);
        return result;
    }

    public static AudioSample[] Resolve(Layer layer, double duration)
    {
        if (layer.AudioClip is not { OnTimeline: true } clip) return [];
        if (layer.AudioSamples is { } samples) return samples;
        double end = clip.End(duration);
        return end > clip.TrimStart ? [new("source", 0, clip.Position, [new(clip.TrimStart, end)])] : [];
    }

    internal static void Validate(AudioSample[] samples)
    {
        if (samples.Length > 4096 || samples.Select(item => item?.Id).Distinct().Count() != samples.Length)
            throw new InvalidDataException("Invalid audio sample list.");
        foreach (var item in samples)
        {
            if (item is null || !Format.ValidId(item.Id) || item.Track is < 0 or > 4095 ||
                !double.IsFinite(item.Position) || item.Position < 0 || item.Spans is not { Length: > 0 and <= 4096 } ||
                item.Spans.Any(span => span is null || !double.IsFinite(span.Start) || !double.IsFinite(span.End) ||
                    span.Start < 0 || span.End <= span.Start) || !double.IsFinite(item.End))
                throw new InvalidDataException("Invalid audio sample.");
            item.FadeIn?.Validate();
            item.FadeOut?.Validate();
            if ((item.FadeIn?.Length ?? 0) > item.Duration || (item.FadeOut?.Length ?? 0) > item.Duration)
                throw new InvalidDataException("A fade cannot exceed the sample duration.");
            foreach (var envelope in item.Envelopes ?? [])
            {
                if (envelope is null || !double.IsFinite(envelope.From) || !double.IsFinite(envelope.To) ||
                    !double.IsFinite(envelope.Origin) || envelope.From < 0 || envelope.To <= envelope.From ||
                    envelope.To > item.Duration + .000001 || envelope.Fade is null)
                    throw new InvalidDataException("Invalid audio envelope.");
                envelope.Fade.Validate();
            }
        }
        foreach (var track in samples.GroupBy(item => item.Track))
        {
            double end = 0;
            foreach (var item in track.OrderBy(item => item.Position))
            {
                if (item.Position < end - .000001) throw new InvalidDataException("Samples on the same track cannot overlap.");
                end = item.End;
            }
        }
    }
}
