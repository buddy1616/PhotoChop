using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], Pixels> particleImages = new();

    public Pixels? ParticleSprite(ParticleAsset asset) => asset.Data is { } bytes
        ? particleImages.GetValue(bytes, data => DecodeImage(data)) : null;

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
                sprites.GetValueOrDefault(emitter.AssetId) is { } image)
                layer = layer with { ParticlePixels = ParticleSprite(image) };
            bool legacy = layer.TransformsEnabled && layer.Effects.Any(effect =>
                effect.Enabled && effect.Replication?.Type == ReplicationType.ParticleEmitter);
            if (layer.Emitter is null && !legacy) return layer;

            var world = document.AnimateEmitters || layer.Kind == LayerKind.ParticleEmitter
                ? FindMatrix(document.Layers, layer.Id, SKMatrix.Identity, SKMatrix.Identity, includeTargetEffects: false)
                : null;

            Replication Prepare(Replication options, int firstFollowing)
            {
                // A Replicator emitter receives artwork after earlier effects. Only later transforms affect its output.
                if (world is not { } output) return options with { EmitterViewport = null, EmitterVelocity = null };
                if (layer.TransformsEnabled)
                    foreach (var later in layer.Effects.Skip(firstFollowing).Where(later => later.Enabled && later.Kind == EffectKind.Transform))
                        output = SKMatrix.Concat(output, Matrix(later.Spatial!));
                if (!output.TryInvert(out var inverse)) return options with { EmitterViewport = null, EmitterVelocity = null };
                var rect = inverse.MapRect(SKRect.Create(document.Width, document.Height));
                var viewport = EnclosingPixels(rect);
                double angle = options.Emitter == ParticleEmitterKind.Flame ? -Math.PI / 2 : options.RainDirection * Math.PI / 180;
                var center = new SKPoint(document.Width / 2f, document.Height / 2f);
                var next = new SKPoint(center.X + (float)(Math.Cos(angle) * options.Speed),
                    center.Y + (float)(Math.Sin(angle) * options.Speed));
                var velocity = inverse.MapPoint(next) - inverse.MapPoint(center);
                return options with
                {
                    EmitterViewport = viewport, EmitterTime = document.TimelineSeconds, EmitterVelocity = new(velocity.X, velocity.Y),
                    EmitterLoopSeconds = document.EmitterLoopSeconds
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

    private static Frame EmitParticles(Frame frame, Replication options)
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
        bool flame = options.Emitter == ParticleEmitterKind.Flame;
        double lifetime = flame ? options.FlameLifetime : 2 * (along + radius) / speed;
        long repeat = options.EmitterLoopSeconds is { } loop ? Math.Max(1, (long)Math.Round(loop * options.Density)) : 0;
        double rate = repeat == 0 ? options.Density : repeat / options.EmitterLoopSeconds!.Value;
        long last = (long)Math.Floor(options.EmitterTime * rate);
        long first = (long)Math.Ceiling(Math.Max(last - 16383, (options.EmitterTime - lifetime) * rate));
        var bounds = SKRect.Create(area.Width, area.Height);
        double baseX = flame ? frame.X + frame.Pixels.Width / 2d - area.X : area.Width / 2d;
        double baseY = flame ? frame.Y + frame.Pixels.Height / 2d - area.Y : area.Height / 2d;
        using var paint = flame ? new SKPaint() : null;
        for (long birth = first; birth <= last; birth++)
        {
            long slot = repeat == 0 ? birth : (birth % repeat + repeat) % repeat;
            uint key = unchecked((uint)slot * 0x9e3779b9u + (uint)options.Seed);
            double age = options.EmitterTime - birth / rate;
            double depth = 1 - RandomFraction(key ^ 0x85ebca6bu) * options.Depth * .8;
            double phase = Math.Tau * RandomFraction(key ^ 0xc2b2ae35u);
            double sway = Math.Sin(Math.Tau * options.WobbleRate * age + phase);
            double side = (RandomFraction(key) * 2 - 1) * (flame ? options.FlameWidth / 2 : across);
            double distance = age * speed;
            if (flame)
            {
                double progress = age / lifetime;
                double fade = options.FlameFade == 0 ? 1 :
                    Math.Clamp((1 - progress) / options.FlameFade, 0, 1);
                double flicker = 1 - options.FlameFlicker * (.5 + .5 * Math.Sin(Math.Tau * options.FlameFlickerRate * age + phase));
                paint!.Color = SKColors.White.WithAlpha(Byte(fade * flicker));
                if (paint.Color.Alpha == 0) continue;
                side += (sway - Math.Sin(phase)) * options.FlameSway * options.FlameWidth * .7;
            }
            else
            {
                distance -= along + radius * depth;
                side += sway * options.Wobble * options.Wobble * Math.Max(radius * 2, across * .32);
            }
            float width = (float)(source.Width * size * depth), height = (float)(source.Height * size * depth);
            float x = (float)(baseX + distance * dx - side * dy);
            float y = (float)(baseY + distance * dy + side * dx);
            var target = SKRect.Create(x - width / 2, y - height / 2, width, height);
            var extent = SKRect.Create(x - (float)radius, y - (float)radius, (float)(2 * radius), (float)(2 * radius));
            if (!extent.IntersectsWith(bounds)) continue;
            canvas.Save();
            canvas.RotateDegrees((float)options.ParticleRotation, x, y);
            canvas.DrawBitmap(bitmap, target, paint);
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
