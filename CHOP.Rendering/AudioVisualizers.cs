using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static SKColor VisualizerColor(PixelValue color, double gain = 1) =>
        new(Byte(color.R), Byte(color.G), Byte(color.B), Byte(color.A * gain));

    private static void DrawAudioLine(SKCanvas canvas, int width, int height, AudioSpectrum spectrum, double time,
        AudioVisualizer settings, Func<double, PixelValue> ramp)
    {
        float baseline = settings.Upper && settings.Lower ? height / 2f : settings.Upper ? height - 1 : 1;
        float heightPerSide = settings.Upper && settings.Lower ? height / 2f - 1 : height - 2;
        double Sample(int index) => settings.Style == AudioVisualizerStyle.Waveform
            ? spectrum.Peak(time - .12 + index * .24 / settings.Bands, time - .12 + (index + 1) * .24 / settings.Bands)
            : spectrum.Value(time, index, settings.Bands, settings.HighPassHz, settings.LowPassHz);
        var levels = Enumerable.Range(0, settings.Bands).Select(Sample).ToArray();
        if (!levels.Any(level => level > 0)) return;
        using var shader = SKShader.CreateLinearGradient(new(0, 0), new(width, 0),
            Enumerable.Range(0, 32).Select(index => VisualizerColor(ramp(index / 31d))).ToArray(), null, SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Shader = shader };
        if (settings.Upper) Draw(-1);
        if (settings.Lower) Draw(1);

        void Draw(int direction)
        {
            using var path = new SKPath();
            float step = (width - 2f) / (settings.Bands - 1);
            SKPoint Point(int i) => new(1 + i * step, baseline + direction * heightPerSide * (float)levels[i]);
            path.MoveTo(Point(0));
            for (int i = 1; i < settings.Bands; i++)
            {
                var previous = Point(i - 1);
                var next = Point(i);
                if (settings.LineStyle == AudioLineStyle.Bezier)
                    path.CubicTo(previous.X + step * .5f, previous.Y, next.X - step * .5f, next.Y, next.X, next.Y);
                else path.LineTo(next);
            }
            canvas.DrawPath(path, paint);
        }
    }

    private static void DrawAudioVignette(SKCanvas canvas, int width, int height, AudioSpectrum spectrum, double time,
        AudioVisualizer settings, Func<double, PixelValue> ramp)
    {
        if (settings.Coverage <= 0) return;
        const int steps = 48;
        var colors = new SKColor[steps + 1];
        var stops = new float[steps + 1];
        double Band(int low, int high)
        {
            low = Math.Max(low, settings.HighPassHz);
            high = Math.Min(high, settings.LowPassHz);
            return low < high ? spectrum.Value(time, 0, 1, low, high) : 0;
        }
        double bass = Band(20, 250), mids = Band(250, 4000), treble = Band(4000, 12000);
        if (settings.Direction == VignetteDirection.TrebleAtEdge) (bass, treble) = (treble, bass);
        for (int i = 0; i <= steps; i++)
        {
            double outward = i / (double)steps;
            double level = outward < .5 ? treble + (mids - treble) * (outward * 2)
                : mids + (bass - mids) * (outward * 2 - 1);
            colors[i] = VisualizerColor(ramp(1 - outward), Math.Min(1, 5 * outward) * level);
            stops[i] = (float)(1 - settings.Coverage * (1 - outward));
        }
        using var shader = SKShader.CreateRadialGradient(new(0, 0), 1, colors, stops, SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader };
        canvas.Save();
        canvas.Translate(width / 2f, height / 2f);
        canvas.Scale(width / 2f, height / 2f);
        canvas.DrawRect(-1, -1, 2, 2, paint);
        canvas.Restore();
    }

    public Document ApplyAutoMatrix(Document frame) => AutoMatrix.Evaluate(frame, (layer, signal) =>
    {
        if (layer.Kind != LayerKind.Audio || layer.AudioData is not { } bytes) return null;
        if (layer.AudioTime < 0) return 0;
        try
        {
            var spectrum = AudioSpectrum.Read(bytes);
            return signal switch
            {
                "Bass" => spectrum.Value(layer.AudioTime, 0, 1, 20, 250),
                "Mids" => spectrum.Value(layer.AudioTime, 0, 1, 250, 4000),
                "Treble" => spectrum.Value(layer.AudioTime, 0, 1, 4000, 12000),
                "Volume" => spectrum.Peak(layer.AudioTime, layer.AudioTime + .025),
                _ => null
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException) { return 0; }
    }, layer =>
    {
        var replication = layer.TransformsEnabled
            ? layer.Effects.Where(effect => effect.Enabled && effect.Kind == EffectKind.Replicator && effect.Replication is not null).ToArray()
            : [];
        Area IncludeCopies(Area bounds)
        {
            foreach (var effect in replication) bounds = ReplicatedBounds(bounds, effect.Replication!);
            return bounds;
        }

        if (layer is { Kind: LayerKind.Audio, Visualizer.IsVisual: true })
        {
            var (width, height) = layer.Visualizer.SizeOn(layer);
            return IncludeCopies(new(layer.RasterX, layer.RasterY, width, height));
        }
        if (layer.Kind == LayerKind.Group)
        {
            if (MoveBounds(frame, layer) is not { } extent ||
                TextMoveMatrix(frame.Layers, layer.Id) is not { } transform || !transform.TryInvert(out var inverse))
                return null;
            return IncludeCopies(EnclosingPixels(inverse.MapRect(extent)));
        }
        if (replication.Length > 0 && PrepareLayer(layer, layer.Effects) is { } replicated)
            return new Area(replicated.X, replicated.Y, replicated.Pixels.Width, replicated.Pixels.Height);
        if (PrepareLayer(layer, []) is not { } artwork) return null;
        var bounds = ContentBounds(artwork.Pixels, artwork.X, artwork.Y);
        return EnclosingPixels(bounds);
    });
}
