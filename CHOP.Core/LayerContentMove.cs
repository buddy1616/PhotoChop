namespace Chop.Core;

public sealed record ContentMove(string[] Ids, PointD Delta);

public static class LayerContentMove
{
    public static bool Supports(Layer layer) => layer.Kind is not (LayerKind.Fill or LayerKind.Effect) &&
        (layer.Kind != LayerKind.Audio || layer.Visualizer is { Style: AudioVisualizerStyle.Spectrum });

    public static Layer[] Roots(Document document, IReadOnlyCollection<string> ids)
    {
        var selected = ids.ToHashSet(StringComparer.Ordinal);
        var layers = document.AllLayers().ToDictionary(layer => layer.Id, StringComparer.Ordinal);
        if (selected.Count == 0 || selected.Count != ids.Count || !selected.IsSubsetOf(layers.Keys))
            throw new InvalidDataException("Select valid layers to move.");

        var parentIds = layers.Values.SelectMany(parent => parent.Children.Select(child => (child.Id, Parent: parent.Id)))
            .ToDictionary(item => item.Id, item => item.Parent, StringComparer.Ordinal);
        bool HasSelectedAncestor(Layer layer)
        {
            for (var item = layer; ; item = layers[parentIds[item.Id]])
            {
                if (item.Id != layer.Id && selected.Contains(item.Id)) return true;
                for (string? joint = item.PuppetPart?.ParentId; joint is not null && layers.TryGetValue(joint, out var part);
                    joint = part.PuppetPart?.ParentId)
                    if (selected.Contains(joint)) return true;
                if (!parentIds.ContainsKey(item.Id)) break;
            }
            return false;
        }
        return layers.Values.Where(layer => selected.Contains(layer.Id) && !HasSelectedAncestor(layer)).ToArray();
    }
}
