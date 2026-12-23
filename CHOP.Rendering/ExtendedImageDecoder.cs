using System.Text;
using Chop.Core;
using ImageMagick;

namespace Chop.Rendering;

internal static class ExtendedImageDecoder
{
    public static bool IsSupported(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 12 && data.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            string brands = Encoding.ASCII.GetString(data.Slice(8, Math.Min(data.Length - 8, 64)));
            return new[] { "heic", "heix", "hevc", "hevx", "mif1", "msf1", "avif", "avis" }
                .Any(brand => brands.Contains(brand, StringComparison.Ordinal));
        }
        return data.StartsWith("BM"u8) || data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8) ||
            data.StartsWith("II*\0"u8) || data.StartsWith("MM\0*"u8) ||
            data.StartsWith("II+\0"u8) || data.StartsWith("MM\0+"u8);
    }

    public static Pixels Decode(byte[] data)
    {
        try
        {
            var info = new MagickImageInfo(data);
            Format.Dimensions(checked((int)info.Width), checked((int)info.Height));
            var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
            using var image = new MagickImage(data, settings);
            image.AutoOrient();
            Format.Dimensions(checked((int)image.Width), checked((int)image.Height));
            using var pixels = image.GetPixels();
            var rgba = pixels.ToByteArray(PixelMapping.RGBA) ?? throw new InvalidDataException("Unable to read image pixels.");
            return new((int)image.Width, (int)image.Height, rgba);
        }
        catch (MagickException error)
        {
            throw new InvalidDataException($"Could not decode image. {error.Message}", error);
        }
    }
}
