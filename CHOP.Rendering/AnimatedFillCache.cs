using System.IO.Compression;
using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private readonly AnimatedFillCache animatedFills = new();

    /// <summary>Retains compact, exact variants of animated coarse noise and horizontal blur.</summary>
    private sealed class AnimatedFillCache
    {
        private const long Budget = 32 * 1024 * 1024;
        internal readonly record struct Key(string Color, int Width, int Height, Effect Noise, Effect Blur);
        private sealed record Entry(Key Key, int Width, int OffsetX, int[] Rows, byte[] Data, WeakReference<Pixels> Expanded)
        {
            public long Size => Data.LongLength + Rows.LongLength * sizeof(int);
        }
        private readonly Dictionary<Key, LinkedListNode<Entry>> lookup = new();
        private readonly LinkedList<Entry> recent = new();
        private long bytes;

        public Frame? Find(Key key, int x, int y)
        {
            Entry entry;
            lock (lookup)
            {
                if (!lookup.TryGetValue(key, out var node)) return null;
                recent.Remove(node);
                recent.AddFirst(node);
                entry = node.Value;
            }

            if (entry.Expanded.TryGetTarget(out var retained)) return new(retained, x + entry.OffsetX, y);
            int stride = entry.Width * 4;
            int height = entry.Rows.Length;
            var compact = new byte[checked(stride * (entry.Rows[^1] + 1))];
            using (var input = new DeflateStream(new MemoryStream(entry.Data, writable: false), CompressionMode.Decompress))
                input.ReadExactly(compact);
            var output = new byte[checked(stride * height)];
            for (int row = 0; row < height; row++)
                compact.AsSpan(entry.Rows[row] * stride, stride).CopyTo(output.AsSpan(row * stride, stride));
            var pixels = new Pixels(entry.Width, height, output);
            entry.Expanded.SetTarget(pixels);
            return new(pixels, x + entry.OffsetX, y);
        }

        public void Remember(Key key, Frame frame, int sourceX)
        {
            if (CompressIdenticalRows(frame.Pixels) is not { } packed) return;
            using var stream = new MemoryStream();
            using (var compressor = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true))
                compressor.Write(packed.Pixels.Rgba);
            var entry = new Entry(key, frame.Pixels.Width, frame.X - sourceX, packed.Rows, stream.ToArray(), new(frame.Pixels));
            if (entry.Size > Budget) return;

            lock (lookup)
            {
                if (lookup.ContainsKey(key)) return;
                while (bytes + entry.Size > Budget || lookup.Count >= 256)
                {
                    var oldest = recent.Last!;
                    bytes -= oldest.Value.Size;
                    lookup.Remove(oldest.Value.Key);
                    recent.RemoveLast();
                }
                lookup.Add(key, recent.AddFirst(entry));
                bytes += entry.Size;
            }
        }
    }
}
