using Chop.Core;
using QRCoder;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public static Pixels QrIcon() => RenderQrCode(new("Photoshop Sucks"), 132);

    internal static Pixels RenderQrCode(QrCodeSettings settings, int size)
    {
        settings.Validate();
        using var code = QRCodeGenerator.GenerateQrCode(settings.Content, QRCodeGenerator.ECCLevel.H, forceUtf8: true, eciMode: QRCodeGenerator.EciMode.Utf8);
        var modules = code.ModuleMatrix;
        int unit = Math.Max(1, size / modules.Count);
        size = Math.Max(size, modules.Count);
        int offset = (size - modules.Count * unit) / 2;
        var pixels = new byte[checked(size * size * 4)];
        Array.Fill(pixels, (byte)255);
        int center = modules.Count / 2;
        int half = (modules.Count - 8) / 16;
        int version = (modules.Count - 29) / 4;
        int[] alignment = AlignmentCenters(version, modules.Count - 8);
        for (int y = 0; y < modules.Count; y++)
        for (int x = 0; x < modules.Count; x++)
        {
            bool hole = settings.BlankCenter && Math.Abs(x - center) <= half && Math.Abs(y - center) <= half &&
                !(alignment.Any(a => Math.Abs(a + 4 - x) <= 2) && alignment.Any(a => Math.Abs(a + 4 - y) <= 2));
            if (!hole && !modules[y][x]) continue;
            for (int row = 0; row < unit; row++)
            {
                int index = ((offset + y * unit + row) * size + offset + x * unit) * 4;
                for (int i = 0; i < unit; i++, index += 4)
                {
                    pixels[index] = pixels[index + 1] = pixels[index + 2] = 0;
                    if (hole) pixels[index + 3] = 0;
                }
            }
        }
        return new(size, size, pixels);
    }

    // ISO alignment patterns must remain intact even where they cross the center opening.
    private static int[] AlignmentCenters(int version, int width)
    {
        if (version <= 1) return [];
        int count = version / 7 + 2;
        int step = version == 32 ? 26 : (version * 4 + count * 2 + 1) / (count * 2 - 2) * 2;
        return [6, .. Enumerable.Range(0, count - 1).Select(i => width - 7 - i * step)];
    }

    private static Pixels? AudioRaster(Layer layer)
    {
        if (layer is not { AudioData: { } audio, Visualizer: { Style: AudioVisualizerStyle.Spectrum } settings })
            return null;
        AudioSpectrum spectrum;
        try { spectrum = AudioSpectrum.Read(audio); }
        catch (Exception error) when (error is IOException or InvalidDataException) { return null; }
        int width = Math.Min(2048, layer.Width), height = Math.Min(1024, layer.Height);
        // Render to layer dimensions so its masks and transforms use the same coordinates.
        using var bitmap = Surface(layer.Width, layer.Height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(layer.Width / (float)width, layer.Height / (float)height);
        var ramp = GradientRamp.Sampler(settings.FrequencyColors ?? [new(0, "#FF37DBEF"), new(1, "#FFFF5C91")]);
        using var paint = new SKPaint();
        float axis = settings.Upper && settings.Lower ? height / 2f : settings.Upper ? height : 0;
        float cell = (settings.Upper && settings.Lower ? height / 2f : height) / settings.ValueSteps;
        for (int band = 0; band < settings.Bands; band++)
        {
            int level = (int)Math.Round(spectrum.Value(layer.AudioTime, band, settings.Bands) * settings.ValueSteps);
            var color = ramp(band / (double)(settings.Bands - 1));
            paint.Color = new SKColor(Byte(color.R), Byte(color.G), Byte(color.B), Byte(color.A));
            float x = band * width / (float)settings.Bands;
            float right = (band + 1) * width / (float)settings.Bands;
            for (int step = 0; step < level; step++)
            {
                float low = step * cell, high = (step + 1) * cell;
                float gap = Math.Min(1, cell * .15f);
                if (settings.Upper) canvas.DrawRect(x, axis - high + gap, right - x - .25f, cell - gap, paint);
                if (settings.Lower) canvas.DrawRect(x, axis + low, right - x - .25f, cell - gap, paint);
            }
        }
        canvas.Flush();
        return Unpremultiply(bitmap);
    }
}
