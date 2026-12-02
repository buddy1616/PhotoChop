using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private async void RunMoveGestureBenchmark()
    {
        var dispatcher = Dispatcher;
        StartWaiting();
        string results;
        try
        {
            results = await Task.Run(() =>
            {
                var runs = Enumerable.Range(1, 3).Select(run => new
                {
                    Run = run,
                    Scenarios = MoveGestureBenchmark.Run(1536, 1024, preview => dispatcher.Invoke(() => StartBenchmarkViewport(preview)))
                }).ToArray();
                return JsonSerializer.Serialize(runs, new JsonSerializerOptions { WriteIndented = true });
            });
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            Say(error.Message);
            return;
        }
        finally { StopWaiting(); }
        var dialog = new Window { Owner = this, Title = "Move Gesture Benchmark", Width = 690, Height = 590,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var copy = Button("Copy contents", () => Clipboard.SetText(results));
        DockPanel.SetDock(copy, System.Windows.Controls.Dock.Bottom);
        panel.Children.Add(copy);
        panel.Children.Add(new TextBox { Text = results, IsReadOnly = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = panel;
        dialog.ShowDialog();

        Action<PointD> StartBenchmarkViewport(MoveGesturePreview preview)
        {
            var frame = EditorCanvas.Bitmap(preview.Content);
            var underlay = preview.Background is { } background ? EditorCanvas.Bitmap(background) : null;
            var canvas = new EditorCanvas { ImageWidth = 1536, ImageHeight = 1024, Zoom = .5 };
            var overlay = new EditorCanvas.TextOverlay("benchmark", frame,
                new Matrix(1, 0, 0, 1, preview.Origin.X, preview.Origin.Y), 1) { Underlay = underlay };
            canvas.FloatingMoveImage = overlay;
            var size = new Size(768, 512);
            canvas.Measure(size);
            canvas.Arrange(new Rect(size));
            var surface = new RenderTargetBitmap(768, 512, 96, 96, PixelFormats.Pbgra32);
            return delta => dispatcher.Invoke(() =>
            {
                overlay.Delta = new Vector(delta.X, delta.Y);
                canvas.InvalidateVisual();
                canvas.UpdateLayout();
                surface.Clear();
                surface.Render(canvas);
            }, DispatcherPriority.Render);
        }
    }
}
