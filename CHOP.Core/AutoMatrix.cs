using System.Reflection;
using System.Text.RegularExpressions;

namespace Chop.Core;

public sealed record AutoProperty(string LayerId, string Path, string? EffectId = null);
public sealed record AutoPropertyOption(AutoProperty Property, string Label, double Value);
public sealed record AutoMatrixLink(string Id, AutoProperty Target, AutoProperty Source,
    double SourceMin = 0, double SourceMax = 1, double TargetMin = 0, double TargetMax = 1, bool Enabled = true, double Factor = 1);

public static class AutoMatrix
{
    private static readonly (string Channel, int Shift)[] fillChannels = [("Red", 16), ("Green", 8), ("Blue", 0), ("Alpha", 24)];
    private static readonly HashSet<string> audioSignals = ["Bass", "Mids", "Treble", "Volume"];
    private static readonly Dictionary<Type, string[]> fields = new()
    {
        [typeof(Layer)] = ["Opacity", "FillOpacity", "Size", "TextBend", "Width", "Height", "CornerRadius", "AudioTime"],
        [typeof(Transform)] = ["X", "Y", "ScaleX", "ScaleY", "Rotation"],
        [typeof(Placement)] = ["X", "Y", "ScaleX", "ScaleY"],
        [typeof(PuppetJoint)] = ["Rotation", "ScaleX", "ScaleY", "Position"],
        [typeof(PointD)] = ["X", "Y"],
        [typeof(AudioVisualizer)] = ["Bands", "ValueSteps", "HighPassHz", "LowPassHz", "Coverage"],
        [typeof(Effect)] = ["A", "B", "Size", "Spread", "Opacity", "GlowRange", "Spatial", "Lighting", "Replication"],
        [typeof(BevelLighting)] = ["Depth", "Soften", "HighlightOpacity", "ShadowOpacity", "Contrast", "HighlightContrast", "ShadowContrast"],
        [typeof(Replication)] = ["Columns", "Rows", "HorizontalSpacing", "VerticalSpacing", "Spokes", "Radius", "CenterAngle",
            "RandomCopies", "RandomSpread", "Seed", "FractalDepth", "FractalDistance", "FractalScalePercent"]
    };

    private static readonly (string Path, string Label, bool Horizontal, double Anchor)[] scaleAnchors =
    [
        ("Transform.ScaleX.Left", "Transform Scale X - Left Align", true, 0),
        ("Transform.ScaleX.Center", "Transform Scale X - Center", true, .5),
        ("Transform.ScaleX.Right", "Transform Scale X - Right Align", true, 1),
        ("Transform.ScaleY.Top", "Transform Scale Y - Align Top", false, 0),
        ("Transform.ScaleY.Middle", "Transform Scale Y - Middle", false, .5),
        ("Transform.ScaleY.Bottom", "Transform Scale Y - Align Bottom", false, 1)
    ];

    private static AutoProperty Canonical(AutoProperty property) =>
        property.EffectId is null && scaleAnchors.Any(item => item.Path == property.Path)
            ? property with { Path = property.Path[..property.Path.LastIndexOf('.')] } : property;

    public static IEnumerable<AutoPropertyOption> Options(Layer layer, bool source, bool includePlacement = false)
    {
        IEnumerable<AutoPropertyOption> List(object value, string? effect, string prefix, string label)
        {
            foreach (string name in fields.GetValueOrDefault(value.GetType()) ?? [])
            {
                if (value is Layer && !LayerField(layer, name)) continue;
                if (value is Effect style && name is "A" or "B" or "Size" or "Spread" or "Opacity" or "GlowRange" &&
                    EffectField(style.Kind, name) is null) continue;
                var field = value.GetType().GetProperty(name)!;
                if (field.GetValue(value) is not { } item) continue;
                string path = prefix + name;
                string title = label + ((value is Effect e ? EffectField(e.Kind, name) : null) ?? Display(name));
                if (item is double or int) yield return new(new(layer.Id, path, effect), title, Convert.ToDouble(item));
                else foreach (var child in List(item, effect, path + ".", title + " · ")) yield return child;
            }
        }
        if (layer.Kind == LayerKind.Fill)
        {
            uint color = Format.Color(layer.Color);
            foreach (var (channel, shift) in fillChannels)
                yield return new(new(layer.Id, "Color." + channel), "Fill · " + channel, ((color >> shift) & 255) / 255d);
        }
        foreach (var option in List(layer, null, "", "")) yield return option;
        foreach (var option in List(layer.Transform, null, "Transform.", "Transform · "))
            if (source || option.Property.Path is not ("Transform.ScaleX" or "Transform.ScaleY")) yield return option;
        if (!source)
            foreach (var anchor in scaleAnchors)
                yield return new(new(layer.Id, anchor.Path), anchor.Label,
                    anchor.Horizontal ? layer.Transform.ScaleX : layer.Transform.ScaleY);
        if (includePlacement)
            foreach (var option in List(layer.Placement, null, "Placement.", "Canvas Placement · ")) yield return option;
        if (layer.PuppetPart is { } part)
            foreach (var option in List(part.Joint, null, "Joint.", "Joint · ")) yield return option;
        if (layer.Visualizer is { } visualizer)
            foreach (var option in List(visualizer, null, "Visualizer.", "Visualizer · ")) yield return option;
        foreach (var effect in layer.Effects)
            foreach (var option in List(effect, effect.Id, "", CommandEngine.EffectLabel(effect.Kind) + " · ")) yield return option;
        if (source && layer.Kind == LayerKind.Audio)
            foreach (string signal in audioSignals) yield return new(new(layer.Id, signal), "Audio · " + signal, 0);
    }

    private static string Display(string name) => Regex.Replace(name, "(?<=[a-z])(?=[A-Z])", " ");
    private static bool LayerField(Layer layer, string name) => name switch
    {
        "Size" or "TextBend" => layer.Kind == LayerKind.Text,
        "Width" or "Height" => layer.Kind is LayerKind.Rectangle or LayerKind.Ellipse ||
            layer.Visualizer?.Style == AudioVisualizerStyle.RadialVignette,
        "CornerRadius" => layer.Kind == LayerKind.Rectangle,
        "AudioTime" => layer.Kind == LayerKind.Audio && layer.AudioClip?.OnTimeline != true,
        _ => true
    };

    private static string? EffectField(EffectKind kind, string field) => (kind, field) switch
    {
        (EffectKind.GaussianBlur, "A") => "Radius",
        (EffectKind.MotionBlur, "A") => "Distance",
        (EffectKind.MotionBlur, "B") => "Angle",
        (EffectKind.BrightnessContrast, "A") => "Brightness",
        (EffectKind.BrightnessContrast, "B") => "Contrast",
        (EffectKind.HueSaturation, "A") => "Hue",
        (EffectKind.HueSaturation, "B") => "Saturation",
        (EffectKind.Noise or EffectKind.Burn or EffectKind.Dodge or EffectKind.Opacity, "A") => "Amount",
        (EffectKind.Noise, "B") => "Seed",
        (EffectKind.Stroke or EffectKind.BitCrush, "A") => kind == EffectKind.Stroke ? "Thickness" : "Block size",
        (EffectKind.DropShadow or EffectKind.InnerShadow or EffectKind.Extrude or EffectKind.BevelEmboss or EffectKind.GradientOverlay, "A") => "Angle",
        (EffectKind.DropShadow or EffectKind.InnerShadow or EffectKind.Extrude, "B") => "Distance",
        (EffectKind.BevelEmboss, "B") => "Altitude",
        (EffectKind.DropShadow or EffectKind.InnerShadow or EffectKind.BevelEmboss or EffectKind.Glow, "Size") => "Size",
        (EffectKind.DropShadow or EffectKind.Glow, "Spread") => "Spread",
        (EffectKind.Glow, "GlowRange") => "Range",
        (EffectKind.ColorOverlay or EffectKind.GradientOverlay or EffectKind.PatternOverlay or EffectKind.Stroke or
            EffectKind.DropShadow or EffectKind.InnerShadow or EffectKind.Extrude or EffectKind.Glow, "Opacity") => "Opacity",
        _ => null
    };

    public static void Validate(AutoMatrixLink[] links)
    {
        if (links.Length > 256 || links.Any(link => link is null || !Format.ValidId(link.Id) || !Valid(link.Source) || !Valid(link.Target) ||
            !double.IsFinite(link.SourceMin) || !double.IsFinite(link.SourceMax) || link.SourceMin >= link.SourceMax ||
            !double.IsFinite(link.TargetMin) || !double.IsFinite(link.TargetMax) || !double.IsFinite(link.Factor) || Math.Abs(link.Factor) > 1000 ||
            Math.Abs(link.TargetMin) > 1_000_000 || Math.Abs(link.TargetMax) > 1_000_000))
            throw new InvalidDataException("Choose valid endpoints and a finite input and output range.");
        if (links.Select(link => link.Id).Distinct().Count() != links.Length ||
            links.Where(link => link.Enabled).Select(link => Canonical(link.Target)).Distinct().Count() != links.Count(link => link.Enabled))
            throw new InvalidDataException("Each enabled AutoMatrix target can have one source.");
        var targets = links.Where(link => link.Enabled).ToDictionary(link => Canonical(link.Target));
        foreach (var target in targets.Keys)
        {
            var visited = new HashSet<AutoProperty>();
            for (var current = target; targets.TryGetValue(current, out var link); current = Canonical(link.Source))
                if (!visited.Add(current)) throw new InvalidDataException("AutoMatrix links cannot form a cycle.");
        }

        static bool Valid(AutoProperty? property) => property is not null && Format.ValidId(property.LayerId) &&
            (property.EffectId is null || Format.ValidId(property.EffectId)) && property.Path is { Length: > 0 and <= 100 };
    }

    public static Document Evaluate(Document doc, Func<Layer, string, double?> audioSignal, Func<Layer, Area?>? contentBounds = null)
    {
        if (doc.AutoMatrixLinks.Length == 0) return doc;
        var layers = doc.AllLayers().ToDictionary(layer => layer.Id);
        var pending = doc.AutoMatrixLinks.Where(link => link.Enabled).ToDictionary(link => Canonical(link.Target));
        var changed = new Dictionary<string, Layer>();
        var computed = new HashSet<AutoProperty>();
        var signals = new Dictionary<AutoProperty, double?>();
        void Apply(AutoProperty target)
        {
            if (!computed.Add(target) || !pending.TryGetValue(target, out var link)) return;
            Apply(Canonical(link.Source));
            if (!layers.TryGetValue(link.Source.LayerId, out var source) || !layers.TryGetValue(target.LayerId, out var layer)) return;
            double? reading;
            if (link.Source.EffectId is null && audioSignals.Contains(link.Source.Path))
            {
                if (!signals.TryGetValue(link.Source, out reading))
                    signals.Add(link.Source, reading = audioSignal(source, link.Source.Path));
            }
            else reading = Access(source, link.Source, null).Value;
            if (reading is not { } value || !double.IsFinite(value)) return;
            double amount = Math.Clamp((value - link.SourceMin) / (link.SourceMax - link.SourceMin), 0, 1);
            double next = link.TargetMin + (link.TargetMax - link.TargetMin) * amount * link.Factor;
            if (Access(layer, link.Target, next, contentBounds).Layer is { } update && update != layer)
                changed[layer.Id] = layers[layer.Id] = update;
        }
        foreach (var target in pending.Keys) Apply(target);
        Layer Update(Layer layer)
        {
            var next = changed.GetValueOrDefault(layer.Id, layer);
            if (layer.Children.Length == 0) return next;
            var children = layer.Children.Select(Update).ToArray();
            if (children.SequenceEqual(layer.Children, ReferenceEqualityComparer.Instance)) return next;
            next = next with { Children = children };
            return next.Puppet is null ? next : PuppetRig.Synchronize(next);
        }
        return changed.Count == 0 ? doc : doc with { Layers = doc.Layers.Select(Update).ToArray() };
    }

    private static (double? Value, Layer? Layer) Access(Layer layer, AutoProperty reference, double? replacement, Func<Layer, Area?>? contentBounds = null)
    {
        if (reference.EffectId is null && scaleAnchors.FirstOrDefault(item => item.Path == reference.Path) is { Path: not null } anchor)
        {
            var transform = layer.Transform;
            double previous = anchor.Horizontal ? transform.ScaleX : transform.ScaleY;
            if (replacement is not { } scale || Math.Abs(scale) < .001 || scale == previous)
                return (previous, layer);
            var bounds = contentBounds?.Invoke(layer) ?? new Area(layer.RasterX, layer.RasterY, layer.Width, layer.Height);
            double pivot = anchor.Horizontal ? bounds.X + bounds.Width * anchor.Anchor : bounds.Y + bounds.Height * anchor.Anchor;
            double shift = (previous - scale) * pivot;
            double angle = transform.Rotation * Math.PI / 180;
            transform = anchor.Horizontal
                ? transform with { ScaleX = scale, X = transform.X + shift * Math.Cos(angle), Y = transform.Y + shift * Math.Sin(angle) }
                : transform with { ScaleY = scale, X = transform.X - shift * Math.Sin(angle), Y = transform.Y + shift * Math.Cos(angle) };
            return (previous, layer with { Transform = transform });
        }
        if (layer.Kind == LayerKind.Fill && reference.EffectId is null && reference.Path.StartsWith("Color.", StringComparison.Ordinal))
        {
            foreach (var (channel, shift) in fillChannels)
            {
                if (reference.Path != "Color." + channel) continue;
                uint packed = Format.Color(layer.Color);
                double value = ((packed >> shift) & 255) / 255d;
                if (replacement is not { } target) return (value, layer);
                uint component = (uint)Math.Round(Math.Clamp(target, 0, 1) * 255);
                uint color = (packed & ~(255u << shift)) | (component << shift);
                return (value, color == packed ? layer : layer with { Color = $"#{color:X8}" });
            }
            return default;
        }

        var path = reference.Path.Split('.');
        double? original = null;
        object Change(object parent, int index)
        {
            if (index >= path.Length || !fields.TryGetValue(parent.GetType(), out var allowed) || !allowed.Contains(path[index]) ||
                parent is Layer && !LayerField(layer, path[index])) return parent;
            var property = parent.GetType().GetProperty(path[index])!;
            if (property.GetValue(parent) is not { } value) return parent;
            object next;
            if (index == path.Length - 1 && value is double or int)
            {
                original = Convert.ToDouble(value);
                if (replacement is null || replacement == original) return parent;
                next = value is int ? (object)(int)Math.Round(replacement.Value) : replacement.Value;
            }
            else next = Change(value, index + 1);
            if (Equals(next, value)) return parent;
            object copy = parent switch
            {
                Layer l => l with { }, Transform t => t with { }, Placement p => p with { },
                Effect e => e with { }, BevelLighting b => b with { }, Replication r => r with { },
                AudioVisualizer v => v with { }, PuppetJoint j => j with { }, PointD point => point,
                _ => throw new InvalidDataException("Unsupported AutoMatrix property.")
            };
            property.SetValue(copy, next);
            return copy;
        }

        try
        {
            Layer result;
            if (reference.EffectId is { } id)
            {
                int index = Array.FindIndex(layer.Effects, effect => effect.Id == id);
                if (index < 0) return default;
                var effect = (Effect)Change(layer.Effects[index], 0);
                if (effect == layer.Effects[index]) return (original, layer);
                CommandEngine.CheckEffect(effect);
                var effects = (Effect[])layer.Effects.Clone();
                effects[index] = effect;
                result = layer with { Effects = effects };
            }
            else
            {
                result = path[0] switch
                {
                    "Transform" => layer with { Transform = (Transform)Change(layer.Transform, 1) },
                    "Placement" => layer with { Placement = (Placement)Change(layer.Placement, 1) },
                    "Joint" when layer.PuppetPart is { } part => ReplaceJoint(layer, part, (PuppetJoint)Change(part.Joint, 1)),
                    "Visualizer" when layer.Visualizer is { } visualizer => layer with { Visualizer = (AudioVisualizer)Change(visualizer, 1) },
                    _ => (Layer)Change(layer, 0)
                };
                if (reference.Path == "Transform.Rotation" && layer.RotationPivot is { } pivot && result.Transform != layer.Transform)
                {
                    var before = layer.Transform.NativeMatrix().Map(pivot.X, pivot.Y);
                    var after = result.Transform.NativeMatrix().Map(pivot.X, pivot.Y);
                    result = result with { Transform = result.Transform with
                        { X = result.Transform.X + before.X - after.X, Y = result.Transform.Y + before.Y - after.Y } };
                }
                if (result == layer) return (original, layer);
                if (result.Opacity is < 0 or > 1 || result.FillOpacity is < 0 or > 1 || Math.Abs(result.Transform.ScaleX) < .001 ||
                    Math.Abs(result.Transform.ScaleY) < .001 || Math.Abs(result.Placement.ScaleX) < .001 || Math.Abs(result.Placement.ScaleY) < .001 ||
                    result.AudioTime < 0 && result.AudioTime != layer.AudioTime || result.Size is < 1 or > 512 ||
                    result.TextBend is < -1 or > 1 || result.CornerRadius < 0)
                    return (original, null);
                if (result.Width != layer.Width || result.Height != layer.Height) Format.Dimensions(result.Width, result.Height);
                result.Visualizer?.Validate();
            }
            return (original, result);
        }
        catch (Exception error) when (error is InvalidDataException or OverflowException or ArgumentException)
        { return (original, null); }
    }

    private static Layer ReplaceJoint(Layer layer, PuppetPart part, PuppetJoint joint) =>
        joint == part.Joint ? layer : layer with { PuppetPart = part with { Local = PuppetRig.Constrain(part, joint, honorLocks: true) } };
}
