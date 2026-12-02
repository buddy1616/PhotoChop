using System.Diagnostics;
using Chop.Core;

namespace Chop.Rendering;

public sealed record MoveGesturePreview(Pixels? Background, Pixels Content, PointD Origin);
public sealed record MoveGestureTiming(string Scenario, double PrepareMilliseconds, double ViewportSetupMilliseconds, double PointerMedianMilliseconds,
    double PointerWorstMilliseconds, double MouseUpMilliseconds, double FinalizeMilliseconds, double CompositeMilliseconds);

public static class MoveGestureBenchmark
{
    public static MoveGestureTiming[] Run(int width, int height,
        Func<MoveGesturePreview, Action<PointD>>? startViewport = null)
    {
        return new[] { "Whole layer", "Rectangular selection", "Irregular selection", "Repeated floating move" }
            .Select(RunScenario).ToArray();

        MoveGestureTiming RunScenario(string name)
        {
            var renderer = new SkiaRenderer();
            var engine = new CommandEngine(renderer);
            var fixture = RenderBenchmarkWorkload.CreateDocument(width, height);
            var layer = fixture.Layers[1] with { Effects = [] };
            var document = fixture with { Layers = [fixture.Layers[0], layer] };
            const int events = 120;
            bool whole = name == "Whole layer";
            bool repeated = name == "Repeated floating move";
            var x = layer.RasterX + 10;
            var y = layer.RasterY + 10;
            if (!whole)
                document = name == "Irregular selection"
                    ? engine.Preview(document, Command.Of("selection.lasso", new LassoArgs(
                        [new(x, y), new(x + 90, y + 4), new(x + 55, y + 34), new(x + 67, y + 65), new(x + 2, y + 55)], SelectionMode.Replace)))
                    : engine.Preview(document, Command.Of<Area?>("document.selection", new(x, y, 90, 65)));
            var initialFrame = whole && startViewport is not null ? renderer.Composite(document) : null;
            long began = Stopwatch.GetTimestamp();
            var visual = whole ? WholeLayer() : Floating(document);
            double prepare = Elapsed(began);
            long viewportStart = Stopwatch.GetTimestamp();
            var draw = startViewport?.Invoke(visual);
            double viewportSetup = draw is null ? 0 : Elapsed(viewportStart);
            var samples = new List<double>(events);
            double mouseUp = 0;
            var accumulated = new PointD(0, 0);
            for (int drag = 0; drag < (repeated ? 2 : 1); drag++)
            {
                PointD delta = default;
                for (int index = 0; index < events; index++)
                {
                    long start = Stopwatch.GetTimestamp();
                    delta = new(Math.Round(index * .73), Math.Round(index * .22));
                    var position = new PointD(accumulated.X + delta.X, accumulated.Y + delta.Y);
                    draw?.Invoke(position);
                    samples.Add(Elapsed(start));
                }
                long release = Stopwatch.GetTimestamp();
                document = engine.Preview(document, Command.Of(whole ? "layer.moveContent" : "layer.moveSelection", delta, layer.Id));
                mouseUp += Elapsed(release);
                accumulated = new(accumulated.X + delta.X, accumulated.Y + delta.Y);
            }

            long finalize = Stopwatch.GetTimestamp();
            document = renderer.ResolveFloating(document);
            double finalized = Elapsed(finalize);
            long render = Stopwatch.GetTimestamp();
            _ = renderer.Composite(document);
            double composite = Elapsed(render);
            samples.Sort();
            return new(name, prepare, viewportSetup, samples[samples.Count / 2], samples[^1], mouseUp, finalized, composite);

            MoveGesturePreview WholeLayer()
            {
                var ghost = renderer.MoveGhost(document, layer)!.Value;
                return new(initialFrame, ghost.Pixels, new(ghost.World.TransX, ghost.World.TransY));
            }
            MoveGesturePreview Floating(Document target)
            {
                var preview = renderer.PrepareFloatingMove(target, layer.Id)!;
                return new(preview.Background, preview.Content, new(preview.Source.X, preview.Source.Y));
            }
        }

        static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
}
