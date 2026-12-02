using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed record FloatingMovePreview(Pixels Background, Pixels Content, Area Source);

public sealed partial class SkiaRenderer
{
    public bool CanOverlayFloatingMove(Document doc, string id)
    {
        if (doc.Color != PixelBuffer.Rgba8 || doc.IccProfile is not null ||
            !(doc.Layers.LastOrDefault(item => item.Visible && item.Opacity > 0) is { Kind: LayerKind.Raster } layer) ||
            layer.Id != id || layer.Opacity != 1 || layer.FillOpacity != 1 || layer.Blend != Blend.Normal ||
            layer.Clipped || layer.Mask is not null || layer.VectorMask is not null || layer.Effects.Any(ProcessesPixels) ||
            (layer.TransformsEnabled && CommandEngine.EffectiveBlend(layer) != Blend.Normal) ||
            WorldMatrix(doc.Layers, id, SKMatrix.Identity) is not { } world)
            return false;
        return world == SKMatrix.CreateTranslation(world.TransX, world.TransY) &&
            world.TransX == MathF.Truncate(world.TransX) && world.TransY == MathF.Truncate(world.TransY) &&
            (doc.Floating?.Source ?? doc.Selection) is not null;
    }

    private sealed record MoveExtraction(Area Source, PixelSelection? Mask, RasterEdit Remaining, Pixels Content, int LocalX, int LocalY, bool HasContent);
    private sealed class MoveCache { public MoveExtraction? Last; }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Layer, MoveCache> moveCache = new();

    private MoveExtraction? ExtractFloatingMove(Document doc, Layer layer)
    {
        var area = (doc.Floating?.Source ?? doc.Selection)!.Value;
        var mask = doc.Floating is { } floating ? floating.Mask : doc.SelectionMask;
        var cache = moveCache.GetOrCreateValue(layer);
        lock (cache)
        {
            if (cache.Last is { } prior && prior.Source == area && ReferenceEquals(prior.Mask, mask)) return prior;
            if (ResolveRaster(layer) is not { } raster || WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) is not { } world)
                return null;
            using var timing = Diagnostics?.Measure("Interactive move pixel extraction");
            var content = new PixelBuffer(area.Width, area.Height, PixelBuffer.Rgba8);
            var pixels = raster.Pixels;
            var remaining = (byte[])pixels.Rgba.Clone();
            int localX = area.X - (int)world.TransX, localY = area.Y - (int)world.TransY;
            bool hasContent = false;
            for (int y = Math.Max(0, raster.Y - localY); y < Math.Min(area.Height, raster.Y + pixels.Height - localY); y++)
            for (int x = Math.Max(0, raster.X - localX); x < Math.Min(area.Width, raster.X + pixels.Width - localX); x++)
            {
                int index = (localY + y - raster.Y) * pixels.Width + localX + x - raster.X;
                byte coverage = mask?.Amount(area.X + x, area.Y + y) ?? 255;
                if (coverage == 0) continue;
                double alpha = PixelBuffer.Alpha(pixels, index);
                hasContent |= alpha > 0;
                if (coverage == 255) content.Copy(pixels, index, y * area.Width + x);
                else content.CopyWithAlpha(pixels, index, y * area.Width + x, alpha * coverage / 255d);
                remaining[index * 4 + 3] = Byte(alpha * (255 - coverage) / 255d);
            }
            return cache.Last = new(area, mask, new(new(pixels.Width, pixels.Height, remaining), raster.X, raster.Y),
                content.Finish(), localX, localY, hasContent);
        }
    }

    public FloatingMovePreview? PrepareFloatingMove(Document doc, string id, Func<Document, Pixels?>? accelerate = null)
    {
        if (!CanOverlayFloatingMove(doc, id)) return null;
        var layer = doc.Layers.Single(item => item.Id == id);
        if (ExtractFloatingMove(doc, layer) is not { } cut) return null;
        using var timing = Diagnostics?.Measure("Interactive move underlay composite");
        var underlay = (doc with { Floating = null }).ReplaceLayer(id, layer with
        {
            Pixels = cut.Remaining.Pixels, RasterX = cut.Remaining.X, RasterY = cut.Remaining.Y, PixelShifts = []
        });
        return new(accelerate?.Invoke(underlay) ?? Composite(underlay), cut.Content, cut.Source);
    }

    private Layer? CommitCachedMove(Document original, Layer layer, FloatingPixels floating)
    {
        if (!CanOverlayFloatingMove(original, layer.Id) || original.SelectionMask is { Soft: true } ||
            ExtractFloatingMove(original, layer) is not { } cut) return null;
        if (!cut.HasContent) return layer;
        using var timing = Diagnostics?.Measure("Interactive move final pixel merge");
        var remaining = cut.Remaining;
        int destX = cut.LocalX + floating.X, destY = cut.LocalY + floating.Y;
        int x = Math.Min(destX, remaining.X), y = Math.Min(destY, remaining.Y);
        int width = Math.Max(destX + cut.Content.Width, remaining.X + remaining.Pixels.Width) - x;
        int height = Math.Max(destY + cut.Content.Height, remaining.Y + remaining.Pixels.Height) - y;
        Format.Dimensions(width, height);
        var output = new PixelBuffer(width, height, PixelBuffer.Rgba8);
        for (int row = 0; row < remaining.Pixels.Height; row++)
            output.Copy(remaining.Pixels, row * remaining.Pixels.Width,
                (remaining.Y + row - y) * width + remaining.X - x, remaining.Pixels.Width);
        for (int row = 0; row < cut.Content.Height; row++)
        for (int col = 0; col < cut.Content.Width; col++)
        {
            int from = row * cut.Content.Width + col;
            double alpha = PixelBuffer.Alpha(cut.Content, from);
            if (alpha == 0) continue;
            int to = (destY + row - y) * width + destX + col - x;
            if (alpha == 1 || output.Get(to).A == 0) output.Copy(cut.Content, from, to);
            else output.Set(to, PixelBuffer.Get(cut.Content, from).Over(output.Get(to)));
        }
        return layer with { Pixels = output.Finish(), RasterX = x, RasterY = y, PixelShifts = [] };
    }
}
