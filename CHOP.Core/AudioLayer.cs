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
