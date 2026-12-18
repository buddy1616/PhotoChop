using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace Chop.Core;

public enum DataPadding { None, Left, Right }
public enum LayerDataType { IncrementalInteger }
public enum DataIncrement { ReplicatorIndex }

public sealed record LayerDataObject(string Name, long Start = 1, long Step = 1, DataPadding Padding = DataPadding.None,
    char Character = '0', int Digits = 4, LayerDataType Type = LayerDataType.IncrementalInteger,
    DataIncrement IncrementOn = DataIncrement.ReplicatorIndex)
{
    [JsonIgnore] public string Key => Name.Replace(' ', '_');
    [JsonIgnore] public string Code => $"<<Layer.DataObjects.{Key}.Value>>";

    public string Value(int index)
    {
        decimal value = Start + (decimal)Step * index;
        string digits = Math.Abs(value).ToString(CultureInfo.InvariantCulture);
        int width = Digits - (value < 0 ? 1 : 0);
        digits = Padding switch
        {
            DataPadding.Left => digits.PadLeft(Math.Max(0, width), Character),
            DataPadding.Right => digits.PadRight(Math.Max(0, width), Character),
            _ => digits
        };
        return value < 0 ? "-" + digits : digits;
    }

    public static void Check(LayerDataObject[]? values)
    {
        if (values is null) return;
        if (values.Length > 128) throw new InvalidDataException("Use up to 128 data objects per layer.");
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
            if (value?.Name is not { Length: > 0 and <= 80 } || !value.Key.Any(char.IsLetterOrDigit) ||
                !value.Key.All(c => char.IsLetterOrDigit(c) || c == '_') || !keys.Add(value.Key) ||
                !Enum.IsDefined(value.Padding) || !Enum.IsDefined(value.Type) || !Enum.IsDefined(value.IncrementOn) ||
                value.Digits is < 1 or > 32 || char.IsControl(value.Character) || char.IsSurrogate(value.Character))
                throw new InvalidDataException("Use unique data object names with letters, numbers, spaces or underscores, and 1–32 padding digits.");
    }
}

public static partial class LayerData
{
    private sealed record TemplateFlag(bool HasCodes);
    private static readonly ConditionalWeakTable<RichText, TemplateFlag> templates = new();

    public static bool HasCodes(Layer layer) => layer.Kind == LayerKind.Text && layer.Pixels is null &&
        (layer.Typography is { } rich
            ? templates.GetValue(rich, item => new(item.PlainText.Contains("<<Layer.", StringComparison.Ordinal))).HasCodes
            : layer.Text.Contains("<<Layer.", StringComparison.Ordinal));
    public static bool HasCodesInTree(Layer layer) => HasCodes(layer) || layer.Children.Any(HasCodesInTree);

    public readonly record struct Instance(int Index, int? Row = null, int? Column = null);

    [GeneratedRegex(@"<<Layer\.([\p{L}\p{N}_.]+)>>", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    public static IEnumerable<string> Properties(Layer layer, ReplicationType? replicator)
    {
        yield return "Name";
        yield return "Opacity";
        yield return "Fill.Opacity";
        yield return "Transform.X";
        yield return "Transform.Y";
        yield return "Transform.Width";
        yield return "Transform.Height";
        yield return "Transform.ScaleX";
        yield return "Transform.ScaleY";
        yield return "Transform.Rotation";
        if (HasFill(layer)) yield return "Fill.Color.Hex";
        if (replicator is not null) yield return "Effects.Replicator.Index";
        if (replicator is ReplicationType.Linear or ReplicationType.Grid)
        {
            yield return "Effects.Replicator.Row";
            yield return "Effects.Replicator.Column";
        }
        foreach (var item in layer.DataObjects ?? []) yield return $"DataObjects.{item.Key}.Value";
    }

    private static bool HasFill(Layer layer) => layer.Kind is LayerKind.Fill or LayerKind.Text or LayerKind.Rectangle or LayerKind.Ellipse;

    private static double? Dimension(Layer layer, bool horizontal)
    {
        double width = layer.Pixels?.Width ?? layer.Width, height = layer.Pixels?.Height ?? layer.Height;
        if (layer.Typography is { Width: > 0 } text) width = text.Width;
        if (layer.Typography is { Height: > 0 } box) height = box.Height;
        var placement = layer.Placement;
        var matrix = (layer.RasterGrid ?? Projective.Identity).Then(layer.ActiveTransform.NativeMatrix(layer.RotationPivot))
            .Then(new(placement.ScaleX, 0, placement.X, 0, placement.ScaleY, placement.Y))
            .Then(layer.ActiveTransform.Warp ?? Projective.Identity).Then(layer.ImagePlacement ?? Projective.Identity);
        PointD[] corners = [matrix.Map(layer.RasterX, layer.RasterY), matrix.Map(layer.RasterX + width, layer.RasterY),
            matrix.Map(layer.RasterX, layer.RasterY + height), matrix.Map(layer.RasterX + width, layer.RasterY + height)];
        var coordinates = corners.Select(point => horizontal ? point.X : point.Y).ToArray();
        return coordinates.All(double.IsFinite) ? coordinates.Max() - coordinates.Min() : null;
    }

    public static Layer Bind(Layer layer, Instance? instance, IReadOnlyList<Layer>? parents = null)
    {
        if (!HasCodes(layer)) return layer;
        string? Resolve(string path)
        {
            if (path.Split('.') is ["DataObjects", var key, "Value"])
            {
                var item = Find(layer);
                if (item is null && parents is not null)
                    foreach (var parent in parents)
                        if ((item = Find(parent)) is not null) break;
                return item?.Value(instance?.Index ?? 0);
                LayerDataObject? Find(Layer source) => source.DataObjects?.FirstOrDefault(
                    candidate => candidate.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            }

            var transform = layer.ActiveTransform;
            object? value = path switch
            {
                "Name" => layer.Name,
                "Opacity" => layer.Opacity,
                "Fill.Opacity" => layer.FillOpacity,
                "Fill.Color.Hex" when HasFill(layer) => layer.Color,
                "Transform.X" => transform.X,
                "Transform.Y" => transform.Y,
                "Transform.Width" => Dimension(layer, horizontal: true),
                "Transform.Height" => Dimension(layer, horizontal: false),
                "Transform.ScaleX" => transform.ScaleX,
                "Transform.ScaleY" => transform.ScaleY,
                "Transform.Rotation" => transform.Rotation,
                "Effects.Replicator.Index" => instance?.Index,
                "Effects.Replicator.Row" => instance?.Row,
                "Effects.Replicator.Column" => instance?.Column,
                _ => null
            };
            return value is double number ? number.ToString("0.###", CultureInfo.InvariantCulture)
                : Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } text ? text : null;
        }

        if (layer.Typography is not { } rich)
            return layer with { Text = CodePattern().Replace(layer.Text, match => Resolve(match.Groups[1].Value) ?? match.Value) };

        TextParagraph BindParagraph(TextParagraph paragraph)
        {
            string text = string.Concat(paragraph.Runs.Select(run => run.Text));
            var changes = CodePattern().Matches(text).Select(match => (Match: match, Value: Resolve(match.Groups[1].Value)))
                .Where(change => change.Value is not null).ToArray();
            if (changes.Length == 0) return paragraph;
            var output = new List<TextRun>();
            int runStart = 0, index = 0, consumed = 0;
            foreach (var run in paragraph.Runs)
            {
                int runEnd = runStart + run.Text.Length;
                int cursor = Math.Max(runStart, consumed);
                while (index < changes.Length && changes[index].Match.Index < runEnd)
                {
                    var change = changes[index++];
                    if (change.Match.Index > cursor)
                        output.Add(new(text[cursor..change.Match.Index], run.Style));
                    output.Add(new(change.Value!, run.Style));
                    consumed = cursor = change.Match.Index + change.Match.Length;
                }
                if (cursor < runEnd) output.Add(new(text[cursor..runEnd], run.Style));
                runStart = runEnd;
            }
            return paragraph with { Runs = output.ToArray() };
        }

        var bound = rich with { Paragraphs = rich.Paragraphs.Select(BindParagraph).ToArray() };
        return layer with { Typography = bound, Text = bound.PlainText };
    }
}
