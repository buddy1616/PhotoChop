using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], Pixels> particleImages = new();

    private Document PrepareEmitters(Document document)
    {
        if (!document.AllLayers().Any(layer => layer.Kind == LayerKind.ParticleEmitter || layer.Effects.Any(effect =>
            effect.Enabled && effect.Replication?.Type == ReplicationType.ParticleEmitter))) return document;

        var sprites = document.ParticleCatalog().ToDictionary(sprite => sprite.Id);

        Layer Visit(Layer layer)
        {
            var children = layer.Children.Select(Visit).ToArray();
            if (!children.SequenceEqual(layer.Children, ReferenceEqualityComparer.Instance))
                layer = layer with { Children = children };
            if (layer.Kind == LayerKind.ParticleEmitter && layer.Emitter is { } emitter &&
                sprites.GetValueOrDefault(emitter.AssetId)?.Data is { } image)
                layer = layer with { ParticlePixels = particleImages.GetValue(image, bytes => DecodeImage(bytes)) };
            bool legacy = layer.Effects.Any(effect => effect.Enabled && effect.Replication?.Type == ReplicationType.ParticleEmitter);
            if (!layer.TransformsEnabled || layer.Emitter is null && !legacy) return layer;

            var world = document.AnimateEmitters
                ? FindMatrix(document.Layers, layer.Id, SKMatrix.Identity, SKMatrix.Identity, includeTargetEffects: false)
                : null;

            Replication Prepare(Replication options, int firstFollowing)
            {
                // A Replicator emitter receives artwork after earlier effects. Only later transforms affect its output.
                if (world is not { } output) return options with { EmitterViewport = null, EmitterVelocity = null };
                foreach (var later in layer.Effects.Skip(firstFollowing).Where(later => later.Enabled && later.Kind == EffectKind.Transform))
                    output = SKMatrix.Concat(output, Matrix(later.Spatial!));
                if (!output.TryInvert(out var inverse)) return options with { EmitterViewport = null, EmitterVelocity = null };
                var rect = inverse.MapRect(SKRect.Create(document.Width, document.Height));
                var viewport = EnclosingPixels(rect);
                double angle = options.RainDirection * Math.PI / 180;
                var center = new SKPoint(document.Width / 2f, document.Height / 2f);
                var next = new SKPoint(center.X + (float)(Math.Cos(angle) * options.Speed),
                    center.Y + (float)(Math.Sin(angle) * options.Speed));
                var velocity = inverse.MapPoint(next) - inverse.MapPoint(center);
                return options with
                {
                    EmitterViewport = viewport, EmitterTime = document.TimelineSeconds, EmitterVelocity = new(velocity.X, velocity.Y)
                };
            }

            return layer with
            {
                Emitter = layer.Emitter is { } particle ? particle with { Options = Prepare(particle.Options, 0) } : null,
                Effects = legacy ? layer.Effects.Select((effect, index) => effect.Enabled &&
                    effect.Replication is { Type: ReplicationType.ParticleEmitter } options
                    ? effect with { Replication = Prepare(options, index + 1) } : effect).ToArray() : layer.Effects
            };
        }

        return document with { Layers = document.Layers.Select(Visit).ToArray() };
    }

    private static Frame Rain(Frame frame, Replication options)
    {
        if (options.EmitterViewport is not { } area || area.Width <= 0 || area.Height <= 0 ||
            options.EmitterVelocity is not { } motion) return frame;
        double speed = Math.Sqrt(motion.X * motion.X + motion.Y * motion.Y);
        if (!(speed > 0) || !double.IsFinite(speed)) return frame;
        Format.Dimensions(area.Width, area.Height);
        var crop = styleSourceCrops.GetValue(frame.Pixels, CropStyleSource);
        if (crop.Pixels is not { } source) return frame;
        var precision = WorkingPrecision(source);
        using var output = Surface(area.Width, area.Height, precision);
        using var canvas = new SKCanvas(output);
        using var bitmap = RasterBitmap(source, precision);
        canvas.Clear(SKColors.Transparent);
        double dx = motion.X / speed, dy = motion.Y / speed;
        double along = Math.Abs(dx) * area.Width / 2 + Math.Abs(dy) * area.Height / 2;
        double across = Math.Abs(dy) * area.Width / 2 + Math.Abs(dx) * area.Height / 2;
        double size = options.ParticleSizePercent / 100d;
        double radius = size * Math.Sqrt((double)source.Width * source.Width + (double)source.Height * source.Height) / 2;
        double lifetime = 2 * (along + radius) / speed;
        long last = (long)Math.Floor(options.EmitterTime * options.Density);
        double firstVisible = (options.EmitterTime - lifetime) * options.Density;
        long first = (long)Math.Ceiling(Math.Max(last - 16383, firstVisible));
        if (!options.PrefillCanvas) first = Math.Max(0, first);
        var bounds = SKRect.Create(area.Width, area.Height);
        for (long birth = first; birth <= last; birth++)
        {
            uint key = unchecked((uint)birth * 0x9e3779b9u + (uint)options.Seed);
            double side = (RandomFraction(key) * 2 - 1) * across;
            double depth = 1 - RandomFraction(key ^ 0x85ebca6bu) * options.Depth * .8;
            double distance = (options.EmitterTime - birth / (double)options.Density) * speed - along - radius * depth;
            float width = (float)(source.Width * size * depth), height = (float)(source.Height * size * depth);
            float x = (float)(area.Width / 2d + distance * dx - side * dy);
            float y = (float)(area.Height / 2d + distance * dy + side * dx);
            var target = SKRect.Create(x - width / 2, y - height / 2, width, height);
            var extent = SKRect.Create(x - (float)radius, y - (float)radius, (float)(2 * radius), (float)(2 * radius));
            if (!extent.IntersectsWith(bounds)) continue;
            canvas.Save();
            canvas.RotateDegrees((float)options.ParticleRotation, x, y);
            canvas.DrawBitmap(bitmap, target);
            canvas.Restore();
        }
        canvas.Flush();
        return new(Unpremultiply(output, precision), area.X, area.Y);
    }

    private static double RandomFraction(uint bits)
    {
        // Mix each birth independently so adjacent particles do not follow a repeating diagonal.
        bits ^= bits >> 16;
        bits = unchecked(bits * 0x7feb352du);
        bits ^= bits >> 15;
        bits = unchecked(bits * 0x846ca68bu);
        bits ^= bits >> 16;
        return bits / 4294967296d;
    }
}
