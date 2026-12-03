using System.Runtime.CompilerServices;
using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private sealed record StrokeDelta(WeakReference<Pixels> Previous, Area Bounds);
    private readonly ConditionalWeakTable<Pixels, StrokeDelta> strokeDirtyAreas = new();
    private sealed record MaskStrokeDelta(WeakReference<AlphaMask> Previous, Area LocalBounds);
    private readonly ConditionalWeakTable<AlphaMask, MaskStrokeDelta> maskDirtyAreas = new();

    private sealed record RasterCoverage(SKRect Bounds);
    private readonly ConditionalWeakTable<Pixels, RasterCoverage> puppetCoverage = new();

    /// <summary>Recompose the affected area for a supported raster edit or puppet pose.</summary>
    public Pixels? TryCompositeDirtyStroke(Document prior, Document target, Pixels previousFrame) =>
        TryCompositeDirtyStroke(prior, target, previousFrame, out _);

    public Pixels? TryCompositeDirtyStroke(Document prior, Document target, Pixels previousFrame, out Area dirtyArea)
    {
        dirtyArea = default;
        if (previousFrame.Width != target.Width || previousFrame.Height != target.Height ||
            FindDirtyBrushBounds(prior, target) is not { } patchBounds) return null;
        dirtyArea = patchBounds;
        int x = patchBounds.X, y = patchBounds.Y, width = patchBounds.Width, height = patchBounds.Height;
        if (width == 0 || height == 0) return previousFrame;

        using var timing = Diagnostics?.Measure("CPU dirty region composite");
        var patch = CompositeRegion(target.Layers, new(x, y, width, height));
        byte[] bytes = (byte[])previousFrame.Rgba.Clone();
        for (int row = 0; row < height; row++)
            patch.Rgba.AsSpan(row * width * 4, width * 4).CopyTo(bytes.AsSpan(((y + row) * target.Width + x) * 4, width * 4));
        return new(target.Width, target.Height, bytes);
    }

    private Area? FindDirtyBrushBounds(Document prior, Document target, bool allowAffine = false)
    {
        if (prior.Lighting.Kind == GlobalLightKind.Point || target.Lighting.Kind == GlobalLightKind.Point ||
            prior.Lighting.Altitude != 45 || target.Lighting.Altitude != 45 ||
            prior.Lighting != target.Lighting || prior.GlobalLightAngle != target.GlobalLightAngle || prior.Width != target.Width || prior.Height != target.Height ||
            prior.Color != target.Color || target.Color.Mode != ChannelColorMode.Rgb ||
            prior.IccProfile is not null || target.IccProfile is not null ||
            prior.Floating is not null || target.Floating is not null || prior.Layers.Length != target.Layers.Length)
            return null;

        Area? dirty = null;
        if (!InspectTier(prior.Layers, target.Layers, SKMatrix.Identity)) return null;
        if (dirty is not { } bounds) return null;
        int x = Math.Max(0, bounds.X), y = Math.Max(0, bounds.Y);
        int width = Math.Min(target.Width, bounds.X + bounds.Width) - x;
        int height = Math.Min(target.Height, bounds.Y + bounds.Height) - y;
        if (width <= 0 || height <= 0) return new Area(0, 0, 0, 0);
        if ((long)width * height > (long)target.Width * target.Height / 3) return null;

        return new(x, y, width, height);

        bool InspectPosedPart(Layer before, Layer after, SKMatrix parent)
        {
            if ((after with { Transform = before.Transform, PuppetPart = before.PuppetPart }) != before ||
                !CanDrawGroupDirectly(before) || !CanDrawGroupDirectly(after) || after.Clipped ||
                target.Color != PixelBuffer.Rgba8 ||
                after.Children.Any(layer => layer.Visible && (layer.Kind != LayerKind.Raster || layer.RasterGrid is not null ||
                    layer.Clipped || layer.PixelShifts.Length != 0 || layer.Effects.Any(ProcessesPixels) ||
                    SpatialMatrix(layer) != SKMatrix.Identity))) return false;

            foreach (var layer in after.Children)
            {
                if (!layer.Visible || layer.Pixels is not { } source) continue;
                var art = LayerMatrix(layer, !layer.TransformsEnabled);
                var local = puppetCoverage.GetValue(source, pixels => new(ContentBounds(pixels, 0, 0))).Bounds;
                if (local.IsEmpty) continue;
                local.Offset(layer.RasterX, layer.RasterY);
                local.Inflate(2, 2);
                foreach (var part in new[] { before, after })
                {
                    var world = SKMatrix.Concat(parent, SKMatrix.Concat(LayerMatrix(part, false), art));
                    var projected = world.MapRect(local);
                    if (!float.IsFinite(projected.Left) || !float.IsFinite(projected.Top) ||
                        !float.IsFinite(projected.Right) || !float.IsFinite(projected.Bottom)) return false;
                    var canvas = SKRect.Create(target.Width, target.Height);
                    if (!projected.IntersectsWith(canvas)) continue;
                    projected.Intersect(canvas);
                    int left = (int)MathF.Floor(projected.Left), top = (int)MathF.Floor(projected.Top);
                    int right = (int)MathF.Ceiling(projected.Right), bottom = (int)MathF.Ceiling(projected.Bottom);
                    if (dirty is { } previous)
                    {
                        left = Math.Min(left, previous.X);
                        top = Math.Min(top, previous.Y);
                        right = Math.Max(right, previous.X + previous.Width);
                        bottom = Math.Max(bottom, previous.Y + previous.Height);
                    }
                    dirty = new(left, top, right - left, bottom - top);
                }
            }
            return true;
        }

        bool InspectTier(Layer[] before, Layer[] after, SKMatrix parent)
        {
            if (before.Length != after.Length) return false;
            for (int i = 0; i < after.Length; i++)
            {
                var layer = after[i];
                var previous = before[i];
                if (layer.Kind == LayerKind.Group)
                {
                    if (layer.PuppetPart is not null && previous.PuppetPart is not null && layer.Transform != previous.Transform)
                    {
                        if (!InspectPosedPart(previous, layer, parent)) return false;
                        continue;
                    }
                    // Isolated groups can depend on the entire group bounds.
                    if (!CanDrawGroupDirectly(layer) || (layer with { Children = previous.Children }) != previous ||
                        !InspectTier(previous.Children, layer.Children, SKMatrix.Concat(parent,
                            LayerMatrix(layer, !layer.TransformsEnabled)))) return false;
                    continue;
                }

                if (layer.Kind is not (LayerKind.Raster or LayerKind.Fill) ||
                    layer.Kind == LayerKind.Fill && layer.Effects.Any(ProcessesPixels)) return false;
                if (ReferenceEquals(layer, previous)) continue;
                if (dirty is not null || layer.Kind != LayerKind.Raster || layer.PixelShifts.Length != 0 ||
                    ActiveVectorMask(layer.VectorMask) ||
                    layer.RasterGrid is not null || SpatialMatrix(layer) != SKMatrix.Identity)
                    return false;
                var world = SKMatrix.Concat(parent, LayerMatrix(layer, !layer.TransformsEnabled));
                if (!allowAffine && !IntegerTranslation(world)) return false;
                Area local;
                if (layer.Pixels is { } pixels && (layer with { Pixels = previous.Pixels }) == previous &&
                    strokeDirtyAreas.TryGetValue(pixels, out var edit) && edit.Previous.TryGetTarget(out var source) &&
                    ReferenceEquals(previous.Pixels, source))
                    local = edit.Bounds;
                else if (layer.Pixels is { } moved && ReferenceEquals(moved, previous.Pixels) &&
                    (layer with { RasterX = previous.RasterX, RasterY = previous.RasterY }) == previous)
                {
                    var bounds = moveGhosts.TryGetValue(moved, out var ghost) ? ghost.ContentBounds : SKRect.Create(moved.Width, moved.Height);
                    int left = Math.Min(layer.RasterX, previous.RasterX), top = Math.Min(layer.RasterY, previous.RasterY);
                    local = new(left + (int)bounds.Left, top + (int)bounds.Top,
                        Math.Abs(layer.RasterX - previous.RasterX) + (int)bounds.Width,
                        Math.Abs(layer.RasterY - previous.RasterY) + (int)bounds.Height);
                }
                else if (layer.Mask is { } mask && (layer with { Mask = previous.Mask }) == previous &&
                    maskDirtyAreas.TryGetValue(mask, out var maskEdit) && maskEdit.Previous.TryGetTarget(out var priorMask) &&
                    ReferenceEquals(previous.Mask, priorMask))
                    local = maskEdit.LocalBounds with { X = maskEdit.LocalBounds.X + mask.X, Y = maskEdit.LocalBounds.Y + mask.Y };
                else return false;
                int padding = 0;
                if (layer.TransformsEnabled)
                {
                    if (layer.Pixels is not { } afterPixels || previous.Pixels is not { } beforePixels ||
                        afterPixels.Width != beforePixels.Width || afterPixels.Height != beforePixels.Height)
                    {
                        if (layer.Effects.Any(ProcessesPixels)) return false;
                    }
                    foreach (var effect in layer.Effects.Where(ProcessesPixels))
                    {
                        if (EffectSupport(effect) is not { } reach || padding + reach > 16_384) return false;
                        padding += (int)Math.Ceiling(reach);
                    }
                }
                var localBounds = SKRect.Create(local.X - padding, local.Y - padding,
                    local.Width + 2 * padding, local.Height + 2 * padding);
                // Linear image sampling may draw from the pixels next to the changed source rectangle.
                if (!IntegerTranslation(world)) localBounds.Inflate(2, 2);
                var projected = world.MapRect(localBounds);
                if (!float.IsFinite(projected.Left) || !float.IsFinite(projected.Top) ||
                    !float.IsFinite(projected.Right) || !float.IsFinite(projected.Bottom)) return false;
                var canvas = SKRect.Create(target.Width, target.Height);
                if (!projected.IntersectsWith(canvas)) dirty = new(0, 0, 0, 0);
                else
                {
                    projected.Intersect(canvas);
                    int left = (int)MathF.Floor(projected.Left), top = (int)MathF.Floor(projected.Top);
                    dirty = new(left, top, (int)MathF.Ceiling(projected.Right) - left, (int)MathF.Ceiling(projected.Bottom) - top);
                }
            }
            return true;
        }
    }

    private static bool IntegerTranslation(SKMatrix world) =>
        world == SKMatrix.CreateTranslation(world.TransX, world.TransY) &&
        world.TransX == MathF.Truncate(world.TransX) && world.TransY == MathF.Truncate(world.TransY);

    private static double? EffectSupport(Effect effect)
    {
        // Allow only filters whose output at each pixel depends on a known local neighborhood.
        double? reach = effect.Kind switch
        {
            EffectKind.GaussianBlur => 3 * effect.A + 2,
            EffectKind.DropShadow => Math.Abs(effect.B) + 4 * effect.Size + 2,
            EffectKind.InnerShadow => Math.Abs(effect.B) + 3 * effect.Size + 2,
            EffectKind.Glow => 4 * effect.Size + 2,
            EffectKind.Stroke => effect.A + 2,
            EffectKind.BevelEmboss => 4 * effect.Size + 3 * (effect.Lighting?.Soften ?? 0) + 4,
            EffectKind.GradientOverlay or EffectKind.PatternOverlay or EffectKind.ColorOverlay or
                EffectKind.BrightnessContrast or EffectKind.HueSaturation or EffectKind.Grayscale or
                EffectKind.Opacity or EffectKind.Burn or EffectKind.Dodge => 0,
            _ => null
        };
        return reach is >= 0 and <= 16_384 ? reach : null;
    }

}
