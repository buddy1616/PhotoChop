using Chop.Core;
using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class LayerDataTests
{
    [Theory]
    [InlineData(ReplicationType.Grid)]
    [InlineData(ReplicationType.Random)]
    public void WiderLaterNumbersAreNotClipped(ReplicationType type)
    {
        var renderer = new SkiaRenderer();
        var style = new CharacterStyle(Font: "Liberation Sans", Size: 28, Color: "#FF000000");
        var template = new Layer("label", "Label", LayerKind.Text)
        {
            Size = 28, Transform = new(10, 10),
            Typography = RichText.FromPlain("<<Layer.DataObjects.Number.Value>>", style),
            DataObjects = [new("Number", Start: 1, Step: 87)]
        };
        var options = new Replication(Type: type, Columns: 1, HorizontalSpacing: 100,
            RandomCopies: 1, RandomSpread: 30, Seed: 17);
        var effect = new Effect("repeat", EffectKind.Replicator) { Replication = options };
        var doc = new Document("test", 240, 100);
        var actual = renderer.Composite(doc with { Layers = [template with { Effects = [effect] }] });
        var expectedSource = template with { Typography = RichText.FromPlain("88", style), DataObjects = null };
        var random = new Random(17);
        int dx = type == ReplicationType.Grid ? 100 : random.Next(-30, 31);
        int dy = type == ReplicationType.Grid ? 0 : random.Next(-30, 31);
        var expected = renderer.Composite(doc with { Layers = [expectedSource with
        {
            Transform = expectedSource.Transform with { X = 10 + dx, Y = 10 + dy }
        }] });
        int expectedPixels = 0, missing = 0;
        for (int i = 3; i < actual.Rgba.Length; i += 4)
        {
            if (expected.Rgba[i] == 255)
            {
                expectedPixels++;
                if (actual.Rgba[i] == 0) missing++;
            }
        }
        Assert.True(expectedPixels > 0);
        Assert.Equal(0, missing);
    }

    [Fact]
    public void RichTextCodesCanSpanRunsAndUseTheStyleAtTheOpeningDelimiter()
    {
        const string code = "<<Layer.DataObjects.Ticket_Number.Value>>";
        var first = new CharacterStyle(Color: "#FF120000");
        var second = new CharacterStyle(Color: "#FF001200");
        var layer = new Layer("text", "Number", LayerKind.Text)
        {
            Typography = new([new([new("#GA-" + code[..16], first), new(code[16..] + " / <<Layer.Name>>", second)], new())])
        };
        var ticket = new Layer("ticket", "Ticket", LayerKind.Group)
        {
            DataObjects = [new("Ticket Number", Start: 1, Step: 2, Padding: DataPadding.Left)]
        };

        var bound = LayerData.Bind(layer, new(4, 1, 1), [ticket]).Typography!;
        Assert.Equal("#GA-0009 / Number", bound.PlainText);
        Assert.Equal(first, Assert.Single(bound.Paragraphs[0].Runs, run => run.Text == "0009").Style);
        Assert.Contains(code, layer.Typography.PlainText);
        Assert.Equal("-7000", new LayerDataObject("Negative", Start: -7, Padding: DataPadding.Right, Digits: 5).Value(0));
    }

    [Fact]
    public void ReplicatedTicketGroupRendersTheCorrectTextInEachGridCell()
    {
        var renderer = new SkiaRenderer();
        var style = new CharacterStyle(Font: "Liberation Sans", Size: 13, Color: "#FF000000");
        var label = new Layer("label", "Ticket Number", LayerKind.Text)
        {
            Transform = new(4, 3), Size = style.Size,
            Typography = RichText.FromPlain("#GA-<<Layer.DataObjects.Ticket_Number.Value>>  <<Layer.Effects.Replicator.Row>>:<<Layer.Effects.Replicator.Column>>", style)
        };
        var background = new Layer("back", "Ticket", LayerKind.Rectangle) { Width = 104, Height = 23, Color = "#FFFFFFFF" };
        var ticket = new Layer("ticket", "Ticket", LayerKind.Group)
        {
            Children = [background, label], DataObjects = [new("Ticket Number", Padding: DataPadding.Left)],
            Effects = [new Effect("copies", EffectKind.Replicator)
                { Replication = new(Columns: 1, HorizontalSpacing: 104, Rows: 1, VerticalSpacing: 23, Vertical: ReplicationDirection.Positive) }]
        };
        var doc = new Document("tickets", 220, 60) { Layers = [ticket] };
        var rendered = renderer.Composite(doc);
        for (int row = 0; row < 2; row++)
        for (int col = 0; col < 2; col++)
        {
            string value = $"#GA-{row * 2 + col + 1:D4}  {row}:{col}";
            var single = renderer.Composite(new Document("one", 104, 23)
            {
                Layers = [background, label with { Typography = RichText.FromPlain(value, style) }]
            });
            for (int line = 0; line < single.Height; line++)
                Assert.True(single.Rgba.AsSpan(line * 104 * 4, 104 * 4).SequenceEqual(
                    rendered.Rgba.AsSpan(((row * 23 + line) * rendered.Width + col * 104) * 4, 104 * 4)));
        }
    }

    [Fact]
    public void DataObjectsRoundTripAndCanBeUndone()
    {
        var engine = new CommandEngine(new SkiaRenderer());
        engine.Execute(Command.Of("document.create", new NewArgs("doc", 64, 32)));
        engine.Execute(Command.Of("layer.create", new LayerArgs("text", "Text", LayerKind.Text)));
        var objects = new[] { new LayerDataObject("Ticket Number", Start: 12, Step: -1, Padding: DataPadding.Left) };
        engine.Execute(Command.Of("layer.dataObjects", objects, "text"));
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.chop");
        try
        {
            ProjectFile.Save(path, engine.Current!);
            Assert.Equal(objects, ProjectFile.Open(path).Layers.Single().DataObjects);
        }
        finally { File.Delete(path); }
        engine.Execute(Command.Of("history.undo", 0));
        Assert.Null(engine.Current!.Layers.Single().DataObjects);
    }
}
