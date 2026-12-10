using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private void EditCurves()
    {
        if (!CanEditLevels() || active?.Engine is not { } engine || ActiveLayer() is not { } layer) return;
        bool mask = ActiveRasterMask() is not null;
        string action = mask ? "mask.curves" : "layer.curves";
        var dialog = new Window { Owner = EditorOwner, Title = mask ? "Mask Curves" : "Curves", Width = 380,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(14) };
        dialog.Content = panel;
        var channels = new ComboBox { ItemsSource = Enum.GetValues<LevelsChannel>(), SelectedItem = LevelsChannel.Rgb };
        if (!mask && engine.Current?.Color.Mode == ChannelColorMode.Rgb)
        {
            panel.Children.Add(new Label { Content = "Channel", Target = channels });
            panel.Children.Add(channels);
        }
        var graph = new CurvesGraph { Height = 270, Margin = new Thickness(0, 8, 0, 4) };
        panel.Children.Add(graph);
        panel.Children.Add(new TextBlock { Text = "Click or drag to adjust. Right-click a point to remove it." });
        var live = new CheckBox { Content = "Live preview", IsChecked = true };
        panel.Children.Add(live);
        CurvesArgs Read() => new(graph.Points.ToArray(), (LevelsChannel)channels.SelectedItem);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (live.IsChecked == true) Guard(() => preview = engine.Preview(Command.Of(action, Read(), layer.Id)));
            else preview = null;
            UpdateCanvas();
        };
        graph.Changed += () => timer.Start();
        channels.SelectionChanged += (_, _) => timer.Start();
        live.Click += (_, _) => timer.Start();
        var buttons = new WrapPanel();
        buttons.Children.Add(Button("Reset", graph.Reset));
        var apply = Button("Apply", () => dialog.DialogResult = true);
        apply.IsDefault = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) });
        panel.Children.Add(buttons);
        bool accepted = dialog.ShowDialog() == true;
        timer.Stop();
        preview = null;
        if (!accepted || !Run(action, Read(), layer.Id)) UpdateCanvas();
    }
}

internal sealed class CurvesGraph : FrameworkElement
{
    private readonly List<PointD> points = [new(0, 0), new(1, 1)];
    private int dragging = -1;
    public IReadOnlyList<PointD> Points => points;
    public event Action? Changed;

    public void Reset()
    {
        points.Clear();
        points.AddRange([new(0, 0), new(1, 1)]);
        Update();
    }

    private Point Plot(PointD point) => new(point.X * ActualWidth, (1 - point.Y) * ActualHeight);

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        dc.DrawRectangle(Brushes.DarkSlateGray, null, new Rect(RenderSize));
        var grid = new Pen(Brushes.SlateGray, 1);
        for (int i = 1; i < 4; i++)
        {
            dc.DrawLine(grid, Plot(new(i / 4d, 0)), Plot(new(i / 4d, 1)));
            dc.DrawLine(grid, Plot(new(0, i / 4d)), Plot(new(1, i / 4d)));
        }
        dc.DrawLine(grid, Plot(new(0, 0)), Plot(new(1, 1)));
        var curve = new CurvesArgs(points.ToArray()).Curve();
        var pen = new Pen(Brushes.Gold, 2);
        var last = Plot(new(0, curve(0)));
        for (int i = 1; i <= 160; i++)
        {
            double x = i / 160d;
            var next = Plot(new(x, curve(x)));
            dc.DrawLine(pen, last, next);
            last = next;
        }
        foreach (var point in points) dc.DrawEllipse(Brushes.White, null, Plot(point), 4, 4);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var point = e.GetPosition(this);
        dragging = points.FindIndex(item => (Plot(item) - point).Length < 9);
        if (dragging < 0)
        {
            if (points.Count >= 32) return;
            double x = Math.Clamp(point.X / ActualWidth, .001, .999);
            dragging = points.FindIndex(item => item.X > x);
            if (x - points[dragging - 1].X < .001 || points[dragging].X - x < .001)
            { dragging = -1; return; }
            points.Insert(dragging, new(x, .5));
        }
        CaptureMouse();
        Move(point);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging >= 0 && IsMouseCaptured) Move(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        dragging = -1;
        ReleaseMouseCapture();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        int index = points.FindIndex(item => (Plot(item) - e.GetPosition(this)).Length < 9);
        if (index <= 0 || index >= points.Count - 1) return;
        points.RemoveAt(index);
        Update();
        e.Handled = true;
    }

    private void Move(Point point)
    {
        double x = dragging == 0 ? 0 : dragging == points.Count - 1 ? 1 :
            Math.Clamp(point.X / ActualWidth, points[dragging - 1].X + .0005, points[dragging + 1].X - .0005);
        points[dragging] = new(x, Math.Clamp(1 - point.Y / ActualHeight, 0, 1));
        Update();
    }

    private void Update()
    {
        InvalidateVisual();
        Changed?.Invoke();
    }
}
