using System.Runtime.CompilerServices;
using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private sealed record StrokeDelta(WeakReference<Pixels> Previous, Area Bounds);
    private readonly ConditionalWeakTable<Pixels, StrokeDelta> strokeDirtyAreas = new();
    private sealed record MaskStrokeDelta(WeakReference<AlphaMask> Previous, Area LocalBounds);
    private readonly ConditionalWeakTable<AlphaMask, MaskStrokeDelta> maskDirtyAreas = new();

    /// <summary>Recompose only the affected area for a direct raster brush edit on a simple CPU document.</summary>
    public Pixels? TryCompositeDirtyStroke(Document prior, Document target, Pixels previousFrame)
    {
        if (previousFrame.Width != target.Width || previousFrame.Height != target.Height ||
            FindDirtyBrushBounds(prior, target) is not { } patchBounds) return null;
        int x = patchBounds.X, y = patchBounds.Y, width = patchBounds.Width, height = patchBounds.Height;
        if (width == 0 || height == 0) return previousFrame;

        using var timing = Diagnostics?.Measure("CPU dirty region composite");
        var patch = CompositeRegion(target.Layers, new(x, y, width, height));
        byte[] bytes = (byte[])previousFrame.Rgba.Clone();
        for (int row = 0; row < height; row++)
            patch.Rgba.AsSpan(row * width * 4, width * 4).CopyTo(bytes.AsSpan(((y + row) * target.Width + x) * 4, width * 4));
        return new(target.Width, target.Height, bytes);
    }

    private Area? FindDirtyBrushBounds(Document prior, Document target)
    {
        if (prior.Width != target.Width || prior.Height != target.Height ||
            prior.Color != target.Color || target.Color.Mode != ChannelColorMode.Rgb ||
            prior.IccProfile is not null || target.IccProfile is not null ||
            prior.Floating is not null || target.Floating is not null || prior.Layers.Length != target.Layers.Length)
            return null;

        Area? dirty = null;
        for (int i = 0; i < target.Layers.Length; i++)
        {
            var layer = target.Layers[i];
            var previous = prior.Layers[i];
            // Flat sources with no spatial filters have no dependencies beyond the brush bounds.
            if (layer.Kind is not (LayerKind.Raster or LayerKind.Fill) || layer.Clipped ||
                layer.Effects.Any(ProcessesPixels) || ActiveVectorMask(layer.VectorMask) ||
                layer.Transform != new Transform() || layer.Placement != new Placement() ||
                layer.RasterGrid is not null || layer.ImagePlacement is not null)
                return null;
            if (ReferenceEquals(layer, previous)) continue;
            if (dirty is not null || layer.Kind != LayerKind.Raster || layer.PixelShifts.Length != 0) return null;
            if (layer.Pixels is { } pixels && (layer with { Pixels = previous.Pixels }) == previous &&
                strokeDirtyAreas.TryGetValue(pixels, out var edit) && edit.Previous.TryGetTarget(out var source) &&
                ReferenceEquals(previous.Pixels, source))
                dirty = edit.Bounds;
            else if (layer.Mask is { } mask && (layer with { Mask = previous.Mask }) == previous &&
                maskDirtyAreas.TryGetValue(mask, out var maskEdit) && maskEdit.Previous.TryGetTarget(out var priorMask) &&
                ReferenceEquals(previous.Mask, priorMask))
                dirty = maskEdit.LocalBounds with { X = maskEdit.LocalBounds.X + mask.X, Y = maskEdit.LocalBounds.Y + mask.Y };
            else return null;
        }
        if (dirty is not { } bounds) return null;
        int x = Math.Max(0, bounds.X), y = Math.Max(0, bounds.Y);
        int width = Math.Min(target.Width, bounds.X + bounds.Width) - x;
        int height = Math.Min(target.Height, bounds.Y + bounds.Height) - y;
        if (width <= 0 || height <= 0) return new Area(0, 0, 0, 0);
        if ((long)width * height > (long)target.Width * target.Height / 3) return null;

        return new(x, y, width, height);
    }

}
