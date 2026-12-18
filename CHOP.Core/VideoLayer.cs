namespace Chop.Core;

public sealed record VideoSource(int Width, int Height, double Duration, double FramesPerSecond)
{
    public const int MaxBytes = 256 * 1024 * 1024;
    public void Validate()
    {
        Format.Dimensions(Width, Height);
        if (!double.IsFinite(Duration) || Duration <= 0 || !double.IsFinite(FramesPerSecond) ||
            FramesPerSecond is < .01 or > 240 || Duration * FramesPerSecond > int.MaxValue - 1)
            throw new InvalidDataException("Invalid video duration or frame rate.");
    }

    public static void ValidateData(byte[]? bytes)
    {
        if (bytes is null || bytes.Length is < 12 or > MaxBytes || !bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8))
            throw new InvalidDataException("Choose an MP4 video up to 256 MiB.");
    }
}

public sealed record VideoImport(string Id, string AudioId, string Name, VideoSource Source, byte[] Video, byte[] Audio, ReorderArgs? Order = null);

public sealed record VideoReplacement(VideoSource Source, byte[] Data);
