using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    /// <summary>Reuses the exact premultiplied backdrop below the first changing layer in an export.</summary>
    internal sealed class VideoFrameCache(SkiaRenderer renderer) : IDisposable
    {
        private Layer[] previous = [];
        private SKBitmap? backdrop;
        private Area region;
        internal int CachedLayerCount { get; private set; }

        public byte[] Render(Document frame)
        {
            var resolved = ResolveDocumentLighting(renderer.ResolveFloating(frame));
            var layers = renderer.ProfiledLayers(resolved);
            var area = new Area(0, 0, frame.Width, frame.Height);
            if (area != region)
            {
                previous = [];
                ResetBackdrop();
                region = area;
            }

            int stable = 0;
            while (stable < layers.Length && stable < previous.Length &&
                SameLayer(layers[stable], previous[stable], ignoreNonVisualAudioTime: true))
                stable++;
            // A clipping stack must always be rendered together, including its base.
            while (stable > 0 && ((stable < layers.Length && layers[stable].Clipped) ||
                (stable < previous.Length && previous[stable].Clipped)))
                stable--;

            if (stable < CachedLayerCount) ResetBackdrop();
            if (stable > CachedLayerCount)
            {
                ResetBackdrop();
                backdrop = Surface(area.Width, area.Height);
                using var baseCanvas = new SKCanvas(backdrop);
                baseCanvas.Clear(SKColors.Transparent);
                renderer.DrawTier(backdrop, baseCanvas, layers.AsSpan(0, stable), area, SKMatrix.Identity);
                baseCanvas.Flush();
                CachedLayerCount = stable;
            }
            else if (backdrop is not null)
                renderer.Diagnostics?.Count("MP4 cached backdrop reuse");

            using var output = Surface(area.Width, area.Height);
            using var canvas = new SKCanvas(output);
            if (backdrop is null) canvas.Clear(SKColors.Transparent);
            else
            {
                using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
                canvas.DrawBitmap(backdrop, 0, 0, replace);
            }
            renderer.DrawTier(output, canvas, layers.AsSpan(stable), area, SKMatrix.Identity);
            canvas.Flush();
            previous = layers;
            return Read(output).Rgba;
        }

        private void ResetBackdrop()
        {
            backdrop?.Dispose();
            backdrop = null;
            CachedLayerCount = 0;
        }

        public void Dispose() => ResetBackdrop();
    }
}
