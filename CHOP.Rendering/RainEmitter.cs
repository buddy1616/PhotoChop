using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static Document PrepareEmitters(Document document)
    {
        Layer Visit(Layer layer)
        {
            var children = layer.Children.Select(Visit).ToArray();
            if (!children.SequenceEqual(layer.Children, ReferenceEqualityComparer.Instance))
                layer = layer with { Children = children };
            if (!layer.TransformsEnabled || !layer.Effects.Any(effect => effect.Enabled &&
                effect.Replication?.Type == ReplicationType.ParticleEmitter) ||
                WorldMatrix(document.Layers, layer.Id, SKMatrix.Identity) is not { } world || !world.TryInvert(out var inverse))
                return layer;
            var rect = inverse.MapRect(SKRect.Create(document.Width, document.Height));
            var viewport = EnclosingPixels(rect);
            return layer with { Effects = layer.Effects.Select(effect => effect.Enabled &&
                effect.Replication is { Type: ReplicationType.ParticleEmitter } emitter
                ? effect with { Replication = emitter with { EmitterViewport = viewport, EmitterTime = document.TimelineSeconds } }
                : effect).ToArray() };
        }
        if (!document.AllLayers().Any(layer => layer.Effects.Any(effect =>
            effect.Enabled && effect.Replication?.Type == ReplicationType.ParticleEmitter))) return document;
        return document with { Layers = document.Layers.Select(Visit).ToArray() };
    }

    private static Frame Rain(Frame frame, Replication options)
    {
        if (options.EmitterViewport is not { } area || area.Width <= 0 || area.Height <= 0) return frame;
        Format.Dimensions(area.Width, area.Height);
        var crop = styleSourceCrops.GetValue(frame.Pixels, CropStyleSource);
        if (crop.Pixels is not { } source) return frame;
        var precision = WorkingPrecision(source);
        using var output = Surface(area.Width, area.Height, precision);
        using var canvas = new SKCanvas(output);
        using var bitmap = RasterBitmap(source, precision);
        canvas.Clear(SKColors.Transparent);
        double angle = options.RainDirection * Math.PI / 180;
        double dx = Math.Cos(angle), dy = Math.Sin(angle);
        double along = Math.Abs(dx) * area.Width / 2 + Math.Abs(dy) * area.Height / 2;
        double across = Math.Abs(dy) * area.Width / 2 + Math.Abs(dx) * area.Height / 2;
        double size = options.ParticleSizePercent / 100d;
        double extent = size * (Math.Abs(dx) * source.Width + Math.Abs(dy) * source.Height) / 2;
        double lifetime = 2 * (along + extent * (1 + options.Depth * .8)) / options.Speed;
        long last = (long)Math.Floor(options.EmitterTime * options.Density);
        long first = Math.Max(options.PrefillCanvas ? long.MinValue : 0,
            (long)Math.Ceiling((options.EmitterTime - lifetime) * options.Density));
        // Bound very slow, dense emitters to a predictable amount of work per canvas frame.
        first = Math.Max(first, last - 16383);
        var bounds = SKRect.Create(area.Width, area.Height);
        for (long birth = first; birth <= last; birth++)
        {
            var random = new Random(unchecked((int)(birth * 1664525 + options.Seed)));
            double side = (random.NextDouble() * 2 - 1) * across;
            double depth = 1 + (random.NextDouble() * 2 - 1) * options.Depth * .8;
            double distance = (options.EmitterTime - birth / (double)options.Density) * options.Speed - along - extent * depth;
            float width = (float)(source.Width * size * depth), height = (float)(source.Height * size * depth);
            float x = (float)(area.Width / 2d + distance * dx - side * dy) - width / 2;
            float y = (float)(area.Height / 2d + distance * dy + side * dx) - height / 2;
            var target = SKRect.Create(x, y, width, height);
            if (target.IntersectsWith(bounds)) canvas.DrawBitmap(bitmap, target);
        }
        canvas.Flush();
        return new(Unpremultiply(output, precision), area.X, area.Y);
    }
}
