using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    /// <summary>Replaces invariant layer artwork in export snapshots only, leaving placement and blending live.</summary>
    internal sealed class ExportLayerBakePlan
    {
        private const long Budget = 64L * 1024 * 1024;
        private readonly SkiaRenderer renderer;
        private readonly HashSet<string> candidates = [];
        private readonly Dictionary<string, BakedLayer?> baked = new(StringComparer.Ordinal);
        private long remaining = Budget;
        private sealed record BakedLayer(Frame Frame, Effect[] BlendEffects);

        public ExportLayerBakePlan(SkiaRenderer renderer, Document document)
        {
            this.renderer = renderer;
            if (document.Color.Mode != ChannelColorMode.Rgb || document.IccProfile is not null) return;

            var animatedPixels = document.AutoMatrixLinks.Where(link => link.Enabled && !PlacementOnly(link.Target))
                .Select(link => link.Target.LayerId).ToHashSet(StringComparer.Ordinal);
            var automatedPlacement = document.AutoMatrixLinks.Where(link => link.Enabled && PlacementOnly(link.Target) &&
                link.Target.Path != "Opacity").Select(link => link.Target.LayerId).ToHashSet(StringComparer.Ordinal);
            var timeline = document.Timeline;
            var states = (timeline?.KeyFrames ?? []).Concat((timeline?.Tracks ?? []).SelectMany(track => track.KeyFrames)).SelectMany(frame => frame.Layers).ToLookup(state => state.Id);
            bool customLighting = document.Lighting.Kind != GlobalLightKind.Directional || document.Lighting.Altitude != 45;

            void AddCandidates(Layer[] layers, bool root)
            {
                for (int index = 0; index < layers.Length; index++)
                {
                    var layer = layers[index];
                    if (layer.PuppetPart?.Mesh is not null || states[layer.Id].Any(state => state.Mesh is not null)) continue;
                    if (layer.Kind == LayerKind.Group)
                    {
                        AddCandidates(layer.Children, root: false);
                        continue;
                    }
                    if (layer.Kind is LayerKind.Effect or LayerKind.Video or LayerKind.ParticleEmitter || layer.Layout is not null || animatedPixels.Contains(layer.Id) ||
                        layer.Effects.Any(effect => effect.Replication?.Type == ReplicationType.ParticleEmitter)) continue;
                    var keys = states[layer.Id].ToArray();
                    var first = keys.FirstOrDefault();
                    if (keys.Any(state =>
                        state.FillOpacity != first!.FillOpacity || state.TransformsEnabled != first.TransformsEnabled ||
                        !SameEffectVisibility(state, first, layer.Effects))) continue;
                    if (layer.Kind == LayerKind.Audio && (layer.Visualizer is not { IsVisual: true } ||
                        layer.AudioClip is { OnTimeline: true } || keys.Any(state => state.AudioTime != first!.AudioTime))) continue;
                    // Fill pixels depend on the destination bounds. Only bake root fills with a fixed viewport.
                    if (layer.Kind == LayerKind.Fill && (!root || layer.Clipped || index + 1 < layers.Length && layers[index + 1].Clipped ||
                        layer.RasterGrid is not null || automatedPlacement.Contains(layer.Id) ||
                        keys.Any(state => state.Transform != first!.Transform || state.ImagePlacement != first.ImagePlacement ||
                            state.Placement != first.Placement))) continue;
                    if (customLighting && layer.Effects.Any(effect => effect.UseGlobalLight && Effect.UsesLight(effect.Kind))) continue;
                    candidates.Add(layer.Id);
                }
            }
            AddCandidates(document.Layers, root: true);
        }

        private static bool PlacementOnly(AutoProperty target) =>
            target.EffectId is null && (target.Path == "Opacity" ||
                target.Path.StartsWith("Transform.", StringComparison.Ordinal) ||
                target.Path.StartsWith("Placement.", StringComparison.Ordinal) ||
                target.Path.StartsWith("Joint.", StringComparison.Ordinal));

        private static bool SameEffectVisibility(LayerKeyState a, LayerKeyState b, Effect[] effects) =>
            effects.All(effect => a.Effects.GetValueOrDefault(effect.Id, effect.Enabled) ==
                b.Effects.GetValueOrDefault(effect.Id, effect.Enabled));

        public Document Apply(Document document)
        {
            if (candidates.Count == 0) return document;
            Layer[] Visit(Layer[] layers)
            {
                Layer[]? result = null;
                for (int i = 0; i < layers.Length; i++)
                {
                    var layer = layers[i];
                    if (!layer.Visible || layer.Opacity == 0) continue;
                    Layer current = layer;
                    if (layer.Children.Length > 0)
                    {
                        var children = Visit(layer.Children);
                        if (!ReferenceEquals(children, layer.Children)) current = layer with { Children = children };
                    }
                    else if (candidates.Contains(layer.Id))
                    {
                        if (!baked.TryGetValue(layer.Id, out var saved))
                        {
                            saved = Prepare(layer, document);
                            baked.Add(layer.Id, saved);
                        }
                        else if (saved is not null) renderer.Diagnostics?.Count("Export baked layer reuse");

                        if (saved is not null)
                        {
                            var frame = saved.Frame;
                            current = layer with
                            {
                                Kind = LayerKind.Raster, Pixels = frame.Pixels, PixelShifts = [],
                                RasterX = frame.X, RasterY = frame.Y, Width = frame.Pixels.Width, Height = frame.Pixels.Height,
                                Transform = layer.Kind == LayerKind.Fill
                                    ? new Transform()
                                    : layer.Transform,
                                Mask = null, VectorMask = null, FillOpacity = 1, Effects = saved.BlendEffects
                            };
                        }
                    }
                    if (ReferenceEquals(layer, current)) continue;
                    result ??= (Layer[])layers.Clone();
                    result[i] = current;
                }
                return result ?? layers;
            }

            var layers = Visit(document.Layers);
            return ReferenceEquals(layers, document.Layers) ? document : document with { Layers = layers };
        }

        private BakedLayer? Prepare(Layer layer, Document document)
        {
            if (remaining <= 0) return null;
            Effect[] effects = layer.TransformsEnabled ? layer.Effects : [];
            if (layer.Kind == LayerKind.Fill) effects = effects.Where(effect => effect.Kind != EffectKind.Transform).ToArray();
            // A non-Normal outer glow is drawn over the backdrop in a separate pass.
            if (effects.LastOrDefault(ProcessesPixels) is
                { Kind: EffectKind.Glow, Alignment: StrokeAlignment.Outside, Mode: not Blend.Normal }) return null;

            Area? fill = null;
            if (layer.Kind == LayerKind.Fill)
            {
                var world = SKMatrix.Concat(SpatialMatrix(layer), LayerMatrix(layer, !layer.TransformsEnabled));
                fill = FillBounds(new(0, 0, document.Width, document.Height), world);
            }

            if (renderer.PrepareLayer(layer, effects, fillArea: fill) is not { } frame ||
                frame.Pixels.StorageBytes > remaining) return null;
            remaining -= frame.Pixels.StorageBytes;
            renderer.Diagnostics?.Count("Export baked layer", frame.Pixels.StorageBytes);
            return new(frame, effects.Where(effect => effect.Kind == EffectKind.BlendMode).ToArray());
        }
    }
}
