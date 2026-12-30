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
        int width = modules.Count - 8;
        int unit = Math.Max(1, size / (width + settings.Padding * 2));
        int offset = (size - width * unit) / 2;
        using var bitmap = Surface(size, size);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { Color = new SKColor(Format.Color(settings.Background)), IsAntialias = true };
        var frame = SKRect.Create(size, size);
        float radius = (float)Math.Min(settings.CornerRadius, Math.Min(size / 2d, offset * 2d));
        canvas.DrawRoundRect(frame, radius, radius, paint);
        paint.Color = new SKColor(Format.Color(settings.Ink));
        paint.IsAntialias = false;
        int centerSize = Math.Max(1, (int)Math.Round(width * settings.CenterPercent / 100d));
        int centerStart = (width - centerSize) / 2;
        int centerEnd = centerStart + centerSize;
        if (settings.CenterImage is { Length: > 0 } imageBytes)
        {
            using var image = SKImage.FromEncodedData(imageBytes) ?? throw new InvalidDataException("Invalid QR center image.");
            float boxSize = centerSize * unit * (float)(settings.CenterImageScale / 100);
            float scale = Math.Min(boxSize / image.Width, boxSize / image.Height);
            float x = offset + (centerStart + centerSize / 2f) * unit;
            float y = offset + (centerStart + centerSize / 2f) * unit;
            var rect = SKRect.Create(x - image.Width * scale / 2, y - image.Height * scale / 2, image.Width * scale, image.Height * scale);
            canvas.DrawImage(image, rect, new SKSamplingOptions(SKFilterMode.Linear));
        }
        int version = (width - 21) / 4;
        int[] alignment = AlignmentCenters(version, width);
        for (int y = 0; y < width; y++)
        for (int x = 0; x < width; x++)
        {
            bool alignmentPattern = alignment.Any(a => Math.Abs(a - x) <= 2) && alignment.Any(a => Math.Abs(a - y) <= 2);
            bool structural = alignmentPattern || x == 6 || y == 6 ||
                x <= 8 && (y <= 8 || y >= width - 8) || y <= 8 && x >= width - 8 ||
                version >= 7 && (x < 6 && y >= width - 11 || y < 6 && x >= width - 11);
            bool hole = (settings.BlankCenter || settings.CenterImage is { Length: > 0 }) && !structural && x >= centerStart && x < centerEnd && y >= centerStart && y < centerEnd;
            if (hole || !modules[y + 4][x + 4]) continue;
            var rect = SKRect.Create(offset + x * unit, offset + y * unit, unit, unit);
            if (settings.ModuleShape == QrModuleShape.Dot && !structural && unit >= 2)
            {
                paint.IsAntialias = true;
                canvas.DrawCircle(rect.MidX, rect.MidY, unit * .5f, paint);
                paint.IsAntialias = false;
            }
            else canvas.DrawRect(rect, paint);
        }
        canvas.Flush();
        return Unpremultiply(bitmap);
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
        if (layer.AudioTime < 0 || layer is not { AudioData: { } audio, Visualizer: { IsVisual: true } settings })
            return null;
        AudioSpectrum spectrum;
        try { spectrum = AudioSpectrum.Read(audio); }
        catch (Exception error) when (error is IOException or InvalidDataException) { return null; }
        var (width, height) = settings.SizeOn(layer);
        using var bitmap = Surface(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        var ramp = GradientRamp.Sampler(settings.FrequencyColors ?? [new(0, "#FF37DBEF"), new(1, "#FFFF5C91")]);
        using var paint = new SKPaint();
        float axis = settings.Upper && settings.Lower ? height / 2f : settings.Upper ? height : 0;
        const int cell = AudioVisualizer.PixelsPerStep;
        if (settings.Circular)
        {
            DrawCircularAudio(canvas, width, spectrum, layer.AudioTime, settings, ramp);
            canvas.Flush();
            return Unpremultiply(bitmap);
        }
        if (settings.Style == AudioVisualizerStyle.RadialVignette)
        {
            DrawAudioVignette(canvas, width, height, spectrum, layer.AudioTime, settings, ramp);
            canvas.Flush();
            return Unpremultiply(bitmap);
        }
        if (settings.Style is AudioVisualizerStyle.Line or AudioVisualizerStyle.Waveform)
        {
            DrawAudioLine(canvas, width, height, spectrum, layer.AudioTime, settings, ramp);
            canvas.Flush();
            return Unpremultiply(bitmap);
        }
        for (int band = 0; band < settings.Bands; band++)
        {
            int level = (int)Math.Round(spectrum.Value(layer.AudioTime, band, settings.Bands, settings.HighPassHz, settings.LowPassHz) * settings.ValueSteps);
            var color = ramp(band / (double)(settings.Bands - 1));
            paint.Color = new SKColor(Byte(color.R), Byte(color.G), Byte(color.B), Byte(color.A));
            int x = band * AudioVisualizer.PixelsPerBand;
            float barWidth = (float)(settings.Thickness > 0 ? settings.Thickness : AudioVisualizer.PixelsPerBand - 1);
            float barLeft = x + (AudioVisualizer.PixelsPerBand - barWidth) / 2;
            for (int step = 0; step < level; step++)
            {
                float low = step * cell, high = (step + 1) * cell;
                const int gap = 1;
                if (settings.Upper) canvas.DrawRect(barLeft, axis - high + gap, barWidth, cell - gap, paint);
                if (settings.Lower) canvas.DrawRect(barLeft, axis + low, barWidth, cell - gap, paint);
            }
        }
        canvas.Flush();
        return Unpremultiply(bitmap);
    }
}
