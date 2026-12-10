namespace Chop.Core;

public sealed record TimelineSettings(int KeyFrames = 1, int TransitionFrames = 0, double FramesPerSecond = 24, bool Loop = false, int[]? KeyPositions = null, int? TotalFrames = null, TimelineInterpolation[]? Interpolation = null);

public sealed record LayerKeyState(string Id, bool Visible, double Opacity, double FillOpacity, bool TransformsEnabled,
    Transform Transform, Placement Placement, Projective? ImagePlacement, PuppetJoint? Joint, Dictionary<string, bool> Effects, string? Variant = null, PuppetMesh? Mesh = null, double? AudioTime = null, AudioMix? Mix = null, Dictionary<int, AudioMix>? TrackMixes = null);

public sealed record TimelineKeyFrame(LayerKeyState[] Layers);

public sealed partial record AnimationTimeline(TimelineSettings Settings, TimelineKeyFrame[] KeyFrames, KeyframeTrack[]? Tracks = null)
{
    public static int FrameCount(TimelineSettings settings) => settings.TotalFrames ?? 1 + (settings.KeyFrames - 1) * (settings.TransitionFrames + 1);

    public static TimelineSettings EvenlySpaced(int keys, double fps, double frames, bool loop)
    {
        if (keys is < 1 or > 1000 || !double.IsFinite(frames) || frames < keys || frames > 1_000_000 || frames != Math.Truncate(frames))
            throw new InvalidDataException("Choose a whole frame count at least as large as the number of keyframes.");
        int count = (int)frames;
        var positions = Enumerable.Range(0, keys).Select(index => keys == 1 ? 0
            : (int)Math.Round((double)index * (count - 1) / (keys - 1), MidpointRounding.AwayFromZero)).ToArray();
        var settings = new TimelineSettings(keys, 0, fps, loop, positions, count);
        ValidateSettings(settings);
        return settings;
    }

    public static int KeyPosition(TimelineSettings settings, int key) =>
        settings.KeyPositions?[key] ?? key * (settings.TransitionFrames + 1);

    public static int KeyAt(TimelineSettings settings, int frame)
    {
        if (settings.KeyPositions is not { } positions)
            return Math.Clamp(frame / (settings.TransitionFrames + 1), 0, settings.KeyFrames - 1);
        int index = Array.BinarySearch(positions, frame);
        return index >= 0 ? index : Math.Max(0, ~index - 1);
    }

    internal static Document EditKey(Document doc, int frame, bool insert)
    {
        var timeline = doc.Timeline ?? new(new(), [Capture(doc)]);
        var settings = timeline.Settings;
        int total = FrameCount(settings);
        if (frame < 0 || frame >= total) throw new InvalidDataException("Choose a frame on the timeline.");
        var positions = Enumerable.Range(0, settings.KeyFrames).Select(key => KeyPosition(settings, key)).ToList();
        var keys = timeline.KeyFrames.ToList();
        int index = positions.BinarySearch(frame);
        if (insert)
        {
            if (index >= 0) return doc;
            var state = Capture(AtFrameCore(doc, timeline, frame));
            positions.Insert(~index, frame);
            keys.Insert(~index, state);
        }
        else
        {
            if (index < 0) throw new InvalidDataException("Choose a keyframe to delete.");
            if (keys.Count == 1) throw new InvalidDataException("Keep at least one keyframe.");
            positions.RemoveAt(index);
            keys.RemoveAt(index);
        }
        var updated = settings with { KeyFrames = keys.Count, KeyPositions = positions.ToArray(), TotalFrames = total,
            Interpolation = positions.Take(keys.Count - 1).Select(position => InterpolationAt(settings, KeyAt(settings, position))).ToArray() };
        ValidateSettings(updated);
        return doc with { Timeline = timeline with { Settings = updated, KeyFrames = keys.ToArray() } };
    }

    public static TimelineSettings WithDuration(TimelineSettings settings, double seconds)
    {
        ValidateSettings(settings);
        if (!double.IsFinite(seconds) || seconds <= 0)
            throw new InvalidDataException("Enter a positive duration in seconds.");
        if (settings.KeyPositions is not null)
        {
            var retimed = settings with { FramesPerSecond = FrameCount(settings) / seconds };
            ValidateSettings(retimed);
            return retimed;
        }
        int intervals = Math.Max(1, settings.KeyFrames - 1);
        int keys = Math.Max(2, settings.KeyFrames);
        double minimum = Math.Max(1, Math.Ceiling((seconds - 1) / intervals));
        double maximum = Math.Min(1001, Math.Floor((seconds * 240 - 1) / intervals));
        if (minimum > maximum)
            throw new InvalidDataException("That duration cannot be represented with the current keyframe count. Adjust the keyframe count first.");
        int stride = (int)Math.Clamp(Math.Round((seconds * settings.FramesPerSecond - 1) / intervals), minimum, maximum);
        double fps = (1 + intervals * stride) / seconds;
        var result = settings with { KeyFrames = keys, TransitionFrames = stride - 1, FramesPerSecond = fps };
        ValidateSettings(result);
        return result;
    }

    private static readonly AudioMix DefaultMix = new();
    private static readonly Dictionary<int, AudioMix> EmptyTrackMixes = [];

    public static TimelineKeyFrame Capture(Document doc) => new(doc.AllLayers().Select(layer => new LayerKeyState(
        layer.Id, layer.Visible, layer.Opacity, layer.FillOpacity, layer.TransformsEnabled, layer.Transform, layer.Placement,
        layer.ImagePlacement, layer.PuppetPart?.Joint, layer.Effects.ToDictionary(effect => effect.Id, effect => effect.Enabled), layer.PuppetPart?.ActiveVariant, layer.PuppetPart?.Mesh, layer.Kind is LayerKind.Audio or LayerKind.Video ? layer.AudioTime : null, layer.Kind == LayerKind.Audio ? layer.AudioMix ?? DefaultMix : null,
        layer.Kind == LayerKind.Audio ? layer.AudioTrackMixes ?? EmptyTrackMixes : null)).ToArray());

    public static void ValidateSettings(TimelineSettings settings)
    {
        if (settings.KeyFrames is < 1 or > 1000 || settings.TransitionFrames is < 0 or > 1000 ||
            !double.IsFinite(settings.FramesPerSecond) || settings.FramesPerSecond is < 1 or > 240)
            throw new InvalidDataException("Use 1–1000 keyframes, 0–1000 transition frames, and 1–240 FPS.");
        if (settings.Interpolation is { } modes && (modes.Length != settings.KeyFrames - 1 || modes.Any(mode => !Enum.IsDefined(mode))))
            throw new InvalidDataException("Invalid timeline interpolation.");
        if (settings.KeyPositions is { } positions)
        {
            if (settings.TotalFrames is not (>= 1 and <= 1_000_000) || positions.Length != settings.KeyFrames ||
                positions.Any(frame => frame < 0 || frame >= settings.TotalFrames) ||
                positions.Zip(positions.Skip(1)).Any(pair => pair.First >= pair.Second))
                throw new InvalidDataException("Invalid timeline keyframe positions.");
        }
        else if (settings.TotalFrames is not null) throw new InvalidDataException("Explicit duration requires keyframe positions.");
    }

    internal static void Validate(AnimationTimeline timeline)
    {
        if (timeline.Settings is null || timeline.KeyFrames is null) throw new InvalidDataException("Invalid timeline.");
        ValidateSettings(timeline.Settings);
        if (timeline.KeyFrames.Length != timeline.Settings.KeyFrames) throw new InvalidDataException("Invalid keyframe count.");
        ValidateTracks(timeline);
        foreach (var frame in timeline.KeyFrames.Concat((timeline.Tracks ?? []).SelectMany(track => track.KeyFrames)))
        {
            if (frame?.Layers is null) throw new InvalidDataException("Invalid keyframe.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var state in frame.Layers)
            {
                if (state is null || !Format.ValidId(state.Id) || !ids.Add(state.Id) || state.Effects is null ||
                    state.Effects.Keys.Any(id => !Format.ValidId(id)) || state.Transform is null || state.Placement is null ||
                    !double.IsFinite(state.Opacity) || state.Opacity is < 0 or > 1 ||
                    state.AudioTime is { } audioTime && (!double.IsFinite(audioTime) || audioTime < 0) ||
                    !double.IsFinite(state.FillOpacity) || state.FillOpacity is < 0 or > 1)
                    throw new InvalidDataException("Invalid layer state in keyframe.");
                state.Transform.NativeMatrix().Inverse();
                state.Transform.Warp?.Inverse();
                state.ImagePlacement?.Inverse();
                new Projective(state.Placement.ScaleX, 0, state.Placement.X, 0, state.Placement.ScaleY, state.Placement.Y).Inverse();
                state.Mesh?.Validate();
                state.Mix?.Validate();
                foreach (var (track, mix) in state.TrackMixes ?? [])
                {
                    if (track is < 0 or > 4095 || mix is null) throw new InvalidDataException("Invalid keyframed mixer track.");
                    mix.Validate();
                }
                if (state.Joint is { } joint) PuppetRig.Validate(new(Local: joint));
            }
        }
    }

    internal static Document Configure(Document doc, TimelineSettings settings, int current)
    {
        ValidateSettings(settings);
        var old = doc.Timeline;
        if (old?.Settings == settings) return doc;
        var source = old?.KeyFrames ?? [Capture(doc)];
        var frames = Enumerable.Range(0, settings.KeyFrames).Select(i => i < source.Length ? source[i] : source[Math.Clamp(current, 0, source.Length - 1)]).ToArray();
        return doc with { Timeline = new(settings, frames, RetimedTracks(old, settings)) };
    }

    internal static Document Record(Document doc, int key, int? frame = null)
    {
        doc = RecordGlobal(doc, key);
        return RecordTracks(doc, frame ?? KeyPosition(doc.Timeline?.Settings ?? new(), key));
    }

    private static Document RecordGlobal(Document doc, int key)
    {
        if (doc.Timeline is not { } timeline) return doc;
        var captured = Capture(doc);
        var current = timeline.KeyFrames[key].Layers;
        if (captured.Layers.Length == current.Length && captured.Layers.Zip(current, SameTracks).All(equal => equal))
        {
            if (captured.Layers.Zip(current, SameState).All(equal => equal)) return doc;
            var updated = (TimelineKeyFrame[])timeline.KeyFrames.Clone();
            updated[key] = captured;
            return doc with { Timeline = timeline with { KeyFrames = updated } };
        }
        var layerIds = captured.Layers.Select(state => state.Id).ToHashSet(StringComparer.Ordinal);
        var frames = timeline.KeyFrames.Select((frame, index) =>
        {
            var old = frame.Layers.ToDictionary(state => state.Id);
            var states = captured.Layers.Select(state =>
            {
                if (!old.TryGetValue(state.Id, out var prior)) return state;
                if (index != key)
                {
                    var effects = state.Effects.ToDictionary(item => item.Key, item => prior.Effects.GetValueOrDefault(item.Key, item.Value));
                    string? variant = prior.Variant is { } id && layerIds.Contains(id) ? id : state.Variant;
                    state = prior with { Effects = effects, Variant = variant };
                }
                return SameState(state, prior) ? prior : state;
            });
            var items = states.ToArray();
            return items.SequenceEqual(frame.Layers, ReferenceEqualityComparer.Instance) ? frame : new TimelineKeyFrame(items);
        }).ToArray();
        return frames.SequenceEqual(timeline.KeyFrames, ReferenceEqualityComparer.Instance) ? doc
            : doc with { Timeline = timeline with { KeyFrames = frames } };
    }

    private static bool SameTracks(LayerKeyState left, LayerKeyState right) =>
        left.Id == right.Id && left.Effects.Count == right.Effects.Count && left.Effects.Keys.All(right.Effects.ContainsKey);

    private static bool SameState(LayerKeyState left, LayerKeyState right) =>
        (left with { Effects = right.Effects }) == right && left.Effects.Count == right.Effects.Count &&
        left.Effects.All(effect => right.Effects.TryGetValue(effect.Key, out bool value) && value == effect.Value);

    public static Document AtKeyFrame(Document doc, int key)
    {
        if (doc.Timeline is not { } timeline)
            return key == 0 ? doc : throw new InvalidDataException("Choose an existing keyframe.");
        if ((uint)key >= timeline.KeyFrames.Length) throw new InvalidDataException("Choose an existing keyframe.");
        return AtEditingFrame(doc, key, KeyPosition(timeline.Settings, key));
    }

    public static Document AtFrame(Document doc, int frame, bool? loopEmitters = null)
    {
        if (doc.Timeline is not { } timeline)
            return frame == 0 ? WithAudioTime(doc, 0, animateEmitters: true) : throw new InvalidDataException("Choose an existing frame.");
        if (frame < 0 || frame >= FrameCount(timeline.Settings)) throw new InvalidDataException("Choose an existing frame.");
        var rendered = WithAudioTime(AtFrameCore(doc, timeline, frame), frame / timeline.Settings.FramesPerSecond, animateEmitters: true);
        return rendered.AnimateEmitters && (loopEmitters ?? timeline.Settings.Loop)
            ? rendered with { EmitterLoopSeconds = FrameCount(timeline.Settings) / timeline.Settings.FramesPerSecond } : rendered;
    }

    private static Document AtFrameCore(Document doc, AnimationTimeline timeline, int frame)
    {
        if (timeline.Tracks is not { Length: > 0 })
        {
            var settings = timeline.Settings;
            int key = KeyAt(settings, frame);
            int start = KeyPosition(settings, key);
            if (frame <= start || key == timeline.KeyFrames.Length - 1)
                return Materialize(doc, timeline.KeyFrames[key], null, 0);
            int end = KeyPosition(settings, key + 1);
            return Materialize(doc, timeline.KeyFrames[key], timeline.KeyFrames[key + 1],
                Interpolate(InterpolationAt(settings, key), (frame - start) / (double)(end - start)));
        }
        var evaluated = EvaluateStates(timeline.Settings, timeline.KeyFrames, frame);
        foreach (var track in timeline.Tracks ?? [])
            foreach (var state in EvaluateStates(track.Settings, track.KeyFrames, frame))
                evaluated[state.Key] = state.Value;
        return Materialize(doc, new(evaluated.Values.ToArray()), null, 0);
    }

    public static Document AtEditingFrame(Document doc, int key, int frame)
    {
        if (doc.Timeline is not { } timeline) return doc;
        if (timeline.Tracks is not { Length: > 0 }) return Materialize(doc, timeline.KeyFrames[key], null, 0);
        var states = timeline.KeyFrames[key].Layers.ToDictionary(state => state.Id);
        foreach (var track in timeline.Tracks ?? [])
            foreach (var state in track.KeyFrames[KeyAt(track.Settings, frame)].Layers)
                states[state.Id] = state;
        return Materialize(doc, new(states.Values.ToArray()), null, 0);
    }

    public static Document WithAudioTime(Document doc, double seconds, bool animateEmitters = false)
    {
        bool animatedEmitter = false;
        var sources = doc.AutoMatrixLinks.Where(link => link.Enabled).Select(link => link.Source.LayerId).ToHashSet();
        Layer[] Update(Layer[] layers)
        {
            Layer Transform(Layer layer)
            {
                animatedEmitter |= layer.TransformsEnabled && (layer.Kind == LayerKind.ParticleEmitter ||
                    layer.Effects.Any(effect => effect.Enabled && effect.Replication?.Type == ReplicationType.ParticleEmitter));
                if (layer.Children.Length != 0)
                {
                    var children = Update(layer.Children);
                    return ReferenceEquals(children, layer.Children) ? layer : layer with { Children = children };
                }
                if (layer.Kind == LayerKind.Video && layer.Video is { } video && layer.AudioClip is { OnTimeline: true } videoClip)
                {
                    var sample = AudioSample.Resolve(layer, video.Duration).OrderByDescending(item => item.Track)
                        .Select(item => item.At(seconds, videoClip.TrimStart, videoClip.End(video.Duration)))
                        .FirstOrDefault(item => item.HasValue);
                    return layer with { AudioTime = sample?.SourceTime ?? -1, VideoGain = sample?.Gain ?? 0 };
                }
                if (layer.AudioClip is not { OnTimeline: true } clip || layer.Visualizer is not { IsVisual: true } && !sources.Contains(layer.Id))
                    return layer;
                double sourceTime = -1;
                if (layer.AudioSamples is { } samples)
                {
                    foreach (var sample in samples.OrderBy(item => item.Track))
                        if (sample.At(seconds, clip.TrimStart, clip.TrimEnd ?? double.PositiveInfinity) is { } source)
                        { sourceTime = source.SourceTime; break; }
                }
                else sourceTime = clip.SourceTime(seconds, double.PositiveInfinity) ?? -1;
                return sourceTime == layer.AudioTime ? layer : layer with { AudioTime = sourceTime };
            }
            var changed = layers.Select(Transform).ToArray();
            return changed.SequenceEqual(layers, ReferenceEqualityComparer.Instance) ? layers : changed;
        }
        var layers = Update(doc.Layers);
        bool animate = animatedEmitter && (animateEmitters || seconds > 0);
        double time = animate ? seconds : 0;
        return ReferenceEquals(layers, doc.Layers) && doc.TimelineSeconds == time && doc.AnimateEmitters == animate && doc.EmitterLoopSeconds is null ? doc :
            doc with { Layers = layers, TimelineSeconds = time, AnimateEmitters = animate, EmitterLoopSeconds = null };
    }

    private static Document Materialize(Document doc, TimelineKeyFrame first, TimelineKeyFrame? second, double t)
    {
        var start = first.Layers.ToDictionary(state => state.Id);
        var end = second?.Layers.ToDictionary(state => state.Id);
        Layer Evaluate(Layer layer)
        {
            var children = layer.Children.Select(Evaluate).ToArray();
            var next = children.SequenceEqual(layer.Children, ReferenceEqualityComparer.Instance) ? layer : layer with { Children = children };
            if (start.TryGetValue(layer.Id, out var state))
            {
                if (end?.TryGetValue(layer.Id, out var other) == true) state = Tween(state, other, t);
                var effects = layer.Effects.Select(effect => state.Effects.TryGetValue(effect.Id, out bool enabled)
                    && effect.Enabled != enabled ? effect with { Enabled = enabled } : effect).ToArray();
                var part = layer.PuppetPart;
                if (part is not null && state.Joint is { } local)
                {
                    var variant = state.Variant is { } id && layer.Children.Any(child => child.Id == id) ? id : part.ActiveVariant;
                    if (part.Joint != local || part.ActiveVariant != variant || part.Mesh != state.Mesh)
                        part = part with { Local = local, ActiveVariant = variant, Mesh = state.Mesh };
                }
                next = next with { Visible = state.Visible, Opacity = state.Opacity, FillOpacity = state.FillOpacity,
                    Transform = layer.PuppetPart is null ? state.Transform : layer.Transform, TransformsEnabled = state.TransformsEnabled,
                    Placement = state.Placement, ImagePlacement = state.ImagePlacement, PuppetPart = part,
                    AudioTime = state.AudioTime ?? layer.AudioTime,
                    AudioMix = state.Mix ?? layer.AudioMix,
                    AudioTrackMixes = state.TrackMixes ?? layer.AudioTrackMixes,
                    Effects = effects.SequenceEqual(layer.Effects, ReferenceEqualityComparer.Instance) ? layer.Effects : effects };
            }
            if (next.Puppet is not null) next = PuppetRig.Synchronize(next);
            return next == layer ? layer : next;
        }
        var result = doc.Layers.Select(Evaluate).ToArray();
        return result.SequenceEqual(doc.Layers, ReferenceEqualityComparer.Instance) ? doc : doc with { Layers = result };
    }

    private static LayerKeyState Tween(LayerKeyState a, LayerKeyState b, double t)
    {
        double Lerp(double x, double y) => x + (y - x) * t;
        double Angle(double x, double y) => x + Math.IEEERemainder(y - x, 360) * t;
        double Scale(double x, double y) => Math.Sign(x) == Math.Sign(y) ? Lerp(x, y) : x;
        Projective? Matrix(Projective? x, Projective? y)
        {
            if (x == y) return x;
            var m = x ?? Projective.Identity;
            var n = y ?? Projective.Identity;
            if (m.G != 0 || m.H != 0 || n.G != 0 || n.H != 0 || m.I != 1 || n.I != 1) return x;
            double s = Math.Sqrt(m.A * m.A + m.D * m.D), u = Math.Sqrt(n.A * n.A + n.D * n.D);
            if (s < 1e-9 || u < 1e-9) return x;
            double v = (m.A * m.E - m.B * m.D) / s, w = (n.A * n.E - n.B * n.D) / u;
            double rotation = Angle(Math.Atan2(m.D, m.A) * 180 / Math.PI, Math.Atan2(n.D, n.A) * 180 / Math.PI);
            double shear = Lerp((m.A * m.B + m.D * m.E) / s, (n.A * n.B + n.D * n.E) / u);
            return new Projective(Lerp(s, u), shear, 0, 0, Scale(v, w), 0)
                .Then(new Transform(Lerp(m.C, n.C), Lerp(m.F, n.F), Rotation: rotation).NativeMatrix());
        }
        var p = a.Placement;
        var q = b.Placement;
        var from = a.Transform;
        var to = b.Transform;
        return a with
        {
            Opacity = Lerp(a.Opacity, b.Opacity),
            FillOpacity = Lerp(a.FillOpacity, b.FillOpacity),
            Transform = new(Lerp(from.X, to.X), Lerp(from.Y, to.Y), Scale(from.ScaleX, to.ScaleX),
                Scale(from.ScaleY, to.ScaleY), Math.Abs(to.Rotation - from.Rotation) >= 360
                    ? Lerp(from.Rotation, to.Rotation) : Angle(from.Rotation, to.Rotation), Matrix(from.Warp, to.Warp)),
            Placement = new(Lerp(p.X, q.X), Lerp(p.Y, q.Y), Scale(p.ScaleX, q.ScaleX), Scale(p.ScaleY, q.ScaleY)),
            ImagePlacement = Matrix(a.ImagePlacement, b.ImagePlacement),
            Mix = TweenMix(a.Mix, b.Mix, t),
            TrackMixes = TweenTrackMixes(a.TrackMixes, b.TrackMixes, t),
            AudioTime = a.AudioTime is { } audio && b.AudioTime is { } nextAudio ? Lerp(audio, nextAudio) : a.AudioTime,
            Mesh = PuppetMesh.Interpolate(a.Mesh, b.Mesh, t),
            Joint = a.Joint is { } j && b.Joint is { } k
                ? new(new(Lerp(j.Position.X, k.Position.X), Lerp(j.Position.Y, k.Position.Y)), Angle(j.Rotation, k.Rotation),
                    Lerp(j.ScaleX, k.ScaleX), Lerp(j.ScaleY, k.ScaleY), Matrix(j.Affine, k.Affine)) : a.Joint
        };
    }
}
