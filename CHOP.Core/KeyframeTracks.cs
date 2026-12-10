namespace Chop.Core;

public enum TimelineInterpolation { Linear, Logarithmic, Exponential, Smooth, Hold }

public sealed record KeyframeTrack(string Id, string Name, TimelineSettings Settings, TimelineKeyFrame[] KeyFrames, string[] LayerIds);
public sealed record KeyframeTrackEdit(string TrackId, int Frame);
public sealed record KeyframeTrackAssignment(string? TrackId, string[] Layers);

public sealed partial record AnimationTimeline
{
    public static TimelineInterpolation InterpolationAt(TimelineSettings settings, int key) =>
        settings.Interpolation is { } modes && key >= 0 && key < modes.Length ? modes[key] : TimelineInterpolation.Linear;

    public static double Interpolate(TimelineInterpolation mode, double t) => mode switch
    {
        TimelineInterpolation.Logarithmic => Math.Log10(1 + 9 * t),
        TimelineInterpolation.Exponential => t * t,
        TimelineInterpolation.Smooth => t * t * (3 - 2 * t),
        TimelineInterpolation.Hold => t >= 1 ? 1 : 0,
        _ => t
    };

    private static Dictionary<string, LayerKeyState> EvaluateStates(TimelineSettings settings, TimelineKeyFrame[] keys, int frame)
    {
        int index = KeyAt(settings, frame);
        var states = keys[index].Layers.ToDictionary(state => state.Id);
        int start = KeyPosition(settings, index);
        if (frame <= start || index >= keys.Length - 1) return states;
        int end = KeyPosition(settings, index + 1);
        double t = Interpolate(InterpolationAt(settings, index), (frame - start) / (double)(end - start));
        if (t == 0) return states;
        foreach (var other in keys[index + 1].Layers)
            if (states.TryGetValue(other.Id, out var prior)) states[other.Id] = Tween(prior, other, t);
        return states;
    }

    internal static Document InitializeMixerKeys(Document document, AnimationTimeline timeline)
    {
        var layers = document.AllLayers().Where(layer => layer.Kind == LayerKind.Audio).ToDictionary(layer => layer.Id);
        if (!timeline.KeyFrames.Concat((timeline.Tracks ?? []).SelectMany(track => track.KeyFrames))
            .SelectMany(key => key.Layers).Any(state => state.Mix is null && layers.ContainsKey(state.Id)))
            return document;
        TimelineKeyFrame[] Initialize(TimelineKeyFrame[] keys) => keys.Select(key =>
            new TimelineKeyFrame(key.Layers.Select(state => layers.TryGetValue(state.Id, out var layer) && state.Mix is null
                ? state with { Mix = layer.AudioMix ?? DefaultMix, TrackMixes = layer.AudioTrackMixes ?? EmptyTrackMixes }
                : state).ToArray())).ToArray();
        return document with { Timeline = timeline with
        {
            KeyFrames = Initialize(timeline.KeyFrames),
            Tracks = timeline.Tracks?.Select(track => track with { KeyFrames = Initialize(track.KeyFrames) }).ToArray()
        }};
    }

    internal static Document ApplyMixToAllKeys(Document document, Layer original, AudioMixEdit edit)
    {
        if (document.Timeline is not { } timeline) return document;
        bool rowEdit = edit.Track is not null;
        var before = (edit.Track is { } track ? original.AudioTrackMixes?.GetValueOrDefault(track) : original.AudioMix) ?? DefaultMix;
        var requested = edit.Mix;
        AudioMix Apply(AudioMix prior) => prior with
        {
            Volume = requested.Volume == before.Volume ? prior.Volume : requested.Volume,
            Pan = requested.Pan == before.Pan ? prior.Pan : requested.Pan,
            BassDb = requested.BassDb == before.BassDb ? prior.BassDb : requested.BassDb,
            MidDb = requested.MidDb == before.MidDb ? prior.MidDb : requested.MidDb,
            TrebleDb = requested.TrebleDb == before.TrebleDb ? prior.TrebleDb : requested.TrebleDb,
            Mute = rowEdit && requested.Mute != before.Mute ? requested.Mute : prior.Mute,
            Solo = rowEdit && requested.Solo != before.Solo ? requested.Solo : prior.Solo
        };
        TimelineKeyFrame[] Update(TimelineKeyFrame[] frames) => frames.Select(frame => new TimelineKeyFrame(
            frame.Layers.Select(state =>
            {
                if (state.Id != original.Id) return state;
                if (edit.Track is not { } row) return state with { Mix = Apply(state.Mix ?? before) };
                var mixes = new Dictionary<int, AudioMix>(state.TrackMixes ?? original.AudioTrackMixes ?? []);
                mixes[row] = Apply(mixes.GetValueOrDefault(row) ?? DefaultMix);
                return state with { TrackMixes = mixes };
            }).ToArray())).ToArray();

        var assigned = timeline.Tracks?.FirstOrDefault(track => track.LayerIds.Contains(original.Id));
        return document with { Timeline = assigned is null ? timeline with { KeyFrames = Update(timeline.KeyFrames) } :
            timeline with { Tracks = timeline.Tracks!.Select(track => track.Id == assigned.Id
                ? track with { KeyFrames = Update(track.KeyFrames) } : track).ToArray() } };
    }

    public static IEnumerable<Layer> LayersOnTrack(Document document, string trackId)
    {
        var tracks = document.Timeline?.Tracks ?? [];
        if (trackId.Length == 0)
        {
            var assigned = tracks.SelectMany(track => track.LayerIds).ToHashSet();
            return document.AllLayers().Where(layer => !assigned.Contains(layer.Id));
        }
        var members = tracks.FirstOrDefault(track => track.Id == trackId)?.LayerIds.ToHashSet() ?? [];
        return document.AllLayers().Where(layer => members.Contains(layer.Id));
    }

    private static AudioMix? TweenMix(AudioMix? a, AudioMix? b, double t)
    {
        if (a == b) return a;
        var initialMix = a ?? new();
        var to = b ?? new();
        return initialMix with
        {
            Volume = initialMix.Volume + (to.Volume - initialMix.Volume) * t,
            Pan = initialMix.Pan + (to.Pan - initialMix.Pan) * t
        };
    }

    private static Dictionary<int, AudioMix>? TweenTrackMixes(Dictionary<int, AudioMix>? a, Dictionary<int, AudioMix>? b, double t)
    {
        if (ReferenceEquals(a, b)) return a;
        return (a?.Keys ?? Enumerable.Empty<int>()).Union(b?.Keys ?? Enumerable.Empty<int>()).ToDictionary(id => id,
            id => TweenMix(a?.GetValueOrDefault(id), b?.GetValueOrDefault(id), t) ?? new AudioMix());
    }

    public static AudioMix AudioMixAt(Document document, Layer layer, int audioTrack, double seconds)
    {
        var original = layer.AudioMix ?? new();
        var row = layer.AudioTrackMixes?.GetValueOrDefault(audioTrack) ?? new();
        if (document.Timeline is not { } timeline) return original.WithTrack(row);
        var track = timeline.Tracks?.FirstOrDefault(item => item.LayerIds.Contains(layer.Id));
        var settings = track?.Settings ?? timeline.Settings;
        var keys = track?.KeyFrames ?? timeline.KeyFrames;
        double position = Math.Clamp(seconds * settings.FramesPerSecond, 0, FrameCount(settings) - 1);
        int i = KeyAt(settings, (int)position);
        var a = keys[i].Layers.FirstOrDefault(state => state.Id == layer.Id);
        if (a is null) return original.WithTrack(row);
        var first = a.Mix ?? original;
        var firstRow = a.TrackMixes is null ? row : a.TrackMixes.GetValueOrDefault(audioTrack) ?? new();
        if (i == keys.Length - 1 || position == KeyPosition(settings, i)) return first.WithTrack(firstRow);
        var b = keys[i + 1].Layers.FirstOrDefault(state => state.Id == layer.Id);
        if (b is null) return first.WithTrack(firstRow);
        int start = KeyPosition(settings, i), end = KeyPosition(settings, i + 1);
        double t = Interpolate(InterpolationAt(settings, i), (position - start) / (end - start));
        return TweenMix(first, b.Mix ?? original, t)!.WithTrack(TweenMix(firstRow,
            b.TrackMixes is null ? row : b.TrackMixes.GetValueOrDefault(audioTrack) ?? new AudioMix(), t)!);
    }

    internal static Document AddTrack(Document doc, string id, string name)
    {
        var timeline = doc.Timeline ?? new(new(), [Capture(doc)]);
        if (!Format.ValidId(id) || string.IsNullOrWhiteSpace(name) || name.Length > 128 ||
            (timeline.Tracks?.Length ?? 0) >= 64 || timeline.Tracks?.Any(track => track.Id == id) == true)
            throw new InvalidDataException("Enter a unique track ID and a name.");
        var global = timeline.Settings;
        int duration = FrameCount(global);
        if (duration < 2)
        {
            global = EvenlySpaced(global.KeyFrames, global.FramesPerSecond, 2, global.Loop);
            timeline = timeline with { Settings = global };
            duration = 2;
        }
        var track = new KeyframeTrack(id, name, EvenlySpaced(2, global.FramesPerSecond, duration, global.Loop),
            [new([]), new([])], []);
        return doc with { Timeline = timeline with { Tracks = [.. timeline.Tracks ?? [], track] } };
    }

    internal static Document AssignTrack(Document doc, KeyframeTrackAssignment assignment)
    {
        if (doc.Timeline is not { } timeline) throw new InvalidDataException("Add a keyframe track first.");
        var tracks = timeline.Tracks ?? [];
        if (assignment.TrackId is { } id && !tracks.Any(track => track.Id == id))
            throw new InvalidDataException("Choose an existing keyframe track.");
        var ids = assignment.Layers.ToHashSet();
        if (ids.Count == 0 || ids.Except(doc.AllLayers().Select(layer => layer.Id)).Any())
            throw new InvalidDataException("Select existing layers.");
        LayerKeyState[] AssignedAt(int frame) => Capture(AtFrameCore(doc, timeline, frame)).Layers
            .Where(state => ids.Contains(state.Id)).ToArray();
        TimelineKeyFrame[] ReplaceStates(TimelineSettings settings, TimelineKeyFrame[] keys, bool add) =>
            keys.Select((key, i) => new TimelineKeyFrame([.. key.Layers.Where(state => !ids.Contains(state.Id)),
                .. (add ? AssignedAt(KeyPosition(settings, i)) : [])])).ToArray();
        var updated = tracks.Select(track =>
        {
            bool add = track.Id == assignment.TrackId;
            var members = track.LayerIds.Where(layerId => !ids.Contains(layerId)).Concat(add ? ids : []).ToArray();
            return track with { LayerIds = members, KeyFrames = ReplaceStates(track.Settings, track.KeyFrames, add) };
        }).ToArray();
        return doc with { Timeline = timeline with
        {
            Tracks = updated,
            KeyFrames = assignment.TrackId is null ? ReplaceStates(timeline.Settings, timeline.KeyFrames, true) : timeline.KeyFrames
        }};
    }

    internal static Document EditTrackKey(Document doc, KeyframeTrackEdit edit, bool insert)
    {
        return UpdateTrack(doc, edit.TrackId, track =>
        {
            var isolated = doc with { Timeline = new(track.Settings, track.KeyFrames) };
            var changed = EditKey(isolated, edit.Frame, insert).Timeline!;
            var members = track.LayerIds.ToHashSet();
            return track with { Settings = changed.Settings, KeyFrames = changed.KeyFrames.Select(key =>
                new TimelineKeyFrame(key.Layers.Where(state => members.Contains(state.Id)).ToArray())).ToArray() };
        });
    }

    internal static Document CycleInterpolation(Document doc, KeyframeTrackEdit edit)
    {
        var timeline = doc.Timeline ?? throw new InvalidDataException("Add keyframes first.");
        TimelineSettings Cycle(TimelineSettings settings)
        {
            int key = KeyAt(settings, edit.Frame);
            if (edit.Frame < KeyPosition(settings, 0) || key >= settings.KeyFrames - 1) return settings;
            var modes = Enumerable.Range(0, settings.KeyFrames - 1).Select(i => InterpolationAt(settings, i)).ToArray();
            modes[key] = (TimelineInterpolation)(((int)modes[key] + 1) % Enum.GetValues<TimelineInterpolation>().Length);
            return settings with { Interpolation = modes };
        }
        return edit.TrackId == "" ? doc with { Timeline = timeline with { Settings = Cycle(timeline.Settings) } }
            : UpdateTrack(doc, edit.TrackId, track => track with { Settings = Cycle(track.Settings) });
    }

    internal static Document ConfigureTrack(Document doc, string id, TimelineSettings settings) => UpdateTrack(doc, id, track =>
    {
        ValidateSettings(settings);
        var master = doc.Timeline!.Settings;
        if (FrameCount(settings) != FrameCount(master) || settings.FramesPerSecond != master.FramesPerSecond)
            throw new InvalidDataException("Keyframe tracks share the global duration and frame rate.");
        var states = Enumerable.Range(0, settings.KeyFrames).Select(i =>
            new TimelineKeyFrame(EvaluateStates(track.Settings, track.KeyFrames, KeyPosition(settings, i)).Values.ToArray())).ToArray();
        var modes = Enumerable.Range(0, settings.KeyFrames - 1).Select(i =>
            InterpolationAt(track.Settings, KeyAt(track.Settings, KeyPosition(settings, i)))).ToArray();
        return track with { Settings = settings with { Interpolation = modes }, KeyFrames = states };
    });

    internal static Document RemoveTrack(Document doc, string id)
    {
        var timeline = doc.Timeline ?? throw new InvalidDataException("Choose an existing keyframe track.");
        var track = (timeline.Tracks ?? []).FirstOrDefault(item => item.Id == id)
            ?? throw new InvalidDataException("Choose an existing keyframe track.");
        if (track.LayerIds.Length != 0)
        {
            var existing = doc.AllLayers().Select(layer => layer.Id).ToHashSet();
            var members = track.LayerIds.Where(existing.Contains).ToArray();
            if (members.Length != 0) doc = AssignTrack(doc, new(null, members));
        }
        timeline = doc.Timeline!;
        return doc with { Timeline = timeline with { Tracks = timeline.Tracks!.Where(item => item.Id != id).ToArray() } };
    }

    private static Document UpdateTrack(Document doc, string id, Func<KeyframeTrack, KeyframeTrack> update)
    {
        if (doc.Timeline is not { Tracks: { } tracks } timeline || !tracks.Any(track => track.Id == id))
            throw new InvalidDataException("Choose an existing keyframe track.");
        return doc with { Timeline = timeline with { Tracks = tracks.Select(track => track.Id == id ? update(track) : track).ToArray() } };
    }

    private static Document RecordTracks(Document doc, int frame)
    {
        if (doc.Timeline is not { Tracks.Length: > 0 } timeline) return doc;
        var states = Capture(doc).Layers.ToDictionary(state => state.Id);
        var tracks = timeline.Tracks.Select(track =>
        {
            var members = track.LayerIds.Where(states.ContainsKey).ToArray();
            int index = KeyAt(track.Settings, frame);
            var keys = track.KeyFrames.Select((key, i) =>
            {
                var next = members.Select(id => states[id]).ToArray();
                if (i != index)
                {
                    var previous = key.Layers.ToDictionary(state => state.Id);
                    next = next.Select(state => previous.TryGetValue(state.Id, out var old) ? old with
                    {
                        Effects = state.Effects.ToDictionary(effect => effect.Key, effect => old.Effects.GetValueOrDefault(effect.Key, effect.Value))
                    } : state).ToArray();
                }
                return key.Layers.Length == next.Length && key.Layers.Zip(next, SameState).All(equal => equal) ? key : new TimelineKeyFrame(next);
            }).ToArray();
            return members.Length == track.LayerIds.Length && keys.SequenceEqual(track.KeyFrames, ReferenceEqualityComparer.Instance)
                ? track : track with { LayerIds = members, KeyFrames = keys };
        }).ToArray();
        return tracks.SequenceEqual(timeline.Tracks, ReferenceEqualityComparer.Instance) ? doc : doc with { Timeline = timeline with { Tracks = tracks } };
    }

    private static KeyframeTrack[]? RetimedTracks(AnimationTimeline? timeline, TimelineSettings settings)
    {
        return timeline?.Tracks?.Select(track =>
        {
            int before = FrameCount(track.Settings), after = FrameCount(settings);
            var positions = Enumerable.Range(0, track.KeyFrames.Length)
                .Select(i => (Frame: (int)Math.Round(KeyPosition(track.Settings, i) * (after - 1d) / Math.Max(1, before - 1)), Index: i))
                .DistinctBy(item => item.Frame).ToArray();
            return track with
            {
                Settings = new(positions.Length, 0, settings.FramesPerSecond, settings.Loop, positions.Select(item => item.Frame).ToArray(),
                    after, positions.SkipLast(1).Select(item => InterpolationAt(track.Settings, item.Index)).ToArray()),
                KeyFrames = positions.Select(item => track.KeyFrames[item.Index]).ToArray()
            };
        }).ToArray();
    }

    private static void ValidateTracks(AnimationTimeline timeline)
    {
        var ids = new HashSet<string>();
        var members = new HashSet<string>();
        if (timeline.Tracks is { Length: > 64 }) throw new InvalidDataException("Too many keyframe tracks.");
        foreach (var track in timeline.Tracks ?? [])
        {
            if (track is null || !Format.ValidId(track.Id) || !ids.Add(track.Id) || string.IsNullOrWhiteSpace(track.Name) ||
                track.Name.Length > 128 || track.Settings is null || track.KeyFrames is null || track.LayerIds is null ||
                track.KeyFrames.Length != track.Settings.KeyFrames ||
                FrameCount(track.Settings) != FrameCount(timeline.Settings) ||
                track.LayerIds.Any(id => !Format.ValidId(id) || !members.Add(id)))
                throw new InvalidDataException("Invalid keyframe track.");
            ValidateSettings(track.Settings);
            var assigned = track.LayerIds.ToHashSet();
            if (track.KeyFrames.Any(key => key?.Layers is null || key.Layers.Any(state => state is null || !assigned.Contains(state.Id))))
                throw new InvalidDataException("Invalid keyframe track assignment.");
        }
    }
}
