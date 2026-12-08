using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock.Layout;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private const string TimelinePaneName = "Timeline";
    private readonly TextBox timelineKeys = new() { Width = 60 };
    private readonly TextBox timelineTransitions = new() { Width = 60 };
    private readonly TextBox timelineDuration = new() { Width = 68 };
    private readonly ComboBox timelineDurationUnit = new() { ItemsSource = new[] { "Seconds", "Minutes" }, SelectedIndex = 0 };
    private readonly TextBox timelineFps = new() { Width = 60 };
    private readonly CheckBox timelineLoop = new() { Content = "Loop", VerticalAlignment = VerticalAlignment.Center };
    private readonly Slider timelineSlider = new() { Minimum = 0, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly TextBlock timelinePosition = new();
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
        Field("Transition frames", timelineTransitions);
        Field("FPS", timelineFps);
        settings.Children.Add(Button("Apply", ConfigureTimeline));
        Field("Duration", timelineDuration);
        settings.Children.Add(timelineDurationUnit);
        settings.Children.Add(Button("Set Duration", SetTimelineDuration));
        timelineDurationUnit.SelectionChanged += (_, _) => UpdateDurationField(active?.Engine.Current?.Timeline?.Settings ?? new());
        panel.Children.Add(settings);
        timelineGraph.Margin = new Thickness(120, 0, 0, 0);
        timelineSlider.Margin = new Thickness(120, 0, 0, 0);
        panel.Children.Add(timelineGraph);
        panel.Children.Add(timelineSlider);
        var playback = new WrapPanel();
        playback.Children.Add(Button("|<", () => JumpTimeline(false), "First frame"));
        playback.Children.Add(Button("Play", PlayTimeline));
        playback.Children.Add(Button("Stop", StopTimeline));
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
            if (timelineGraph.ActualWidth <= 0 || !timelineSlider.IsEnabled) return;
            timelineSlider.Value = Math.Round(Math.Clamp((e.GetPosition(timelineGraph).X - 5) /
                Math.Max(1, timelineGraph.ActualWidth - 10), 0, 1) * timelineSlider.Maximum);
        };
        timelineClock.Tick += (_, _) => AdvanceTimeline();
        var dock = new DockPanel();
        DockPanel.SetDock(panel, System.Windows.Controls.Dock.Top);
        dock.Children.Add(panel);
        dock.Children.Add(new ScrollViewer { Content = timelineAudioTracks, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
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
            var bottom = new LayoutAnchorablePane { DockHeight = new GridLength(226), DockMinHeight = 135 };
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

    private void ConfigureTimeline()
    {
        if (active?.Engine.Current is not { } doc) return;
        Guard(() =>
        {
            var settings = new TimelineSettings(int.Parse(timelineKeys.Text, CultureInfo.CurrentCulture),
                int.Parse(timelineTransitions.Text, CultureInfo.CurrentCulture), double.Parse(timelineFps.Text, CultureInfo.CurrentCulture), timelineLoop.IsChecked == true);
            AnimationTimeline.ValidateSettings(settings);
            if (settings.KeyFrames < (doc.Timeline?.Settings.KeyFrames ?? 1) && !Confirm("Remove the keyframes beyond the new count?")) return;
            StopTimeline();
            Run("timeline.configure", settings);
        });
    }

    private double DurationUnitScale => timelineDurationUnit.SelectedIndex == 1 ? 60 : 1;

    private void SetTimelineDuration()
    {
        if (active?.Engine.Current is null) return;
        Guard(() => Run("timeline.duration",
            double.Parse(timelineDuration.Text, CultureInfo.CurrentCulture) * DurationUnitScale));
    }

    private void UpdateDurationField(TimelineSettings settings) =>
        timelineDuration.Text = (AnimationTimeline.FrameCount(settings) / settings.FramesPerSecond / DurationUnitScale)
            .ToString("0.######", CultureInfo.CurrentCulture);

    private void RefreshTimeline()
    {
        var settings = active?.Engine.Current?.Timeline?.Settings ?? new();
        int stride = settings.TransitionFrames + 1;
        int frame = active?.TimelineTween is null ? (active?.Engine.KeyFrame ?? 0) * stride : active.TimelineDisplayFrame;
        updatingTimeline = true;
        try
        {
            if (!ReferenceEquals(lastTimelineSession, active) || settings != lastTimelineSettings)
            {
                timelineKeys.Text = settings.KeyFrames.ToString(CultureInfo.CurrentCulture);
                timelineTransitions.Text = settings.TransitionFrames.ToString(CultureInfo.CurrentCulture);
                timelineFps.Text = settings.FramesPerSecond.ToString(CultureInfo.CurrentCulture);
                UpdateDurationField(settings);
                lastTimelineSettings = settings;
                lastTimelineSession = active;
            }
            timelineLoop.IsChecked = settings.Loop;
            int total = AnimationTimeline.FrameCount(settings);
            timelineSlider.IsEnabled = active is not null && total > 1;
            timelineSlider.Maximum = total - 1;
            timelineSlider.Value = frame;
            timelinePosition.Text = active is null ? "" : frame % stride == 0
                ? $"Frame {frame + 1} / {total}  ·  Keyframe {frame / stride + 1}"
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
        int stride = settings.TransitionFrames + 1;
        int key = frame / stride;
        if (session.Engine.KeyFrame != key) session.Engine.SeekKeyFrame(key);
        session.TimelineDisplayFrame = frame;
        var keyed = session.Engine.Current!;
        var rendered = frame % stride == 0
            ? AnimationTimeline.WithAudioTime(keyed, frame / settings.FramesPerSecond)
            : AnimationTimeline.AtFrame(doc, frame);
        session.TimelineTween = frame % stride == 0 && ReferenceEquals(keyed, rendered) ? null : rendered;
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
        return session.Engine.KeyFrame * (settings.TransitionFrames + 1) / settings.FramesPerSecond;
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

    protected override void OnRender(DrawingContext context)
    {
        double width = ActualWidth;
        if (width <= 0) return;
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, ActualHeight));
        double middle = ActualHeight / 2;
        context.DrawLine(new Pen(Track, 1), new Point(0, middle), new Point(width, middle));
        int stride = settings.TransitionFrames + 1;
        int frames = AnimationTimeline.FrameCount(settings);
        double At(double frame) => 5 + frame / Math.Max(1, frames - 1) * Math.Max(0, width - 10);
        if (frames <= 160)
            for (int frame = 1; frame < frames; frame++)
                if (frame % stride != 0)
                    context.DrawLine(new Pen(Track, 1), new Point(At(frame), middle - 3), new Point(At(frame), middle + 3));
        for (int key = 0; key < settings.KeyFrames; key++)
        {
            double x = At(key * stride);
            var diamond = new StreamGeometry();
            using (var shape = diamond.Open())
            {
                shape.BeginFigure(new Point(x, middle - 5), true, true);
                shape.LineTo(new Point(x + 4, middle), true, false);
                shape.LineTo(new Point(x, middle + 5), true, false);
                shape.LineTo(new Point(x - 4, middle), true, false);
            }
            context.DrawGeometry(Key, null, diamond);
        }
        double playhead = At(current);
        context.DrawLine(new Pen(CursorBrush, 2), new Point(playhead, 1), new Point(playhead, ActualHeight - 1));
    }
}
