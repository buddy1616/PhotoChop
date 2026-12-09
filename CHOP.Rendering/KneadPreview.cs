using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

/// <summary>A BGRA8 update to a raw-layer preview, in document coordinates.</summary>
public sealed record KneadPreviewUpdate(Area Area, byte[] Bgra);

public sealed partial class SkiaRenderer
{
    public KneadPreview CreateKneadPreview(Document document, string id, bool mask = false)
    {
        document = ResolveFloating(document);
        var layer = document.AllLayers().Single(item => item.Id == id);
        if (mask)
            return new KneadPreview(document with { Color = PixelBuffer.Rgba8 }, SKMatrix.Identity,
                CopyMaskPixels(document with { Selection = null, SelectionMask = null }, layer));
        if (layer.Kind != LayerKind.Raster) throw new InvalidDataException("Select a raster layer to Knead.");
        layer = PrepareRasterEditing(document, layer);
        var working = document.ReplaceLayer(id, layer);
        var world = WorldMatrix(working.Layers, layer.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        return new KneadPreview(working, world, ResolveRaster(layer));
    }

    /// <summary>Worker-owned preview state. Call serially and keep the source document unchanged.</summary>
    public sealed class KneadPreview
    {
        private readonly Document document;
        private readonly SKMatrix world, inverse;
        private readonly RasterEdit? initial;
        private RasterEdit? checkpoint;
        private KneadStroke[] completed = [];
        private Area? previousDraft;
        private Area? fullEdits;
        private bool shown, needsReset, lastLive;

        internal KneadPreview(Document document, SKMatrix world, RasterEdit? initial)
        {
            this.document = document;
            this.world = world;
            this.initial = checkpoint = initial;
            if (!world.TryInvert(out inverse)) throw new InvalidDataException("Layer transform cannot be inverted.");
        }

        public KneadPreviewUpdate? Render(KneadStroke[] strokes, KneadStroke? active, bool live)
        {
            Area? dirty = previousDraft;
            if (needsReset || completed.Length > strokes.Length ||
                !completed.SequenceEqual(strokes.Take(completed.Length), ReferenceEqualityComparer.Instance))
            {
                dirty = Union(dirty, fullEdits);
                checkpoint = initial;
                completed = [];
                fullEdits = null;
            }
            // If a stroke exceeds the work limit, the next request redraws from the original saved state.
            needsReset = true;
            if (checkpoint is not null)
                for (int i = completed.Length; i < strokes.Length; i++)
                {
                    if (KneadPatch(document, checkpoint, world, [strokes[i]]) is not { } addition) continue;
                    dirty = Union(dirty, addition.Source);
                    fullEdits = Union(fullEdits, addition.Source);
                    checkpoint = ApplyShift(checkpoint, addition);
                }
            completed = strokes;

            var draft = live && active is not null && checkpoint is not null
                ? KneadPatch(document, checkpoint, world, [active]) : null;
            previousDraft = draft?.Source;
            dirty = Union(dirty, previousDraft);
            if (lastLive != live) dirty = Union(dirty, fullEdits);
            lastLive = live;
            if (!shown) dirty = EnclosingPixels(inverse.MapRect(SKRect.Create(document.Width, document.Height)));
            shown = true;
            if (dirty is not { } patch) { needsReset = false; return null; }
            var bounds = world.MapRect(SKRect.Create(patch.X, patch.Y, patch.Width, patch.Height));
            var canvas = SKRect.Create(document.Width, document.Height);
            if (!bounds.IntersectsWith(canvas)) { needsReset = false; return null; }
            bounds.Intersect(canvas);
            var area = EnclosingPixels(bounds);
            byte[] bytes = new byte[checked(area.Width * area.Height * 4)];
            RasterEdit? basis = live ? checkpoint : initial;
            for (int y = 0; y < area.Height; y++)
            for (int x = 0; x < area.Width; x++)
            {
                var local = inverse.MapPoint(area.X + x + .5f, area.Y + y + .5f);
                int lx = (int)Math.Floor(local.X), ly = (int)Math.Floor(local.Y);
                var pixels = basis?.Pixels;
                int source = basis is null ? -1 : Index(pixels!, basis.X, basis.Y, lx, ly);
                if (draft?.Patch is { } warped && Index(warped, draft.Source.X, draft.Source.Y, lx, ly) is >= 0 and var hit)
                {
                    pixels = warped;
                    source = hit;
                }
                if (source < 0 || pixels is null) continue;
                int from = source * 4, to = (y * area.Width + x) * 4;
                bytes[to] = pixels.Rgba[from + 2];
                bytes[to + 1] = pixels.Rgba[from + 1];
                bytes[to + 2] = pixels.Rgba[from];
                bytes[to + 3] = pixels.Rgba[from + 3];
            }
            needsReset = false;
            return new(area, bytes);
        }

        private static int Index(Pixels pixels, int x, int y, int atX, int atY) =>
            (uint)(atX - x) < pixels.Width && (uint)(atY - y) < pixels.Height
                ? (atY - y) * pixels.Width + atX - x : -1;

        private static Area? Union(Area? a, Area? b)
        {
            if (a is not { } first) return b;
            if (b is not { } second) return a;
            int left = Math.Min(first.X, second.X), top = Math.Min(first.Y, second.Y);
            return new(left, top, Math.Max(first.X + first.Width, second.X + second.Width) - left,
                Math.Max(first.Y + first.Height, second.Y + second.Height) - top);
        }
    }
}
