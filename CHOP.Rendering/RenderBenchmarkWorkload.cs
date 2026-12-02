using Chop.Core;

namespace Chop.Rendering;

public sealed record RenderBenchmarkScenario(string Name, int Samples,
    Func<CommandEngine, Document, int, Document> Prepare, bool Cold = false, EffectKind[]? ExpectedEffects = null, bool ForceCpu = false,
    Func<CommandEngine, Document, Document>? Start = null, bool ShareViewport = false);

public static partial class RenderBenchmarkWorkload
{
    public static IReadOnlyList<(int Width, int Height)> Sizes { get; } =
        Array.AsReadOnly(new[] { (512, 384), (1536, 1024), (3072, 2048) });

    private static readonly Lazy<byte[]> PatternFixture = new(() => new SkiaRenderer().EncodePng(new Pixels(3, 2,
        [90, 50, 20, 180, 255, 40, 210, 255, 0, 0, 0, 0, 75, 201, 60, 64, 255, 255, 255, 255, 5, 5, 5, 200])));

    public static IReadOnlyList<RenderBenchmarkScenario> Scenarios { get; } = Array.AsReadOnly(new RenderBenchmarkScenario[]
    {
        new("Cold render", 1, (_, doc, _) => doc),
        new("Cached renders", 5, (_, doc, _) => doc),
        new("Shared viewport / cached frames", 4, (_, doc, _) => doc, ShareViewport: true),
        new("Shared viewport / opacity edits", 4, (engine, doc, sample) =>
            engine.Preview(doc, Command.Of("layer.opacity", .9 - sample * .08, "layer-1")), ShareViewport: true),
        new("Move layer", 3, (engine, doc, sample) => engine.Preview(doc,
            Command.Of("layer.move", new PointD(18 + sample * 14, 25), "layer-1"))),
        new("Opacity and blend edits", 3, (engine, doc, sample) =>
        {
            var faded = engine.Preview(doc, Command.Of("layer.opacity", .8 - sample * .1, "layer-1"));
            return engine.Preview(faded, Command.Of("layer.blend", sample == 1 ? Blend.Screen : Blend.Multiply, "layer-1"));
        }),
        new("Scale and rotate layer", 3, (engine, doc, sample) => engine.Preview(doc,
            Command.Of("layer.transform", new Transform(12, 8, 1.1, .9, 10 + sample * 5), "layer-2"))),
        new("Adjust layer effect", 5, (engine, doc, sample) => engine.Preview(doc,
            Command.Of("effect.update", doc.Layers[1].Effects[0] with { A = .08 + sample * .04 }, "layer-1"))),
        new("Brush stroke", 3, (engine, doc, sample) => Paint(engine, doc, sample, TonalStroke.None)),
        new("Burn stroke", 3, (engine, doc, sample) => Paint(engine, doc, sample, TonalStroke.Burn)),
        new("Dodge stroke", 3, (engine, doc, sample) => Paint(engine, doc, sample, TonalStroke.Dodge)),
        new("Paint layer mask", 1, (engine, doc, _) =>
        {
            var masked = engine.Preview(doc, Command.Of("mask.add", 0, "layer-1"));
            return engine.Preview(masked, Command.Of("mask.paintStroke", Stroke(doc, 0, TonalStroke.None) with { Erase = true }, "layer-1"));
        }),
        new("Clipping stack and CPU fallback", 1, (engine, doc, _) => engine.Preview(doc,
            Command.Of("layer.clipping", true, "layer-2")), ForceCpu: true),
        new("Repeated clipping fallback", 3, (engine, doc, _) => engine.Preview(doc,
            Command.Of("layer.clipping", true, "layer-2")), ForceCpu: true),
        new("GPU clipping stack", 3, (engine, doc, _) => engine.Preview(doc,
            Command.Of("layer.clipping", true, "layer-2"))),
        new("GPU raster mask edits", 3, (engine, doc, sample) =>
        {
            var clean = IsolateEffect(doc);
            var masked = engine.Preview(clean, Command.Of("mask.add", 0, "layer-1"));
            return engine.Preview(masked, Command.Of("mask.paintStroke", Stroke(doc, sample, TonalStroke.None) with { Erase = true }, "layer-1"));
        }),
        new("Consecutive raster strokes", 3, (engine, doc, sample) => Paint(engine, doc, sample, TonalStroke.None),
            Start: (_, doc) => IsolateEffect(doc)),
        new("Consecutive mask strokes", 3, (engine, doc, sample) => engine.Preview(doc,
                Command.Of("mask.paintStroke", Stroke(doc, sample, TonalStroke.None) with { Erase = true }, "layer-1")),
            Start: (engine, doc) => engine.Preview(IsolateEffect(doc), Command.Of("mask.add", 0, "layer-1"))),
        new("Render without effects", 3, (_, doc, _) => IsolateEffect(doc)),
        new("Isolated Color Overlay", 5, (_, doc, sample) => IsolateEffect(doc,
            doc.Layers[1].Effects[1] with { Opacity = .3 + sample * .08 })),
        new("Isolated Brightness/Contrast", 5, (_, doc, sample) => IsolateEffect(doc,
            doc.Layers[1].Effects[0] with { A = .14 + sample * .025 })),
        new("Chained pointwise adjustments", 5, (_, doc, sample) => IsolateEffect(doc,
            doc.Layers[1].Effects[0] with { A = .21 + sample * .03 },
            doc.Layers[1].Effects[1], new Effect("chain-hue", EffectKind.HueSaturation, A: 25, B: .2))),
        new("Isolated Gradient Overlay", 5, (_, doc, sample) => IsolateEffect(doc,
            new Effect("gradient", EffectKind.GradientOverlay, A: 15 + sample * 29, Mode: Blend.Multiply, Opacity: .75,
                Stops: [new(0, "#FF449AEF"), new(.35, "#6033AA55"), new(1, "#FFFF7722")]))),
        new("Isolated Pattern Overlay", 5, (_, doc, sample) => IsolateEffect(doc,
            new Effect("pattern", EffectKind.PatternOverlay, Mode: Blend.Overlay, Opacity: .35 + sample * .1,
                Texture: new LayerTexture((TexturePreset)(sample % 3), Scale: 1.5)))),
        new("Bitmap Pattern Overlay edits", 5, (_, doc, sample) => IsolateEffect(doc,
            new Effect("bitmap-pattern", EffectKind.PatternOverlay, Mode: Blend.SoftLight, Opacity: .4 + sample * .1,
                Texture: new LayerTexture(Png: PatternFixture.Value, Scale: 2))))
    });

    private static Document IsolateEffect(Document document, params Effect[] effects) =>
        document with { Layers = document.Layers.Select((layer, index) =>
            index != 1 && layer.Effects.Length == 0 ? layer : layer with { Effects = index == 1 ? effects : [] }).ToArray() };

    private static Document Paint(CommandEngine engine, Document doc, int sample, TonalStroke tone) =>
        engine.Preview(doc, Command.Of("layer.paintStroke", Stroke(doc, sample, tone), "layer-1"));

    private static StrokeArgs Stroke(Document doc, int sample, TonalStroke tone)
    {
        var layer = doc.Layers[1];
        int x = layer.RasterX, y = layer.RasterY + sample * 4;
        return new([new(x + 30, y + 36), new(x + 50, y + 46), new(x + 70, y + 41)], 20, .8, .7,
            "#FF4678BA", false, Tone: tone);
    }

    public static Document CreateDocument(int width, int height)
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
