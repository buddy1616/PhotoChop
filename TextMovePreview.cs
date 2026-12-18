using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;

namespace PhotoChop;

public partial class MainWindow
{
    private void ShowTextMovePreview(Session session, Document doc, Layer layer, BitmapSource? underlay = null, bool newlyCreated = false)
    {
        if (session.MaskOnly is not null || session.VectorMaskOnly || session.ChannelView is not (null or "composite")) return;
        try
        {
            ApplyTextMovePreview(session, doc, layer, underlay, newlyCreated);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or OverflowException)
        {
            Say(error.Message);
        }
    }

    private void ApplyTextMovePreview(Session session, Document doc, Layer layer, BitmapSource? underlay, bool newlyCreated)
    {
        if (renderer.TextMoveRaster(doc, layer) is not { } visual) return;
        var world = visual.World;
        var origin = world.MapPoint(visual.Raster.X, visual.Raster.Y);
        var placement = new Matrix(world.ScaleX, world.SkewY, world.SkewX, world.ScaleY, origin.X, origin.Y);
        if (session.View.MovingText is { } current && current.LayerId == layer.Id &&
            current.Placement == placement && current.Delta.LengthSquared == 0)
        {
            if (current.Underlay is null && !current.LoadingUnderlay) PrepareTextUnderlay(session, doc, layer, current);
            return;
        }
        var overlay = new EditorCanvas.TextOverlay(layer.Id, EditorCanvas.Bitmap(visual.Raster.Pixels), placement, layer.Opacity)
        {
            Underlay = underlay ?? (session.View.MovingText is { } existing && existing.LayerId == layer.Id ? existing.Underlay : null),
            ShowAtOrigin = newlyCreated
        };
        session.View.MovingText = overlay;
        session.View.InvalidateVisual();
        if (overlay.Underlay is null && !newlyCreated) PrepareTextUnderlay(session, doc, layer, overlay);
    }

    private async void PrepareTextUnderlay(Session session, Document doc, Layer layer, EditorCanvas.TextOverlay overlay)
    {
        overlay.LoadingUnderlay = true;
        try
        {
            var background = await Task.Run(() => EditorCanvas.Bitmap(renderer.Composite(
                doc.ReplaceLayer(layer.Id, layer with { Visible = false }))));
            if (!ReferenceEquals(session.View.MovingText, overlay)) return;
            overlay.Underlay = background;
            session.View.InvalidateVisual();
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or OverflowException)
        {
            System.Diagnostics.Debug.WriteLine(error.Message);
        }
        finally { overlay.LoadingUnderlay = false; }
    }

    private static void ClearTextMovePreview(Session session)
    {
        session.View.MovingText = null;
        session.View.InvalidateVisual();
    }

    private sealed class MoveBitmapSlot
    {
        public BitmapSource? Bitmap;
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pixels, MoveBitmapSlot> moveBitmaps = new();

    private async Task PrepareLayerGhost(Session session, Document doc, Layer layer)
    {
        if (session.MaskOnly is not null || session.VectorMaskOnly || session.ChannelView is not (null or "composite")) return;
        var original = moveOriginal;
        try
        {
            var result = await Task.Run(() =>
            {
                using var extraction = renderer.Diagnostics?.Measure("Interactive whole-layer ghost preparation");
                if (renderer.MoveGhost(doc, layer) is not { } ghost) return ((BitmapSource?, SKMatrix, SKRect))(null, default, default);
                var slot = moveBitmaps.GetOrCreateValue(ghost.Pixels);
                lock (slot)
                    return (slot.Bitmap ??= EditorCanvas.Bitmap(ghost.Pixels), ghost.World, ghost.Bounds);
            });
            if (result.Item1 is not { } bitmap || !ReferenceEquals(active, session) ||
                !ReferenceEquals(original, moveOriginal) || moveId != layer.Id || gesture != "Move") return;
            var world = result.Item2;
            session.View.MovingText = new EditorCanvas.TextOverlay(layer.Id, bitmap,
                new Matrix(world.ScaleX, world.SkewY, world.SkewX, world.ScaleY, world.TransX, world.TransY),
                layer.Opacity) { Delta = moveVisualDelta };
            var bounds = result.Item3;
            if (!layer.IsLayoutObject) moveBounds = new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            session.View.InvalidateVisual();
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or OverflowException)
        { System.Diagnostics.Debug.WriteLine(error.Message); }
    }

    private void PreviewLayerMove(Document doc, Point end)
    {
        using var timing = renderer.Diagnostics?.Measure("Interactive whole-layer pointer update");
        var motion = end - gestureStart;
        int axis = tool == "Move" ? MoveAxis(motion) : 0;
        var delta = ConstrainMove(SnapLayoutMove(ConstrainMove(motion, axis)), axis);
        if (delta.LengthSquared > 0 && moveBounds is { } bounds)
        {
            var shifted = bounds;
            shifted.Offset(delta);
            var snapped = SnapMarqueeEdges(shifted);
            delta += ConstrainMove(snapped.Location - shifted.Location, axis);
        }

        if (moveContentIds is not null)
        {
            moveVisualDelta = delta;
            if (moveBounds is { } groupOutline)
            {
                groupOutline.Offset(delta);
                canvas.MoveOutline = groupOutline;
            }
            canvas.InvalidateVisual();
            return;
        }

        var mapped = moveParentInverse.MapVector((float)delta.X, (float)delta.Y);
        var original = moveOriginal!;
        var placement = original with { X = original.X + mapped.X, Y = original.Y + mapped.Y };
        if (tool == "Layout" && doc.AllLayers().FirstOrDefault(layer => layer.Id == moveId && layer.IsLayoutObject) is { } item &&
            doc.AllLayers().FirstOrDefault(group => group.IsLayoutGroup && group.Children.Any(child => child.Id == item.Id)) is { } parent)
        {
            placement = LayoutGeometry.FitObject(parent, item, placement).Transform;
            if (moveParentInverse.TryInvert(out var world))
            {
                var actual = world.MapVector((float)(placement.X - original.X), (float)(placement.Y - original.Y));
                delta = new Vector(actual.X, actual.Y);
            }
        }
        if (placement == (movePreview ?? original)) return;
        movePreview = placement;
        moveVisualDelta = delta;
        if (tool == "Layout" && ActiveLayer() is { IsLayoutObject: true, Layout.Shape: LayoutShape.Line } line &&
            LayoutLinePoints(doc, line) is { } endpoints)
            canvas.LayoutLineHandles = endpoints.Select(p => new PointD(p.X + delta.X, p.Y + delta.Y)).ToArray();
        if (canvas.MovingText is { } overlay && overlay.LayerId == moveId) overlay.Delta = delta;
        if (moveBounds is { } outline)
        {
            outline.Offset(delta);
            canvas.MoveOutline = outline;
        }
        canvas.InvalidateVisual();
    }
}
