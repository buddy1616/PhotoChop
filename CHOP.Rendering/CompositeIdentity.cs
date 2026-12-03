using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    /// <summary>Whether these snapshots can reuse the same rendered composite.</summary>
    public static bool SameComposite(Document target, Document prior) =>
        target.Width == prior.Width && target.Height == prior.Height && target.Color == prior.Color &&
        target.Floating == prior.Floating && target.Lighting == prior.Lighting &&
        target.GlobalLightAngle == prior.GlobalLightAngle && ReferenceEquals(target.IccProfile, prior.IccProfile) &&
        SameLayers(target.Layers, prior.Layers);

    private static bool SameLayers(Layer[] target, Layer[] prior)
    {
        if (ReferenceEquals(target, prior)) return true;
        if (target.Length != prior.Length) return false;
        for (int i = 0; i < target.Length; i++)
        {
            var current = target[i];
            var previous = prior[i];
            if (ReferenceEquals(current, previous)) continue;
            if ((current with
                {
                    Name = previous.Name,
                    Locked = previous.Locked,
                    InitiallyCollapsed = previous.InitiallyCollapsed,
                    Children = previous.Children
                }) != previous || !SameLayers(current.Children, previous.Children))
                return false;
        }
        return true;
    }
}
