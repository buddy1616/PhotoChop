using Chop.Core;

namespace Chop.Rendering;

public enum GpuApproximateEffect { GaussianBlur, DropShadow, InnerShadow, InnerGlow, OuterGlow }

/// <summary>Effect coverage is independent of document compositing. Unspecified preferences retain existing defaults.</summary>
public sealed class GpuEffectOptions(IEnumerable<EffectKind>? disabled = null, bool disableOuterGlow = false,
    IEnumerable<GpuApproximateEffect>? approximate = null)
{
    private readonly HashSet<EffectKind> disabledEffects = disabled?.ToHashSet() ?? [];

    private readonly HashSet<GpuApproximateEffect> approximateEffects = approximate?.ToHashSet() ?? [];

    public bool AllowsApproximation(GpuApproximateEffect effect) => approximateEffects.Contains(effect) && (effect switch
    {
        GpuApproximateEffect.GaussianBlur => Allows(EffectKind.GaussianBlur),
        GpuApproximateEffect.DropShadow => Allows(EffectKind.DropShadow),
        GpuApproximateEffect.InnerShadow => Allows(EffectKind.InnerShadow),
        GpuApproximateEffect.InnerGlow => Allows(EffectKind.Glow),
        GpuApproximateEffect.OuterGlow => AllowsOuterGlow,
        _ => false
    });

    public bool AllowsOuterGlow { get; } = !disableOuterGlow;

    public bool Allows(EffectKind effect) => !disabledEffects.Contains(effect);
}
