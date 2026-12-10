using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    /// <summary>Whether these snapshots can reuse the same rendered composite.</summary>
    public static bool SameComposite(Document target, Document prior) => SameComposite(target, prior, ignoreNonVisualAudioTime: false);

    private static bool SameComposite(Document target, Document prior, bool ignoreNonVisualAudioTime) =>
        target.TimelineSeconds == prior.TimelineSeconds && target.AnimateEmitters == prior.AnimateEmitters && target.EmitterLoopSeconds == prior.EmitterLoopSeconds &&
        ReferenceEquals(target.Particles, prior.Particles) && target.Width == prior.Width && target.Height == prior.Height && target.Color == prior.Color &&
        target.Floating == prior.Floating && target.Lighting == prior.Lighting &&
        target.GlobalLightAngle == prior.GlobalLightAngle && ReferenceEquals(target.IccProfile, prior.IccProfile) &&
        SameLayers(target.Layers, prior.Layers, ignoreNonVisualAudioTime);

    private static bool SameLayers(Layer[] target, Layer[] prior, bool ignoreNonVisualAudioTime)
    {
        if (ReferenceEquals(target, prior)) return true;
        if (target.Length != prior.Length) return false;
        for (int i = 0; i < target.Length; i++)
            if (!SameLayer(target[i], prior[i], ignoreNonVisualAudioTime)) return false;
        return true;
    }

    private static bool SameLayer(Layer current, Layer previous, bool ignoreNonVisualAudioTime) =>
        ReferenceEquals(current, previous) || (current with
        {
            AudioTime = ignoreNonVisualAudioTime && current.Kind == LayerKind.Audio && current.Visualizer is not { IsVisual: true }
                ? previous.AudioTime : current.AudioTime,
            AudioMix = previous.AudioMix, AudioTrackMixes = previous.AudioTrackMixes,
            Name = previous.Name,
            Locked = previous.Locked,
            InitiallyCollapsed = previous.InitiallyCollapsed,
            Children = previous.Children
        }) == previous && SameLayers(current.Children, previous.Children, ignoreNonVisualAudioTime);
}
