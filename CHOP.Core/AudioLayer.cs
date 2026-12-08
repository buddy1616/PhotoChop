namespace Chop.Core;

public enum AudioFormat { Wave, Mp3 }
public sealed record AudioImport(string Id, string Name, string? Path = null, byte[]? Data = null);

public static class AudioLayer
{
    public const int MaxBytes = 128 * 1024 * 1024;

    public static AudioFormat Identify(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 12 or > MaxBytes) throw new InvalidDataException("Audio must be between 12 bytes and 128 MiB.");
        if (bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WAVE"u8)) return AudioFormat.Wave;
        if (bytes[..3].SequenceEqual("ID3"u8) || bytes[0] == 255 && (bytes[1] & 0xe6) == 0xe2) return AudioFormat.Mp3;
        throw new InvalidDataException("Choose an MP3 or WAV audio file.");
    }

    internal static byte[] Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 12 or > MaxBytes) throw new InvalidDataException("Audio must be between 12 bytes and 128 MiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}

public sealed record AudioVisualizerEdit(AudioVisualizer Settings, double? Time = null);

public enum AudioVisualizerStyle { None, Spectrum }

public sealed record AudioVisualizer(AudioVisualizerStyle Style = AudioVisualizerStyle.None,
    int Bands = 48, int ValueSteps = 20, bool Upper = true, bool Lower = false,
    GradientStop[]? FrequencyColors = null, int HighPassHz = 0, int LowPassHz = 12000)
{
    public const int PixelsPerBand = 4;
    public const int PixelsPerStep = 3;
    public (int Width, int Height) GraphSize() =>
        (Bands * PixelsPerBand, ValueSteps * PixelsPerStep * (Upper && Lower ? 2 : 1));

    public void Validate()
    {
        if (!Enum.IsDefined(Style) || Bands is < 4 or > 128 || ValueSteps is < 1 or > 128 ||
            Style != AudioVisualizerStyle.None && !Upper && !Lower)
            throw new InvalidDataException("Use 4–128 frequency bands, 1–128 value steps, and at least one side.");
        if (HighPassHz < 0 || LowPassHz > 12000 || HighPassHz >= LowPassHz)
            throw new InvalidDataException("Set the high-pass cutoff below the low-pass cutoff, within 0–12,000 Hz.");
        if (FrequencyColors is not null) GradientRamp.Validate(FrequencyColors);
    }
}

public sealed record AudioClip(bool OnTimeline = false, double Position = 0, double TrimStart = 0, double? TrimEnd = null)
{
    public void Validate()
    {
        if (!double.IsFinite(Position) || Position < 0 || !double.IsFinite(TrimStart) || TrimStart < 0 ||
            TrimEnd is { } end && (!double.IsFinite(end) || end <= TrimStart))
            throw new InvalidDataException("Enter a nonnegative timeline position and a trim end after the start.");
    }

    public double End(double duration) => Math.Min(duration, TrimEnd ?? duration);

    public double? SourceTime(double timelineTime, double duration)
    {
        double time = TrimStart + (timelineTime - Position);
        return time >= TrimStart && time < End(duration) ? time : null;
    }
}
