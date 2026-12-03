using System.Windows;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Chop.Core;
using Chop.Rendering;
using System.Diagnostics;

namespace PhotoChop;

internal sealed class EditorCanvas : FrameworkElement
{
    private static readonly Brush workspace = Frozen(new SolidColorBrush(Color.FromRgb(23, 25, 30)));
    private Brush checker = CreateChecker(8);
    private int checkerSize = 8;
    public bool ShowPixelGrid { get; set; } = true;
    public PointD[] MeshHandles { get; set; } = [];
    public PointD? LightHandle { get; set; }
    public Point? BrushPointer { get; set; }
    public double BrushDiameter { get; set; }
    public bool EllipticalMarquee { get; set; }
    public PointD[]? LayoutLineHandles { get; set; }
    public PointD[]? ShapePreview { get; set; }
    public double ShapeCornerRadius { get; set; }
    public bool ClosedShapePreview { get; set; }
    private static readonly Pen pixelGrid = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(100, 235, 235, 235)), 1));
    private static readonly Pen brushLight = Frozen(new Pen(Brushes.White, 1));
    private static readonly Pen brushDark = Frozen(new Pen(Brushes.Black, 2.5));

    public void SetCheckerSize(int size)
    {
        size = Math.Clamp(size, 2, 64);
        if (size == checkerSize) return;
        checkerSize = size;
        checker = CreateChecker(size);
    }
    private static readonly Pen border = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(110, 119, 136)), 1));
    private static readonly Pen textBoundsPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(87, 207, 255)), 1.5)
        { DashStyle = DashStyles.Dash });
    private static readonly Pen textBoundsBacking = Frozen(new Pen(Brushes.Black, 3) { DashStyle = DashStyles.Dash });
    private static readonly Pen selectionBacking = Frozen(new Pen(Brushes.Black, 5));
    private static readonly Pen selectionLight = Frozen(new Pen(Brushes.White, 3));
    private static readonly Pen selectionDark = Frozen(new Pen(Brushes.Black, 2) { DashStyle = DashStyles.Dash });
    public BitmapSource? Frame { get; set; }
    public D3DImage? SharedFrame { get; set; }
    internal sealed class TextOverlay(string layerId, BitmapSource image, Matrix placement, double opacity)
    {
        public string LayerId { get; } = layerId;
        public BitmapSource Image { get; } = image;
        public Brush Silhouette { get; } = Frozen(new ImageBrush(image));
        public Matrix Placement { get; } = placement;
        public double Opacity { get; } = opacity;
        public BitmapSource? Underlay { get; set; }
        public Vector Delta { get; set; }
        public bool ShowAtOrigin { get; init; }
        public bool LoadingUnderlay { get; set; }
    }

    public TextOverlay? MovingText { get; set; }
    public TextOverlay? FloatingMoveImage { get; set; }
    internal sealed record TransformImage(BitmapSource Image, Matrix Placement, BitmapSource Underlay);
    public TransformImage? TransformedPreview { get; set; }
    public BitmapSource? TonalFrame { get; set; }
    public double Zoom { get; set; } = 1;
    public Point Offset { get; set; }
    private PixelSelection? outlineSource;
    private Geometry? outline;
    public PixelSelection? SelectionMask { get; set; }
    private Pen guidePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(72, 205, 233)), 1));
    private Pen ghostGuidePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(127, 231, 252)), 1)
        { DashStyle = DashStyles.Dash });
    private Color? currentGuideColor;
    public void SetGuideColor(Color color)
    {
        if (currentGuideColor == color) return;
        currentGuideColor = color;
        var brush = Frozen(new SolidColorBrush(color));
        guidePen = Frozen(new Pen(brush, 1));
        ghostGuidePen = Frozen(new Pen(brush, 1) { DashStyle = DashStyles.Dash });
    }

    public PathContour[]? PathOverlay { get; set; }
    public HashSet<(int Contour, int Node)> SelectedPathNodes { get; set; } = [];
    public IReadOnlyList<PointD>? LassoPath { get; set; }
    public GradientArgs? GradientGuide { get; set; }
    public PointD[]? TransformBox { get; set; }
    public PointD? TransformOrigin { get; set; }
    public bool ShowTransformEdges { get; set; }

    public IReadOnlyList<Guide> Guides { get; set; } = [];
    public Guide? GhostGuide { get; set; }
    public string? DraggedGuide { get; set; }
    public Area? Selection { get; set; }
    public Rect? Marquee { get; set; }
    public Rect? MoveOutline { get; set; }
    public PointD[][]? TextEditOutline { get; set; }
    internal sealed record PaintOverlay(StrokeArgs Stroke, Area? Clip);
    public BrushDragPreview? ActiveBrush { get; set; }
    public List<BrushDragPreview> PendingBrush { get; } = [];
    public List<PaintOverlay> PendingPaint { get; } = [];
    public IReadOnlyList<PointD>? Stroke { get; set; }
    public string StrokeColor { get; set; } = "#FFFFFFFF";
    public double StrokeSize { get; set; }
    public double StrokeOpacity { get; set; }
    public bool Erasing { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }

    public EditorCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
    }

    public Point FromView(Point view) => new((view.X - Offset.X) / Zoom, (view.Y - Offset.Y) / Zoom);
    private Point ToView(PointD p) => new(Offset.X + p.X * Zoom, Offset.Y + p.Y * Zoom);

    public SkiaRenderer? Renderer { get; set; }
    private RenderDiagnostics? inputCollector;
    private long inputAt;
    private RenderDiagnostics? frameCollector;
    private long frameRequestedAt;

    public void MarkInteractiveInput()
    {
        if (Renderer?.Diagnostics is not { } collector) return;
        inputCollector = collector;
        inputAt = Stopwatch.GetTimestamp();
        presentationInputAt = inputAt;
    }

    public void MarkRenderedFrame(RenderDiagnostics? collector, long requestedAt)
    {
        frameCollector = collector;
        frameRequestedAt = requestedAt;
        if (collector is not null && SharedFrame is not null && !presentationQueued)
        {
            presentationQueued = true;
            CompositionTarget.Rendering += MeasureSharedPresentation;
        }
        presentationCollector = SharedFrame is null ? null : collector;
        presentationRequestedAt = requestedAt;
    }

    private RenderDiagnostics? presentationCollector;
    private bool presentationQueued;
    private long presentationRequestedAt, presentationInputAt;

    private void MeasureSharedPresentation(object? sender, EventArgs args)
    {
        CompositionTarget.Rendering -= MeasureSharedPresentation;
        presentationQueued = false;
        if (IsVisible && SharedFrame is not null && presentationCollector is { } collector)
        {
            collector.RecordElapsed("GPU request to WPF composition callback", presentationRequestedAt);
            collector.RecordElapsed("Input to shared viewport composition callback", presentationInputAt);
            collector.Count("GPU shared viewport WPF composition callbacks");
        }
        presentationInputAt = 0;
        presentationCollector = null;
    }

    public PuppetHandle[] PuppetHandles { get; set; } = [];
    private static readonly Pen puppetLink = new(Brushes.DeepSkyBlue, 1.5);

    protected override void OnRender(DrawingContext dc)
    {
        var collector = Renderer?.Diagnostics;
        using var timing = collector?.Measure("Viewport drawing submission (WPF CPU)");
        if (collector is not null && ImageWidth > 0 && ImageHeight > 0)
        {
            collector.ViewportFrame();
            if (ReferenceEquals(collector, inputCollector))
                collector.RecordElapsed("Interactive input to viewport draw", inputAt);
            if (ReferenceEquals(collector, frameCollector))
                collector.RecordElapsed("Render request to viewport draw", frameRequestedAt);
        }
        inputCollector = frameCollector = null;
        dc.DrawRectangle(workspace, null, new Rect(RenderSize));
        if (ImageWidth == 0 || ImageHeight == 0) return;
        var imageArea = new Rect(Offset.X, Offset.Y, ImageWidth * Zoom, ImageHeight * Zoom);
        dc.DrawRectangle(checker, border, imageArea);
        dc.PushClip(new RectangleGeometry(imageArea));
        if (((ImageSource?)(TonalFrame ?? TransformedPreview?.Underlay ?? FloatingMoveImage?.Underlay ?? MovingText?.Underlay ?? Frame) ?? SharedFrame) is { } frame) dc.DrawImage(frame, imageArea);
        if (TransformedPreview is { } transformed)
        {
            var matrix = transformed.Placement;
            matrix.Scale(Zoom, Zoom);
            matrix.Translate(Offset.X, Offset.Y);
            dc.PushTransform(new MatrixTransform(matrix));
            dc.DrawImage(transformed.Image, new Rect(0, 0, transformed.Image.PixelWidth, transformed.Image.PixelHeight));
            dc.Pop();
        }
        if (FloatingMoveImage is { } floating)
        {
            using var overlayTiming = collector?.Measure("Interactive floating viewport drawing submission");
            var area = new Rect(Offset.X + (floating.Placement.OffsetX + floating.Delta.X) * Zoom,
                Offset.Y + (floating.Placement.OffsetY + floating.Delta.Y) * Zoom,
                floating.Image.PixelWidth * Zoom, floating.Image.PixelHeight * Zoom);
            dc.DrawImage(floating.Image, area);
        }
        if (MoveOutline is { } movingBounds)
        {
            var outline = new Rect(Offset.X + movingBounds.X * Zoom, Offset.Y + movingBounds.Y * Zoom,
                movingBounds.Width * Zoom, movingBounds.Height * Zoom);
            dc.DrawRectangle(null, selectionBacking, outline);
            dc.DrawRectangle(null, selectionDark, outline);
        }
        if (TonalFrame is null && MovingText is { } moving && (moving.ShowAtOrigin || moving.Underlay is not null || moving.Delta.LengthSquared > 0))
        {
            var matrix = moving.Placement;
            matrix.Translate(moving.Delta.X, moving.Delta.Y);
            matrix.Scale(Zoom, Zoom);
            matrix.Translate(Offset.X, Offset.Y);
            var bounds = new Rect(0, 0, moving.Image.PixelWidth, moving.Image.PixelHeight);
            if (moving.Delta.LengthSquared > 0)
            {
                var shadow = matrix;
                shadow.Translate(1.5, 1.5);
                dc.PushTransform(new MatrixTransform(shadow));
                dc.PushOpacityMask(moving.Silhouette);
                dc.DrawRectangle(Brushes.Black, null, bounds);
                dc.Pop();
                dc.Pop();
            }
            dc.PushTransform(new MatrixTransform(matrix));
            dc.PushOpacity(moving.Underlay is null && !moving.ShowAtOrigin ? moving.Opacity * .65 : moving.Opacity);
            dc.DrawImage(moving.Image, bounds);
            dc.Pop();
            dc.Pop();
        }
        if (ShowPixelGrid && Zoom >= 8)
        {
            var visible = Rect.Intersect(imageArea, new Rect(RenderSize));
            if (!visible.IsEmpty)
            {
                for (int x = (int)Math.Ceiling((visible.Left - Offset.X) / Zoom); x <= (visible.Right - Offset.X) / Zoom; x++)
                    dc.DrawLine(pixelGrid, new Point(Offset.X + x * Zoom, visible.Top), new Point(Offset.X + x * Zoom, visible.Bottom));
                for (int y = (int)Math.Ceiling((visible.Top - Offset.Y) / Zoom); y <= (visible.Bottom - Offset.Y) / Zoom; y++)
                    dc.DrawLine(pixelGrid, new Point(visible.Left, Offset.Y + y * Zoom), new Point(visible.Right, Offset.Y + y * Zoom));
            }
        }
        foreach (var brush in PendingBrush) brush.Draw(dc, Offset, Zoom);
        ActiveBrush?.Draw(dc, Offset, Zoom);
        foreach (var pending in PendingPaint)
            DrawStroke(dc, imageArea, pending.Stroke.Points, pending.Stroke.Size, pending.Stroke.Opacity,
                pending.Stroke.Color, pending.Stroke.Erase, pending.Clip);
        if (Stroke is { Count: > 0 } points)
            DrawStroke(dc, imageArea, points, StrokeSize, StrokeOpacity, StrokeColor, Erasing, Selection);
        if (Selection is { } selection)
        {
            if (SelectionMask is { } mask)
            {
                if (!ReferenceEquals(outlineSource, mask))
                {
                    outlineSource = mask;
                    outline = BuildOutline(mask);
                }
                dc.PushTransform(new MatrixTransform(Zoom, 0, 0, Zoom, Offset.X + selection.X * Zoom, Offset.Y + selection.Y * Zoom));
                dc.DrawGeometry(null, new Pen(Brushes.Black, 5 / Zoom), outline);
                var light = new Pen(Brushes.White, 3 / Zoom);
                var dark = new Pen(Brushes.Black, 2 / Zoom) { DashStyle = DashStyles.Dash };
                dc.DrawGeometry(null, light, outline);
                dc.DrawGeometry(null, dark, outline);
                dc.Pop();
            }
            else DrawOutline(dc, ViewRect(new Rect(selection.X, selection.Y, selection.Width, selection.Height)));
        }
        if (LayoutLineHandles is { Length: 2 } handles)
        {
            var start = ToView(handles[0]);
            var end = ToView(handles[1]);
            dc.DrawLine(selectionDark, start, end);
            foreach (var point in new[] { start, end })
                dc.DrawEllipse(Brushes.White, selectionDark, point, 4, 4);
        }
        if (ShapePreview is { Length: > 1 } shapePoints)
        {
            var path = new StreamGeometry();
            using (var writer = path.Open())
            {
                writer.BeginFigure(ToView(shapePoints[0]), false, ClosedShapePreview);
                writer.PolyLineTo(shapePoints.Skip(1).Select(ToView).ToArray(), true, false);
            }
            dc.DrawGeometry(null, selectionBacking, path);
            dc.DrawGeometry(null, selectionLight, path);
            dc.DrawGeometry(null, selectionDark, path);
        }
        else if (Marquee is { } marquee)
        {
            var r = ViewRect(marquee);
            if (EllipticalMarquee)
            {
                var center = new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);
                dc.DrawEllipse(null, selectionBacking, center, r.Width / 2, r.Height / 2);
                dc.DrawEllipse(null, selectionLight, center, r.Width / 2, r.Height / 2);
                dc.DrawEllipse(null, selectionDark, center, r.Width / 2, r.Height / 2);
            }
            else if (ShapeCornerRadius > 0)
            {
                double radius = Math.Min(ShapeCornerRadius * Zoom, Math.Min(r.Width, r.Height) / 2);
                dc.DrawRoundedRectangle(null, selectionBacking, r, radius, radius);
                dc.DrawRoundedRectangle(null, selectionDark, r, radius, radius);
            }
            else DrawOutline(dc, r);
        }
        if (TextEditOutline is { Length: > 0 } textOutline)
        {
            var geometry = new StreamGeometry();
            using (var outline = geometry.Open())
                foreach (var ring in textOutline)
                {
                    outline.BeginFigure(ToView(ring[0]), false, true);
                    outline.PolyLineTo(ring.Skip(1).Select(ToView).ToArray(), true, false);
                }
            dc.DrawGeometry(null, textBoundsBacking, geometry);
            dc.DrawGeometry(null, textBoundsPen, geometry);
        }
        foreach (var joint in PuppetHandles)
        {
            var point = ToView(joint.Point);
            if (joint.Parent is { } parent) dc.DrawLine(puppetLink, point, ToView(parent));
        }
        foreach (var joint in PuppetHandles)
            dc.DrawEllipse(joint.Selected ? Brushes.DeepSkyBlue : Brushes.Black, puppetLink, ToView(joint.Point), 5, 5);
        dc.Pop();
        if (MeshHandles.Length == 9)
        {
            var pen = new Pen(Brushes.MediumSpringGreen, 1.5);
            for (int i = 0; i < 9; i++)
            {
                var handle = ToView(MeshHandles[i]);
                if (i % 3 < 2) dc.DrawLine(pen, handle, ToView(MeshHandles[i + 1]));
                if (i < 6) dc.DrawLine(pen, handle, ToView(MeshHandles[i + 3]));
                dc.DrawEllipse(Brushes.DarkSlateGray, pen, handle, 4, 4);
            }
        }
        if (LightHandle is { } sun)
        {
            var center = ToView(sun);
            var rays = new Pen(Brushes.Gold, 2);
            for (int i = 0; i < 8; i++)
            {
                var direction = new Vector(Math.Cos(i * Math.PI / 4), Math.Sin(i * Math.PI / 4));
                dc.DrawLine(rays, center + direction * 13, center + direction * 18);
            }
            dc.DrawEllipse(Brushes.Gold, new Pen(Brushes.DarkGoldenrod, 2), center, 9, 9);
        }
        if (BrushPointer is { } pointer && MouseCursorVisible())
        {
            double radius = BrushDiameter * Zoom / 2;
            foreach (var pen in new[] { brushDark, brushLight })
            {
                dc.DrawEllipse(null, pen, pointer, radius, radius);
                const double arm = 7;
                if (radius < arm - 1)
                {
                    foreach (var axis in new[] { new Vector(1, 0), new Vector(0, 1) })
                    {
                        dc.DrawLine(pen, pointer - axis * arm, pointer - axis * (radius + 1));
                        dc.DrawLine(pen, pointer + axis * (radius + 1), pointer + axis * arm);
                    }
                }
            }
        }
        foreach (var guide in Guides)
            if (guide.Id != DraggedGuide) DrawGuide(dc, guide, imageArea, guidePen);
        if (GhostGuide is { } ghost) DrawGuide(dc, ghost, imageArea, ghostGuidePen);
        if (GradientGuide is { } gradient)
        {
            var start = ToView(gradient.Start);
            var end = ToView(gradient.End);
            var line = end - start;
            var steps = new LinearGradientBrush();
            var stops = GradientRamp.Stops(gradient.StartColor, gradient.EndColor, gradient.Stops);
            foreach (var stop in stops)
                steps.GradientStops.Add(new System.Windows.Media.GradientStop(ToColor(stop.Color), stop.Position));
            if (line.Length > 0)
            {
                steps.MappingMode = BrushMappingMode.Absolute;
                steps.StartPoint = start;
                steps.EndPoint = end;
                dc.DrawLine(new Pen(Brushes.Black, 7), start, end);
                dc.DrawLine(new Pen(steps, 4), start, end);
                foreach (var stop in stops)
                {
                    var point = start + line * stop.Position;
                    dc.DrawEllipse(new SolidColorBrush(ToColor(stop.Color)), new Pen(Brushes.Black, 1), point, 4, 4);
                }
            }
        }
        if (PathOverlay is { } paths) DrawVectorPaths(dc, paths);
        if (LassoPath is { Count: > 1 } lasso)
        {
            var trace = new StreamGeometry();
            using (var stream = trace.Open())
            {
                stream.BeginFigure(ToView(lasso[0]), false, true);
                stream.PolyLineTo(lasso.Skip(1).Select(ToView).ToArray(), true, false);
            }
            dc.DrawGeometry(null, selectionBacking, trace);
            dc.DrawGeometry(null, selectionLight, trace);
            dc.DrawGeometry(null, selectionDark, trace);
        }
        if (TransformBox is { Length: 4 } box)
        {
            var controlPoints = box.Select(ToView).ToArray();
            for (int i = 0; i < 4; i++)
            {
                var a = controlPoints[i]; var b = controlPoints[(i + 1) % 4];
                dc.DrawLine(selectionBacking, a, b);
                dc.DrawLine(selectionLight, a, b);
                dc.DrawRectangle(Brushes.White, border, new Rect(a.X - 4, a.Y - 4, 8, 8));
                if (ShowTransformEdges) dc.DrawRectangle(Brushes.White, border,
                    new Rect((a.X + b.X) / 2 - 4, (a.Y + b.Y) / 2 - 4, 8, 8));
            }
            if (TransformOrigin is { } origin)
            {
                var center = ToView(origin);
                dc.DrawEllipse(Brushes.Black, selectionLight, center, 6, 6);
                dc.DrawEllipse(Brushes.White, null, center, 2, 2);
            }
        }
    }

    private static readonly Pen pathPen = Frozen(new Pen(Brushes.DeepSkyBlue, 2));
    private static readonly Pen pathOutline = Frozen(new Pen(Brushes.Black, 4));
    private static readonly Pen pathHandlePen = Frozen(new Pen(Brushes.LightSkyBlue, 1));

    private static Color ToColor(string value)
    {
        uint color = Format.Color(value);
        return Color.FromArgb((byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8), (byte)color);
    }

    private void DrawVectorPaths(DrawingContext dc, PathContour[] contours)
    {
        for (int c = 0; c < contours.Length; c++)
        {
            var contour = contours[c];
            var nodes = contour.Nodes;
            if (nodes.Length == 0) continue;
            var geometry = new StreamGeometry();
            using (var stream = geometry.Open())
            {
                stream.BeginFigure(ToView(nodes[0].Point), false, contour.Closed);
                int count = contour.Closed ? nodes.Length : nodes.Length - 1;
                for (int i = 0; i < count; i++)
                {
                    var a = nodes[i];
                    var b = nodes[(i + 1) % nodes.Length];
                    if (a.Outgoing is null && b.Incoming is null) stream.LineTo(ToView(b.Point), true, false);
                    else stream.BezierTo(ToView(a.Outgoing ?? a.Point), ToView(b.Incoming ?? b.Point), ToView(b.Point), true, false);
                }
            }
            dc.DrawGeometry(null, pathOutline, geometry);
            dc.DrawGeometry(null, pathPen, geometry);
            for (int n = 0; n < nodes.Length; n++)
            {
                var node = nodes[n];
                var anchor = ToView(node.Point);
                void Handle(PointD? point)
                {
                    if (point is not { } p) return;
                    var end = ToView(p);
                    dc.DrawLine(pathHandlePen, anchor, end);
                    dc.DrawEllipse(Brushes.White, pathPen, end, 3, 3);
                }
                Handle(node.Incoming);
                Handle(node.Outgoing);
                dc.DrawRectangle(SelectedPathNodes.Contains((c, n)) ? Brushes.DeepSkyBlue : Brushes.White,
                    pathPen, new Rect(anchor.X - 3, anchor.Y - 3, 6, 6));
            }
        }
    }

    private void DrawGuide(DrawingContext dc, Guide guide, Rect bounds, Pen pen)
    {
        if (guide.Axis == GuideAxis.Vertical)
        {
            double x = Offset.X + guide.Position * Zoom;
            dc.DrawLine(pen, new Point(x, bounds.Top), new Point(x, bounds.Bottom));
        }
        else
        {
            double y = Offset.Y + guide.Position * Zoom;
            dc.DrawLine(pen, new Point(bounds.Left, y), new Point(bounds.Right, y));
        }
    }

    private void DrawStroke(DrawingContext dc, Rect imageArea, IReadOnlyList<PointD> points,
        double size, double opacity, string ink, bool erasing, Area? selection)
    {
        var clip = selection is { } area ? ViewRect(new Rect(area.X, area.Y, area.Width, area.Height)) : imageArea;
        dc.PushClip(new RectangleGeometry(clip));
        var color = (Color)ColorConverter.ConvertFromString(ink)!;
        var brush = new SolidColorBrush(erasing ? Color.FromArgb(160, 230, 230, 230) : color) { Opacity = opacity };
        var pen = new Pen(brush, size * Zoom) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (points.Count == 1)
            dc.DrawEllipse(brush, null, ToView(points[0]), pen.Thickness / 2, pen.Thickness / 2);
        else
        {
            var path = new StreamGeometry();
            using (var ctx = path.Open())
            {
                ctx.BeginFigure(ToView(points[0]), false, false);
                ctx.PolyLineTo(points.Skip(1).Select(ToView).ToArray(), true, false);
            }
            dc.DrawGeometry(null, pen, path);
        }
        dc.Pop();
    }

    private static Geometry BuildOutline(PixelSelection mask)
    {
        var geometry = new StreamGeometry();
        var bounds = mask.Bounds;
        using (var path = geometry.Open())
        {
            void Segment(int x, int y, int rx, int ry)
            {
                path.BeginFigure(new Point(x, y), false, false);
                path.LineTo(new Point(rx, ry), true, false);
            }
            int threshold = mask.Soft && mask.Bits.Any(amount => amount >= 128) ? 128 : 1;
            bool Hit(int x, int y) => mask.Amount(x + bounds.X, y + bounds.Y) >= threshold;
            for (int y = 0; y <= bounds.Height; y++)
            {
                int start = -1;
                for (int x = 0; x <= bounds.Width; x++)
                {
                    bool edge = x < bounds.Width && Hit(x, y - 1) != Hit(x, y);
                    if (edge && start < 0) start = x;
                    if (!edge && start >= 0) { Segment(start, y, x, y); start = -1; }
                }
            }
            for (int x = 0; x <= bounds.Width; x++)
            {
                int start = -1;
                for (int y = 0; y <= bounds.Height; y++)
                {
                    bool edge = y < bounds.Height && Hit(x - 1, y) != Hit(x, y);
                    if (edge && start < 0) start = y;
                    if (!edge && start >= 0) { Segment(x, start, x, y); start = -1; }
                }
            }
        }
        return Frozen(geometry);
    }

    private Rect ViewRect(Rect rect) => new(ToView(new PointD(rect.X, rect.Y)),
        new Size(rect.Width * Zoom, rect.Height * Zoom));

    private static void DrawOutline(DrawingContext dc, Rect rect)
    {
        dc.DrawRectangle(null, selectionBacking, rect);
        dc.DrawRectangle(null, selectionLight, rect);
        dc.DrawRectangle(null, selectionDark, rect);
    }

    public static BitmapSource Bitmap(Pixels pixels)
    {
        var bgra = GC.AllocateUninitializedArray<byte>(pixels.Rgba.Length);
        SkiaSharp.SKSwizzle.SwapRedBlue(bgra, pixels.Rgba, pixels.Width * pixels.Height);
        return Frozen(BitmapSource.Create(pixels.Width, pixels.Height, 96, 96, PixelFormats.Bgra32, null, bgra, pixels.Width * 4));
    }

    public static byte[] ViewportPatch(Pixels pixels, Area area)
    {
        var bgra = GC.AllocateUninitializedArray<byte>(checked(area.Width * area.Height * 4));
        int stride = area.Width * 4;
        for (int row = 0; row < area.Height; row++)
        {
            int source = ((area.Y + row) * pixels.Width + area.X) * 4;
            SkiaSharp.SKSwizzle.SwapRedBlue(bgra.AsSpan(row * stride, stride),
                pixels.Rgba.AsSpan(source, stride), area.Width);
        }
        return bgra;
    }

    private bool MouseCursorVisible() => Cursor == System.Windows.Input.Cursors.None && System.Windows.Input.Mouse.OverrideCursor is null;

    private static Brush CreateChecker(int size)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(170, 176, 185)), null, new Rect(0, 0, size * 2, size * 2));
            var square = new SolidColorBrush(Color.FromRgb(123, 130, 143));
            dc.DrawRectangle(square, null, new Rect(size, 0, size, size));
            dc.DrawRectangle(square, null, new Rect(0, size, size, size));
        }
        return Frozen(new DrawingBrush(group)
        {
            TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, size * 2, size * 2),
            Stretch = Stretch.None
        });
    }

    private static T Frozen<T>(T item) where T : Freezable
    {
        item.Freeze();
        return item;
    }
}
