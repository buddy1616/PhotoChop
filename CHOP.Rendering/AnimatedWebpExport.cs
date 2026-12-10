using System.Buffers.Binary;
using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public void ExportAnimatedWebP(Document document, Stream output, bool loop = false)
    {
        if (!output.CanWrite || !output.CanSeek)
            throw new ArgumentException("Animated WebP requires seekable output.", nameof(output));
        if (document.Width is < 1 or > 16383 || document.Height is < 1 or > 16383)
            throw new InvalidDataException("WebP dimensions must be between 1 and 16,383 pixels per side.");

        var settings = document.Timeline?.Settings ?? new TimelineSettings();
        AnimationTimeline.ValidateSettings(settings);
        document = ResolveFloating(document);
        int frameCount = AnimationTimeline.FrameCount(settings);
        var bake = frameCount > 1 ? new ExportLayerBakePlan(this, document) : null;
        long start = output.Position;
        using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(0u);
        writer.Write("WEBP"u8);
        writer.Write("VP8X"u8);
        writer.Write(10u);
        long flags = output.Position;
        writer.Write(0x02u); // Animation flag. The alpha flag is set once all frames are encoded.
        Write24(writer, document.Width - 1);
        Write24(writer, document.Height - 1);
        writer.Write("ANIM"u8);
        writer.Write(6u);
        writer.Write(0u); // Transparent canvas background.
        writer.Write((ushort)(loop ? 0 : 1));

        bool hasAlpha = false;
        long lastTimestamp = 0;
        Document? previousFrame = null;
        byte[]? frameChunk = null;
        for (int index = 0; index < frameCount; index++)
        {
            var frame = ApplyAutoMatrix(AnimationTimeline.AtFrame(document, index, loop));
            if (frameChunk is null || previousFrame is null || !SameComposite(frame, previousFrame))
            {
                frameChunk = EncodeWebPFrame(Composite(bake?.Apply(frame) ?? frame), index + 1);
                hasAlpha |= (frameChunk[12] & 0x10) != 0; // VP8L alpha-used bit.
                previousFrame = frame;
            }

            long timestamp = (long)Math.Round((index + 1) * 1000d / settings.FramesPerSecond, MidpointRounding.AwayFromZero);
            uint frameSize = checked((uint)frameChunk.Length + 16);
            if (output.Position - start + 8 + frameSize > uint.MaxValue - 1L)
                throw new InvalidDataException("The animation exceeds the 4 GiB WebP container limit.");
            writer.Write("ANMF"u8);
            writer.Write(frameSize);
            Write24(writer, 0); // Frame X and Y use half-pixel-count units.
            Write24(writer, 0);
            Write24(writer, document.Width - 1);
            Write24(writer, document.Height - 1);
            Write24(writer, (int)(timestamp - lastTimestamp));
            writer.Write((byte)2); // Replace the previous frame, including transparent pixels.
            writer.Write(frameChunk);
            lastTimestamp = timestamp;
        }

        long end = output.Position;
        output.Position = start + 4;
        writer.Write(checked((uint)(end - start - 8)));
        if (hasAlpha)
        {
            output.Position = flags;
            writer.Write((byte)0x12);
        }
        output.Position = end;
    }

    private static unsafe byte[] EncodeWebPFrame(Pixels pixels, int frameNumber)
    {
        var info = new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        fixed (byte* rgba = pixels.Rgba)
        {
            using var pixmap = new SKPixmap(info, (IntPtr)rgba, info.RowBytes);
            using var encoded = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 75)) ??
                throw new InvalidDataException($"Could not encode WebP frame {frameNumber}.");
            return ExtractLosslessChunk(encoded.Span);
        }
    }

    private byte[] EncodeAnimatedWebP(Document document)
    {
        using var output = new MemoryStream();
        ExportAnimatedWebP(document, output, document.Timeline?.Settings.Loop ?? false);
        return output.ToArray();
    }

    private static void Write24(BinaryWriter writer, int value)
    {
        writer.Write((byte)value);
        writer.Write((byte)(value >> 8));
        writer.Write((byte)(value >> 16));
    }

    private static byte[] ExtractLosslessChunk(ReadOnlySpan<byte> image)
    {
        if (image.Length < 12 || !image[..4].SequenceEqual("RIFF"u8) || !image.Slice(8, 4).SequenceEqual("WEBP"u8))
            throw new InvalidDataException("The WebP encoder returned an invalid container.");
        int position = 12;
        while (position <= image.Length - 8)
        {
            var chunk = image[position..];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            long paddedSize = (long)size + (size & 1u) + 8;
            if (paddedSize > chunk.Length) break;
            if (chunk[..4].SequenceEqual("VP8L"u8) && size >= 5 && chunk[8] == 0x2f)
                return chunk[..(int)paddedSize].ToArray();
            position += (int)paddedSize;
        }
        throw new InvalidDataException("The WebP encoder returned no lossless image data.");
    }
}
