using System.Diagnostics;

namespace Chop.Rendering;

public sealed record RenderMetric(string Name, long Count, double TotalMilliseconds, double MaxMilliseconds, long Bytes)
{
    public double MeanMilliseconds => Count == 0 ? 0 : TotalMilliseconds / Count;
}

public sealed record RenderDiagnosticSnapshot(RenderMetric[] Metrics, double ViewportFramesPerSecond,
    string? Backend, long TextureCacheBytes, long SkiaResourceBytes,
    long PeakTextureCacheBytes, long PeakSkiaResourceBytes, string? GpuAdapter, int? GpuAvailableMiB, GpuCacheBudget? GpuBudget);

/// <summary>Optional, thread-safe aggregation shared by the renderer and desktop presentation.</summary>
public sealed class RenderDiagnostics
{
    private sealed class Metric
    {
        public long Count, Ticks, Peak, Bytes;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Metric> metrics = new();
    private readonly Queue<long> viewportFrames = new();
    private string? backend, gpuAdapter;
    private int? gpuAvailableMiB;
    private GpuCacheBudget? gpuBudget;
    private long textureBytes, skiaBytes, peakTextureBytes, peakSkiaBytes;
    private const int MaxMetrics = 256;

    public Measurement Measure(string name) => new(this, name, Stopwatch.GetTimestamp());

    public void Count(string name, long bytes = 0) => Record(name, 0, bytes);

    public void RecordElapsed(string name, long start, long bytes = 0)
    {
        if (start != 0) Record(name, Stopwatch.GetTimestamp() - start, bytes);
    }

    public void RecordGpuExecution(ulong nanoseconds) =>
        Record("GPU surface execution (timer query)", (long)(nanoseconds * (Stopwatch.Frequency / 1e9)), 0);

    private void Record(string name, long ticks, long bytes)
    {
        lock (gate)
        {
            if (!metrics.TryGetValue(name, out var metric))
            {
                if (metrics.Count >= MaxMetrics) name = "Other diagnostic samples";
                if (!metrics.TryGetValue(name, out metric)) metrics.Add(name, metric = new());
            }
            metric.Count++;
            metric.Ticks += ticks;
            metric.Peak = Math.Max(metric.Peak, ticks);
            metric.Bytes += bytes;
        }
    }

    public void Backend(string value)
    {
        lock (gate) backend = value;
    }

    public void GpuConfiguration(string adapter, int? availableMiB, GpuCacheBudget budget)
    {
        lock (gate) (gpuAdapter, gpuAvailableMiB, gpuBudget) = (adapter, availableMiB, budget);
    }

    internal void GpuMemory(long textures, long skiaResources)
    {
        lock (gate)
        {
            (textureBytes, skiaBytes) = (textures, skiaResources);
            peakTextureBytes = Math.Max(peakTextureBytes, textures);
            peakSkiaBytes = Math.Max(peakSkiaBytes, skiaResources);
        }
    }

    public void ViewportFrame()
    {
        lock (gate)
        {
            long now = Stopwatch.GetTimestamp();
            PruneFrames(now);
            viewportFrames.Enqueue(now);
        }
    }

    private void PruneFrames(long now)
    {
        while (viewportFrames.TryPeek(out long oldest) && now - oldest >= Stopwatch.Frequency)
            viewportFrames.Dequeue();
    }

    public RenderDiagnosticSnapshot Snapshot()
    {
        lock (gate)
        {
            PruneFrames(Stopwatch.GetTimestamp());
            double milliseconds = 1000d / Stopwatch.Frequency;
            return new(metrics.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new RenderMetric(pair.Key, pair.Value.Count, pair.Value.Ticks * milliseconds,
                    pair.Value.Peak * milliseconds, pair.Value.Bytes)).ToArray(),
                viewportFrames.Count, backend, textureBytes, skiaBytes, peakTextureBytes, peakSkiaBytes, gpuAdapter, gpuAvailableMiB, gpuBudget);
        }
    }

    public readonly struct Measurement(RenderDiagnostics owner, string name, long start) : IDisposable
    {
        public void Dispose() => owner?.RecordElapsed(name, start);
    }
}
