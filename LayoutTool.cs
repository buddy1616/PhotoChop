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

    private void SyncLayoutTool()
    {
        var priorTool = tool;
        if (ActiveLayer()?.Layout is not null && tool != "Layout")
        {
            previousLayoutTool = tool;
            tool = "Layout";
        }
        else if (ActiveLayer()?.Layout is null && tool == "Layout")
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
        if (!Editable(doc, item.Id)) return false;
        StartLayerMove(doc, item);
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

    private Rect SnapLayoutEdges(Rect rect, Document doc)
    {
        if (tool != "Layout" || SelectedLayoutGroup() is not { } group) return rect;
        var nearby = group.Children.Where(item => item.Id != moveId && item.Visible)
            .Select(item => SkiaRenderer.MoveBounds(doc, item)).OfType<SKRect>().ToArray();
        double radius = SnapRadius / canvas.Zoom;
        double Offset(double a, double b, bool horizontal)
        {
            var candidates = nearby.Where(other => horizontal
                    ? other.Bottom + radius >= rect.Top && other.Top - radius <= rect.Bottom
                    : other.Right + radius >= rect.Left && other.Left - radius <= rect.Right)
                .SelectMany(other => horizontal ? new double[] { other.Left, other.Right } : [other.Top, other.Bottom]);
            return candidates.SelectMany(edge => new[] { edge - a, edge - b })
                .Where(delta => Math.Abs(delta) <= radius).OrderBy(Math.Abs).FirstOrDefault();
        }
        rect.Offset(Offset(rect.Left, rect.Right, true), Offset(rect.Top, rect.Bottom, false));
        return rect;
    }
}
