using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private sealed class TransformInteraction(Session session, string id, SpatialKind kind, Area source, bool layoutGroup, bool preserveGroup, bool textTransform, bool maskTransform, string[]? batch = null)
    {
        public Session Session { get; } = session;
        public string Id { get; } = id;
        public SpatialKind Kind { get; } = kind;
        public Area Source { get; } = source;
        public Point[] Corners { get; set; } =
        [
            new(source.X, source.Y), new(source.X + source.Width, source.Y),
            new(source.X + source.Width, source.Y + source.Height), new(source.X, source.Y + source.Height)
        ];
        public Point Origin { get; set; } = new(source.X + source.Width / 2d, source.Y + source.Height / 2d);
        public bool Live { get; set; } = kind != SpatialKind.Skew;
        public bool Changed { get; set; }
        public Point Press { get; set; }
        public bool HasPivot { get; set; }
        public bool PivotChanged { get; set; }
        public Point StartOrigin { get; set; }
        public Point[]? Start { get; set; }
        public int Handle { get; set; }
        public int Axis { get; set; }
        public bool LayoutGroup { get; } = layoutGroup;
        public bool PreserveGroup { get; } = preserveGroup;
        public bool PreparingImage { get; set; }
        public bool RenderingPreview { get; set; }
        public bool Mask { get; } = maskTransform;
        public bool Multiple => batch is not null;
        public Command Command => batch is not null ? Chop.Core.Command.Of("layers.warp", new LayerWarpBatch(batch, Args)) :
            Chop.Core.Command.Of(Mask ? "mask.warp" : PreserveGroup || textTransform ? "layer.warp" : "layer.warpPixels", Args, Id);
        public EditorCanvas.TransformImage? Image { get; set; }
        public Point Center => new(Corners.Average(p => p.X), Corners.Average(p => p.Y));
        public bool Antialias { get; set; } = true;
        public bool ConstrainProportions { get; set; } = true;
        public Action? SyncDimensions { get; set; }
        public WarpArgs Args => new(Kind, Source, Corners.Select(p => new PointD(p.X, p.Y)).ToArray(),
            SavePivot: !Mask && (PivotChanged || HasPivot), CanvasPivot: HasPivot ? new(Origin.X, Origin.Y) : null, Antialias: Kind == SpatialKind.FreeTransform && Antialias);
    }

    private TransformInteraction? interactiveTransform;
    private bool committingTransform;

    private void BeginTransform(SpatialKind kind)
    {
        StopTimeline();
        SnapTimelineToKey();
        if (active?.Engine.Current is not { } doc || ActiveLayer() is not { } layer) return;
        bool mask = ActiveRasterMask() is not null;
        var selected = SelectedLayers();
        Layer[] targets = [layer];
        if (!mask && selected.Length > 1 && !Guard(() => targets = LayerContentMove.Roots(doc, selected))) return;
        bool multiple = targets.Length > 1;
        if (!multiple) layer = targets[0];
        if (!mask && kind == SpatialKind.Skew && targets.Any(target => target.PuppetPart is not null))
        { Say("Puppet joints support affine transforms."); return; }
        if (!mask && !multiple && (layer.IsLayoutObject || layer.IsLayoutGroup && kind == SpatialKind.Skew))
        { EditLayout(layer); return; }
        if (!mask && kind == SpatialKind.Skew && targets.Any(target => target.IsLayoutGroup))
        { Say("Layout groups must retain their proportions."); return; }
        if (targets.Any(target => !Editable(doc, target.Id) || !mask && !TransformClipboard.Supports(target)))
        {
            Say("Select unlocked layers with editable transforms.");
            return;
        }
        CancelTransform();
        CancelGesture();
        Area? source = null;
        if (!Guard(() =>
        {
            if (mask) source = doc.Selection ?? renderer.MaskTransformBounds(doc, layer);
            else
            {
                var pixels = multiple ? doc with { Selection = null, SelectionMask = null } : doc;
                source = UnionTransformBounds(targets.Select(target => LayerTransformBounds(pixels, target)));
            }
        })) return;
        if (source is not { Width: > 0, Height: > 0 } box) { Say("There is no pixel content to transform."); return; }
        var state = interactiveTransform = new(active, layer.Id, kind, box, !mask && targets.Any(target => target.IsLayoutGroup),
            !mask && layer.Kind == LayerKind.Group, layer.Kind == LayerKind.Text, mask,
            multiple ? targets.Select(target => target.Id).ToArray() : null);
        if (!mask && !multiple && layer.PuppetPart is { } joint && SkiaRenderer.WorldMatrix(doc.Layers, layer.Id, SkiaSharp.SKMatrix.Identity) is { } world)
        {
            var pivot = (joint.Binding ?? Projective.Identity).Inverse().Map(joint.Pivot.X, joint.Pivot.Y);
            var position = world.MapPoint((float)pivot.X, (float)pivot.Y);
            state.Origin = new(position.X, position.Y);
        }
        if (!mask && !multiple && kind != SpatialKind.Skew && !state.PreserveGroup && doc.Floating is null)
            _ = PrepareTransformImage(state, doc, layer);
        if (!mask && !multiple && layer.RotationPivot is { } savedPivot && SkiaRenderer.WorldMatrix(doc.Layers, layer.Id, SkiaSharp.SKMatrix.Identity) is { } pivotWorld)
        {
            var position = pivotWorld.MapPoint((float)savedPivot.X, (float)savedPivot.Y);
            state.Origin = new(position.X, position.Y);
            state.HasPivot = true;
        }
        ShowTransformBox();
        RefreshTools();
        canvas.Focus();
    }

    private Area? LayerTransformBounds(Document doc, Layer layer)
    {
        if (layer.Kind == LayerKind.Raster) return renderer.RasterTransformBounds(doc, layer);
        if (layer.Kind == LayerKind.Text) return renderer.TextTransformBounds(doc, layer);
        if (layer.Kind == LayerKind.Group && !layer.IsLayoutGroup)
        {
            var whole = doc with { Selection = null, SelectionMask = null };
            return UnionTransformBounds(layer.Children.Where(child => child.Visible && child.Kind != LayerKind.Effect)
                .Select(child => LayerTransformBounds(whole, child)));
        }
        if (layer.IsLayoutGroup || layer.Kind is LayerKind.Audio or LayerKind.ParticleEmitter or LayerKind.Video)
        {
            if (SkiaRenderer.MoveBounds(doc, layer) is not { IsEmpty: false } bounds) return null;
            int left = (int)Math.Floor(bounds.Left), top = (int)Math.Floor(bounds.Top);
            return new(left, top, (int)Math.Ceiling(bounds.Right) - left, (int)Math.Ceiling(bounds.Bottom) - top);
        }
        return renderer.VisibleLayerBounds(doc, layer.Id) ??
            (layer.Kind == LayerKind.Path ? PathControlBounds(doc, layer) : null);
    }

    private static Area? UnionTransformBounds(IEnumerable<Area?> candidates)
    {
        Area? result = null;
        foreach (var candidate in candidates)
        {
            if (candidate is not { Width: > 0, Height: > 0 } area) continue;
            if (result is not { } prior) { result = area; continue; }
            int x = Math.Min(prior.X, area.X), y = Math.Min(prior.Y, area.Y);
            result = new(x, y, Math.Max(prior.X + prior.Width, area.X + area.Width) - x,
                Math.Max(prior.Y + prior.Height, area.Y + area.Height) - y);
        }
        return result;
    }

    private void ShowTransformBox()
    {
        if (interactiveTransform is not { } state) return;
        var view = state.Session.View;
        view.TransformBox = state.Corners.Select(p => new PointD(p.X, p.Y)).ToArray();
        view.TransformOrigin = new PointD(state.Origin.X, state.Origin.Y);
        view.ShowTransformEdges = state.Kind != SpatialKind.Rotate;
        view.InvalidateVisual();
    }

    private void TransformOptions(TransformInteraction state)
    {
        OptionLabel(state.Kind switch { SpatialKind.FreeTransform => "Free Transform", _ => state.Kind.ToString() });
        var live = new CheckBox { Content = "Live preview", IsChecked = state.Live, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 8, 0) };
        live.Click += (_, _) =>
        {
            state.Live = live.IsChecked == true;
            if (state.Live) PreviewTransform();
            else
            {
                state.Session.View.TransformedPreview = null;
                preview = null;
                UpdateCanvas();
            }
        };
        ToolOptions.Children.Add(live);
        if (state.Kind == SpatialKind.FreeTransform) AddTransformDimensions(state);
        if (state.Kind == SpatialKind.FreeTransform && (state.Mask || state.Command.Name == "layer.warpPixels" &&
            ActiveLayer() is { IsGeneratedArtwork: false, Kind: not LayerKind.Text }))
        {
            var antialias = new CheckBox { Content = "Antialias", IsChecked = state.Antialias,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            antialias.Click += (_, _) =>
            {
                state.Antialias = antialias.IsChecked == true;
                if (state.Live) PreviewTransform();
            };
            ToolOptions.Children.Add(antialias);
        }
        ToolOptions.Children.Add(Button("Apply", ApplyTransform, "Apply transform (Enter)"));
        ToolOptions.Children.Add(Button("Cancel", CancelTransform, "Cancel transform (Esc)"));
    }

    private void AddTransformDimensions(TransformInteraction state)
    {
        var units = new ComboBox { ItemsSource = new[] { "%", "px", "in", "mm" }, SelectedIndex = 0,
            Width = 58, Margin = new Thickness(2, 0, 6, 0) };
        var width = new TextBox { Width = 68, Tag = "TransformDimension", Margin = new Thickness(2, 0, 5, 0) };
        var height = new TextBox { Width = 68, Tag = "TransformDimension", Margin = new Thickness(2, 0, 5, 0) };
        var constrain = new CheckBox { Content = "Constrain proportions", IsChecked = true,
            IsEnabled = !state.LayoutGroup, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0) };
        double resolution = state.Session.Engine.Current?.PixelsPerInch ?? 72;
        double Pixels(double value, double original) => units.SelectedIndex switch
        {
            0 => original * value / 100, 2 => value * resolution, 3 => value * resolution / 25.4, _ => value
        };
        double Display(double pixels, double original) => units.SelectedIndex switch
        {
            0 => pixels / original * 100, 2 => pixels / resolution, 3 => pixels * 25.4 / resolution, _ => pixels
        };
        void Sync()
        {
            var w = (state.Corners[1] - state.Corners[0]).Length;
            var h = (state.Corners[3] - state.Corners[0]).Length;
            width.Text = Display(w, state.Source.Width).ToString("0.###");
            height.Text = Display(h, state.Source.Height).ToString("0.###");
        }
        void ApplyDimension(bool horizontal)
        {
            var field = horizontal ? width : height;
            if (!double.TryParse(field.Text, out double number) || !double.IsFinite(number) || number <= 0)
            { Sync(); return; }
            var anchor = state.Corners[0];
            var x = state.Corners[1] - anchor;
            var y = state.Corners[3] - anchor;
            double determinant = x.X * y.Y - x.Y * y.X;
            if (Math.Abs(determinant) < 1e-9) { Sync(); return; }
            double sx = horizontal ? Pixels(number, state.Source.Width) / x.Length : 1;
            double sy = horizontal ? 1 : Pixels(number, state.Source.Height) / y.Length;
            if (state.LayoutGroup || state.ConstrainProportions)
                sx = sy = horizontal ? sx : sy;
            if (sx is < .01 or > 100 || sy is < .01 or > 100) { Sync(); return; }
            Point[] Scale(Point[] points) => points.Select(point =>
            {
                var d = point - anchor;
                double a = (d.X * y.Y - d.Y * y.X) / determinant;
                double b = (x.X * d.Y - x.Y * d.X) / determinant;
                return anchor + x * (a * sx) + y * (b * sy);
            }).ToArray();
            var result = Scale(state.Corners);
            var origin = Scale([state.Origin])[0];
            UpdateTransformGeometry(state, result, origin);
            Sync();
        }
        width.LostKeyboardFocus += (_, _) => ApplyDimension(true);
        height.LostKeyboardFocus += (_, _) => ApplyDimension(false);
        width.KeyDown += (_, e) => { if (e.Key == Key.Enter) { ApplyDimension(true); e.Handled = true; } };
        height.KeyDown += (_, e) => { if (e.Key == Key.Enter) { ApplyDimension(false); e.Handled = true; } };
        units.SelectionChanged += (_, _) => Sync();
        constrain.Click += (_, _) => state.ConstrainProportions = constrain.IsChecked == true;
        ToolOptions.Children.Add(new TextBlock { Text = "W", VerticalAlignment = VerticalAlignment.Center });
        ToolOptions.Children.Add(width);
        ToolOptions.Children.Add(new TextBlock { Text = "H", VerticalAlignment = VerticalAlignment.Center });
        ToolOptions.Children.Add(height);
        ToolOptions.Children.Add(units);
        ToolOptions.Children.Add(constrain);
        state.SyncDimensions = Sync;
        Sync();
    }

    private async Task PrepareTransformImage(TransformInteraction state, Document doc, Layer layer)
    {
        state.PreparingImage = true;
        try
        {
            var accelerator = preferences.ExperimentalGpu && !state.Session.CpuPreview ? gpu : null;
            var image = await Task.Run(() =>
            {
                using var timing = renderer.Diagnostics?.Measure("Interactive transform preview preparation");
                var source = doc.Selection is null ? doc with { Selection = state.Source } : doc;
                if (renderer.PrepareFloatingMove(source, layer.Id, backdrop => accelerator?.TryComposite(renderer, backdrop).Pixels) is { } floating)
                    return new EditorCanvas.TransformImage(EditorCanvas.Bitmap(floating.Content),
                        new Matrix(1, 0, 0, 1, floating.Source.X, floating.Source.Y), EditorCanvas.Bitmap(floating.Background));
                return null;
            });
            state.Image = image;
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or OverflowException)
        { Debug.WriteLine(error.Message); }
        finally
        {
            state.PreparingImage = false;
            if (ReferenceEquals(interactiveTransform, state)) PreviewTransform();
        }
    }

    private async Task PreviewCompositeTransform(TransformInteraction state)
    {
        if (!state.Live || state.RenderingPreview || state.PreparingImage || !state.Changed ||
            state.Session.Engine.Current is not { } snapshot) return;

        state.RenderingPreview = true;
        try
        {
            while (state.Live && ReferenceEquals(interactiveTransform, state) && ReferenceEquals(active, state.Session) &&
                ReferenceEquals(snapshot, state.Session.Engine.Current))
            {
                var corners = state.Corners;
                var command = state.Command;
                var next = await Task.Run(() => state.Session.Engine.Preview(snapshot, command));
                if (!state.Live || !ReferenceEquals(interactiveTransform, state) || !ReferenceEquals(active, state.Session) ||
                    !ReferenceEquals(snapshot, state.Session.Engine.Current)) return;
                preview = next;
                UpdateCanvas();
                if (ReferenceEquals(corners, state.Corners)) return;
            }
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or OverflowException)
        { Say(error.Message); }
        finally { state.RenderingPreview = false; }
    }

    private void PreviewTransform()
    {
        if (interactiveTransform is not { Live: true } state) return;
        if (state.Kind != SpatialKind.Skew && state.Image is { } ghost && state.Changed)
        {
            var matrix = Projective.FromQuad(state.Args.Source, state.Args.Corners);
            if (Math.Abs(matrix.G) + Math.Abs(matrix.H) < 1e-8)
            {
                var placement = ghost.Placement;
                placement.Append(new Matrix(matrix.A, matrix.D, matrix.B, matrix.E, matrix.C, matrix.F));
                state.Session.View.TransformedPreview = ghost with { Placement = placement };
                state.Session.View.InvalidateVisual();
                return;
            }
        }
        _ = PreviewCompositeTransform(state);
        state.Session.View.InvalidateVisual();
    }

    private async void ApplyTransform()
    {
        if (interactiveTransform is not { } state || committingTransform) return;
        var args = state.Args;
        if (state.Changed && !Guard(() => Projective.FromQuad(args.Source, args.Corners))) return;
        if (!state.Changed && (state.Multiple || !state.PivotChanged)) { CancelTransform(); return; }

        CancelTransform(keepImage: true, render: false);
        committingTransform = true;
        try
        {
            using var timing = renderer.Diagnostics?.Measure("Interactive transform commit");
            await state.Session.Engine.ExecuteTransformAsync(state.Command);
            state.Session.KeepMoveFrame = true;
            if (ReferenceEquals(active, state.Session)) Refresh();
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or OverflowException)
        {
            state.Session.View.TransformedPreview = null;
            state.Session.View.InvalidateVisual();
            Say(error.Message);
        }
        finally { committingTransform = false; }
    }

    private void CancelTransform() => CancelTransform(keepImage: false, render: true);

    private void CancelTransform(bool keepImage, bool render)
    {
        if (interactiveTransform is not { } state) return;
        interactiveTransform = null;
        if (!keepImage) state.Session.View.TransformedPreview = null;
        state.Session.View.TransformBox = null;
        state.Session.View.TransformOrigin = null;
        state.Session.View.Cursor = ToolCursor(tool);
        state.Session.View.InvalidateVisual();
        if (state.Session.View.IsMouseCaptured) state.Session.View.ReleaseMouseCapture();
        preview = null;
        RefreshTools();
        if (render) UpdateCanvas();
    }

    private static int TransformHit(TransformInteraction state, Point p)
    {
        double zoom = state.Session.Zoom;
        double Distance(Point a) => (a - p).Length * zoom;
        if (state.Kind != SpatialKind.Rotate)
        {
            for (int i = 0; i < 4; i++) if (Distance(state.Corners[i]) <= 7) return i;
            for (int i = 0; i < 4; i++)
                if (Distance(Middle(state.Corners[i], state.Corners[(i + 1) % 4])) <= 9) return 4 + i;
        }
        if (state.Kind is not (SpatialKind.Skew or SpatialKind.Scale) && !InsideBox(state.Corners, p))
        {
            for (int i = 0; i < 4; i++)
            {
                var corner = state.Corners[i];
                double distance = Distance(corner);
                if (distance is < 21 or > 47) continue;
                var fromCorner = p - corner;
                if (Vector.Multiply(fromCorner, state.Corners[(i + 1) % 4] - corner) < 0 &&
                    Vector.Multiply(fromCorner, state.Corners[(i + 3) % 4] - corner) < 0) return 8;
            }
        }
        return state.Kind == SpatialKind.FreeTransform && InsideBox(state.Corners, p) ? 9 : -1;
    }

    private bool TransformMouseDown(Point point, MouseButton button)
    {
        if (interactiveTransform is not { } state) return false;
        if (button == MouseButton.Right)
        {
            state.HasPivot = (point - state.Origin).Length * state.Session.Zoom > 9;
            state.PivotChanged = true;
            state.Origin = state.HasPivot ? point : state.Center;
            ShowTransformBox();
            return true;
        }
        if (button != MouseButton.Left) return false;
        int hit = TransformHit(state, point);
        if (hit < 0)
        {
            if (state.Kind == SpatialKind.FreeTransform) ApplyTransform();
            return true;
        }
        state.Press = point;
        state.StartOrigin = state.Origin;
        state.Start = state.Corners.ToArray();
        state.Handle = hit;
        state.Axis = 0;
        state.Session.View.CaptureMouse();
        return true;
    }

    private bool TransformMouseMove(Point point)
    {
        if (interactiveTransform is not { } state) return false;
        if (state.Start is not { } start)
        {
            int hit = TransformHit(state, point);
            state.Session.View.Cursor = ToolCursors.Scaled(hit switch
            {
                < 0 => Cursors.Arrow, 8 => ToolCursors.Rotate, 9 => Cursors.SizeAll,
                _ when state.Kind == SpatialKind.Skew => Cursors.SizeAll,
                >= 4 and <= 7 => EdgeResizeCursor(state.Corners, hit - 4),
                0 or 2 => Cursors.SizeNWSE, _ => Cursors.SizeNESW
            });
            return true;
        }

        var delta = point - state.Press;
        Point[] result;
        if (state.Handle == 9)
        {
            result = start.Select(corner => corner + delta).ToArray();
        }
        else if (state.Handle == 8)
        {
            double angle = Math.Atan2(point.Y - state.Origin.Y, point.X - state.Origin.X) -
                Math.Atan2(state.Press.Y - state.Origin.Y, state.Press.X - state.Origin.X);
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                double step = Math.PI / (!state.Multiple && ActiveLayer()?.IsLayoutObject == true ? 36 : 4);
                angle = Math.Round(angle / step, MidpointRounding.AwayFromZero) * step;
            }
            double c = Math.Cos(angle), s = Math.Sin(angle);
            result = start.Select(p =>
            {
                var d = p - state.Origin;
                return state.Origin + new Vector(c * d.X - s * d.Y, s * d.X + c * d.Y);
            }).ToArray();
        }
        else if (state.Kind == SpatialKind.Skew)
        {
            result = start.ToArray();
            if (state.Handle >= 4)
            {
                int a = state.Handle - 4, b = (a + 1) % 4;
                var axis = Unit(start[b] - start[a]);
                var slide = axis * Vector.Multiply(delta, axis);
                result[a] += slide;
                result[b] += slide;
            }
            else
            {
                int i = state.Handle;
                var first = Unit(start[(i + 1) % 4] - start[i]);
                var second = Unit(start[(i + 3) % 4] - start[i]);
                if (state.Axis == 0 && delta.Length * state.Session.Zoom >= 3)
                    state.Axis = Math.Abs(Vector.Multiply(delta, first)) >= Math.Abs(Vector.Multiply(delta, second)) ? 1 : 2;
                var axis = state.Axis == 2 ? second : first;
                result[i] += axis * Vector.Multiply(delta, axis);
            }
        }
        else if (state.Handle is >= 4 and <= 7)
        {
            bool proportional = state.LayoutGroup || state.ConstrainProportions != Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            result = TransformBoxGeometry.ResizeEdge(start.Select(p => new PointD(p.X, p.Y)).ToArray(),
                state.Handle - 4, new PointD(delta.X, delta.Y), proportional)
                .Select(p => new Point(p.X, p.Y)).ToArray();
        }
        else
        {
            var anchor = start[(state.Handle + 2) % 4];
            var x = Unit(start[1] - start[0]);
            var y = Unit(start[3] - start[0]);
            var initial = start[state.Handle] - anchor;
            var next = initial + delta;
            double sx = Math.Clamp(Vector.Multiply(next, x) / Vector.Multiply(initial, x), .01, 100);
            double sy = Math.Clamp(Vector.Multiply(next, y) / Vector.Multiply(initial, y), .01, 100);
            if (state.LayoutGroup || state.ConstrainProportions != Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                sx = sy = Math.Clamp(Vector.Multiply(next, initial) / initial.LengthSquared, .01, 100);
            result = start.Select(p => anchor + x * (Vector.Multiply(p - anchor, x) * sx) +
                y * (Vector.Multiply(p - anchor, y) * sy)).ToArray();
        }
        UpdateTransformGeometry(state, result, state.Handle == 9 ? state.StartOrigin + delta : state.Origin);
        return true;
    }

    private void UpdateTransformGeometry(TransformInteraction state, Point[] corners, Point origin)
    {
        try
        {
            Projective.FromQuad(state.Source, corners.Select(p => new PointD(p.X, p.Y)).ToArray());
            state.Corners = corners;
            state.Origin = origin;
            state.Changed = true;
            ShowTransformBox();
            state.SyncDimensions?.Invoke();
            PreviewTransform();
        }
        catch (InvalidDataException) { }
    }

    private bool NudgeFreeTransform(PointD delta)
    {
        if (interactiveTransform is not { Kind: SpatialKind.FreeTransform } state) return false;
        if (state.Start is not null) return true;

        var offset = new Vector(delta.X, delta.Y);
        var result = state.Corners.Select(corner => corner + offset).ToArray();
        UpdateTransformGeometry(state, result, state.Origin + offset);
        return true;
    }

    private bool TransformMouseUp(Point point, MouseButton button)
    {
        if (interactiveTransform is not { Start: not null } state || button != MouseButton.Left) return false;
        TransformMouseMove(point);
        state.Start = null;
        if (state.Session.View.IsMouseCaptured) state.Session.View.ReleaseMouseCapture();
        PreviewTransform();
        return true;
    }

    private static Cursor EdgeResizeCursor(Point[] corners, int edge)
    {
        var tangent = corners[(edge + 1) % 4] - corners[edge];
        double angle = Math.Atan2(tangent.X, -tangent.Y);
        int direction = ((int)Math.Round(angle / (Math.PI / 4)) + 4) % 4;
        return direction switch
        {
            0 => Cursors.SizeWE,
            1 => Cursors.SizeNWSE,
            2 => Cursors.SizeNS,
            _ => Cursors.SizeNESW
        };
    }

    private static Point Middle(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
    private static Vector Unit(Vector v) => v / v.Length;
    private static bool InsideBox(Point[] corners, Point point)
    {
        double sign = 0;
        for (int i = 0; i < corners.Length; i++)
        {
            double cross = Vector.CrossProduct(corners[(i + 1) % corners.Length] - corners[i], point - corners[i]);
            if (Math.Abs(cross) < .001) continue;
            if (sign != 0 && Math.Sign(cross) != sign) return false;
            sign = Math.Sign(cross);
        }
        return true;
    }
}
