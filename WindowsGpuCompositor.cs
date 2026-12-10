using System.Runtime.InteropServices;
using System.Windows.Threading;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;

namespace PhotoChop;

/// <summary>Keeps the Win32 window, OpenGL context, and Skia GPU resources on one thread.</summary>
internal sealed class WindowsGpuCompositor : IDisposable
{
    private readonly TaskCompletionSource<Dispatcher> owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GlWindow? window;
    private SkiaRenderer.GpuCompositor? compositor;
    private string? failure;
    private int disposed;
    private long retryAfter;
    private long pressureCheckAfter;
    private readonly int textureOverrideMiB, resourceOverrideMiB;

    public sealed class DocumentResources
    {
        public volatile bool Closed;
        public long NextThumbnailAt;
    }

    private readonly GpuEffectOptions effectOptions;

    public WindowsGpuCompositor(int textureOverrideMiB = 0, int resourceOverrideMiB = 0,
        GpuEffectOptions? effectOptions = null)
    {
        this.effectOptions = effectOptions ?? new();
        this.textureOverrideMiB = textureOverrideMiB;
        this.resourceOverrideMiB = resourceOverrideMiB;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            owner.SetResult(dispatcher);
            try { Dispatcher.Run(); }
            finally
            {
                ReleaseGraphics();
            }
        }) { IsBackground = true, Name = "CHOP Skia GPU" };
        thread.Start();
    }

    public (Pixels? Pixels, string Backend) TryComposite(SkiaRenderer renderer, Document document, DocumentResources? resources = null)
    {
        var result = TryRender(renderer, document, resources, shareViewport: false);
        return (result.Pixels, result.Backend);
    }

    public VideoFrameRender TryCompositeVideo(SkiaRenderer renderer, Document document, DocumentResources resources)
    {
        var result = TryRender(renderer, document, resources, shareViewport: false, premultipliedReadback: true);
        return new(result.Pixels, result.Backend, Premultiplied: true, ReadbackMilliseconds: result.ReadbackMilliseconds);
    }

    internal sealed record Result(Pixels? Pixels, string Backend, WindowsGpuPresentation.Frame? Shared = null, Pixels? Thumbnail = null, double? ReadbackMilliseconds = null);

    public Result TryRender(SkiaRenderer renderer, Document document, DocumentResources? resources, bool shareViewport,
        bool premultipliedReadback = false)
    {
        if (SkiaRenderer.GpuIneligibilityReason(document) is { } reason) return new(null, $"CPU · {reason}");
        if (Volatile.Read(ref disposed) != 0 || resources?.Closed == true) return new(null, "CPU");
        try
        {
            return owner.Task.GetAwaiter().GetResult().Invoke<Result>(() =>
            {
                if (resources?.Closed == true) return new(null, "CPU · document closed");
                long now = Environment.TickCount64;
                if (failure is not null && now < retryAfter) return new(null, failure);
                try
                {
                    if (window is null)
                    {
                        using var timing = renderer.Diagnostics?.Measure("GPU OpenGL context initialization (CPU)");
                        window = new GlWindow(textureOverrideMiB, resourceOverrideMiB);
                    }
                    compositor ??= renderer.CreateGpuCompositor(window.Context, window.Budget, effectOptions);
                    if (Math.Max(document.Width, document.Height) > window.Context.MaxRenderTargetSize)
                        return new(null, "CPU · document exceeds GPU render target limits");

                    if (now >= pressureCheckAfter)
                    {
                        pressureCheckAfter = now + 5000;
                        if (window.CheckAvailableMemory() is < 128)
                        {
                            renderer.Diagnostics?.Count("GPU memory pressure trim");
                            compositor.TrimResources();
                            window.TrimPresentation();
                        }
                    }
                    renderer.Diagnostics?.GpuConfiguration(window.Adapter, window.AvailableMiB, window.Budget);
                    if (!shareViewport && resources is not null) resources.NextThumbnailAt = 0;
                    var presentation = shareViewport ? window.Presentation : null;
                    if (shareViewport && presentation is null)
                        renderer.Diagnostics?.Count("GPU shared viewport unavailable on adapter");
                    if (presentation is not null)
                    {
                        WindowsGpuPresentation.Frame? frame = null;
                        Pixels? thumbnail = null, readback = null;
                        try
                        {
                            if (compositor.Present(document, surface =>
                            {
                                frame = presentation.Share(window.Context, surface, document.Width, document.Height, renderer.Diagnostics);
                                if (frame is null)
                                {
                                    renderer.Diagnostics?.Count("GPU shared viewport readback fallback");
                                    readback = compositor.ReadSurface(surface, document.Width, document.Height, window.MeasureExecution);
                                    return true;
                                }
                                if (resources is null || now >= resources.NextThumbnailAt)
                                {
                                    thumbnail = compositor.ReadThumbnail(surface, document.Width, document.Height, 144);
                                    if (resources is not null) resources.NextThumbnailAt = now + 100;
                                }
                                return true;
                            }, resources))
                            {
                                if (readback is not null) return new(readback, "GPU · Skia OpenGL");
                                var result = new Result(null, "GPU · shared WPF surface", frame, thumbnail);
                                frame = null;
                                return result;
                            }
                        }
                        finally { frame?.Dispose(); }
                    }
                    if (compositor.Composite(document, renderer.Diagnostics is null ? null : window.MeasureExecution, resources, premultipliedReadback) is { } pixels)
                        return new(pixels, "GPU · Skia OpenGL", ReadbackMilliseconds: compositor.LastReadbackMilliseconds);

                    compositor.TrimResources();
                    return new(null, "CPU · GPU surface unavailable");
                }
                catch (Exception error) when (error is InvalidOperationException or ExternalException or
                    DllNotFoundException or EntryPointNotFoundException or NotSupportedException)
                {
                    failure = window is null ? "CPU · OpenGL unavailable" : "CPU · GPU context or resource failure";
                    retryAfter = Environment.TickCount64 + 10_000;
                    System.Diagnostics.Debug.WriteLine($"CHOP GPU fallback: {error.Message}");
                    renderer.Diagnostics?.Count("GPU context reset");
                    ReleaseGraphics();
                    return new(null, failure);
                }
            });
        }
        catch (OperationCanceledException) { return new(null, "CPU"); }
    }

    public Pixels? ReadViewportPixel(Document document, DocumentResources resources, int x, int y)
    {
        if (Volatile.Read(ref disposed) != 0 || resources.Closed) return null;
        try
        {
            return owner.Task.GetAwaiter().GetResult().Invoke(() => compositor?.ReadPixel(document, resources, x, y));
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or ExternalException)
        { return null; }
    }

    public async Task ReleaseDocument(DocumentResources resources)
    {
        resources.Closed = true;
        if (Volatile.Read(ref disposed) != 0) return;
        var dispatcher = await owner.Task.ConfigureAwait(false);
        try
        {
            await dispatcher.InvokeAsync(() => compositor?.ReleaseDocument(resources)).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private void ReleaseGraphics()
    {
        try { compositor?.Dispose(); }
        finally
        {
            compositor = null;
            window?.Dispose();
            window = null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        owner.Task.GetAwaiter().GetResult().BeginInvokeShutdown(DispatcherPriority.Normal);
    }

    private sealed class GlWindow : IDisposable
    {
        private IntPtr window, dc, gl, library;
        private GRGlInterface? api;
        private GRContext? context;
        private GlRenderTimer? renderTimer;
        private WindowsGpuPresentation? presentation;
        private bool triedPresentation;
        public WindowsGpuPresentation? Presentation
        {
            get
            {
                if (!triedPresentation)
                {
                    triedPresentation = true;
                    presentation = WindowsGpuPresentation.TryCreate(window, Resolve);
                }
                return presentation;
            }
        }
        private bool triedRenderTimer;
        public GRContext Context => context!;

        public void TrimPresentation() => presentation?.TrimFreeSurfaces();

        private readonly int memoryQuery;
        public string Adapter { get; }
        public int? AvailableMiB { get; private set; }
        public GpuCacheBudget Budget { get; }

        public GlWindow(int textureOverrideMiB, int resourceOverrideMiB)
        {
            try
            {
                library = NativeLibrary.Load("opengl32.dll", typeof(GlWindow).Assembly, DllImportSearchPath.System32);
                window = CreateWindowEx(0, "STATIC", "CHOP OpenGL", 0x80000000, 0, 0, 1, 1,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (window == IntPtr.Zero || (dc = GetDC(window)) == IntPtr.Zero) throw Unavailable();
                var format = new PixelFormat
                {
                    Size = (ushort)Marshal.SizeOf<PixelFormat>(), Version = 1,
                    Flags = 0x24, // PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL
                    ColorBits = 32, AlphaBits = 8
                };
                int choice = ChoosePixelFormat(dc, ref format);
                if (choice == 0 || DescribePixelFormat(dc, choice, format.Size, ref format) == 0 ||
                    (format.Flags & 0x40) != 0 || !SetPixelFormat(dc, choice, ref format)) // PFD_GENERIC_FORMAT
                    throw Unavailable();
                gl = wglCreateContext(dc);
                if (gl == IntPtr.Zero || !wglMakeCurrent(dc, gl)) throw Unavailable();
                Adapter = Marshal.PtrToStringAnsi(glGetString(0x1F01)) ?? "Unknown OpenGL renderer";
                string[] extensions = (Marshal.PtrToStringAnsi(glGetString(0x1F03)) ?? "").Split(' ');
                memoryQuery = extensions.Contains("GL_NVX_gpu_memory_info") ? 0x9049 :
                    extensions.Contains("GL_ATI_meminfo") ? 0x87FC : 0;
                Budget = GpuCacheBudget.Choose(CheckAvailableMemory(), textureOverrideMiB, resourceOverrideMiB);
                System.Diagnostics.Debug.WriteLine($"CHOP OpenGL renderer: {Adapter}");
                api = GRGlInterface.CreateOpenGl(Resolve) ?? throw Unavailable();
                context = GRContext.CreateGl(api) ?? throw Unavailable();
            }
            catch { Dispose(); throw; }
        }

        public int? CheckAvailableMemory()
        {
            if (memoryQuery == 0) return null;
            // ATI reports four values; the first is total free texture memory, in KiB.
            var values = new int[4];
            glGetIntegerv((uint)memoryQuery, values);
            return AvailableMiB = values[0] > 0 ? values[0] / 1024 : null;
        }

        public void MeasureExecution(SKSurface surface, RenderDiagnostics collector)
        {
            if (!triedRenderTimer)
            {
                triedRenderTimer = true;
                string? version = Marshal.PtrToStringAnsi(glGetString(0x1F02)); // GL_VERSION
                if (Version.TryParse(version?.Split(' ')[0], out var glVersion) && glVersion >= new Version(3, 3))
                    renderTimer = GlRenderTimer.TryCreate(Resolve);
            }
            renderTimer?.Sample(surface, collector);
        }

        private IntPtr Resolve(string name)
        {
            IntPtr address = wglGetProcAddress(name);
            return address.ToInt64() is 0 or 1 or 2 or 3 or -1
                ? (NativeLibrary.TryGetExport(library, name, out var core) ? core : IntPtr.Zero)
                : address;
        }

        private static InvalidOperationException Unavailable() => new("No usable hardware OpenGL context.");

        public void Dispose()
        {
            renderTimer?.Dispose();
            presentation?.Dispose();
            context?.Dispose();
            api?.Dispose();
            if (gl != IntPtr.Zero)
            {
                wglMakeCurrent(IntPtr.Zero, IntPtr.Zero);
                wglDeleteContext(gl);
            }
            if (dc != IntPtr.Zero) ReleaseDC(window, dc);
            if (window != IntPtr.Zero) DestroyWindow(window);
            if (library != IntPtr.Zero) NativeLibrary.Free(library);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PixelFormat
        {
            public ushort Size, Version;
            public uint Flags;
            public byte PixelType, ColorBits, RedBits, RedShift, GreenBits, GreenShift, BlueBits, BlueShift,
                AlphaBits, AlphaShift, AccumBits, AccumRedBits, AccumGreenBits, AccumBlueBits, AccumAlphaBits,
                DepthBits, StencilBits, AuxBuffers, LayerType, Reserved;
            public uint LayerMask, VisibleMask, DamageMask;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(uint extraStyle, string className, string title, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
        [DllImport("gdi32.dll")] private static extern int ChoosePixelFormat(IntPtr dc, ref PixelFormat format);
        [DllImport("gdi32.dll")] private static extern int DescribePixelFormat(IntPtr dc, int index, uint size, ref PixelFormat format);
        [DllImport("gdi32.dll")] private static extern bool SetPixelFormat(IntPtr dc, int index, ref PixelFormat format);
        [DllImport("opengl32.dll")] private static extern IntPtr glGetString(uint name);
        [DllImport("opengl32.dll")] private static extern void glGetIntegerv(uint name, [Out] int[] values);
        [DllImport("opengl32.dll")] private static extern IntPtr wglCreateContext(IntPtr dc);
        [DllImport("opengl32.dll")] private static extern bool wglMakeCurrent(IntPtr dc, IntPtr context);
        [DllImport("opengl32.dll")] private static extern bool wglDeleteContext(IntPtr context);
        [DllImport("opengl32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr wglGetProcAddress(string name);
    }
}
