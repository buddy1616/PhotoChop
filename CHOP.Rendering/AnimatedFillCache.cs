using System.IO.Compression;
using Chop.Core;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private readonly AnimatedFillCache animatedFills = new();

    private static AnimatedFillCache.Key? AnimatedFillKey(Layer layer, Effect[] effects, Area? area)
    {
        if (layer.Kind != LayerKind.Fill || layer.MaskEnabled && layer.Mask is not null ||
            ActiveVectorMask(layer.VectorMask) || effects is not
                [{ Kind: EffectKind.Noise, Enabled: true, Size: >= 2 } noise,
                 { Kind: EffectKind.MotionBlur, Enabled: true, A: >= .01, B: 0 } blur]) return null;
        int width = area?.Width ?? layer.Width, height = area?.Height ?? layer.Height;
        return (long)width * height >= 250_000 ? new(layer.Color, width, height, noise, blur) : null;
    }

    /// <summary>Retains compact, exact variants of animated coarse noise and horizontal blur.</summary>
    private sealed class AnimatedFillCache
    {
        private const long Budget = 32 * 1024 * 1024;
        internal readonly record struct Key(string Color, int Width, int Height, Effect Noise, Effect Blur);
        internal sealed record Entry(Key Key, int Width, int OffsetX, int[] Rows, byte[] Data, WeakReference<Pixels> Expanded)
        {
            public int PackedHeight => Rows[^1] + 1;
            public long Size => Data.LongLength + Rows.LongLength * sizeof(int);
            public Pixels TextureKey { get; } = new(Width, Rows[^1] + 1, []);
            public Pixels RowMapKey { get; } = new(1, Rows.Length, []);

            public Pixels ReadPacked()
            {
                var rgba = new byte[checked(Width * PackedHeight * 4)];
                using var input = new DeflateStream(new MemoryStream(Data, writable: false), CompressionMode.Decompress);
                input.ReadExactly(rgba);
                return new(Width, PackedHeight, rgba);
            }

            public Pixels CreateRowMap()
            {
                var rgba = new byte[Rows.Length * 4];
                for (int i = 0; i < Rows.Length; i++)
                {
                    rgba[i * 4] = (byte)Rows[i];
                    rgba[i * 4 + 1] = (byte)(Rows[i] >> 8);
                    rgba[i * 4 + 3] = 255;
                }
                return new(1, Rows.Length, rgba);
            }
        }
        private readonly Dictionary<Key, LinkedListNode<Entry>> lookup = new();
        private readonly LinkedList<Entry> recent = new();
        private long bytes;

        public Entry? Get(Key key)
        {
            lock (lookup)
            {
                if (!lookup.TryGetValue(key, out var node)) return null;
                recent.Remove(node);
                recent.AddFirst(node);
                return node.Value;
            }
        }

        public Frame? Find(Key key, int x, int y)
        {
            if (Get(key) is not { } entry) return null;
            if (entry.Expanded.TryGetTarget(out var retained)) return new(retained, x + entry.OffsetX, y);
            int stride = entry.Width * 4;
            int height = entry.Rows.Length;
            var compact = entry.ReadPacked().Rgba;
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
