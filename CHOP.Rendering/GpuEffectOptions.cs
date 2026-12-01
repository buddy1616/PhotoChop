using Chop.Core;

namespace Chop.Rendering;

/// <summary>Effect coverage is independent of document compositing. Unspecified preferences retain existing defaults.</summary>
public sealed class GpuEffectOptions(IEnumerable<EffectKind>? disabled = null, bool disableOuterGlow = false)
{
    private readonly HashSet<EffectKind> disabledEffects = disabled?.ToHashSet() ?? [];

    public bool AllowsOuterGlow { get; } = !disableOuterGlow;

    public bool Allows(EffectKind effect) => !disabledEffects.Contains(effect);
}
