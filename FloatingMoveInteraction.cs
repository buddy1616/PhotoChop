using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private sealed class FloatingGesture(Document source, string id)
    {
        public Document Source { get; } = source;
        public string Id { get; } = id;
        public BitmapSource? Underlay { get; set; }
        public BitmapSource? Content { get; set; }
        public Area Area { get; set; }
        public bool Failed { get; set; }
        public Area? ContentSelection { get; set; }
        public PixelSelection? ContentMask { get; set; }
    }

    private void BeginFloatingGesture(Session session, Document doc, string id)
    {
        using var timing = renderer.Diagnostics?.Measure("Interactive move pointer down");
        if (!CanPresentFloatingMove(session) || !renderer.CanOverlayFloatingMove(doc, id)) { session.FloatingGesture = null; return; }
        if (session.FloatingGesture is { } existing && existing.Id == id && !existing.Failed &&
            ReferenceEquals(existing.Source.Layers, doc.Layers) && doc.Floating is { } floated &&
            floated.Source == (existing.Source.Floating?.Source ?? existing.Source.Selection) &&
            ReferenceEquals(floated.Mask, existing.Source.Floating is { } previous ? previous.Mask : existing.Source.SelectionMask))
            return;
        var state = session.FloatingGesture = new(doc, id);
        _ = PrepareFloatingGesture(session, state);
    }

    private static bool CanPresentFloatingMove(Session session) =>
        session.MaskOnly is null && !session.VectorMaskOnly && session.ChannelView is null or "composite";

    private async Task PrepareFloatingGesture(Session session, FloatingGesture state)
    {
        try
        {
            var accelerator = preferences.ExperimentalGpu && !session.CpuPreview ? gpu : null;
            var rendered = await Task.Run(() =>
            {
                if (renderer.PrepareFloatingMove(state.Source, state.Id, backdrop => accelerator?.TryComposite(renderer, backdrop).Pixels) is not { } preview)
                    return (Underlay: (BitmapSource?)null, Content: (BitmapSource?)null, Area: default(Area), Selection: (Area?)null, Mask: (PixelSelection?)null);
                using var conversion = renderer.Diagnostics?.Measure("Interactive move bitmap conversion");
                return (Underlay: (BitmapSource?)EditorCanvas.Bitmap(preview.Background),
                    Content: (BitmapSource?)EditorCanvas.Bitmap(preview.Content), Area: preview.Source, Selection: preview.ContentSelection, Mask: preview.ContentMask);
            });
            if (!ReferenceEquals(session.FloatingGesture, state)) return;
            (state.Underlay, state.Content, state.Area, state.ContentSelection, state.ContentMask) = rendered;
            state.Failed = state.Content is null;
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or OverflowException)
        {
            state.Failed = true;
        }
        if (!ReferenceEquals(active, session) || !ReferenceEquals(session.FloatingGesture, state)) return;
        if (gesture == "Move selection" && selectionDragDelta is { } delta && session.Engine.Current is { } current)
            PositionFloatingGesture(session, current, delta);
        else if (session.Engine.Current?.Floating is not null) UpdateCanvas();
    }

    private bool PositionFloatingGesture(Session session, Document doc, PointD delta)
    {
        using var timing = renderer.Diagnostics?.Measure("Interactive move pointer update");
        if (!CanPresentFloatingMove(session)) return false;
        if (session.FloatingGesture is not { Failed: false } state ||
            !ReferenceEquals(doc.Layers, state.Source.Layers)) return false;
        var floated = doc.Floating;
        if (state.Content is not null && state.Underlay is not null)
        {
            if (session.View.FloatingMoveImage is not { } overlay || !ReferenceEquals(overlay.Image, state.Content))
                session.View.FloatingMoveImage = overlay = new EditorCanvas.TextOverlay(state.Id, state.Content,
                    new Matrix(1, 0, 0, 1, state.Area.X, state.Area.Y), 1) { Underlay = state.Underlay, ShowAtOrigin = true };
            overlay.Delta = new Vector((floated?.X ?? 0) + delta.X, (floated?.Y ?? 0) + delta.Y);
            if (overlay.Delta.LengthSquared == 0) session.View.FloatingMoveImage = null;
        }
        var selection = floated?.Source ?? (state.Content is null ? state.Source.Selection : state.ContentSelection);
        var mask = floated is not null ? floated.Outline : state.Content is null ? state.Source.SelectionMask : state.ContentMask;
        int x = (floated?.X ?? 0) + (int)delta.X, y = (floated?.Y ?? 0) + (int)delta.Y;
        session.View.Selection = selection is { } area ? area with { X = area.X + x, Y = area.Y + y } : null;
        // The canvas draws mask geometry relative to the moving selection origin.
        session.View.SelectionMask = mask;
        session.View.InvalidateVisual();
        return !state.Failed;
    }
}
