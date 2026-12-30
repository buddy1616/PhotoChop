using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;

namespace PhotoChop;

public partial class MainWindow
{
    private string? gesture;
    private string? moveId;
    private string[]? moveContentIds;
    private Chop.Core.Transform? moveOriginal;
    private Rect? moveBounds;
    private Vector moveVisualDelta;
    private Chop.Core.Transform? movePreview;
    private Document? preview;
    private Command? paintPreview;
    private object? paintGesture;
    private bool straightPaintStroke;
    private TonalDragPreview? tonalDrag;
    private BrushDragPreview? brushDrag;
    private bool committingPaintStroke;
    private SKMatrix moveParentInverse = SKMatrix.Identity;
    private Point gestureStart;
    private Point panOrigin;
    private enum MarqueeStyle { Normal, FixedRatio, FixedSize }
    private MarqueeStyle marqueeStyle;
    private bool ellipticalMarquee;
    private double marqueeWidth = 1;
    private double marqueeHeight = 1;
    private double fixedWidth = 100;
    private double fixedHeight = 100;
    private Area? selectionOrigin;
    private Chop.Core.SelectionMode selectionMode;
    private PointD? selectionDragDelta;
    private readonly List<PointD> stroke = [];
    private readonly List<PointD> lassoPoints = [];
    private int bucketTolerance;
    private bool polygonalLasso;
    private bool polygonDrawing;
    private int wandTolerance;
    private Chop.Core.SelectionMode ModifierSelectionMode() => Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ?
        Chop.Core.SelectionMode.Subtract : Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ?
        Chop.Core.SelectionMode.Add : Chop.Core.SelectionMode.Replace;

    private void HookCanvas(EditorCanvas view)
    {
        view.MouseWheel += (_, e) =>
        {
            if (gesture is not null || guideDrag is not null) return;
            if (sessions.FirstOrDefault(session => ReferenceEquals(session.View, view)) is { } hovered) Activate(hovered);
            if (active is null) return;
            view.MarkInteractiveInput();
            var modifiers = Keyboard.Modifiers;
            double scroll = e.Delta / 120.0 * 64;
            if (modifiers.HasFlag(ModifierKeys.Control))
            {
                active.Offset += new Vector(scroll, 0);
                UpdateView();
            }
            else if (modifiers.HasFlag(ModifierKeys.Shift))
            {
                active.Offset += new Vector(0, scroll);
                UpdateView();
            }
            else ZoomBy(Math.Pow(1.15, e.Delta / 120.0), e.GetPosition(canvas));
            e.Handled = true;
        };
        view.MouseDown += CanvasDown;
        view.Renderer = renderer;
        view.MouseMove += CanvasMove;
        view.PreviewMouseMove += (_, e) =>
        {
            if (sessions.FirstOrDefault(item => ReferenceEquals(item.View, view)) is not { } session) return;
            if (e.LeftButton == MouseButtonState.Pressed || e.MiddleButton == MouseButtonState.Pressed)
                view.MarkInteractiveInput();
            view.BrushPointer = IsSamplingCanvas(session) || tool is not ("Brush" or "Eraser" or "Masker" or "Burn" or "Dodge") ? null : e.GetPosition(view);
            view.BrushDiameter = brushSize;
            ShowPixelInfo(session, view.FromView(e.GetPosition(view)));
            view.InvalidateVisual();
        };
        view.MouseLeave += (_, _) => { view.BrushPointer = null; view.InvalidateVisual(); };
        view.PreviewMouseMove += (_, _) => RefreshMarqueeCursor();
        view.PreviewKeyDown += (_, _) => RefreshMarqueeCursor();
        view.PreviewKeyUp += (_, _) => RefreshMarqueeCursor();
        view.MouseUp += CanvasUp;
        view.LostMouseCapture += (_, _) =>
        {
            if (interactiveTransform is { } transform) transform.Start = null;
            if (gesture is not null || guideDrag is not null) CancelGesture();
            if (pathDrag is not null)
            {
                pathDrag = null;
                RefreshPathOverlay();
            }
        };
        view.MouseLeave += (_, _) => { if (gesture is null) { lastCursor = null; Say(); } };
    }

    private bool gradientFill;
    private Chop.Core.GradientStop[] fillGradient = DefaultRamp("#FF000000", "#FFFFFFFF");
    private GradientArgs GradientAt(Point end) => new(new(gestureStart.X, gestureStart.Y), new(end.X, end.Y), fillGradient[0].Color, fillGradient[^1].Color, fillGradient);

    private void CanvasDown(object sender, MouseButtonEventArgs e)
    {
        if (active?.Engine.Current is not { } doc || gesture is not null || guideDrag is not null) return;
        if (timelinePlaying is null && e.ChangedButton == MouseButton.Left && !Keyboard.IsKeyDown(Key.Space)) SnapTimelineToKey();
        var view = e.GetPosition(canvas);
        var point = canvas.FromView(view);
        canvas.Focus();
        if (e.ChangedButton == MouseButton.Left && !Keyboard.IsKeyDown(Key.Space) &&
            sampleColorRange?.Invoke(active, point) == true)
        {
            e.Handled = true;
            return;
        }
        if (!Keyboard.IsKeyDown(Key.Space) && BeginLightDrag(doc, point, e.ChangedButton)) { e.Handled = true; return; }
        if (!Keyboard.IsKeyDown(Key.Space) && BeginMeshDrag(doc, point, e.ChangedButton)) { e.Handled = true; return; }
        if (ActiveRasterMask() is null && !Keyboard.IsKeyDown(Key.Space) && BeginPuppetDrag(doc, point, e.ChangedButton))
        {
            e.Handled = true;
            return;
        }
        if (ActiveRasterMask() is null && e.ChangedButton == MouseButton.Right && !Keyboard.IsKeyDown(Key.Space) && BeginLayoutRotation(doc, point))
        {
            e.Handled = true;
            return;
        }
        if (!Keyboard.IsKeyDown(Key.Space) && TransformMouseDown(point, e.ChangedButton))
        {
            e.Handled = true;
            return;
        }
        if (!Keyboard.IsKeyDown(Key.Space) && PathMouseDown(point, e.ChangedButton))
        {
            e.Handled = true;
            return;
        }
        if (e.ChangedButton == MouseButton.Right && doc.Selection is not null &&
            tool is "Selection" or "Lasso" or "Magic Wand")
        {
            ShowPathContext(doc, null);
            e.Handled = true;
            return;
        }
        if (tool == "Move" && e.ChangedButton == MouseButton.Left && !Keyboard.IsKeyDown(Key.Space) && HitGuide(active, view) is { } guide)
        {
            BeginGuide(active, canvas, guide, existing: true);
            TrackGuide(view);
            e.Handled = true;
            return;
        }
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && Keyboard.IsKeyDown(Key.Space)))
        {
            gesture = "Pan";
            gestureStart = view;
            panOrigin = active.Offset;
        }
        else if (e.ChangedButton == MouseButton.Left)
        {
            if (tool is not ("Selection" or "Lasso") &&
                (point.X < 0 || point.Y < 0 || point.X >= doc.Width || point.Y >= doc.Height)) return;
            gestureStart = point;
            switch (tool)
            {
                case "Layout":
                    if (BeginLayoutDrag(doc, point, e)) canvas.CaptureMouse();
                    e.Handled = true;
                    return;
                case "Text":
                    break;
                case "Eyedropper": Sample(point); return;
                case "Transform": BeginTransform(SpatialKind.FreeTransform); return;
                case "Rotate": BeginTransform(SpatialKind.Rotate); return;
                case "Scale": BeginTransform(SpatialKind.Scale); return;
                case "Magic Wand":
                    RunLayer(ActiveRasterMask() is null ? "selection.wand" : "mask.wand", new WandArgs(new PointD(point.X, point.Y), wandTolerance, ModifierSelectionMode()));
                    return;
                case "Lasso" when polygonalLasso:
                    if (e.ClickCount >= 2) { FinishPolygon(); return; }
                    if (!polygonDrawing) { polygonDrawing = true; selectionMode = ModifierSelectionMode(); }
                    if (lassoPoints.Count < 20000) lassoPoints.Add(new PointD(point.X, point.Y));
                    canvas.LassoPath = lassoPoints.ToArray();
                    canvas.InvalidateVisual();
                    e.Handled = true;
                    return;
                case "Bucket" when gradientFill:
                    if (ActiveLayer() is not { } gradientLayer || !Editable(doc, gradientLayer.Id) ||
                        (gradientLayer.Kind != LayerKind.Raster && ActiveRasterMask() is null))
                    { Say("Select an unlocked raster layer or raster mask to apply a gradient."); return; }
                    canvas.GradientGuide = GradientAt(point);
                    break;
                case "Bucket":
                    RunLayer(ActiveRasterMask() is null ? "layer.bucket" : "mask.bucket", new BucketArgs(new PointD(point.X, point.Y), foreground, bucketTolerance));
                    return;
                case "Lasso":
                    selectionMode = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ? Chop.Core.SelectionMode.Subtract :
                        Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? Chop.Core.SelectionMode.Add : Chop.Core.SelectionMode.Replace;
                    lassoPoints.Add(new PointD(point.X, point.Y));
                    canvas.LassoPath = lassoPoints;
                    break;
                case "Selection":
                    selectionMode = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ? Chop.Core.SelectionMode.Subtract
                        : Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? Chop.Core.SelectionMode.Add : Chop.Core.SelectionMode.Replace;
                    if (marqueeStyle != MarqueeStyle.FixedSize && selectionMode == Chop.Core.SelectionMode.Replace &&
                        doc.Selected((int)Math.Floor(point.X), (int)Math.Floor(point.Y)) && doc.Selection is { } selection &&
                        point.X >= selection.X && point.X < selection.X + selection.Width &&
                        point.Y >= selection.Y && point.Y < selection.Y + selection.Height)
                        selectionOrigin = selection;
                    else if (marqueeStyle != MarqueeStyle.FixedSize) gestureStart = SnapMarqueePoint(point);
                    break;
                case "Move":
                    if (ActiveRasterMask() is { } movingMask)
                    {
                        if (!Editable(doc, movingMask.Id) ||
                            doc.Selection is not null && !doc.Selected((int)Math.Floor(point.X), (int)Math.Floor(point.Y))) return;
                        moveId = movingMask.Id;
                        gesture = "Move mask";
                        canvas.CaptureMouse();
                        e.Handled = true;
                        return;
                    }
                    if (ActiveLayer() is not { } target || !TryMoveTargets(doc, target, out var targets)) return;
                    if (targets.Length == 1 && UsesSelectionMove(doc, targets[0]) && doc.Selection is { } selected)
                    {
                        if (!doc.Selected((int)Math.Floor(point.X), (int)Math.Floor(point.Y))) return;
                        StopTimeline();
                        SnapTimelineToKey();
                        selectionOrigin = selected;
                        moveId = targets[0].Id;
                        gesture = "Move selection";
                        BeginFloatingGesture(active, doc, targets[0].Id);
                        canvas.CaptureMouse();
                        e.Handled = true;
                        return;
                    }
                    StartLayerMove(doc, target, targets);
                    break;
                case "Burn":
                case "Dodge":
                case "Brush":
                case "Masker":
                case "Eraser":
                    if (ActiveLayer() is not { Locked: false } raster || !Editable(doc, raster.Id) ||
                        (tool != "Masker" && raster.Kind != LayerKind.Raster && ActiveRasterMask() is null))
                    { Say("Select an unlocked raster layer to paint."); return; }
                    var hit = new PointD(point.X, point.Y);
                    bool paintsMask = tool == "Masker" || ActiveRasterMask() is not null;
                    straightPaintStroke = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) &&
                        active.LastPaintStroke is { } anchor && anchor.LayerId == raster.Id && anchor.Mask == paintsMask;
                    if (straightPaintStroke && active.LastPaintStroke is { } previous && previous.End != hit)
                        stroke.Add(previous.End);
                    stroke.Add(hit);
                    if (tool is "Brush" or "Burn" or "Dodge" || tool == "Eraser" && paintsMask)
                    {
                        paintGesture = new object();
                        if (tool == "Brush" && !paintsMask)
                        {
                            brushDrag = new(canvas, doc, new StrokeArgs([], brushSize, hardness, brushOpacity, foreground, false, Pencil: pencilMode));
                            canvas.ActiveBrush = brushDrag;
                            foreach (var sample in stroke) brushDrag.Add(sample);
                        }
                        else PreviewStroke(raster.Id);
                    }
                    else canvas.Stroke = stroke;
                    canvas.StrokeColor = foreground;
                    canvas.StrokeSize = brushSize;
                    canvas.StrokeOpacity = brushOpacity;
                    canvas.Erasing = tool == "Eraser";
                    break;
            }
            gesture = tool == "Bucket" && gradientFill ? "Gradient" : tool;
        }
        else return;
        canvas.CaptureMouse();
        canvas.InvalidateVisual();
        e.Handled = true;
    }

    private static int MoveAxis(Vector delta) => !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 0
        : Math.Abs(delta.X) >= Math.Abs(delta.Y) ? 1 : 2;

    private static Vector ConstrainMove(Vector delta, int axis) => axis switch
    {
        1 => new(delta.X, 0),
        2 => new(0, delta.Y),
        _ => delta
    };

    private bool TryMoveTargets(Document doc, Layer activeLayer, out Layer[] targets)
    {
        var selected = SelectedLayers();
        var ids = selected.Contains(activeLayer.Id) ? selected : [activeLayer.Id];
        targets = LayerContentMove.Roots(doc, ids);
        if (targets.All(layer => LayerContentMove.Supports(layer) && Editable(doc, layer.Id))) return true;
        Say("Select unlocked layers with movable content.");
        return false;
    }

    private static bool UsesSelectionMove(Document doc, Layer layer) =>
        doc.Selection is not null && layer.Kind == LayerKind.Raster;

    private bool NudgeMove(Key key, ModifierKeys modifiers)
    {
        if (Keyboard.FocusedElement is ComboBox or Slider || modifiers is not (ModifierKeys.None or ModifierKeys.Shift))
            return false;
        double step = modifiers == ModifierKeys.Shift ? 10 : 1;
        var delta = key switch
        {
            Key.Left => new PointD(-step, 0),
            Key.Right => new PointD(step, 0),
            Key.Up => new PointD(0, -step),
            Key.Down => new PointD(0, step),
            _ => default
        };
        if (delta == default) return false;
        if (NudgeFreeTransform(delta)) return true;
        if (tool is not ("Move" or "Layout") || active?.Engine.Current is not { } doc ||
            ActiveLayer() is not { } layer || interactiveTransform is not null || gesture is not null ||
            guideDrag is not null || editingText is not null) return false;
        if (ActiveRasterMask() is { } mask) { Run("mask.move", delta, mask.Id); return true; }
        if (!TryMoveTargets(doc, layer, out var targets) || active is not { } session) return true;
        session.KeepMoveFrame = true;
        bool moved = targets.Length == 1
            ? Run(UsesSelectionMove(doc, targets[0]) ? "layer.moveSelection" : "layer.moveContent", delta, targets[0].Id)
            : Run("layers.moveContent", new ContentMove(targets.Select(item => item.Id).ToArray(), delta));
        if (!moved) session.KeepMoveFrame = false;
        return true;
    }

    private void StartLayerMove(Document doc, Layer target, Layer[]? targets = null)
    {
        using var timing = renderer.Diagnostics?.Measure("Interactive whole-layer pointer down");
        if (targets is { Length: 1 }) target = targets[0];
        moveId = target.Id;
        moveOriginal = target.Transform;
        if (targets is { Length: > 1 })
        {
            moveContentIds = targets.Select(item => item.Id).ToArray();
            moveBounds = null;
            foreach (var item in targets)
            {
                if (SkiaRenderer.MoveBounds(doc, item) is not { } itemBounds) continue;
                var rect = new Rect(itemBounds.Left, itemBounds.Top, Math.Max(0, itemBounds.Width), Math.Max(0, itemBounds.Height));
                moveBounds = moveBounds is { } prior ? Rect.Union(prior, rect) : rect;
            }
            moveVisualDelta = default;
            return;
        }
        moveParentInverse = SKMatrix.Identity;
        var parent = doc.AllLayers().FirstOrDefault(layer => layer.Children.Any(child => child.Id == target.Id));
        var parentWorld = parent is null ? SKMatrix.Identity :
            SkiaRenderer.WorldMatrix(doc.Layers, parent.Id, SKMatrix.Identity) ?? SKMatrix.Identity;
        var moveSpace = SKMatrix.Concat(parentWorld,
            SKMatrix.CreateScale((float)target.Placement.ScaleX, (float)target.Placement.ScaleY));
        if (moveSpace.TryInvert(out var inverted)) moveParentInverse = inverted;
        moveBounds = SkiaRenderer.MoveBounds(doc, target) is { } bounds
            ? new Rect(bounds.Left, bounds.Top, Math.Max(0, bounds.Width), Math.Max(0, bounds.Height)) : null;
        moveVisualDelta = default;
        PrepareLayoutSnapping(doc, target);
        _ = PrepareLayerGhost(active!, doc, target);
    }

    private void CanvasMove(object sender, MouseEventArgs e)
    {
        if (active?.Engine.Current is not { } doc) return;
        var view = e.GetPosition(canvas);
        if (guideDrag?.Source == canvas)
        {
            TrackGuide(view);
            e.Handled = true;
            return;
        }
        if (tool == "Move" && gesture is null && sender is EditorCanvas hoveredView &&
            sessions.FirstOrDefault(session => ReferenceEquals(session.View, hoveredView)) is { } hoveredSession &&
            !IsSamplingCanvas(hoveredSession))
            hoveredView.Cursor = HitGuide(hoveredSession, e.GetPosition(hoveredView)) is { } hovered ? GuideCursor(hovered.Axis) : ToolCursor(tool);
        var point = canvas.FromView(view);
        if (lightDrag is not null) { DragLight(doc, point); e.Handled = true; return; }
        if (PreviewMesh(point)) { e.Handled = true; return; }
        if (PreviewPuppetDrag(point)) { e.Handled = true; return; }
        if (gesture == "Layout rotation")
        {
            PreviewLayoutRotation(point);
            e.Handled = true;
            return;
        }
        if (sender == canvas && UpdatePathDrag(point)) { e.Handled = true; return; }
        if (polygonDrawing && gesture is null)
        {
            canvas.LassoPath = lassoPoints.Append(new PointD(point.X, point.Y)).ToArray();
            canvas.InvalidateVisual();
        }
        if (gesture != "Pan" && TransformMouseMove(point)) { e.Handled = true; return; }
        lastCursor = point;
        switch (gesture)
        {
            case "Gradient":
                canvas.GradientGuide = GradientAt(point);
                canvas.InvalidateVisual();
                break;
            case "Pan":
                active.Offset = panOrigin + (view - gestureStart);
                UpdateView();
                break;
            case "Lasso":
                if (lassoPoints.Count < 19999 && (point - new Point(lassoPoints[^1].X, lassoPoints[^1].Y)).Length * canvas.Zoom >= 2)
                    lassoPoints.Add(new PointD(point.X, point.Y));
                canvas.InvalidateVisual();
                break;
            case "Burn":
            case "Dodge":
            case "Masker":
            case "Brush":
            case "Eraser":
                if (!straightPaintStroke && stroke.Count < 99999 && (point - new Point(stroke[^1].X, stroke[^1].Y)).Length >= .25)
                {
                    stroke.Add(new(point.X, point.Y));
                    if (brushDrag is { } brush) brush.Add(stroke[^1]);
                    else if (paintGesture is not null && active.ActiveId is { } paintId) PreviewStroke(paintId);
                }
                canvas.InvalidateVisual();
                break;
            case "Selection" when selectionOrigin is not null:
                var outline = GestureBounds(point);
                canvas.Selection = new Area((int)outline.X, (int)outline.Y, (int)outline.Width, (int)outline.Height);
                canvas.InvalidateVisual();
                break;
            case "Selection":
            case "Chop":
            case "Shape":
            case "Text":
                canvas.Marquee = GestureBounds(point);
                canvas.EllipticalMarquee = gesture == "Selection" && ellipticalMarquee || gesture == "Shape" && shapeKind == ShapeToolKind.Ellipse;
                canvas.ShapePreview = gesture == "Shape" && shapeKind is not (ShapeToolKind.Rectangle or ShapeToolKind.RoundedRectangle or ShapeToolKind.Ellipse)
                    ? ShapePoints(canvas.Marquee.Value, point) : null;
                canvas.ShapeCornerRadius = gesture == "Shape" && shapeKind == ShapeToolKind.RoundedRectangle ? shapeCornerRadius : 0;
                canvas.ClosedShapePreview = shapeKind != ShapeToolKind.Line;
                canvas.InvalidateVisual();
                break;
            case "Move mask":
                var maskMotion = point - gestureStart;
                maskMotion = ConstrainMove(maskMotion, MoveAxis(maskMotion));
                selectionDragDelta = new(Math.Round(maskMotion.X), Math.Round(maskMotion.Y));
                UpdateCanvas();
                break;
            case "Move selection":
                var selectionDelta = point - gestureStart;
                selectionDelta = ConstrainMove(selectionDelta, MoveAxis(selectionDelta));
                selectionDragDelta = new(Math.Round(selectionDelta.X), Math.Round(selectionDelta.Y));
                if (!PositionFloatingGesture(active, doc, selectionDragDelta.Value)) UpdateCanvas();
                break;
            case "Layout endpoint":
                LayoutEndpointAt(point);
                break;
            case "Move":
                PreviewLayerMove(doc, point);
                break;
        }
        Say();
    }



    private async void CanvasUp(object sender, MouseButtonEventArgs e)
    {
        if (lightDrag is not null && e.ChangedButton == MouseButton.Left && active?.Engine.Current is { } lightingDocument)
        {
            DragLight(lightingDocument, canvas.FromView(e.GetPosition(canvas)));
            var light = lightDrag;
            CancelGesture();
            if (light is not null) Run("document.lighting", light);
            e.Handled = true;
            return;
        }
        if (EndMeshDrag(canvas.FromView(e.GetPosition(canvas)), e.ChangedButton)) { e.Handled = true; return; }
        if (EndPuppetDrag(canvas.FromView(e.GetPosition(canvas)), e.ChangedButton)) { e.Handled = true; return; }
        if (e.ChangedButton == MouseButton.Right && gesture == "Layout rotation")
        {
            FinishLayoutRotation(canvas.FromView(e.GetPosition(canvas)));
            e.Handled = true;
            return;
        }
        if (e.ChangedButton == MouseButton.Left && FinishPathDrag(canvas.FromView(e.GetPosition(canvas))))
        {
            e.Handled = true;
            return;
        }
        if (TransformMouseUp(canvas.FromView(e.GetPosition(canvas)), e.ChangedButton))
        {
            e.Handled = true;
            return;
        }
        if (guideDrag?.Source == canvas && e.ChangedButton == MouseButton.Left)
        {
            FinishGuide(e.GetPosition(canvas));
            e.Handled = true;
            return;
        }
        if (gesture is null || active is null ||
            (gesture == "Pan" ? e.ChangedButton is not (MouseButton.Left or MouseButton.Middle) : e.ChangedButton != MouseButton.Left)) return;
        string completed = gesture;
        var end = canvas.FromView(e.GetPosition(canvas));
        var bounds = GestureBounds(end);
        int x = (int)Math.Floor(bounds.X), y = (int)Math.Floor(bounds.Y);
        var area = new Area(x, y, (int)Math.Ceiling(bounds.Right) - x, (int)Math.Ceiling(bounds.Bottom) - y);
        bool renderedStroke = paintGesture is not null;
        if (!straightPaintStroke && stroke.Count is > 0 and < 100000 && stroke[^1] != new PointD(end.X, end.Y))
            stroke.Add(new(end.X, end.Y));
        var brushPreview = brushDrag;
        if (brushPreview is not null)
        {
            brushPreview.Add(stroke[^1]);
            brushPreview.Flush(finish: true);
        }
        var tonal = tonalDrag;
        if (tonal is not null) tonal.Add(stroke[^1], finish: true);
        var points = stroke.ToArray();
        var lasso = completed == "Lasso" ? lassoPoints.Append(new PointD(end.X, end.Y)).ToArray() : [];
        if (completed == "Move" && active.Engine.Current is { } movingDoc)
            PreviewLayerMove(movingDoc, end);
        var lineDrag = layoutLineDrag;
        var lineArgs = completed == "Layout endpoint" ? LayoutEndpointAt(end) : null;
        var contentDelta = new PointD(moveVisualDelta.X, moveVisualDelta.Y);
        var contentIds = moveContentIds;
        bool layoutMove = tool == "Layout";
        var moved = movePreview;
        var original = moveOriginal;
        string? id = moveId;
        var motion = end - gestureStart;
        var gradient = completed == "Gradient" ? GradientAt(end) : null;
        var originalSelection = selectionOrigin;
        var mode = selectionMode;
        var movedPixels = completed is "Move mask" or "Move selection" ? ConstrainMove(motion, MoveAxis(motion)) : motion;
        var moveSelection = new PointD(Math.Round(movedPixels.X), Math.Round(movedPixels.Y));
        bool mask = ActiveRasterMask() is not null;
        bool textMoved = completed == "Move" && canvas.MovingText is not null && moved != original && moved is not null;
        if (completed == "Move selection" && moveSelection != default && active.Engine.Current is { } floatDoc &&
            PositionFloatingGesture(active, floatDoc, moveSelection))
            selectionDragDelta = null;
        CancelGesture(keepPaintFrame: renderedStroke, keepTextPreview: textMoved);
        switch (completed)
        {
            case "Layout endpoint":
                if (lineDrag is { } changedLine && lineArgs is not null && (end - gestureStart).LengthSquared > 0)
                    Run("layout.line", lineArgs, changedLine.Id);
                RefreshTools();
                break;
            case "Text":
                FinishTextEdit();
                if (active.Engine.Current is { } textDoc)
                {
                    if (Math.Abs(motion.X * canvas.Zoom) >= 3 && Math.Abs(motion.Y * canvas.Zoom) >= 3)
                    {
                        var left = Math.Clamp(area.X, 0, textDoc.Width - 1);
                        var top = Math.Clamp(area.Y, 0, textDoc.Height - 1);
                        var right = Math.Clamp(area.X + area.Width, left + 1, textDoc.Width);
                        var bottom = Math.Clamp(area.Y + area.Height, top + 1, textDoc.Height);
                        CreateBoundedText(new Area(left, top, right - left, bottom - top));
                    }
                    else EditTextAt(textDoc, new PointD(end.X, end.Y));
                }
                break;
            case "Gradient":
                if (gradient is not null && motion.LengthSquared > .01) RunLayer(mask ? "mask.gradient" : "layer.gradient", gradient);
                break;
            case "Lasso":
                if (lasso.Length >= 3) Run("selection.lasso", new LassoArgs(lasso, mode));
                break;
            case "Burn":
            case "Dodge":
            case "Masker":
            case "Brush":
            case "Eraser":
                if (points.Length > 0 && active.ActiveId is { } paintTarget)
                {
                    var paint = new StrokeArgs(points, brushSize, hardness, StrokeOpacity(completed), foreground, completed == "Eraser", Pencil: completed == "Brush" && pencilMode, Tone: StrokeTone(completed));
                    if (renderedStroke)
                    {
                        e.Handled = true;
                        await CommitPaintStroke(active, paintTarget, paint, mask, brushPreview);
                        return;
                    }
                    var paintSession = active;
                    var view = canvas;
                    var overlay = new EditorCanvas.PaintOverlay(paint, active.Engine.Current?.Selection);
                    view.PendingPaint.Add(overlay);
                    view.InvalidateVisual();
                    if (!Run(completed == "Masker" ? "mask.maskerStroke" : mask ? "mask.paintStroke" : "layer.paintStroke", paint, paintTarget))
                    {
                        view.PendingPaint.Remove(overlay);
                        view.InvalidateVisual();
                    }
                    else paintSession.LastPaintStroke = (paintTarget, mask || completed == "Masker", points[^1]);
                }
                break;
            case "Move mask":
                if (moveSelection != default) Run("mask.move", moveSelection, id);
                break;
            case "Move selection":
                using (renderer.Diagnostics?.Measure("Interactive move pointer up and command"))
                if (moveSelection != default) Run("layer.moveSelection", moveSelection, id);
                break;
            case "Move":
                using (renderer.Diagnostics?.Measure("Interactive whole-layer pointer up and command"))
                {
                    if (contentIds is not null && contentDelta != default && active is { } batchSession)
                    {
                        batchSession.KeepMoveFrame = true;
                        if (!Run("layers.moveContent", new ContentMove(contentIds, contentDelta))) batchSession.KeepMoveFrame = false;
                    }
                    else if (moved is not null && original is not null && moved != original)
                    {
                        var moveSession = active;
                        if (moveSession is not null) moveSession.KeepMoveFrame = true;
                        var delta = layoutMove ? new PointD(moved.X - original.X, moved.Y - original.Y) : contentDelta;
                        if (!Run(layoutMove ? "layer.move" : "layer.moveContent", delta, id) && moveSession is not null)
                        {
                            moveSession.KeepMoveFrame = false;
                            ClearTextMovePreview(moveSession);
                        }
                    }
                }
                break;
            case "Selection":
                if (originalSelection is { } previous)
                    Run("selection.translate", new PointD(area.X - previous.X, area.Y - previous.Y));
                else if (bounds.Width >= 1 && bounds.Height >= 1)
                    Run("selection.rectangle", new RectangleSelection(area, mode, ellipticalMarquee));
                else if (mode == Chop.Core.SelectionMode.Replace) Run<Area?>("document.selection", null);
                break;
            case "Chop":
                if (bounds.Width >= 1 && bounds.Height >= 1) { Run("document.chop", area); Fit(); }
                break;
            case "Shape":
                if (shapeKind == ShapeToolKind.Line ? (end - gestureStart).Length >= 1 : bounds.Width >= 1 && bounds.Height >= 1)
                {
                    if (mask)
                    {
                        var kind = shapeKind switch
                        {
                            ShapeToolKind.Ellipse => RasterMaskShape.Ellipse,
                            ShapeToolKind.Line => RasterMaskShape.Line,
                            ShapeToolKind.Triangle or ShapeToolKind.Polygon => RasterMaskShape.Polygon,
                            _ => RasterMaskShape.Rectangle
                        };
                        var shapePoints = kind is RasterMaskShape.Line or RasterMaskShape.Polygon ? ShapePoints(bounds, end) : null;
                        RunLayer("mask.shape", new MaskShapeArgs(kind, area, foreground,
                            shapeKind == ShapeToolKind.RoundedRectangle ? shapeCornerRadius : 0, shapePoints));
                    }
                    else if (shapeKind is ShapeToolKind.Rectangle or ShapeToolKind.RoundedRectangle or ShapeToolKind.Ellipse)
                        CreateLayer(shapeKind == ShapeToolKind.Ellipse ? LayerKind.Ellipse : LayerKind.Rectangle,
                            new(x, y), area.Width, area.Height,
                            cornerRadius: shapeKind == ShapeToolKind.RoundedRectangle ? shapeCornerRadius : 0);
                    else
                    {
                        string shapeId = Format.Id();
                        var position = NewLayerPosition();
                        if (position.Parent is { } parent) active.Collapsed.Remove(parent);
                        Run("layer.createShape", new VectorShapeArgs(shapeId, shapeKind.ToString(), ShapePoints(bounds, end),
                            foreground, shapeKind != ShapeToolKind.Line, position.Parent, position.Before), selectId: shapeId);
                    }
                }
                break;
        }
        e.Handled = true;
    }

    private PointD[] ShapePoints(Rect bounds, Point end)
    {
        if (shapeKind == ShapeToolKind.Line)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                var delta = end - gestureStart;
                double step = Math.PI / 4;
                double angle = Math.Round(Math.Atan2(delta.Y, delta.X) / step) * step;
                end = gestureStart + new Vector(Math.Cos(angle), Math.Sin(angle)) * delta.Length;
            }
            return [new(gestureStart.X, gestureStart.Y), new(end.X, end.Y)];
        }
        int sides = shapeKind == ShapeToolKind.Triangle ? 3 : polygonSides;
        if (sides == 3) return [new(bounds.X + bounds.Width / 2, bounds.Y), new(bounds.Right, bounds.Bottom), new(bounds.Left, bounds.Bottom)];
        return Enumerable.Range(0, sides).Select(i =>
        {
            double angle = -Math.PI / 2 + i * 2 * Math.PI / sides;
            return new PointD(bounds.X + bounds.Width / 2 * (1 + Math.Cos(angle)),
                bounds.Y + bounds.Height / 2 * (1 + Math.Sin(angle)));
        }).ToArray();
    }

    private Rect GestureBounds(Point current)
    {
        if (selectionOrigin is not { } selection || active?.Engine.Current is not { } doc)
        {
            if (gesture != "Selection") return new Rect(gestureStart, current);
            if (marqueeStyle == MarqueeStyle.FixedSize)
                return SnapMarqueeEdges(new Rect(Math.Floor(current.X - fixedWidth / 2), Math.Floor(current.Y - fixedHeight / 2), fixedWidth, fixedHeight));
            if (marqueeStyle == MarqueeStyle.FixedRatio)
            {
                var motion = current - gestureStart;
                var direction = new Vector(motion.X < 0 ? -1 : 1, motion.Y < 0 ? -1 : 1);
                double limit = 32768 / Math.Max(marqueeWidth, marqueeHeight);
                double scale = Math.Min(Math.Max(Math.Abs(motion.X) / marqueeWidth, Math.Abs(motion.Y) / marqueeHeight), limit);
                scale = Math.Min(SnapRatioScale(gestureStart, direction, marqueeWidth, marqueeHeight, scale), limit);
                var end = gestureStart + new Vector(direction.X * marqueeWidth * scale, direction.Y * marqueeHeight * scale);
                return new Rect(gestureStart, end);
            }
            return new Rect(gestureStart, SnapMarqueePoint(current));
        }
        var delta = current - gestureStart;
        int x = (int)Math.Clamp(Math.Round(selection.X + delta.X), 0, doc.Width - selection.Width);
        int y = (int)Math.Clamp(Math.Round(selection.Y + delta.Y), 0, doc.Height - selection.Height);
        var snapped = SnapMarqueeEdges(new Rect(x, y, selection.Width, selection.Height));
        return new Rect(Math.Clamp(snapped.X, 0, doc.Width - selection.Width),
            Math.Clamp(snapped.Y, 0, doc.Height - selection.Height), selection.Width, selection.Height);
    }

    private static bool Editable(Document document, string id)
    {
        var all = document.AllLayers().ToArray();
        for (string? target = id; target is not null;)
        {
            if (all.FirstOrDefault(layer => layer.Id == target) is not { Locked: false }) return false;
            target = all.FirstOrDefault(layer => layer.Children.Any(child => child.Id == target))?.Id;
        }
        return true;
    }

    private double burnExposure = .35, dodgeExposure = .35;

    private double StrokeOpacity(string name) => name switch
    {
        "Burn" => burnExposure,
        "Dodge" => dodgeExposure,
        _ => brushOpacity
    };

    private static TonalStroke StrokeTone(string tool) => tool switch
    {
        "Burn" => TonalStroke.Burn,
        "Dodge" => TonalStroke.Dodge,
        _ => TonalStroke.None
    };

    private async Task CommitPaintStroke(Session session, string target, StrokeArgs paint, bool mask, BrushDragPreview? brush)
    {
        session.KeepPaintFrame = true;
        if (brush is not null) session.View.PendingBrush.Add(brush);
        else session.CommittedTonalFrame = session.View.TonalFrame;
        committingPaintStroke = true;
        bool committed = false;
        try
        {
            await session.Engine.ExecutePaintStrokeAsync(Command.Of(mask ? "mask.paintStroke" : "layer.paintStroke", paint, target));
            session.LastPaintStroke = (target, mask, paint.Points[^1]);
            if (brush is null) session.TonalDocument = session.Engine.Current;
            committed = true;
        }
        catch (Exception error)
        {
            session.KeepPaintFrame = false;
            if (brush is not null) session.View.PendingBrush.Remove(brush);
            else session.View.TonalFrame = session.CommittedTonalFrame = null;
            Guard(() => throw error);
        }
        finally
        {
            committingPaintStroke = false;
            Refresh(updateCanvas: !committed || brush is null && session.CommittedTonalFrame is null);
        }

        if (!committed || brush is null && session.CommittedTonalFrame is null) return;
        var snapshot = session.Engine.Current;
        await Task.Delay(150);
        // The next stroke or document activation schedules its own exact render.
        if (ReferenceEquals(active, session) && ReferenceEquals(snapshot, session.Engine.Current) &&
            !committingPaintStroke && paintGesture is null)
            UpdateCanvas();
    }

    private void PreviewStroke(string id)
    {
        if (tonalDrag is { } inProgress)
        {
            inProgress.Add(stroke[^1]);
            canvas.InvalidateVisual();
            return;
        }

        var tone = StrokeTone(tool);
        if (tone != TonalStroke.None && ActiveRasterMask() is null && active is { ChannelView: null or "composite", MaskOnly: null, VectorMaskOnly: false } session &&
            session.Engine.Current is { } document &&
            (session.CommittedTonalFrame ?? (session.Rendered is { } rendered && SkiaRenderer.SameComposite(document, rendered)
                ? session.Frame : null)) is { } frame &&
            ActiveLayer() is { } layer && renderer.ResolveRaster(layer) is { } raster &&
            SkiaRenderer.WorldMatrix(document.Layers, id, SKMatrix.Identity) is { } world && world.TryInvert(out var inverse))
        {
            var settings = new StrokeArgs([], brushSize, hardness, StrokeOpacity(tool), foreground, false, Tone: tone);
            tonalDrag = new TonalDragPreview(document, frame, layer, raster, inverse, settings);
            session.View.TonalFrame = tonalDrag.Bitmap;
            foreach (var sample in stroke) tonalDrag.Add(sample);
            session.View.InvalidateVisual();
            return;
        }
        paintPreview = Command.Of(ActiveRasterMask()?.Id == id ? "mask.paintStroke" : "layer.paintStroke",
            new StrokeArgs(stroke.ToArray(), brushSize, hardness, StrokeOpacity(tool), foreground, Erase: tool == "Eraser", Pencil: tool == "Brush" && pencilMode, Tone: StrokeTone(tool)), id);
        UpdateCanvas();
    }

    private void CancelGesture(bool keepPaintFrame = false, bool keepTextPreview = false)
    {
        bool wasPainting = paintGesture is not null;
        paintGesture = null;
        straightPaintStroke = false;
        paintPreview = null;
        tonalDrag = null;
        brushDrag?.Stop();
        brushDrag = null;
        canvas.ActiveBrush = null;
        if (!keepPaintFrame) canvas.TonalFrame = active?.CommittedTonalFrame;
        if (wasPainting && !keepPaintFrame) UpdateCanvas();
        canvas.GradientGuide = null;
        if (guideDrag is not null) CancelGuide();
        if (gesture == "Move" && !keepTextPreview && active is { } moveSession) ClearTextMovePreview(moveSession);
        gesture = null;
        if (selectionOrigin is not null && active?.Engine.Current is { } document)
        {
            canvas.Selection = document.Selection;
            canvas.SelectionMask = document.SelectionMask;
        }
        selectionOrigin = null;
        moveId = null;
        moveContentIds = null;
        layoutLineDrag = null;
        layoutRotationDrag = null;
        puppetDrag = null;
        meshDrag = null;
        lightDrag = null;
        layoutSnapGeometry = null;
        if (tool == "Layout") canvas.Cursor = ToolCursors.LayoutOpen;
        moveOriginal = null;
        moveBounds = null;
        moveVisualDelta = default;
        canvas.MoveOutline = null;
        movePreview = null;
        if (preview is not null || selectionDragDelta is not null)
        {
            preview = null;
            selectionDragDelta = null;
            UpdateCanvas();
        }
        stroke.Clear();
        polygonDrawing = false;
        lassoPoints.Clear();
        canvas.LassoPath = null;
        canvas.Stroke = null;
        canvas.Marquee = null;
        canvas.ShapePreview = null;
        canvas.ShapeCornerRadius = 0;
        if (canvas.IsMouseCaptured) canvas.ReleaseMouseCapture();
        if (tool == "Layout") SyncLayoutTool();
        canvas.InvalidateVisual();
    }

    private void Sample(Point point)
    {
        if (active is not { } session || session.Engine.Current is not { } doc || session.Rendered != doc) return;
        int x = (int)Math.Floor(point.X), y = (int)Math.Floor(point.Y);
        if (x < 0 || x >= doc.Width || y < 0 || y >= doc.Height) return;
        if (ActiveRasterMask() is { } mask)
        {
            byte gray = renderer.SampleMask(doc, mask, x, y);
            foreground = $"#FF{gray:X2}{gray:X2}{gray:X2}";
            RefreshTools();
            return;
        }
        var sampled = session.SharedFrameDocument is { } shared ? gpu?.ReadViewportPixel(shared, session.GpuResources, x, y) : null;
        var bytes = (sampled ?? session.Composite ?? renderer.Composite(doc)).Rgba;
        int i = sampled is null ? (y * doc.Width + x) * 4 : 0;
        foreground = $"#{bytes[i + 3]:X2}{bytes[i]:X2}{bytes[i + 1]:X2}{bytes[i + 2]:X2}";
        RefreshTools();
    }

    private void ZoomBy(double factor, Point? anchor = null)
    {
        if (active is null) return;
        var pivot = anchor ?? new Point(canvas.ActualWidth / 2, canvas.ActualHeight / 2);
        var pixel = canvas.FromView(pivot);
        active.Zoom = Math.Clamp(active.Zoom * factor, .01, 64);
        active.Offset = new(pivot.X - pixel.X * active.Zoom, pivot.Y - pixel.Y * active.Zoom);
        UpdateView();
    }

    private void Fit()
    {
        if (active?.Engine.Current is not { } doc || canvas.ActualWidth < 1 || canvas.ActualHeight < 1) return;
        active.NeedsFit = false;
        active.Zoom = Math.Clamp(Math.Min((canvas.ActualWidth - 36) / doc.Width, (canvas.ActualHeight - 36) / doc.Height), .01, 64);
        Center(doc);
    }

    private void ActualPixels()
    {
        if (active?.Engine.Current is not { } doc) return;
        active.Zoom = 1 / VisualTreeHelper.GetDpi(canvas).DpiScaleX;
        Center(doc);
    }

    private void Center(Document doc)
    {
        active!.Offset = new((canvas.ActualWidth - doc.Width * active.Zoom) / 2, (canvas.ActualHeight - doc.Height * active.Zoom) / 2);
        UpdateView();
    }

    private void UpdateView()
    {
        if (active is null) return;
        canvas.Zoom = active.Zoom;
        canvas.Offset = active.Offset;
        UpdateScrollBars(active);
        canvas.InvalidateVisual();
        RefreshNavigation();
        Say();
    }

    private void UpdateScrollBars(Session session)
    {
        if (session.Engine.Current is { } doc)
        {
            session.Viewport.UpdateBars(session.Offset, session.Zoom, doc.Width, doc.Height);
            UpdateRulers(session);
        }
    }

    private void FinishPolygon()
    {
        var points = lassoPoints.ToArray();
        var mode = selectionMode;
        CancelGesture();
        if (points.Length >= 3) Run("selection.lasso", new LassoArgs(points, mode));
    }

    private void SetTool(string name)
    {
        if (ActiveRasterMask() is null && ActiveLayer()?.IsLayoutObject == true && name != "Layout") return;
        if (name != "Text") FinishTextEdit();
        CancelTransform();
        CancelPathEditing();
        CancelGesture();
        bool changedTonalPreview = (StrokeTone(tool) == TonalStroke.None) != (StrokeTone(name) == TonalStroke.None);
        tool = name;
        if (changedTonalPreview && preferences.ExperimentalGpu && active is { } previewSession)
        {
            previewSession.Rendered = null;
            UpdateCanvas();
        }
        if (active?.VectorMaskTarget is not null && name is not ("Pen" or "Path Select")) FinishVectorMaskEditing();
        foreach (var session in sessions)
        {
            session.View.Cursor = IsSamplingCanvas(session) ? ToolCursors.Eyedropper : ToolCursor(name);
            session.View.BrushPointer = session.View.IsMouseOver && session.View.Cursor == Cursors.None
                ? Mouse.GetPosition(session.View) : null;
            session.View.BrushDiameter = brushSize;
            session.View.InvalidateVisual();
        }
        RefreshTools();
        RefreshPathOverlay();
    }

    private void RefreshMarqueeCursor()
    {
        if (tool is not ("Selection" or "Lasso" or "Magic Wand") || interactiveTransform is not null) return;
        foreach (var session in sessions)
            session.View.Cursor = IsSamplingCanvas(session) ? ToolCursors.Eyedropper : ToolCursor(tool);
    }

    private static Cursor ToolCursor(string name) => ToolCursors.Scaled(name switch
    {
        "Move" => Cursors.SizeAll, "Brush" or "Eraser" or "Masker" or "Burn" or "Dodge" => Cursors.None,
        "Bucket" => ToolCursors.Bucket, "Pen" => ToolCursors.Pen, "Path Select" => Cursors.Arrow,
        "Magic Wand" => Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ? ToolCursors.WandSubtract :
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? ToolCursors.WandAdd : ToolCursors.Wand,
        "Selection" or "Lasso" => Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ? ToolCursors.SelectionSubtract :
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? ToolCursors.SelectionAdd : Cursors.Cross, "Chop" => Cursors.SizeNWSE, "Text" => Cursors.IBeam,
        "Shape" => Cursors.SizeNESW, "Eyedropper" => ToolCursors.Eyedropper,
        "Transform" or "Scale" => Cursors.ScrollAll, "Rotate" => ToolCursors.Rotate, "Layout" => ToolCursors.LayoutOpen, _ => Cursors.Arrow
    });

    private bool pencilMode;
    private static readonly (string Title, string[] Tools)[] ToolSections =
    [
        ("Painting Tools", ["Brush", "Eraser", "Masker", "Burn", "Dodge", "Bucket", "Eyedropper"]),
        ("Selection Tools", ["Selection", "Lasso", "Magic Wand"]),
        ("Vector Tools", ["Pen", "Path Select", "Shape", "Text"]),
        ("Other Tools", ["Move", "Transform", "Rotate", "Scale", "Chop"])
    ];
    private IEnumerable<string> OrderedTools() => (preferences.ToolOrder ?? ToolSections.SelectMany(section => section.Tools).ToArray())
        .Concat(ToolNames).Where(ToolNames.Contains).Distinct();

    private static string ToolLabel(string name) => name switch
    {
        "Selection" => "Marquee", "Bucket" => "Fill", _ => name
    };

    private static (string Icon, string? Key) ToolPresentation(string name) => name switch
    {
        "Brush" => ("✎", "B"), "Eraser" => ("eraser", "E"), "Masker" => ("masker", null),
        "Burn" => ("◒", null), "Dodge" => ("☀", null),
        "Bucket" => ("bucket", "G"), "Eyedropper" => ("eyedropper", "I"),
        "Selection" => ("⬚", "M"), "Lasso" => ("⤺", "L"), "Magic Wand" => ("wand", "W"),
        "Pen" => ("✒", "P"), "Path Select" => ("➚", "A"), "Shape" => ("△", null),
        "Text" => ("Ⅰ", "T"), "Move" => ("✥", "V"), "Transform" => ("⤢", null), "Rotate" => ("↻", null), "Scale" => ("↔", null), "Chop" => ("⌗", "C"),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private void RefreshTools()
    {
        SyncLayoutTool();
        toolStack.Children.Clear();
        var visible = preferences.Tools ?? ToolNames;
        var order = tool == "Layout" ? [] : OrderedTools().Where(visible.Contains).ToArray();
        foreach (var section in ToolSections)
        {
            var names = order.Where(section.Tools.Contains).ToArray();
            if (names.Length == 0) continue;
            if (toolStack.Children.Count != 0) toolStack.Children.Add(new Separator { Margin = new Thickness(3, 3, 3, 3) });
            var buttons = new WrapPanel { Margin = new Thickness(2), MaxWidth = 62, HorizontalAlignment = HorizontalAlignment.Left };
            toolStack.Children.Add(buttons);
            foreach (var name in names)
            {
                var (icon, key) = ToolPresentation(name);
                string label = ToolLabel(name);
                var button = Button("", () => SetTool(name), key is null ? label : $"{label} ({key})");
                button.Width = 27;
                button.Height = 27;
                button.Padding = new Thickness(2);
                button.Content = name == "Text" ? LayerArt(TextLayerGeometry) : icon.Length == 1
                    ? new TextBlock { Text = icon, FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 16 }
                    : new Image { Width = 21, Height = 21, Source = ToolCursors.Icon(icon) };
                System.Windows.Automation.AutomationProperties.SetName(button, label);
                if (name == tool) button.BorderBrush = new SolidColorBrush(Color.FromRgb(80, 167, 255));
                buttons.Children.Add(button);
            }
        }

        toolColors.Children.Clear();
        toolColors.Children.Add(ColorButton("Foreground", foreground, value => foreground = value));
        toolColors.Children.Add(ColorButton("Background", background, value => background = value));
        toolColors.Children.Add(Button("⇄  Swap (X)", SwapColors, "Swap foreground and background colors"));
        ToolOptions.Children.Clear();
        if (interactiveTransform is { } transform) { TransformOptions(transform); return; }
        OptionLabel(ToolLabel(tool));
        if (tool == "Move")
        {
            foreach (var alignment in Enum.GetValues<LayerAlignment>())
            {
                var button = Button(alignment.ToString(), () =>
                {
                    var ids = SelectedLayers();
                    if (ActiveRasterMask() is not null) RunLayer("mask.align", alignment);
                    else if (ids.Length > 1) Run("layers.align", new LayerAlignmentBatch(ids, alignment));
                    else RunLayer("layer.align", alignment);
                },
                    $"Align {alignment.ToString().ToLowerInvariant()} within the selection or canvas");
                button.IsEnabled = active?.Engine.Current is { } doc && ActiveLayer() is { } layer &&
                    (ActiveRasterMask() is not null || LayerContentMove.Supports(layer)) && Editable(doc, layer.Id);
                ToolOptions.Children.Add(button);
            }
        }
        if (active?.VectorMaskTarget is not null && (tool is "Pen" or "Path Select"))
            ToolOptions.Children.Add(Button("Finish Vector Mask Editing", FinishVectorMaskEditing));
        if (tool == "Bucket")
        {
            var fillModes = new ComboBox { ItemsSource = new[] { "Paint Bucket", "Gradient" }, SelectedIndex = gradientFill ? 1 : 0 };
            fillModes.SelectionChanged += (_, _) =>
            {
                CancelGesture();
                gradientFill = fillModes.SelectedIndex == 1;
                RefreshTools();
            };
            ToolOptions.Children.Add(fillModes);
            if (gradientFill)
            {
                ToolOptions.Children.Add(Button("Edit Gradient Stops…", () =>
                    fillGradient = EditGradientStops(EditorOwner, fillGradient) ?? fillGradient));
            }
            else NumberOption("Tolerance", 0, 255, bucketTolerance, value => bucketTolerance = (int)value);
        }
        if (tool == "Magic Wand") NumberOption("Tolerance", 0, 255, wandTolerance, value => wandTolerance = (int)value);
        if (tool == "Lasso")
        {
            OptionLabel("Mode");
            var modes = new ComboBox { ItemsSource = new[] { "Normal", "Polygonal" }, SelectedIndex = polygonalLasso ? 1 : 0 };
            modes.SelectionChanged += (_, _) => { CancelGesture(); polygonalLasso = modes.SelectedIndex == 1; };
            ToolOptions.Children.Add(modes);
        }
        if (tool == "Brush")
        {
            OptionLabel("Mode");
            var modes = new ComboBox { ItemsSource = new[] { "Brush", "Pencil" }, SelectedIndex = pencilMode ? 1 : 0 };
            modes.SelectionChanged += (_, _) => { CancelGesture(); pencilMode = modes.SelectedIndex == 1; RefreshTools(); };
            ToolOptions.Children.Add(modes);
        }
        if (tool is "Brush" or "Eraser" or "Masker" or "Burn" or "Dodge")
        {
            NumberOption("Size", 1, 512, brushSize, value => brushSize = value);
            if (tool != "Brush" || !pencilMode) NumberOption("Hardness", 0, 1, hardness, value => hardness = value);
            OptionLabel(StrokeTone(tool) == TonalStroke.None ? "Opacity (%)" : "Exposure (%)");
            string ownerTool = tool;
            var opacity = StyleFields.Range(StrokeOpacity(ownerTool) * 100, 0, 100);
            opacity.Slider.Width = 75;
            opacity.Slider.ValueChanged += (_, _) =>
            {
                double value = opacity.Slider.Value / 100;
                switch (ownerTool)
                {
                    case "Burn": burnExposure = value; break;
                    case "Dodge": dodgeExposure = value; break;
                    default: brushOpacity = value; break;
                }
            };
            ToolOptions.Children.Add(opacity.Row);
        }
        if (tool == "Selection") AddMarqueeOptions();
        if (tool == "Text") OptionLabel("Click for point text or drag a text box");
        if (tool == "Shape")
        {
            var list = new ComboBox { ItemsSource = Enum.GetValues<ShapeToolKind>(), SelectedItem = shapeKind };
            list.SelectionChanged += (_, _) => { if (list.SelectedItem is ShapeToolKind kind) { shapeKind = kind; RefreshTools(); } };
            ToolOptions.Children.Add(list);
            if (shapeKind == ShapeToolKind.RoundedRectangle)
                NumberOption("Corner radius (px)", 0, Format.MaxDimension, shapeCornerRadius, value => shapeCornerRadius = value);
            if (shapeKind == ShapeToolKind.Polygon) NumberOption("Sides", 3, 64, polygonSides, value => polygonSides = (int)Math.Round(value));
        }
        if (tool == "Transform")
        {
            ToolOptions.Children.Add(Button("Free Transform", () => BeginTransform(SpatialKind.FreeTransform)));
            ToolOptions.Children.Add(Button("Scale…", ScaleLayer));
            ToolOptions.Children.Add(Button("Position and Rotation…", EditTransform));
        }
    }

    private void AddMarqueeOptions()
    {
        OptionLabel("Mode");
        var mode = new ComboBox { ItemsSource = new[] { "Rectangular", "Elliptical" }, SelectedIndex = ellipticalMarquee ? 1 : 0 };
        mode.SelectionChanged += (_, _) => ellipticalMarquee = mode.SelectedIndex == 1;
        ToolOptions.Children.Add(mode);
        OptionLabel("Style");
        var styles = new ComboBox { ItemsSource = new[] { "Normal", "Fixed Ratio", "Fixed Size" }, SelectedIndex = (int)marqueeStyle };
        styles.SelectionChanged += (_, _) =>
        {
            if (styles.SelectedIndex < 0) return;
            marqueeStyle = (MarqueeStyle)styles.SelectedIndex;
            RefreshTools();
        };
        ToolOptions.Children.Add(styles);
        if (marqueeStyle == MarqueeStyle.Normal) return;
        bool size = marqueeStyle == MarqueeStyle.FixedSize;
        AddNumber(size ? "Width (px)" : "Width ratio", size ? fixedWidth : marqueeWidth,
            value => { if (size) fixedWidth = value; else marqueeWidth = value; });
        AddNumber(size ? "Height (px)" : "Height ratio", size ? fixedHeight : marqueeHeight,
            value => { if (size) fixedHeight = value; else marqueeHeight = value; });

        void AddNumber(string label, double initial, Action<double> assign)
        {
            OptionLabel(label);
            var input = new TextBox { Text = initial.ToString(), Width = 66, Margin = new Thickness(3, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center, ToolTip = label };
            NumericWheel.Enable(input, size ? 1 : .01, 16384, value => assign(size ? Math.Round(value) : value));
            ToolOptions.Children.Add(input);
        }
    }

    private void SwapColors()
    {
        (foreground, background) = (background, foreground);
        RefreshTools();
    }

    private Button ColorButton(string label, string value, Action<string> apply)
    {
        var button = StyleFields.Swatch(this, label + " color", value, color =>
        {
            apply(color);
            RefreshTools();
        });
        return button;
    }

    private void OptionLabel(string text) => ToolOptions.Children.Add(new TextBlock
        { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) });

    private void NumberOption(string name, double min, double max, double initial, Action<double> changed)
    {
        OptionLabel(name);
        var field = new TextBox { Text = initial.ToString(max == 1 ? "0.00" : "0.##"), Width = 54, VerticalAlignment = VerticalAlignment.Center };
        NumericWheel.Enable(field, min, max, changed);
        ToolOptions.Children.Add(field);
    }

    private void ConfigureTools()
    {
        var dialog = new Window { Owner = this, Title = "Configure tools", Width = 730, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var panel = new StackPanel { Margin = new Thickness(12) };
        var sections = new Grid();
        foreach (var _ in ToolSections) sections.ColumnDefinitions.Add(new ColumnDefinition());
        var order = OrderedTools().ToArray();
        var visible = preferences.Tools ?? ToolNames;
        ListBox Section(int column, string title, IEnumerable<string> names)
        {
            var section = new StackPanel { Margin = new Thickness(5) };
            Grid.SetColumn(section, column);
            sections.Children.Add(section);
            section.Children.Add(new TextBlock { Text = title, Margin = new Thickness(2, 0, 0, 5) });
            var items = new ListBox { MinHeight = 175 };
            foreach (string name in names)
            {
                var check = new CheckBox { Content = ToolLabel(name), Tag = name, IsChecked = visible.Contains(name), Margin = new Thickness(3) };
                check.PreviewMouseLeftButtonDown += (_, _) => items.SelectedItem = check;
                items.Items.Add(check);
            }
            items.SelectedIndex = 0;
            section.Children.Add(items);
            var move = new StackPanel { Orientation = Orientation.Horizontal };
            void Reorder(int offset)
            {
                int current = items.SelectedIndex, target = current + offset;
                if (current < 0 || target < 0 || target >= items.Items.Count) return;
                var item = items.Items[current];
                items.Items.RemoveAt(current);
                items.Items.Insert(target, item);
                items.SelectedItem = item;
                items.ScrollIntoView(item);
            }
            move.Children.Add(Button("↑ Up", () => Reorder(-1)));
            move.Children.Add(Button("↓ Down", () => Reorder(1)));
            section.Children.Add(move);
            return items;
        }
        var toolLists = ToolSections.Select((section, index) =>
            Section(index, section.Title, order.Where(section.Tools.Contains))).ToArray();
        panel.Children.Add(sections);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = Button("Apply", () => dialog.DialogResult = true);
        ok.IsDefault = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(2) });
        panel.Children.Add(buttons);
        dialog.Content = panel;
        if (dialog.ShowDialog() != true) return;
        var checks = toolLists.SelectMany(list => list.Items.Cast<CheckBox>()).ToArray();
        preferences.ToolOrder = checks.Select(check => (string)check.Tag).ToArray();
        preferences.Tools = checks.Where(check => check.IsChecked == true).Select(check => (string)check.Tag).ToArray();
        RefreshTools();
    }

    private void WorkspaceShortcuts(object sender, PreProcessInputEventArgs args)
    {
        if ((blockRenderInput || committingPaintStroke || committingTransform) && args.StagingItem.Input is KeyEventArgs or MouseButtonEventArgs or MouseWheelEventArgs or TextCompositionEventArgs)
        {
            args.Cancel();
            return;
        }
        if (args.StagingItem.Input is not KeyEventArgs e) return;
        if ((e.Key is Key.LeftAlt or Key.RightAlt || e.SystemKey is Key.LeftAlt or Key.RightAlt) &&
            (e.RoutedEvent == Keyboard.PreviewKeyDownEvent || e.RoutedEvent == Keyboard.PreviewKeyUpEvent))
            Dispatcher.BeginInvoke(new Action(Mouse.UpdateCursor), System.Windows.Threading.DispatcherPriority.Input);
        if (e.RoutedEvent != Keyboard.PreviewKeyDownEvent || e.Handled)
            return;
        if (!IsActive && !Application.Current.Windows.OfType<AvalonDock.Controls.LayoutFloatingWindowControl>().Any(host => host.IsActive))
            return;
        if (Keyboard.FocusedElement is TextBoxBase or PasswordBox or TimelineSampleRow ||
            Menus.Items.OfType<MenuItem>().Any(menu => menu.IsSubmenuOpen)) return;
        var modifiers = Keyboard.Modifiers;
        Key shortcutKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (shortcutKey == Key.S && modifiers == (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt))
        {
            e.Handled = true;
            if (!e.IsRepeat && active is not null) Dispatcher.BeginInvoke(new Action(ExportPng));
            return;
        }
        if (NudgeMove(e.Key, modifiers)) { e.Handled = true; return; }
        if (((e.Key == Key.A || e.Key == Key.T) && modifiers == ModifierKeys.Control) ||
            (e.Key == Key.I && modifiers is ModifierKeys.Control or (ModifierKeys.Control | ModifierKeys.Shift)))
        {
            OnKey(this, e);
            return;
        }
        if (modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Enter && interactiveTransform is not null)
        {
            OnKey(this, e);
            return;
        }
        if (e.Key == Key.Enter && ActiveLayer() is { } selected)
        {
            if (selected.Layout is not null)
            {
                e.Handled = true;
                EditLayout(selected);
                return;
            }
            if (selected.Puppet is not null || selected.PuppetPart is not null)
            {
                e.Handled = true;
                EditPuppet(selected);
                return;
            }
        }
        string? shortcut = e.Key switch
        {
            Key.C => "Chop", Key.V => "Move", Key.B => "Brush", Key.E => "Eraser", Key.M => "Selection", Key.L => "Lasso",
            Key.P => "Pen", Key.A => "Path Select", Key.G => "Bucket", Key.W => "Magic Wand", Key.I => "Eyedropper", Key.T => "Text", _ => null
        };
        if (shortcut is null) return;
        e.Handled = true;
        SetTool(shortcut);
    }

    private string? InvertTarget()
    {
        if (active?.Engine.Current is not { } document || ActiveLayer() is not { } layer || !Editable(document, layer.Id)) return null;
        if (active.VectorMaskTarget == layer.Id)
            return layer.VectorMask is not null && document.Selection is null ? "vectorMask.invert" : null;
        if (active.MaskTarget == layer.Id || active.MaskOnly == layer.Id)
            return layer.Mask is null ? null : "mask.invert";
        return layer.Kind == LayerKind.Raster ? "layer.invertPixels" : null;
    }

    private bool invertingPixels;

    private async void InvertPixelsOrMask()
    {
        if (invertingPixels || active is not { ActiveId: { } layerId } session) return;
        if (InvertTarget() is not { } command)
        {
            if (session.VectorMaskTarget is not null && session.Engine.Current?.Selection is not null)
                Say("Deselect to invert the whole vector mask, or use a raster mask for selected pixels.");
            return;
        }
        invertingPixels = true;
        StartWaiting();
        try
        {
            await session.Engine.ExecuteInvertAsync(command, layerId);
            if (ReferenceEquals(active, session)) Refresh();
            else if (session.Tab is { } tab) tab.Title = session.Title;
        }
        catch (Exception error) { Guard(() => throw error); }
        finally
        {
            StopWaiting();
            invertingPixels = false;
        }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (IsTimelineSampleShortcut(e) &&
            (timelinePaneContent?.IsKeyboardFocusWithin == true || e.OriginalSource is TimelineSampleRow))
            return;

        if ((tool is "Pen" or "Path Select") && (e.Key is Key.Escape or Key.Enter) && (pathDrag is not null || penLayer is not null))
        {
            if (e.Key == Key.Escape) { CancelPathEditing(); RefreshPathOverlay(); }
            else
            {
                if (pathDrag is not null) FinishPathDrag(canvas.FromView(Mouse.GetPosition(canvas)));
                EndCurrentPath();
            }
            e.Handled = true;
            return;
        }
        if (polygonDrawing && e.Key is Key.Enter or Key.Escape)
        {
            if (e.Key == Key.Enter) FinishPolygon(); else CancelGesture();
            e.Handled = true;
            return;
        }
        if (interactiveTransform is not null && e.Key == Key.Enter &&
            e.OriginalSource is TextBox { Tag: "TransformDimension" }) return;
        if (interactiveTransform is not null && e.Key is Key.Escape or Key.Enter)
        {
            if (e.Key == Key.Enter) ApplyTransform(); else CancelTransform();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && meshEditing is not null && meshDrag is null)
        {
            meshEditing = null;
            UpdateCanvas();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && (gesture is not null || guideDrag is not null)) { CancelGesture(); e.Handled = true; return; }
        if (editingText?.Editor.IsKeyboardFocusWithin == true || e.OriginalSource is TextBoxBase or PasswordBox) return;
        var modifiers = Keyboard.Modifiers;
        if (canvas.IsKeyboardFocusWithin && pathDrag is null && (tool is "Pen" or "Path Select") &&
            EditablePathLayer() is { Kind: LayerKind.Path } path)
        {
            if (e.Key == Key.A && modifiers == ModifierKeys.Control)
            {
                SelectAllPathNodes(path);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Delete && selectedNodes.Count > 0 && active?.Engine.Current is { } doc && Editable(doc, path.Id))
            {
                DeletePathNodes(path, selectedNodes);
                e.Handled = true;
                return;
            }
        }
        bool control = modifiers == ModifierKeys.Control || modifiers == (ModifierKeys.Control | ModifierKeys.Shift);
        bool shift = modifiers.HasFlag(ModifierKeys.Shift);
        Action? action = control ? e.Key switch
        {
            Key.C when !shift => CopyPixels, Key.V when !shift => () => PastePixels(),
            Key.N when shift => () => { if (SelectedLayoutGroup() is not null) CreateLayoutObject(); else CreateLayer(LayerKind.Raster); },
            Key.N => NewDocument, Key.O => OpenDocument, Key.S => () => Save(active, shift),
            Key.E when shift => ExportPng, Key.E => MergeDown, Key.W => () => CloseSession(active),
            Key.Z => () => Run("history.undo", 0), Key.Y => () => Run("history.redo", 0),
            Key.D => () => Run<Area?>("document.selection", null),
            Key.A when !shift => SelectAllPixels,
            Key.I when shift => InvertSelection,
            Key.I => InvertPixelsOrMask,
            Key.L when !shift => EditLevels,
            Key.G when !shift => Group,
            Key.OemSemicolon when !shift => ToggleGuides,
            Key.R when !shift => ToggleRulers,
            Key.OemPlus or Key.Add => () => ZoomBy(1.25), Key.OemMinus or Key.Subtract => () => ZoomBy(.8),
            Key.T => () => BeginTransform(SpatialKind.FreeTransform),
            Key.D0 or Key.NumPad0 => Fit, Key.D1 or Key.NumPad1 => ActualPixels,
            _ => null
        } : null;
        if (action is null && modifiers == ModifierKeys.None)
        {
            if (e.Key == Key.X) action = SwapColors;
            if (e.Key == Key.Delete) action = () => RunLayer(ActiveRasterMask() is null ? "layer.clearSelection" : "mask.clearSelection", 0);
        }
        if (action is null) return;
        action();
        e.Handled = true;
    }
}
