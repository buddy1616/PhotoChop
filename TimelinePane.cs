using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock.Layout;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private const string TimelinePaneName = "Timeline";
    private readonly TextBox timelineKeys = new() { Width = 60 };
    private readonly TextBox timelineDuration = new() { Width = 68 };
    private readonly ComboBox timelineDurationUnit = new() { ItemsSource = new[] { "Seconds", "Minutes", "Frames" }, SelectedIndex = 0 };
    private readonly TextBox timelineFps = new() { Width = 60 };
    private readonly CheckBox timelineLoop = new() { Content = "Loop", VerticalAlignment = VerticalAlignment.Center };
    private readonly Slider timelineSlider = new() { Minimum = 0, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly TextBlock timelinePosition = new();
    private readonly ScrollBar timelineScroll = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(120, 0, 0, 0) };
    private ScrollViewer? timelineTrackScroll;
    private FrameworkElement? timelinePaneContent;
    private double timelineViewLength = 1d / 24;
    private double timelineZoom = 1;
    private readonly TimelineGraph timelineGraph = new() { Height = 34 };
    private readonly DispatcherTimer timelineClock = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(8) };
    private LayoutAnchorable? timelineDock;
    private Session? timelinePlaying;
    private long timelineStart;
    private int timelinePlaybackRequest;
    private int timelineStartFrame;
    private double lastAudioPosition;
    private bool updatingTimeline;
    private bool seekingTimeline;
    private TimelineSettings? lastTimelineSettings;
    private Session? lastTimelineSession;

    private FrameworkElement BuildTimelinePane()
    {
        var panel = new StackPanel { Margin = new Thickness(8, 3, 8, 3) };
        var settings = new WrapPanel();
        void Field(string title, TextBox box)
        {
            settings.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 3, 0) });
            NumericWheel.Enable(box);
            settings.Children.Add(box);
        }
        Field("Keyframes", timelineKeys);
        Field("FPS", timelineFps);
        Field("Duration", timelineDuration);
        settings.Children.Add(timelineDurationUnit);
        settings.Children.Add(Button("Apply", ConfigureTimeline));
        timelineDurationUnit.SelectionChanged += (_, e) =>
        {
            if (e.RemovedItems.Count == 0 || !double.TryParse(timelineDuration.Text, out double value) ||
                !double.TryParse(timelineFps.Text, out double fps) || fps <= 0)
            {
                UpdateDurationField(active?.Engine.Current?.Timeline?.Settings ?? new());
                return;
            }
            double scale = (string)e.RemovedItems[0]! switch { "Minutes" => 60, "Frames" => 1 / fps, _ => 1 };
            double converted = value * scale / DurationUnitScale(fps);
            if (timelineDurationUnit.SelectedIndex == 2) converted = Math.Round(converted);
            timelineDuration.Text = converted.ToString("G12", CultureInfo.CurrentCulture);
        };
        panel.Children.Add(settings);
        timelineGraph.Margin = new Thickness(120, 0, 0, 0);
        timelineSlider.Margin = new Thickness(120, 0, 0, 0);
        timelineSlider.ToolTip = "Scrub the full timeline";
        panel.Children.Add(timelineGraph);
        panel.Children.Add(timelineSlider);
        var playback = new WrapPanel();
        playback.Children.Add(Button("◀ Key", () => StepTimelineKey(-1), "Previous keyframe"));
        playback.Children.Add(Button("Key ▶", () => StepTimelineKey(1), "Next keyframe"));
        playback.Children.Add(Button("|<", () => JumpTimeline(false), "First frame"));
        playback.Children.Add(Button("Play", PlayTimeline));
        playback.Children.Add(Button("Pause", PauseTimeline));
        playback.Children.Add(Button("Stop", () => JumpTimeline(false)));
        playback.Children.Add(Button(">|", () => JumpTimeline(true), "Last frame"));
        playback.Children.Add(timelineLoop);
        timelineLoop.Click += (_, _) =>
        {
            if (!updatingTimeline && active?.Engine.Current is { } doc)
                Run("timeline.configure", (doc.Timeline?.Settings ?? new()) with { Loop = timelineLoop.IsChecked == true });
        };
        timelinePosition.Margin = new Thickness(10, 0, 0, 0);
        timelinePosition.VerticalAlignment = VerticalAlignment.Center;
        playback.Children.Add(timelinePosition);
        panel.Children.Add(playback);
        timelineSlider.ValueChanged += (_, _) =>
        {
            if (updatingTimeline) return;
            StopTimeline();
            SeekTimeline((int)timelineSlider.Value, refresh: true);
        };
        timelineGraph.MouseLeftButtonDown += (_, e) =>
        {
            if (active?.Engine.Current is not { } doc || !timelineSlider.IsEnabled) return;
            var settings = doc.Timeline?.Settings ?? new();
            double x = e.GetPosition(timelineGraph).X;
            int key = timelineGraph.HitKey(x);
            StopTimeline();
            SeekTimeline(key >= 0 ? AnimationTimeline.KeyPosition(settings, key) : timelineGraph.FrameAt(x), refresh: true);
            e.Handled = true;
        };
        timelineGraph.MouseRightButtonUp += (_, e) =>
        {
            if (active?.Engine.Current is not { } doc) return;
            var settings = doc.Timeline?.Settings ?? new();
            double x = e.GetPosition(timelineGraph).X;
            int frame = timelineGraph.FrameAt(x);
            int key = timelineGraph.HitKey(x);
            var menu = new ContextMenu();
            int at = key < 0 ? frame : AnimationTimeline.KeyPosition(settings, key);
            Item(menu, "Insert Keyframe at Cursor", () => EditTimelineKey(at, true)).IsEnabled = key < 0 &&
                AnimationTimeline.KeyPosition(settings, AnimationTimeline.KeyAt(settings, frame)) != frame;
            if (key >= 0) Item(menu, "Delete Keyframe", () => EditTimelineKey(at, false)).IsEnabled = settings.KeyFrames > 1;
            menu.PlacementTarget = timelineGraph;
            menu.IsOpen = true;
            e.Handled = true;
        };
        timelineClock.Tick += (_, _) => AdvanceTimeline();
        timelineScroll.ValueChanged += (_, _) => UpdateTimelineView();
        panel.Children.Add(timelineScroll);
        var dock = new DockPanel();
        timelinePaneContent = dock;
        dock.PreviewKeyDown += HandleTimelineSampleShortcut;
        DockPanel.SetDock(panel, System.Windows.Controls.Dock.Top);
        dock.Children.Add(panel);
        timelineTrackScroll = new ScrollViewer { Content = timelineAudioTracks, Margin = new Thickness(8, 0, 8, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var moreTracks = Button("More tracks ↓", () =>
        {
            if (timelineTrackScroll.VerticalOffset < timelineTrackScroll.ScrollableHeight - 1) timelineTrackScroll.PageDown();
            else timelineTrackScroll.PageUp();
        }, "Scroll through the timeline tracks");
        moreTracks.HorizontalAlignment = HorizontalAlignment.Right;
        moreTracks.Margin = new Thickness(0, 0, 8, 0);
        moreTracks.Visibility = Visibility.Hidden;
        timelineTrackScroll.ScrollChanged += (_, _) =>
        {
            moreTracks.Content = timelineTrackScroll.VerticalOffset < timelineTrackScroll.ScrollableHeight - 1
                ? "More tracks ↓" : "More tracks ↑";
            moreTracks.Visibility = timelineTrackScroll.ScrollableHeight > 1 ? Visibility.Visible : Visibility.Hidden;
        };
        DockPanel.SetDock(moreTracks, System.Windows.Controls.Dock.Bottom);
        dock.Children.Add(moreTracks);
        dock.Children.Add(timelineTrackScroll);
        dock.PreviewMouseWheel += (_, e) =>
        {
            var input = e.OriginalSource as DependencyObject;
            while (input is System.Windows.Media.Visual visual)
            {
                if (input is TextBox or ComboBox) return;
                input = VisualTreeHelper.GetParent(visual);
            }
            double ticks = e.Delta / 120d;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                timelineScroll.Value = Math.Clamp(timelineScroll.Value - ticks * timelineViewLength * .12, 0, timelineScroll.Maximum);
            else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                timelineTrackScroll.ScrollToVerticalOffset(timelineTrackScroll.VerticalOffset - ticks * 48);
            else
            {
                double anchor = Math.Clamp(e.GetPosition(timelineGraph).X / Math.Max(1, timelineGraph.ActualWidth), 0, 1);
                double time = timelineScroll.Value + timelineViewLength * anchor;
                timelineZoom = Math.Clamp(timelineZoom * Math.Pow(1.15, ticks), 1, 4096);
                UpdateTimelineExtent(lastTimelineSettings ?? new(), time, anchor);
            }
            e.Handled = true;
        };
        return dock;
    }

    private void ShowTimeline(bool show)
    {
        if (!show)
        {
            StopTimeline();
            SnapTimelineToKey();
            timelineDock?.Hide();
            return;
        }
        if (timelineDock?.Root != Dock.Layout)
        {
            var root = Dock.Layout.RootPanel;
            var center = root.Children.FirstOrDefault(child => child == documentPane ||
                child is ILayoutContainer branch && branch.Descendents().OfType<LayoutDocumentPane>().Any());
            if (center is null) return;
            var bottom = new LayoutAnchorablePane { DockHeight = new GridLength(226), DockMinHeight = 180 };
            timelineDock = NewPanel(TimelinePaneName);
            timelineDock.Hiding += (_, _) => { StopTimeline(); SnapTimelineToKey(); };
            bottom.Children.Add(timelineDock);
            int index = root.Children.IndexOf(center);
            root.Children.Remove(center);
            var column = new LayoutPanel { Orientation = Orientation.Vertical };
            column.Children.Add(center);
            column.Children.Add(bottom);
            root.Children.Insert(index, column);
        }
        else if (timelineDock!.IsHidden) timelineDock.Show();
        RefreshTimeline();
    }

    private void EditTimelineKey(int frame, bool insert)
    {
        if (Run(insert ? "timeline.insertKey" : "timeline.deleteKey", frame)) SeekTimeline(frame, refresh: true);
    }

    private void UpdateTimelineExtent(TimelineSettings settings, double? time = null, double anchor = 0)
    {
        double duration = AnimationTimeline.FrameCount(settings) / settings.FramesPerSecond;
        timelineViewLength = Math.Clamp(duration / timelineZoom, 1 / settings.FramesPerSecond, duration);
        timelineScroll.Maximum = duration - timelineViewLength;
        timelineScroll.ViewportSize = timelineViewLength;
        timelineScroll.SmallChange = timelineViewLength * .12;
        timelineScroll.LargeChange = timelineViewLength * .85;
        if (time is { } point) timelineScroll.Value = Math.Clamp(point - timelineViewLength * anchor, 0, timelineScroll.Maximum);
        UpdateTimelineView();
    }

    private void UpdateTimelineView()
    {
        timelineGraph.SetView(timelineScroll.Value, timelineViewLength);
        foreach (var row in sampleRows) row.SetView(timelineScroll.Value, timelineViewLength);
    }

    private void ConfigureTimeline()
    {
        if (active?.Engine.Current is not { } doc) return;
        Guard(() =>
        {
            int keys = int.Parse(timelineKeys.Text, CultureInfo.CurrentCulture);
            double fps = double.Parse(timelineFps.Text, CultureInfo.CurrentCulture);
            double duration = double.Parse(timelineDuration.Text, CultureInfo.CurrentCulture);
            double frames = timelineDurationUnit.SelectedIndex == 2 ? duration
                : Math.Round(duration * DurationUnitScale(fps) * fps, MidpointRounding.AwayFromZero);
            var settings = AnimationTimeline.EvenlySpaced(keys, fps, frames, timelineLoop.IsChecked == true);
            if (settings.KeyFrames < (doc.Timeline?.Settings.KeyFrames ?? 1) && !Confirm("Remove the keyframes beyond the new count?")) return;
            StopTimeline();
            Run("timeline.configure", settings);
        });
    }

    private double DurationUnitScale(double fps) => timelineDurationUnit.SelectedIndex switch { 1 => 60, 2 => 1 / fps, _ => 1 };

    private void UpdateDurationField(TimelineSettings settings)
    {
        int frames = AnimationTimeline.FrameCount(settings);
        double duration = timelineDurationUnit.SelectedIndex == 2 ? frames
            : frames / settings.FramesPerSecond / DurationUnitScale(settings.FramesPerSecond);
        timelineDuration.Text = duration.ToString("G12", CultureInfo.CurrentCulture);
    }

    private void RefreshTimeline()
    {
        var settings = active?.Engine.Current?.Timeline?.Settings ?? new();
        int frame = active?.TimelineTween is null ? AnimationTimeline.KeyPosition(settings, active?.Engine.KeyFrame ?? 0) : active.TimelineDisplayFrame;
        int key = AnimationTimeline.KeyAt(settings, frame);
        updatingTimeline = true;
        try
        {
            if (!ReferenceEquals(lastTimelineSession, active) || settings != lastTimelineSettings)
            {
                timelineKeys.Text = settings.KeyFrames.ToString(CultureInfo.CurrentCulture);
                timelineFps.Text = settings.FramesPerSecond.ToString(CultureInfo.CurrentCulture);
                UpdateDurationField(settings);
                if (!ReferenceEquals(lastTimelineSession, active))
                {
                    timelineZoom = 1;
                    timelineScroll.Value = 0;
                }
                lastTimelineSettings = settings;
                lastTimelineSession = active;
                UpdateTimelineExtent(settings);
            }
            timelineLoop.IsChecked = settings.Loop;
            int total = AnimationTimeline.FrameCount(settings);
            timelineSlider.IsEnabled = active is not null && total > 1;
            timelineSlider.Maximum = total - 1;
            timelineSlider.Value = frame;
            timelinePosition.Text = active is null ? "" : frame == AnimationTimeline.KeyPosition(settings, key)
                ? $"Frame {frame + 1} / {total}  ·  Keyframe {key + 1}"
                : $"Frame {frame + 1} / {total}  ·  Transition";
            timelineGraph.Refresh(settings, frame);
            RefreshTimelineAudio(active?.Engine.Current, settings, frame);
        }
        finally { updatingTimeline = false; }
    }

    private void SeekTimeline(int frame, bool refresh)
    {
        if (active is not { } session || session.Engine.Current is not { } doc || committingTransform || committingPaintStroke)
        { RefreshTimeline(); return; }
        if (doc.Floating is not null)
        {
            RefreshTimeline();
            Say("Deselect to commit floating pixels before changing frames.");
            return;
        }
        if (refresh)
        {
            FinishTextEdit();
            CancelTransform();
            CancelPathEditing();
            CancelGesture();
            doc = session.Engine.Current!;
        }
        var settings = doc.Timeline?.Settings ?? new();
        frame = Math.Clamp(frame, 0, AnimationTimeline.FrameCount(settings) - 1);
        int key = AnimationTimeline.KeyAt(settings, frame);
        bool atKey = AnimationTimeline.KeyPosition(settings, key) == frame;
        if (session.Engine.KeyFrame != key) session.Engine.SeekKeyFrame(key);
        session.TimelineDisplayFrame = frame;
        var keyed = session.Engine.Current!;
        var rendered = atKey
            ? AnimationTimeline.WithAudioTime(keyed, frame / settings.FramesPerSecond)
            : AnimationTimeline.AtFrame(doc, frame);
        session.TimelineTween = atKey && ReferenceEquals(keyed, rendered) ? null : rendered;
        seekingTimeline = true;
        try
        {
            if (refresh) Refresh();
            else { RefreshTimeline(); UpdateCanvas(); }
        }
        finally { seekingTimeline = false; }
    }

    private static double KeyPlaybackTime(Session session, Document document)
    {
        var settings = document.Timeline?.Settings ?? new();
        return AnimationTimeline.KeyPosition(settings, session.Engine.KeyFrame) / settings.FramesPerSecond;
    }

    // Transition frames are playback samples. Editing starts on the preceding keyframe.
    private void SnapTimelineToKey()
    {
        if (active?.TimelineTween is null) return;
        active.TimelineTween = null;
        RefreshTimeline();
        UpdateCanvas();
    }

    private void JumpTimeline(bool last)
    {
        StopTimeline();
        SeekTimeline(last ? (int)timelineSlider.Maximum : 0, refresh: true);
    }

    private void StepTimelineKey(int direction)
    {
        if (active?.Engine.Current?.Timeline is not { } timeline) return;
        int frame = (int)timelineSlider.Value;
        var settings = timeline.Settings;
        int key = AnimationTimeline.KeyAt(settings, frame);
        int at = AnimationTimeline.KeyPosition(settings, key);
        int next = direction > 0
            ? (at > frame ? key : Math.Min(key + 1, settings.KeyFrames - 1))
            : (at < frame ? key : Math.Max(key - 1, 0));
        int target = AnimationTimeline.KeyPosition(settings, next);
        StopTimeline();
        double time = target / settings.FramesPerSecond;
        if (time < timelineScroll.Value || time > timelineScroll.Value + timelineViewLength)
            UpdateTimelineExtent(settings, time, .5);
        SeekTimeline(target, refresh: true);
    }

    private async void PlayTimeline()
    {
        if (active is not { } session || session.Engine.Current is not { } doc) return;
        var settings = doc.Timeline?.Settings ?? new();
        if (AnimationTimeline.FrameCount(settings) <= 1 && TimelineAudioLayers(doc).Length == 0) return;
        if (doc.Floating is not null) { Say("Deselect to commit floating pixels before playing."); return; }
        FinishTextEdit();
        CancelTransform();
        CancelPathEditing();
        CancelGesture();
        StopTimeline();
        timelinePlaying = session;
        int request = ++timelinePlaybackRequest;
        int frame = (int)timelineSlider.Value;
        await StartTimelineAudio(doc);
        if (request != timelinePlaybackRequest || !ReferenceEquals(active, session)) return;
        timelineStartFrame = frame == AnimationTimeline.FrameCount(settings) - 1 ? 0 : frame;
        timelineStart = Stopwatch.GetTimestamp();
        SeekTimeline(timelineStartFrame, refresh: false);
        timelineClock.Start();
        lastAudioPosition = timelineStartFrame / settings.FramesPerSecond;
        foreach (var player in timelinePlayers) player.Sync(lastAudioPosition);
    }

    private void AdvanceTimeline()
    {
        if (!ReferenceEquals(active, timelinePlaying) || timelinePlaying?.Engine.Current is not { } document)
        { StopTimeline(); return; }
        var settings = document.Timeline?.Settings ?? new();
        int total = AnimationTimeline.FrameCount(settings);
        double elapsed = Stopwatch.GetElapsedTime(timelineStart).TotalSeconds + timelineStartFrame / settings.FramesPerSecond;
        double duration = total / settings.FramesPerSecond;
        if (elapsed >= duration && !settings.Loop)
        {
            StopTimeline();
            SeekTimeline(total - 1, refresh: false);
            return;
        }
        double position = elapsed % duration;
        foreach (var player in timelinePlayers) player.Sync(position, seek: position < lastAudioPosition);
        lastAudioPosition = position;
        int frame = Math.Min(total - 1, (int)(position * settings.FramesPerSecond));
        if (!rendering && frame != timelinePlaying.TimelineDisplayFrame) SeekTimeline(frame, refresh: false);
    }

    private void PauseTimeline()
    {
        if (timelinePlaying?.Engine.Current is not { } document) return;
        var settings = document.Timeline?.Settings ?? new();
        int frame = timelineClock.IsEnabled ? Math.Min(AnimationTimeline.FrameCount(settings) - 1,
            (int)(lastAudioPosition * settings.FramesPerSecond)) : (int)timelineSlider.Value;
        StopTimeline();
        SeekTimeline(frame, refresh: false);
    }

    private void StopTimeline()
    {
        timelinePlaybackRequest++;
        timelineClock.Stop();
        StopTimelineAudio();
        if (timelinePlaying is { } session)
        {
            timelinePlaying = null;
            if (ReferenceEquals(active, session))
            {
                syncing = true;
                try { RefreshLayers(); RefreshProperties(); }
                finally { syncing = false; }
            }
        }
    }
}

internal sealed class TimelineGraph : FrameworkElement
{
    private static readonly Brush Track = Brushes.SlateGray;
    private static readonly Brush Key = Brushes.LightSteelBlue;
    private static readonly Brush CursorBrush = Brushes.DeepSkyBlue;
    private TimelineSettings settings = new();
    private int current;

    public void Refresh(TimelineSettings next, int frame)
    {
        settings = next;
        current = frame;
        InvalidateVisual();
    }

    private double start, length = 1d / 24;

    public void SetView(double offset, double duration)
    {
        start = offset;
        length = duration;
        InvalidateVisual();
    }

    private double At(int frame) => (frame / settings.FramesPerSecond - start) / length * ActualWidth;

    public int FrameAt(double x) => Math.Clamp((int)Math.Round((start + x / Math.Max(1, ActualWidth) * length) *
        settings.FramesPerSecond), 0, AnimationTimeline.FrameCount(settings) - 1);

    public int HitKey(double x)
    {
        int match = -1;
        double nearest = 11;
        for (int key = 0; key < settings.KeyFrames; key++)
        {
            double position = At(AnimationTimeline.KeyPosition(settings, key));
            double distance = Math.Abs(position - x);
            if (position < 0 || position > ActualWidth || distance >= nearest) continue;
            nearest = distance;
            match = key;
        }
        return match;
    }

    protected override void OnRender(DrawingContext context)
    {
        double width = ActualWidth;
        if (width <= 0) return;
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, ActualHeight));
        double middle = ActualHeight / 2;
        context.DrawLine(new Pen(Track, 1), new Point(0, middle), new Point(width, middle));
        int first = FrameAt(0), end = FrameAt(width);
        if (end - first <= 160)
            for (int frame = first; frame <= end; frame++)
                context.DrawLine(new Pen(Track, 1), new Point(At(frame), middle - 3), new Point(At(frame), middle + 3));
        for (int key = 0; key < settings.KeyFrames; key++)
        {
            double x = At(AnimationTimeline.KeyPosition(settings, key));
            if (x < 0 || x > width) continue;
            var diamond = new StreamGeometry();
            using (var shape = diamond.Open())
            {
                shape.BeginFigure(new Point(x, middle - 8), true, true);
                shape.LineTo(new Point(x + 7, middle), true, false);
                shape.LineTo(new Point(x, middle + 8), true, false);
                shape.LineTo(new Point(x - 7, middle), true, false);
            }
            context.DrawGeometry(AnimationTimeline.KeyPosition(settings, key) == current ? CursorBrush : Key, null, diamond);
        }
        double playhead = At(current);
        if (playhead >= 0 && playhead <= width) context.DrawLine(new Pen(CursorBrush, 2), new Point(playhead, 1), new Point(playhead, ActualHeight - 1));
    }
}
