using System.Runtime.InteropServices;
using Chop.Rendering;
using SkiaSharp;

namespace PhotoChop;

/// <summary>OpenGL 3.3 timer query. Accessed only on the thread that owns the context.</summary>
internal sealed class GlRenderTimer : IDisposable
{
    private const uint TimeElapsed = 0x88BF;
    private const uint QueryResult = 0x8866;
    private const uint QueryResultAvailable = 0x8867;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void Generate(int count, out uint query);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void Delete(int count, ref uint query);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void Begin(uint target, uint query);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void End(uint target);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ReadAvailable(uint query, uint parameter, out int value);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ReadTime(uint query, uint parameter, out ulong value);

    private readonly Delete delete;
    private readonly Begin begin;
    private readonly End end;
    private readonly ReadAvailable ready;
    private readonly ReadTime result;
    private uint query;
    private RenderDiagnostics? pending;

    private GlRenderTimer(Generate generate, Delete delete, Begin begin, End end, ReadAvailable ready, ReadTime result)
    {
        this.delete = delete;
        this.begin = begin;
        this.end = end;
        this.ready = ready;
        this.result = result;
        generate(1, out query);
    }

    public static GlRenderTimer? TryCreate(Func<string, IntPtr> resolve)
    {
        T? Get<T>(string name) where T : Delegate => resolve(name) is var pointer && pointer != IntPtr.Zero
            ? Marshal.GetDelegateForFunctionPointer<T>(pointer) : null;
        return Get<Generate>("glGenQueries") is { } generate && Get<Delete>("glDeleteQueries") is { } delete &&
            Get<Begin>("glBeginQuery") is { } begin && Get<End>("glEndQuery") is { } end &&
            Get<ReadAvailable>("glGetQueryObjectiv") is { } ready && Get<ReadTime>("glGetQueryObjectui64v") is { } result
            ? new(generate, delete, begin, end, ready, result) : null;
    }

    public void Sample(SKSurface surface, RenderDiagnostics collector)
    {
        if (query == 0) return;
        if (pending is not null)
        {
            ready(query, QueryResultAvailable, out int available);
            if (available == 0) return;
            result(query, QueryResult, out ulong nanoseconds);
            pending.RecordGpuExecution(nanoseconds);
            pending = null;
        }

        begin(TimeElapsed, query);
        try
        {
            using var submit = collector.Measure("GPU surface flush and submit (CPU)");
            surface.Flush(submit: true, synchronous: false);
        }
        finally
        {
            end(TimeElapsed);
            pending = collector;
        }
    }

    public void Dispose()
    {
        if (query != 0) delete(1, ref query);
        query = 0;
        pending = null;
    }
}
