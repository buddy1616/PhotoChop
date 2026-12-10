using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private Session? copiedAudioSession;
    private string? copiedAudioLayer;
    private AudioSample[] copiedAudioSamples = [];

    private static bool IsTimelineSampleShortcut(KeyEventArgs e) =>
        (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.C or Key.V) ||
        (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Delete);

    private void HandleTimelineSampleShortcut(object sender, KeyEventArgs e)
    {
        if (!IsTimelineSampleShortcut(e) || e.OriginalSource is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox) return;
        var row = Keyboard.FocusedElement as TimelineSampleRow ??
            sampleRows.FirstOrDefault(item => item.LayerId == audioSelectionLayer && item.Track == audioSelectionTrack) ??
            sampleRows.FirstOrDefault(item => item.LayerId == copiedAudioLayer);
        row?.KeyboardShortcut?.Invoke(e);
        e.Handled = true;
    }

    private void AddSliceAllMenu(ContextMenu menu, double cursor)
    {
        var item = new MenuItem { Header = "Slice All Tracks at Cursor",
            IsEnabled = sampleRows.Any(row => row.Samples.Any(sample => CanSlice(sample, cursor))) };
        item.Click += async (_, _) => await SliceAllTracks(cursor);
        menu.Items.Add(item);
    }

    private static bool CanSlice(AudioSample sample, double time) =>
        time > sample.Position + .000001 && time < sample.End - .000001;

    private async Task SliceAllTracks(double cursor)
    {
        if (active is not { } session || session.Engine.Current is not { } document) return;
        try
        {
            var changes = new Dictionary<string, AudioSample[]>();
            foreach (var layer in document.AllLayers().Where(layer => layer.AudioClip?.OnTimeline == true))
            {
                var samples = layer.AudioSamples;
                if (samples is null)
                {
                    double duration;
                    if (layer.Video is { } video) duration = video.Duration;
                    else if (layer.AudioData is { } audio) duration = await Task.Run(() => AudioSpectrum.Read(audio).Duration);
                    else continue;
                    samples = AudioSample.Resolve(layer, duration);
                }
                if (!samples.Any(sample => CanSlice(sample, cursor))) continue;
                var sliced = new List<AudioSample>();
                foreach (var sample in samples)
                {
                    if (!CanSlice(sample, cursor)) { sliced.Add(sample); continue; }
                    var (left, right) = sample.Slice(cursor, Format.Id());
                    sliced.Add(left);
                    sliced.Add(right);
                }
                changes.Add(layer.Id, sliced.ToArray());
            }
            if (ReferenceEquals(active, session) && ReferenceEquals(session.Engine.Current, document) && changes.Count > 0)
                Run("timeline.sliceAll", changes);
        }
        catch (Exception error) { Guard(() => throw error); }
    }

    private void HookSampleRow(TimelineSampleRow row, AudioSample[] all)
    {
        bool SameTrack() => audioSelectionLayer == row.LayerId && audioSelectionTrack == row.Track;
        row.IsSelected = id => SameTrack() && audioSelection.Contains(id);
        row.Focusable = true;

        void Select(AudioSample? sample, bool extend, bool toggle)
        {
            bool same = SameTrack();
            bool already = same && sample is not null && audioSelection.Contains(sample.Id);
            if (!same || !extend) audioSelection.Clear();
            audioSelectionLayer = row.LayerId;
            audioSelectionTrack = row.Track;
            if (sample is not null)
            {
                if (already && toggle) audioSelection.Remove(sample.Id);
                else audioSelection.Add(sample.Id);
            }
            foreach (var track in sampleRows) track.InvalidateVisual();
        }

        AudioSample[] Selected() => SameTrack() ? row.Samples.Where(sample => audioSelection.Contains(sample.Id)).ToArray() : [];
        bool Save(AudioSample[] samples) => Run("audio.samples", samples, row.LayerId);
        bool Replace(AudioSample sample) => Save(all.Select(item => item.Id == sample.Id ? sample : item).ToArray());
        void Delete()
        {
            var ids = Selected().Select(item => item.Id).ToHashSet();
            if (ids.Count > 0 && Save(all.Where(item => !ids.Contains(item.Id)).ToArray())) audioSelection.Clear();
        }

        bool CanPaste() => ReferenceEquals(copiedAudioSession, active) && copiedAudioLayer == row.LayerId && copiedAudioSamples.Length != 0;
        void Copy()
        {
            var selected = Selected().OrderBy(item => item.Position).ToArray();
            if (selected.Length == 0) return;
            copiedAudioSession = active;
            copiedAudioLayer = row.LayerId;
            copiedAudioSamples = selected;
        }
        void Paste(AudioSample? anchor, double cursor)
        {
            if (!CanPaste()) return;
            double position = anchor?.End ?? Selected().MaxBy(item => item.End)?.End ?? cursor;
            Guard(() =>
            {
                var pasted = AudioSample.Paste(copiedAudioSamples, all, row.Track, position,
                    copiedAudioSamples.Select(_ => Format.Id()).ToArray());
                if (!Save([.. all, .. pasted])) return;
                audioSelectionLayer = row.LayerId;
                audioSelectionTrack = pasted[0].Track;
                audioSelection.Clear();
                foreach (var item in pasted) audioSelection.Add(item.Id);
                foreach (var track in sampleRows) track.InvalidateVisual();
            });
        }
        row.KeyboardShortcut = e =>
        {
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) Copy();
            else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
                Paste(null, timelineSlider.Value / (displayedAudioSettings?.FramesPerSecond ?? 24));
            else if (e.Key == Key.Delete && Selected().Length != 0) Delete();
            else return;
            e.Handled = true;
        };
        row.MouseRightButtonUp += (_, e) =>
        {
            row.Focus();
            var point = e.GetPosition(row);
            var sample = row.Hit(point);
            double cursor = row.TimeAt(point.X);
            row.SetEditCursor(cursor);
            if (sample is not null && (!SameTrack() || !audioSelection.Contains(sample.Id))) Select(sample, false, false);
            var menu = new ContextMenu();
            if (sample is not null)
            {
                Item(menu, "Slice at Cursor", () => Guard(() =>
                {
                    var (left, right) = sample.Slice(cursor, Format.Id());
                    Save([.. all.Where(item => item.Id != sample.Id), left, right]);
                })).IsEnabled = CanSlice(sample, cursor);
                AddFade(true);
                AddFade(false);
                void AddFade(bool incoming)
                {
                    var original = incoming ? sample.FadeIn : sample.FadeOut;
                    Item(menu, original is null ? incoming ? "Add Fade In" : "Add Fade Out" :
                        incoming ? "Remove Fade In" : "Remove Fade Out", () =>
                    {
                        var next = original is null ? new AudioFade(Math.Min(.25, sample.Duration / 2)) : null;
                        Replace(incoming ? sample with { FadeIn = next } : sample with { FadeOut = next });
                    });
                }
            }
            AddSliceAllMenu(menu, cursor);
            if (row.MixAt is not null)
            {
                var envelopes = new MenuItem { Header = "Mix Envelopes" };
                foreach (var flag in Enum.GetValues<MixerEnvelopes>())
                {
                    var option = Item(envelopes, flag.ToString(), () => row.ToggleEnvelope(flag));
                    option.IsCheckable = true;
                    option.IsChecked = row.Envelopes.HasFlag(flag);
                }
                menu.Items.Add(envelopes);
            }
            var selected = Selected();
            Item(menu, "Copy Samples", Copy, "Ctrl+C").IsEnabled = selected.Length > 0;
            Item(menu, "Paste Samples", () => Paste(sample, cursor), "Ctrl+V").IsEnabled = CanPaste();
            var merge = new MenuItem { Header = "Merge Samples", IsEnabled = AudioSample.CanMerge(selected) };
            merge.Click += (_, _) =>
            {
                var ids = selected.Select(item => item.Id).ToHashSet();
                Save([.. all.Where(item => !ids.Contains(item.Id)), AudioSample.Merge(selected)]);
            };
            menu.Items.Add(merge);
            var remove = new MenuItem { Header = "Delete Clip", IsEnabled = selected.Length != 0, InputGestureText = "Delete" };
            remove.Click += (_, _) => Delete();
            menu.Items.Add(remove);
            menu.PlacementTarget = row;
            menu.IsOpen = true;
            menu.Closed += (_, _) => row.SetEditCursor(-1);
            e.Handled = true;
        };

        AudioSample? dragged = null, candidate = null;
        TimelineSampleRow? ghostRow = null;
        bool moved = false;
        bool? fade = null;
        Point down = default;
        bool extend = false;
        void ClearGhost()
        {
            if (ghostRow is null) return;
            ghostRow.Ghost = null;
            ghostRow.InvalidateVisual();
            ghostRow = null;
        }

        row.MouseLeftButtonDown += (_, e) =>
        {
            row.Focus();
            down = e.GetPosition(row);
            extend = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            moved = false;
            candidate = null;
            var handle = row.HitFade(down);
            dragged = handle?.Sample ?? row.Hit(down);
            fade = handle?.In;
            if (dragged is { } target && fade is { } incoming && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
            {
                var old = (incoming ? target.FadeIn : target.FadeOut)!;
                var next = old with { Taper = (AudioTaper)(((int)old.Taper + 1) % 3) };
                Replace(incoming ? target with { FadeIn = next } : target with { FadeOut = next });
                dragged = null;
            }
            else if (dragged is null) Select(null, false, false);
            else row.CaptureMouse();
            e.Handled = true;
        };
        row.MouseMove += (_, e) =>
        {
            if (dragged is not { } original || !row.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
            var point = e.GetPosition(row);
            if (!moved && (point - down).Length < 4) return;
            moved = true;
            ClearGhost();
            if (fade is { } incoming)
            {
                double time = row.TimeAt(point.X);
                double length = Math.Clamp(incoming ? time - original.Position : original.End - time,
                    Math.Min(.001, original.Duration), original.Duration);
                var edit = (incoming ? original.FadeIn : original.FadeOut)! with { Length = length };
                candidate = incoming ? original with { FadeIn = edit } : original with { FadeOut = edit };
                ghostRow = row;
            }
            else
            {
                var destination = sampleRows.FirstOrDefault(target =>
                {
                    if (target.LayerId != row.LayerId) return false;
                    var at = e.GetPosition(target);
                    return at.Y >= 0 && at.Y < target.ActualHeight;
                }) ?? row;
                double position = Math.Max(0, destination.TimeAt(e.GetPosition(destination).X) -
                    (row.TimeAt(down.X) - original.Position));
                double snapDistance = destination.VisibleDuration * 6 / Math.Max(1, destination.ActualWidth);
                var nearby = all.Where(item => item.Id != original.Id && item.Track == destination.Track)
                    .SelectMany(item => new[] { item.End, item.Position - original.Duration })
                    .Append(0).Where(edge => edge >= 0 && Math.Abs(edge - position) <= snapDistance)
                    .OrderBy(edge => Math.Abs(edge - position)).FirstOrDefault(position);
                position = nearby;
                double end = position + original.Duration;
                if (all.Any(item => item.Id != original.Id && item.Track == destination.Track &&
                    item.Position < end - .000001 && item.End > position + .000001))
                { candidate = null; return; }
                candidate = original with { Position = position, Track = destination.Track };
                ghostRow = destination;
            }
            ghostRow.Ghost = candidate;
            ghostRow.InvalidateVisual();
        };
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (!row.IsMouseCaptured) return;
            var original = dragged;
            var next = candidate;
            dragged = null;
            ClearGhost();
            row.ReleaseMouseCapture();
            if (moved && next is not null && original != next)
            {
                audioSelectionLayer = row.LayerId;
                audioSelectionTrack = next.Track;
                audioSelection.Clear();
                audioSelection.Add(next.Id);
                Replace(next);
            }
            else if (!moved && original is not null && fade is null) Select(original, extend, true);
            e.Handled = true;
        };
        row.LostMouseCapture += (_, _) => { dragged = null; ClearGhost(); };
    }
}
