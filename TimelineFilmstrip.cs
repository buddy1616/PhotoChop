using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

internal sealed class TimelineFilmstrip(VideoSource source, byte[] data, AudioClip clip)
{
    private static readonly ConditionalWeakTable<byte[], Dictionary<int, BitmapSource?>> cache = new();
    private static readonly SemaphoreSlim workers = new(2);
    private readonly Dictionary<int, BitmapSource?> images = cache.GetOrCreateValue(data);
    private HashSet<int> requested = [];
    private bool running;

    public void Draw(DrawingContext context, AudioSample sample, Rect bounds, double rowWidth,
        double visibleDuration, HashSet<int> wanted)
    {
        const double tileWidth = 64;
        double pixelsPerSecond = rowWidth / visibleDuration;
        context.PushClip(new RectangleGeometry(bounds));
        double first = Math.Max(0, Math.Floor(-bounds.Left / tileWidth) * tileWidth);
        double last = Math.Min(bounds.Width, rowWidth - bounds.Left);
        for (double offset = first; offset < last; offset += tileWidth)
        {
            double width = Math.Min(tileWidth, bounds.Width - offset);
            double at = sample.Position + (offset + width / 2) / pixelsPerSecond;
            if (sample.At(at, clip.TrimStart, clip.End(source.Duration)) is not { } point) continue;
            int frame = (int)Math.Floor(point.SourceTime * source.FramesPerSecond);
            wanted.Add(frame);
            if (!images.TryGetValue(frame, out var image) || image is null) continue;
            double height = bounds.Height - 2;
            double imageWidth = height * image.PixelWidth / image.PixelHeight;
            var tile = new Rect(bounds.Left + offset, bounds.Top + 1, width, height);
            context.PushClip(new RectangleGeometry(tile));
            context.DrawImage(image, new Rect(tile.Left + (width - imageWidth) / 2, tile.Top, imageWidth, height));
            context.Pop();
        }
        context.Pop();
    }

    public void Request(FrameworkElement row, HashSet<int> wanted)
    {
        if (!requested.SetEquals(wanted)) requested = new(wanted);
        if (!running && requested.Any(frame => !images.ContainsKey(frame))) _ = Load(row);
    }

    private async Task Load(FrameworkElement row)
    {
        running = true;
        try
        {
            // Avoid starting a decode for every intermediate zoom or scroll position.
            await Task.Delay(90);
            while (row.IsLoaded && row.IsVisible)
            {
                await workers.WaitAsync();
                try
                {
                    if (!row.IsLoaded || !row.IsVisible ||
                        requested.FirstOrDefault(frame => !images.ContainsKey(frame), -1) is not (>= 0 and var frame))
                        break;
                    if (images.Count >= 256)
                    {
                        int oldest = images.Keys.FirstOrDefault(key => !requested.Contains(key), -1);
                        if (oldest >= 0) images.Remove(oldest);
                    }
                    images[frame] = await Task.Run(() => Decode(frame));
                    row.InvalidateVisual();
                }
                finally { workers.Release(); }
            }
        }
        finally { running = false; }
    }

    private BitmapSource? Decode(int frame)
    {
        try
        {
            if (VideoMedia.Thumbnail(source, data, frame) is not { } pixels) return null;
            var bytes = pixels.Rgba;
            for (int i = 0; i < bytes.Length; i += 4)
                (bytes[i], bytes[i + 2]) = (bytes[i + 2], bytes[i]);
            var image = BitmapSource.Create(pixels.Width, pixels.Height, 96, 96, PixelFormats.Bgra32,
                null, bytes, pixels.Width * 4);
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        { return null; }
    }
}
