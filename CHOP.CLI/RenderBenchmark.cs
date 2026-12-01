using System.Diagnostics;
using System.Text.Json;
using Chop.Core;
using Chop.Rendering;

internal static class RenderBenchmark
{
    public static void Run()
    {
        // Warm JIT/Skia before sampling, without prewarming the measured renderer caches.
        _ = new SkiaRenderer().Composite(CreateDocument(64, 64));
        var results = new[] { (512, 384), (1536, 1024), (3072, 2048) }.Select(size => Measure(size.Item1, size.Item2));
        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static object Measure(int width, int height)
    {
        var document = CreateDocument(width, height);
        var renderer = new SkiaRenderer { Diagnostics = new RenderDiagnostics() };
        double Render(Document input)
        {
            long start = Stopwatch.GetTimestamp();
            _ = renderer.Composite(input);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var cold = Render(document);
        var warm = Enumerable.Range(0, 5).Select(_ => Render(document)).Order().ElementAt(2);
        var layer = document.Layers[1];
        var changed = Enumerable.Range(0, 5).Select(index =>
        {
            var effect = layer.Effects[0] with { A = .08 + index * .01 };
            return Render(document.ReplaceLayer(layer.Id, layer with { Effects = [effect, .. layer.Effects.Skip(1)] }));
        }).Order().ElementAt(2);
        return new { width, height, layers = document.Layers.Length, coldMs = cold, medianWarmMs = warm,
            medianEffectEditMs = changed, diagnostics = renderer.Diagnostics!.Snapshot().Metrics };
    }

    private static Document CreateDocument(int width, int height)
    {
        var layers = new Layer[5];
        layers[0] = new("background", "Background", LayerKind.Fill) { Color = "#FF25304A" };
        for (int index = 1; index < layers.Length; index++)
        {
            int w = width / 2, h = height / 2;
            var bytes = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int pixel = (y * w + x) * 4;
                bytes[pixel] = (byte)(x + index * 31);
                bytes[pixel + 1] = (byte)(y + index * 47);
                bytes[pixel + 2] = (byte)((x ^ y) + index * 17);
                bytes[pixel + 3] = (byte)(128 + (x + y) % 128);
            }
            layers[index] = new($"layer-{index}", $"Texture {index}", LayerKind.Raster)
            {
                Pixels = new(w, h, bytes), Width = w, Height = h, RasterX = width * index / 10, RasterY = height * index / 11,
                Effects = index switch
                {
                    1 => [new("brightness", EffectKind.BrightnessContrast, A: .12, B: .08),
                          new("overlay", EffectKind.ColorOverlay, Mode: Blend.Multiply, Ink: "#FFE6A070", Opacity: .35)],
                    2 => [new("blur", EffectKind.GaussianBlur, A: 5)],
                    3 => [new("shadow", EffectKind.DropShadow, A: 45, B: 4, Size: 3, Opacity: .6)],
                    _ => [new("hue", EffectKind.HueSaturation, A: 15, B: .1)]
                }
            };
        }
        return new("render-benchmark", width, height) { Layers = layers };
    }
}
