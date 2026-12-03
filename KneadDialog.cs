using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private void OpenKnead()
    {
        StopTimeline();
        SnapTimelineToKey();
        FinishTextEdit();
        CancelTransform();
        CancelGesture();
        if (active is not { } session || session.Engine.Current is not { } source ||
            ActiveLayer() is not { Kind: LayerKind.Raster } layer || !Editable(source, layer.Id))
        {
            Say("Select an unlocked raster layer to Knead.");
            return;
        }

        var dialog = new Window { Owner = EditorOwner, Title = "Knead", Width = 940, Height = 720, MinWidth = 420, MinHeight = 340,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var shell = new DockPanel { Margin = new Thickness(10) };
        dialog.Content = shell;
        var tools = new WrapPanel();
        DockPanel.SetDock(tools, System.Windows.Controls.Dock.Top);
        shell.Children.Add(tools);
        var modes = new ComboBox { ItemsSource = Enum.GetValues<KneadMode>(), SelectedItem = KneadMode.Push, Width = 110 };
        tools.Children.Add(modes);
        var size = StyleFields.Range(80, 2, 2048);
        var strength = StyleFields.Range(60, 0, 100);
        void Field(string name, FrameworkElement field)
        {
            tools.Children.Add(new TextBlock { Text = name, Margin = new Thickness(10, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center });
            field.Width = 145;
            tools.Children.Add(field);
        }
        Field("Brush diameter", size.Row);
        Field("Strength (%)", strength.Row);
        var live = new CheckBox { Content = "Live preview", IsChecked = true, Margin = new Thickness(8, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center };
        tools.Children.Add(live);

        var footer = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(footer, System.Windows.Controls.Dock.Bottom);
        shell.Children.Add(footer);
        var buttons = new WrapPanel();
        DockPanel.SetDock(buttons, System.Windows.Controls.Dock.Right);
        footer.Children.Add(buttons);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        footer.Children.Add(status);
        var surface = new EditorCanvas { ImageWidth = source.Width, ImageHeight = source.Height,
            ShowPixelGrid = false, Selection = source.Selection, SelectionMask = source.SelectionMask, Cursor = Cursors.None };
        shell.Children.Add(surface);

        var strokes = new List<KneadStroke>();
        var points = new List<PointD>();
        KneadStroke? inProgress = null;
        BitmapSource? original = session.Rendered is { } saved && SameComposite(source, saved) ? session.Frame : null;
        bool renderingDraft = false, applying = false, closed = false, dirty = false;
        int revision = 0, previewEpoch = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        void Request()
        {
            revision++;
            dirty = true;
            timer.Start();
        }

        async Task Display()
        {
            if (!dirty || renderingDraft || applying || closed) return;
            dirty = false;
            renderingDraft = true;
            int requested = revision, epoch = previewEpoch;
            var draft = live.IsChecked == true
                ? (inProgress is { } current ? strokes.Append(current with { Points = points.ToArray() }).ToArray() : strokes.ToArray())
                : [];
            try
            {
                if (original is null) original = await Task.Run(() => EditorCanvas.Bitmap(renderer.Composite(source)));
                if (closed || applying) return;
                var frame = draft.Length == 0 ? original : await Task.Run(() =>
                    EditorCanvas.Bitmap(renderer.Composite(session.Engine.Preview(source,
                        Command.Of("layer.knead", new KneadArgs(draft), layer.Id)))));
                if (closed || applying) return;
                // Display completed live frames during a drag, but discard results invalidated by reset or preview-off.
                if (epoch == previewEpoch && (requested == revision || inProgress is not null && live.IsChecked == true) && frame is not null)
                {
                    surface.Frame = frame;
                    surface.InvalidateVisual();
                    status.Text = "";
                }
            }
            catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or InvalidOperationException or OverflowException)
            { if (!closed && !applying && requested == revision) status.Text = error.Message; }
            finally
            {
                renderingDraft = false;
                if (!dirty) timer.Stop();
            }
        }
        timer.Tick += async (_, _) => await Display();

        void Fit()
        {
            surface.Zoom = Math.Max(.001, Math.Min(surface.ActualWidth / source.Width, surface.ActualHeight / source.Height));
            surface.Offset = new((surface.ActualWidth - source.Width * surface.Zoom) / 2,
                (surface.ActualHeight - source.Height * surface.Zoom) / 2);
            surface.InvalidateVisual();
        }
        surface.SizeChanged += (_, _) => Fit();
        tools.Children.Add(Button("Fit", Fit));
        Point? pan = null;
        Point panOffset = default;
        surface.MouseWheel += (_, e) =>
        {
            if (applying || inProgress is not null) return;
            var pointer = e.GetPosition(surface);
            var target = surface.FromView(pointer);
            surface.Zoom = Math.Clamp(surface.Zoom * Math.Pow(1.15, e.Delta / 120d), .001, 32);
            surface.Offset = new(pointer.X - target.X * surface.Zoom, pointer.Y - target.Y * surface.Zoom);
            surface.InvalidateVisual();
            e.Handled = true;
        };
        surface.MouseDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle || applying || inProgress is not null) return;
            pan = e.GetPosition(surface);
            panOffset = surface.Offset;
            surface.CaptureMouse();
            e.Handled = true;
        };
        surface.MouseUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle || pan is null) return;
            pan = null;
            surface.ReleaseMouseCapture();
            e.Handled = true;
        };
        PointD Position(MouseEventArgs e)
        {
            var pointer = e.GetPosition(surface);
            surface.BrushPointer = pointer;
            surface.BrushDiameter = inProgress is { } current ? current.Radius * 2 : size.Slider.Value;
            surface.InvalidateVisual();
            var hit = surface.FromView(pointer);
            return new(Math.Clamp(hit.X, 0, source.Width), Math.Clamp(hit.Y, 0, source.Height));
        }
        void AddPoint(PointD point, bool finish = false)
        {
            if (inProgress is not { } current || points.Count >= 4000) return;
            var prior = points[^1];
            double dx = point.X - prior.X, dy = point.Y - prior.Y;
            double minimum = finish ? .01 : Math.Max(.5, current.Radius / 12);
            if (dx * dx + dy * dy < minimum * minimum) return;
            points.Add(point);
            Request();
        }
        surface.MouseLeftButtonDown += (_, e) =>
        {
            if (applying || pan is not null || inProgress is not null || strokes.Count >= 1000) return;
            var hit = surface.FromView(e.GetPosition(surface));
            if (hit.X < 0 || hit.Y < 0 || hit.X >= source.Width || hit.Y >= source.Height) return;
            points.Clear();
            points.Add(Position(e));
            inProgress = new((KneadMode)modes.SelectedItem, size.Slider.Value / 2, strength.Slider.Value / 100, []);
            surface.CaptureMouse();
            Request();
        };
        surface.MouseMove += (_, e) =>
        {
            if (pan is { } start)
            {
                surface.Offset = panOffset + (e.GetPosition(surface) - start);
                surface.InvalidateVisual();
                return;
            }
            var hit = Position(e);
            if (inProgress is not null) AddPoint(hit);
        };
        surface.MouseLeave += (_, _) => { surface.BrushPointer = null; surface.InvalidateVisual(); };
        surface.MouseLeftButtonUp += (_, e) =>
        {
            if (inProgress is null) return;
            AddPoint(Position(e), finish: true);
            surface.ReleaseMouseCapture();
        };
        surface.LostMouseCapture += (_, _) =>
        {
            pan = null;
            if (inProgress is not { } stroke) return;
            if (points.Count > 1 || stroke.Mode != KneadMode.Push) strokes.Add(stroke with { Points = points.ToArray() });
            inProgress = null;
            points.Clear();
            Request();
        };
        tools.Children.Add(Button("Undo Stroke", () =>
        {
            if (inProgress is null && strokes.Count > 0) { strokes.RemoveAt(strokes.Count - 1); previewEpoch++; Request(); }
        }));
        tools.Children.Add(Button("Reset", () => { if (inProgress is null) { strokes.Clear(); previewEpoch++; Request(); } }));
        live.Click += (_, _) => { previewEpoch++; Request(); };
        var apply = new Button { Content = "Apply", Margin = new Thickness(2), Padding = new Thickness(8, 4, 8, 4) };
        buttons.Children.Add(apply);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) };
        buttons.Children.Add(cancel);
        apply.Click += async (_, _) =>
        {
            if (applying || inProgress is not null) return;
            if (strokes.Count == 0) { dialog.DialogResult = false; return; }
            if (!ReferenceEquals(session.Engine.Current, source))
            { status.Text = "The document changed. Reopen Knead to edit the current layer."; return; }
            applying = true;
            tools.IsEnabled = surface.IsEnabled = apply.IsEnabled = cancel.IsEnabled = false;
            status.Text = "Applying Knead…";
            StartWaiting();
            try
            {
                await session.Engine.ExecuteKneadAsync(new(strokes.ToArray()), layer.Id);
                applying = false;
                dialog.DialogResult = true;
            }
            catch (Exception error)
            {
                status.Text = error.Message;
                applying = false;
                tools.IsEnabled = surface.IsEnabled = apply.IsEnabled = cancel.IsEnabled = true;
            }
            finally { StopWaiting(); }
        };
        dialog.Closing += (_, e) => e.Cancel = applying;
        dialog.Closed += (_, _) => { closed = true; timer.Stop(); };
        dialog.Loaded += (_, _) => { Fit(); status.Text = "Rendering preview…"; Request(); };
        if (dialog.ShowDialog() == true) Refresh();
    }
}
