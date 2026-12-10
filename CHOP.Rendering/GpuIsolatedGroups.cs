using System.Runtime.CompilerServices;
using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public sealed partial class GpuCompositor
    {
        private sealed class GroupImages
        {
            public readonly List<(Area Region, SKMatrix World, Pixels Key)> Keys = [];
        }

        private sealed record MaskExtent(SKRect Bounds);
        private readonly ConditionalWeakTable<AlphaMask, MaskExtent> maskExtents = new();
        private readonly ConditionalWeakTable<object, Dictionary<string, Layer>> latestGroups = new();

        private static MaskExtent NonzeroMaskExtent(AlphaMask mask)
        {
            int left = mask.Width, top = mask.Height, right = 0, bottom = 0;
            for (int y = 0; y < mask.Height; y++)
            for (int x = 0; x < mask.Width; x++)
            {
                if (mask.Alpha[y * mask.Width + x] == 0) continue;
                left = Math.Min(left, x); top = Math.Min(top, y);
                right = Math.Max(right, x + 1); bottom = Math.Max(bottom, y + 1);
            }
            return new(left < right ? new SKRect(mask.X + left, mask.Y + top, mask.X + right, mask.Y + bottom) : SKRect.Empty);
        }

        private readonly ConditionalWeakTable<Layer, GroupImages> groupImages = new();

        private bool TryDrawIsolatedGroup(SKCanvas target, Layer layer, Area region, SKMatrix parent,
            object? owner, List<object> obsolete, Action<SKCanvas, Layer[], SKMatrix> drawChildren)
        {
            if (layer.IsLayoutGroup || SpatialMatrix(layer) != SKMatrix.Identity || HasBackdropEffect(layer.Children))
                return false;
            if (layer.Placement != new Placement() &&
                (layer.TransformsEnabled && layer.Effects.Any(ProcessesPixels) || !parent.TryInvert(out var inverse) ||
                 !IntegerTranslation(SKMatrix.Concat(parent, SKMatrix.Concat(PlacementMatrix(layer.Placement), inverse)))))
                return false;

            var world = SKMatrix.Concat(parent, LayerMatrix(layer, !layer.TransformsEnabled));
            var mask = layer.MaskEnabled ? layer.Mask : null;
            bool vector = ActiveVectorMask(layer.VectorMask);
            var maskOwner = MaskOwner(owner, layer, obsolete);
            var effects = layer.TransformsEnabled ? layer.Effects : [];
            var backdropGlow = effects.LastOrDefault(ProcessesPixels) is
                { Kind: EffectKind.Glow, Alignment: StrokeAlignment.Outside, Mode: not Blend.Normal } halo ? halo : null;
            if (backdropGlow is not null) effects = effects.Where(effect => !ReferenceEquals(effect, backdropGlow)).ToArray();
            var ordered = OrderedEffects(effects).Where(ProcessesPixels).ToArray();
            var mode = layer.TransformsEnabled ? CommandEngine.EffectiveBlend(layer) : layer.Blend;
            using var blender = CreateBlender(mode);
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha(Byte(layer.Opacity * layer.FillOpacity)), BlendMode = ToSkiaBlend(mode) };
            if (blender is not null) paint.Blender = blender;

            var diagnostics = renderer.Diagnostics;
            if (mask is not null && ordered.Length == 0 && backdropGlow is null &&
                IntegerTranslation(world) && IntegerTranslation(target.TotalMatrix))
            {
                var requested = SKRect.Create(region.X, region.Y, region.Width, region.Height);
                if (mask.Outside == 0 || world.MapRect(SKRect.Create(mask.X, mask.Y, mask.Width, mask.Height)).Contains(requested))
                {
                    var covered = world.MapRect(maskExtents.GetValue(mask, NonzeroMaskExtent).Bounds);
                    if (!requested.IntersectsWith(covered)) return true;
                    requested.Intersect(covered);
                    var maskedRegion = EnclosingPixels(requested);
                    if (maskedRegion != region)
                    {
                        diagnostics?.Count("GPU masked group avoided surface bytes", ((long)region.Width * region.Height - (long)maskedRegion.Width * maskedRegion.Height) * 4);
                        region = maskedRegion;
                    }
                }
            }

            if (mask is not null && !vector && ordered.Length == 0 && backdropGlow is null &&
                TryDrawDirectMaskedGroup(target, layer, world, region, mask, owner, maskOwner, paint)) return true;

            if (owner is not null)
            {
                var latest = latestGroups.GetOrCreateValue(owner);
                if (latest.TryGetValue(layer.Id, out var prior) && !ReferenceEquals(prior, layer) &&
                    groupImages.TryGetValue(prior, out var oldImages))
                    foreach (var entry in oldImages.Keys) textures.RemoveExpiredEffect(entry.Key, diagnostics);
                latest[layer.Id] = layer;
            }
            var entries = groupImages.GetOrCreateValue(layer).Keys;
            var key = entries.FirstOrDefault(entry => entry.Region == region && entry.World == world).Key;
            if (key is null)
            {
                if (entries.Count >= 2)
                {
                    textures.RemoveExpiredEffect(entries[0].Key, diagnostics);
                    entries.RemoveAt(0);
                }
                key = new(region.Width, region.Height, []);
                entries.Add((region, world, key));
            }

            bool drawn = false;
            try
            {
                textures.Use(key, _ => RenderGroupSurface() ?? throw new PointwiseUnavailableException(), image =>
                {
                    if (ordered.Length != 0 || backdropGlow is not null)
                    {
                        var neutral = layer with { Mask = null, VectorMask = null, FillOpacity = 1 };
                        drawn = TryDrawStyleStack(target, neutral, null, paint, owner, maskOwner, owner, ordered,
                            backdropGlow, new Frame(key, region.X, region.Y), image);
                    }
                    else
                    {
                        target.DrawImage(image, region.X, region.Y, new SKSamplingOptions(SKFilterMode.Linear), paint);
                        drawn = true;
                    }
                }, diagnostics, "GPU isolated group image cache", owner, (long)region.Width * region.Height * 4);
                if (drawn) diagnostics?.Count("GPU isolated group");
                return drawn;
            }
            catch (PointwiseUnavailableException) { return false; }

            SKImage? RenderGroupSurface()
            {
                using var group = CreateSpatialSurface(region.Width, region.Height);
                if (group is null) return null;
                group.Canvas.Save();
                group.Canvas.Translate(-region.X, -region.Y);
                drawChildren(group.Canvas, layer.Children, world);
                group.Canvas.Restore();

                using var coveragePaint = new SKPaint { BlendMode = SKBlendMode.DstIn };
                if (mask is not null)
                {
                    var maskKey = renderer.gpuMasks.GetValue(mask, item => new(item.Width, item.Height, []));
                    var area = SKRect.Create(region.X, region.Y, region.Width, region.Height);
                    var maskBounds = SKRect.Create(mask.X, mask.Y, mask.Width, mask.Height);
                    if (IntegerTranslation(world) && world.MapRect(maskBounds).Contains(area))
                    {
                        group.Canvas.Save();
                        group.Canvas.Translate(-region.X, -region.Y);
                        group.Canvas.Concat(world);
                        textures.Use(maskKey, _ => UploadMask(mask), image => group.Canvas.DrawImage(image, mask.X, mask.Y, coveragePaint),
                            diagnostics, "GPU raster mask texture cache", maskOwner, (long)mask.Width * mask.Height * 4);
                        group.Canvas.Restore();
                    }
                    else
                    {
                        using var coverage = CreateSpatialSurface(region.Width, region.Height);
                        if (coverage is null) return null;
                        coverage.Canvas.Clear(SKColors.White.WithAlpha(mask.Outside));
                        coverage.Canvas.Translate(-region.X, -region.Y);
                        coverage.Canvas.Concat(world);
                        using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
                        textures.Use(maskKey, _ => UploadMask(mask), image => coverage.Canvas.DrawImage(image, mask.X, mask.Y, replace),
                            diagnostics, "GPU raster mask texture cache", maskOwner, (long)mask.Width * mask.Height * 4);
                        using var raster = coverage.Snapshot();
                        group.Canvas.DrawImage(raster, 0, 0, coveragePaint);
                    }
                    diagnostics?.Count("GPU raster mask application");
                }
                if (vector)
                {
                    using var coverage = CreateSpatialSurface(region.Width, region.Height);
                    if (coverage is null) return null;
                    coverage.Canvas.Translate(-region.X, -region.Y);
                    coverage.Canvas.Concat(world);
                    using var path = ComposeVectorMask(layer.VectorMask!);
                    using var fill = new SKPaint { Color = SKColors.White, IsAntialias = true };
                    coverage.Canvas.DrawPath(path, fill);
                    using var image = coverage.Snapshot();
                    group.Canvas.DrawImage(image, 0, 0, coveragePaint);
                    diagnostics?.Count("GPU vector mask application");
                }
                return group.Snapshot();
            }

            static bool HasBackdropEffect(Layer[] layers) =>
                layers.Any(child => child.Visible && child.Opacity > 0 &&
                    (child.Kind == LayerKind.Effect || HasBackdropEffect(child.Children)));
        }
    }
}
