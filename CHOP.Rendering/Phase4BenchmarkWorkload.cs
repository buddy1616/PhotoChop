using Chop.Core;

namespace Chop.Rendering;

public static partial class RenderBenchmarkWorkload
{
    private sealed record StyleCase(string Name, Func<int, Effect[]> Effects);

    public static IReadOnlyList<RenderBenchmarkScenario> Phase4Scenarios => phase4Scenarios.Value;

    private static readonly Lazy<IReadOnlyList<RenderBenchmarkScenario>> phase4Scenarios = new(() => Array.AsReadOnly(
        new StyleCase[]
        {
            new("Pattern Overlay", n => [Pattern(n)]),
            new("Drop Shadow", n => [Shadow(n)]),
            new("Inner Shadow", n => [Shadow(n) with { Id = "inner-shadow", Kind = EffectKind.InnerShadow, Alignment = StrokeAlignment.Inside }]),
            new("Outer Glow", n => [Glow(n, StrokeAlignment.Outside)]),
            new("Inner Glow", n => [Glow(n, StrokeAlignment.Inside)]),
            new("Stroke", n => [StrokeStyle(n)]),
            new("Bevel and Emboss", n => [Bevel(n)]),
            new("Bevel Contours", n => [Bevel(n) with { Id = "contour", Contour = n % 2 == 0 ? StyleContour.Cone : StyleContour.Ring }]),
            new("Bevel Textures", n => [Bevel(n) with { Id = "texture", Texture = new(TexturePreset.Weave, Scale: 1.5, Depth: .65) }]),
            new("Gaussian Blur", n => [new("blur", EffectKind.GaussianBlur, A: Radius(n))]),
            new("Stacked Layer Styles", n => [Shadow(n), StrokeStyle(n), Pattern(n), new("gradient", EffectKind.GradientOverlay,
                A: 27 + n * 13, Mode: Blend.Screen, Opacity: .5,
                Stops: [new(0, "#80F8A022"), new(.45, "#FF355890"), new(1, "#FF658833")])])
        }.SelectMany(CreateCases).ToArray()));

    private static IReadOnlyList<RenderBenchmarkScenario> HardShadowScenarios => hardShadowScenarios.Value;
    private static readonly Lazy<IReadOnlyList<RenderBenchmarkScenario>> hardShadowScenarios = new(() =>
        CreateCases(new("Hard Drop Shadow", n => [Shadow(n) with { Id = "hard-shadow", Spread = 100,
            Contour = n % 2 == 0 ? StyleContour.Linear : StyleContour.Rounded }])).ToArray());

    private static IReadOnlyList<RenderBenchmarkScenario> AlternativeScenarios => alternativeScenarios.Value;
    private static readonly Lazy<IReadOnlyList<RenderBenchmarkScenario>> alternativeScenarios = new(() =>
        new RenderBenchmarkScenario[]
        {
            new("GPU alternative / Gaussian Blur range", 3, (_, doc, n) => IsolateEffect(doc,
                new Effect("alternative-blur", EffectKind.GaussianBlur, A: (n % 3) switch { 0 => .6, 1 => 1.5, _ => 22 })),
                ExpectedEffects: [EffectKind.GaussianBlur]),
            new("GPU alternative / Drop Shadow contour", 3, (_, doc, n) => IsolateEffect(doc,
                Shadow(n) with { Id = "alternative-shadow", Contour = StyleContour.Rounded }), ExpectedEffects: [EffectKind.DropShadow]),
            new("GPU alternative / Inner Shadow small blur", 3, (_, doc, n) => IsolateEffect(doc,
                Shadow(n) with { Id = "alternative-inner-shadow", Kind = EffectKind.InnerShadow, Size = 1 + n % 3 * .25 }),
                ExpectedEffects: [EffectKind.InnerShadow]),
            new("GPU alternative / Inner Glow small blur", 3, (_, doc, n) => IsolateEffect(doc,
                Glow(n, StrokeAlignment.Inside) with { Id = "alternative-inner-glow", Size = 1 + n % 3 * .25 }),
                ExpectedEffects: [EffectKind.Glow]),
            new("GPU alternative / Outer Glow range and contour", 3, (_, doc, n) => IsolateEffect(doc,
                Glow(n, StrokeAlignment.Outside) with { Id = "alternative-outer-glow", Size = 9 + n,
                    GlowRange = 65, Contour = StyleContour.Rounded }), ExpectedEffects: [EffectKind.Glow])
        });

    private static IEnumerable<RenderBenchmarkScenario> CreateCases(StyleCase style)
    {
        var initial = style.Effects(0);
        var expected = initial.Select(effect => effect.Kind).Distinct().ToArray();
        yield return new($"{style.Name} / initial application", 1,
            (_, doc, _) => IsolateEffect(doc, initial), Cold: true, ExpectedEffects: expected);
        yield return new($"{style.Name} / parameter edits", 3, (_, doc, n) => IsolateEffect(doc, style.Effects(n + 1)),
            ExpectedEffects: expected);
        // Render the original effect again to measure the warm cache separately from parameter changes.
        yield return new($"{style.Name} / cached render", 3, (_, doc, _) => IsolateEffect(doc, initial),
            ExpectedEffects: expected);
        yield return new($"{style.Name} / source pixel edits", 3,
            (engine, doc, n) => Paint(engine, IsolateEffect(doc, initial), n, TonalStroke.None),
            ExpectedEffects: expected);
    }

    private static double Radius(int sample) => 3 + sample * .75;
    private static Effect Shadow(int n) => new("shadow", EffectKind.DropShadow, A: 40, B: Radius(n) + 3,
        Size: Radius(n), Spread: 18, Ink: "#FF182020", Opacity: .64);
    private static Effect Glow(int n, StrokeAlignment alignment) => new($"glow-{alignment}", EffectKind.Glow,
        Size: Radius(n), Ink: "#FFFF6A10", Opacity: .65, Alignment: alignment);
    private static Effect StrokeStyle(int n) => new("stroke", EffectKind.Stroke, A: Radius(n),
        Ink: "#FF33A0C0", Opacity: .82, Alignment: StrokeAlignment.Center);
    private static Effect Bevel(int n) => new("bevel", EffectKind.BevelEmboss, A: 45, B: 35,
        Size: Radius(n), Lighting: new(Technique: BevelTechnique.ChiselHard, Soften: 1), Alignment: StrokeAlignment.Inside);
    private static Effect Pattern(int n) => new("pattern", EffectKind.PatternOverlay,
        Mode: Blend.Overlay, Opacity: .35 + n * .015, Texture: new(Png: PatternFixture.Value, Scale: 1 + (n % 3) * .5));
}
