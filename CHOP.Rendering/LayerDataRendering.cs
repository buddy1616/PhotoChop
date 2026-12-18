using System.Runtime.CompilerServices;
using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static readonly ConditionalWeakTable<Layer, Layer> boundText = new();

    private static Effect? DataReplicator(Layer layer, Effect[] effects) =>
        effects.FirstOrDefault(effect => effect.Enabled && effect.Kind == EffectKind.Replicator &&
            effect.Replication?.Type != ReplicationType.ParticleEmitter) is { } replicator &&
        LayerData.HasCodesInTree(layer) ? replicator : null;

    private static Layer BindDataTree(Layer layer, LayerData.Instance? instance,
        Layer[] parents, bool root = false)
    {
        if (!root && layer.TransformsEnabled && DataReplicator(layer, layer.Effects) is not null) return layer;
        var result = LayerData.Bind(layer, instance, parents);
        if (layer.Kind != LayerKind.Group || !LayerData.HasCodesInTree(layer)) return result;
        var scope = layer.DataObjects is { Length: > 0 } ? [layer, .. parents] : parents;
        return result with { Children = layer.Children.Select(child => BindDataTree(child, instance, scope)).ToArray() };
    }

    private Frame EvaluateDataReplication(Effect[] effects, Effect replicator,
        Func<Effect[], LayerData.Instance, Area?, Frame> render)
    {
        var ordered = OrderedEffects(effects).ToArray();
        int position = Array.IndexOf(ordered, replicator);
        var prefix = ordered[..position];
        var options = replicator.Replication ?? new();
        var (left, right, top, _) = ReplicationGrid(options);
        var original = options.Type is ReplicationType.Grid or ReplicationType.Linear
            ? new LayerData.Instance(-top * (right - left + 1) - left, -top, -left) : new LayerData.Instance(0);
        var frame = render(prefix, original, null);
        var replicated = Replicate(frame, options, fixedBounds: false,
            (instance, bounds) => instance == original ? frame : render(prefix, instance, bounds));
        return Evaluate(replicated.Pixels, ordered[(position + 1)..], replicated.X, replicated.Y);
    }
}
