using System.Windows;
using System.Windows.Input;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;

namespace PhotoChop;

public partial class MainWindow
{
    private string? previousLayoutTool;
    private (string Id, SKMatrix Inverse, PointD[] Points, int Handle)? layoutLineDrag;

    private sealed record LayoutRotationDrag(Layer Item, Layer Group, SKMatrix Parent, SKMatrix Inverse, PointD Center, double StartAngle)
    {
        public Transform? Pending { get; set; }
    }

    private LayoutRotationDrag? layoutRotationDrag;
    private (PointD[] Moving, PointD[][] Obstacles)? layoutSnapGeometry;

    private bool BeginLayoutRotation(Document doc, Point point)
    {
        if (SelectedLayoutGroup() is not { Visible: true, Opacity: > 0 } group ||
            HitLayoutObject(doc, group, point) is not { } item || !Editable(doc, item.Id) ||
            SkiaRenderer.WorldMatrix(doc.Layers, group.Id, SKMatrix.Identity) is not { } parent || !parent.TryInvert(out var inverse))
            return false;
        var center = item.Transform.NativeMatrix().Map(item.Width / 2d, item.Height / 2d);
        var local = inverse.MapPoint((float)point.X, (float)point.Y);
        if (active?.ActiveId != item.Id) SelectLayer(item.Id, updateCanvas: false);
        layoutRotationDrag = new(item, group, parent, inverse, center, Math.Atan2(local.Y - center.Y, local.X - center.X));
        gesture = "Layout rotation";
        canvas.Cursor = ToolCursors.Rotate;
        canvas.CaptureMouse();
        return true;
    }

    private void PreviewLayoutRotation(Point point)
    {
        if (layoutRotationDrag is not { } drag) return;
        var local = drag.Inverse.MapPoint((float)point.X, (float)point.Y);
        double angle = (Math.Atan2(local.Y - drag.Center.Y, local.X - drag.Center.X) - drag.StartAngle) * 180 / Math.PI;
        angle = Math.IEEERemainder(angle, 360);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            angle = Math.Round((drag.Item.Transform.Rotation + angle) / 45, MidpointRounding.AwayFromZero) * 45
                - drag.Item.Transform.Rotation;
        try
        {
            var transformed = LayoutGeometry.FitObject(drag.Group, drag.Item, LayoutGeometry.RotateAroundCenter(drag.Item, angle));
            drag.Pending = transformed.Transform;
            var matrix = transformed.Transform.NativeMatrix();
            canvas.ShapePreview = LayoutGeometry.Outline(drag.Item).Select(p =>
            {
                var local = matrix.Map(p.X, p.Y);
                var world = drag.Parent.MapPoint((float)local.X, (float)local.Y);
                return new PointD(world.X, world.Y);
            }).ToArray();
            canvas.ClosedShapePreview = true;
            canvas.InvalidateVisual();
        }
        catch (System.IO.InvalidDataException) { }
    }

    private void FinishLayoutRotation(Point point)
    {
        PreviewLayoutRotation(point);
        var drag = layoutRotationDrag;
        CancelGesture();
        if (drag?.Pending is { } transform && transform != drag.Item.Transform && active is { } session)
        {
            session.KeepMoveFrame = true;
            if (!Run("layer.transform", transform, drag.Item.Id)) session.KeepMoveFrame = false;
        }
    }

    private void SyncLayoutTool()
    {
        var priorTool = tool;
        bool layoutObject = ActiveLayer()?.IsLayoutObject == true && ActiveRasterMask() is null;
        if (layoutObject && tool != "Layout")
        {
            previousLayoutTool = tool;
            tool = "Layout";
        }
        else if (!layoutObject && tool == "Layout")
        {
            tool = previousLayoutTool ?? "Move";
            previousLayoutTool = null;
        }
        if (active is not null && gesture is null && guideDrag is null && (tool == "Layout" || priorTool != tool))
            canvas.Cursor = tool == "Layout" ? ToolCursors.LayoutOpen : ToolCursor(tool);
        if (gesture is null && layoutLineDrag is null && active is not null &&
            (tool == "Layout" || canvas.LayoutLineHandles is not null))
        {
            var doc = active.Engine.Current;
            canvas.LayoutLineHandles = ActiveLayer() is { IsLayoutObject: true, Layout.Shape: LayoutShape.Line } line && doc is not null
                ? LayoutLinePoints(doc, line) : null;
            canvas.InvalidateVisual();
        }
    }

    private static PointD[]? LayoutLinePoints(Document doc, Layer line)
    {
        if (!line.Visible || line.Opacity == 0 ||
            !doc.AllLayers().Any(layer => layer.IsLayoutGroup && layer.Visible && layer.Opacity > 0 && layer.Children.Any(child => child.Id == line.Id)) ||
            SkiaRenderer.WorldMatrix(doc.Layers, line.Id, SKMatrix.Identity) is not { } matrix) return null;
        var start = matrix.MapPoint(0, line.Height / 2f);
        var end = matrix.MapPoint(line.Width, line.Height / 2f);
        return [new(start.X, start.Y), new(end.X, end.Y)];
    }

    private Layer? HitLayoutObject(Document doc, Layer group, Point point)
    {
        if (!group.Visible || group.Opacity == 0) return null;
        foreach (var item in group.Children.Reverse())
        {
            if (!item.Visible || item.Opacity == 0 ||
                SkiaRenderer.WorldMatrix(doc.Layers, item.Id, SKMatrix.Identity) is not { } world || !world.TryInvert(out var inverse))
                continue;
            var local = inverse.MapPoint((float)point.X, (float)point.Y);
            if (LayoutGeometry.Contains(item, local.X, local.Y, 5 / canvas.Zoom)) return item;
        }
        return null;
    }

    private bool BeginLayoutDrag(Document doc, Point point, MouseButtonEventArgs e)
    {
        if (SelectedLayoutGroup() is not { Visible: true, Opacity: > 0 } group || active is null) return false;
        var item = HitLayoutObject(doc, group, point);
        if (ActiveLayer() is { IsLayoutObject: true, Layout.Shape: LayoutShape.Line } line &&
            LayoutLinePoints(doc, line) is { } points && !line.Locked && !group.Locked &&
            SkiaRenderer.WorldMatrix(doc.Layers, group.Id, SKMatrix.Identity) is { } lineWorld && lineWorld.TryInvert(out var inverse))
        {
            int handle = Array.FindIndex(points, endpoint => (point - new Point(endpoint.X, endpoint.Y)).Length <= 8 / canvas.Zoom);
            if (handle >= 0 && e.ClickCount < 2)
            {
                layoutLineDrag = (line.Id, inverse, points, handle);
                gesture = "Layout endpoint";
                canvas.Cursor = ToolCursors.LayoutGrab;
                return true;
            }
            if (handle >= 0) item = line;
        }
        if (item is null) return false;
        if (item.Id != active.ActiveId) SelectLayer(item.Id, updateCanvas: false);
        if (e.ClickCount >= 2) { EditLayout(item); return false; }
        if (!TryMoveTargets(doc, item, out var targets)) return false;
        StartLayerMove(doc, item, targets);
        canvas.Cursor = ToolCursors.LayoutGrab;
        gesture = "Move";
        return true;
    }

    private LayoutLineArgs? LayoutEndpointAt(Point point)
    {
        if (layoutLineDrag is not { } drag) return null;
        var points = drag.Points.ToArray();
        points[drag.Handle] = new(point.X, point.Y);
        canvas.LayoutLineHandles = points;
        var start = drag.Inverse.MapPoint((float)points[0].X, (float)points[0].Y);
        var end = drag.Inverse.MapPoint((float)points[1].X, (float)points[1].Y);
        canvas.InvalidateVisual();
        return new(new(start.X, start.Y), new(end.X, end.Y));
    }

    private void PrepareLayoutSnapping(Document doc, Layer target)
    {
        layoutSnapGeometry = null;
        if (!target.IsLayoutObject || SelectedLayoutGroup() is not { } group) return;
        var moving = Edges(target);
        var others = group.Children.Where(item => item.Id != target.Id && item.Visible && item.Opacity > 0)
            .Select(Edges).Where(points => points.Length > 1).ToArray();
        layoutSnapGeometry = (moving, others);

        PointD[] Edges(Layer item)
        {
            if (SkiaRenderer.WorldMatrix(doc.Layers, item.Id, SKMatrix.Identity) is not { } matrix) return [];
            return LayoutGeometry.BufferedOutline(item).Select(p =>
            {
                var point = matrix.MapPoint((float)p.X, (float)p.Y);
                return new PointD(point.X, point.Y);
            }).ToArray();
        }
    }

    private Vector SnapLayoutMove(Vector delta)
    {
        if (layoutSnapGeometry is not { } geometry || delta.LengthSquared == 0) return delta;
        var moved = geometry.Moving.Select(p => new PointD(p.X + delta.X, p.Y + delta.Y)).ToArray();
        double radius = SnapRadius / canvas.Zoom;
        var correction = geometry.Obstacles.Select(points => LayoutGeometry.SnapEdges(moved, points, radius))
            .Where(value => value != default).OrderBy(value => value.X * value.X + value.Y * value.Y).FirstOrDefault();
        return delta + new Vector(correction.X, correction.Y);
    }
}
