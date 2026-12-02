using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;

namespace PhotoChop;

/// <summary>Shares a Direct3D 9Ex texture with the OpenGL compositor and WPF when the driver supports WGL_NV_DX_interop.</summary>
internal sealed unsafe class WindowsGpuPresentation : IDisposable
{
    private const uint Texture2D = 0x0DE1, Rgba8 = 0x8058;
    private const int MaxSlots = 3;
    private const long MaxBytes = 64L * 1024 * 1024;
    private readonly IntPtr device, interop;
    private readonly SetShareHandle setShareHandle;
    private readonly CloseDevice close;
    private readonly RegisterObject register;
    private readonly UnregisterObject unregister;
    private readonly AccessObjects lockObjects, unlockObjects;
    private readonly List<Slot> slots = [];
    private bool disposed;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr OpenDevice(IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int SetShareHandle(IntPtr resource, IntPtr shareHandle);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int CloseDevice(IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr RegisterObject(IntPtr device, IntPtr resource, uint name, uint type, uint access);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int UnregisterObject(IntPtr device, IntPtr resource);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int AccessObjects(IntPtr device, int count, IntPtr* resources);

    private WindowsGpuPresentation(IntPtr window, Func<string, IntPtr> resolve)
    {
        var open = Load<OpenDevice>("wglDXOpenDeviceNV");
        setShareHandle = Load<SetShareHandle>("wglDXSetResourceShareHandleNV");
        close = Load<CloseDevice>("wglDXCloseDeviceNV");
        register = Load<RegisterObject>("wglDXRegisterObjectNV");
        unregister = Load<UnregisterObject>("wglDXUnregisterObjectNV");
        lockObjects = Load<AccessObjects>("wglDXLockObjectsNV");
        unlockObjects = Load<AccessObjects>("wglDXUnlockObjectsNV");

        if (Direct3DCreate9Ex(32, out var direct3d) < 0 || direct3d == IntPtr.Zero) throw Unavailable();
        try
        {
            var parameters = new PresentParameters
            {
                Width = 1, Height = 1, BackBufferFormat = 21, Count = 1, SwapEffect = 1,
                DeviceWindow = window, Windowed = 1
            };
            var create = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr, uint, PresentParameters*, IntPtr, IntPtr*, int>)Method(direct3d, 20);
            IntPtr created = IntPtr.Zero;
            // Hardware device, multithreaded COM access from WPF, software vertex processing for the unused draw pipeline.
            if (create(direct3d, 0, 1, window, 0x26, &parameters, IntPtr.Zero, &created) < 0 || created == IntPtr.Zero)
                throw Unavailable();
            device = created;
        }
        finally { Marshal.Release(direct3d); }

        interop = open(device);
        if (interop == IntPtr.Zero)
        {
            Marshal.Release(device);
            throw Unavailable();
        }

        T Load<T>(string name) where T : Delegate
        {
            var address = resolve(name);
            return address == IntPtr.Zero ? throw Unavailable() : Marshal.GetDelegateForFunctionPointer<T>(address);
        }
    }

    public static WindowsGpuPresentation? TryCreate(IntPtr window, Func<string, IntPtr> resolve)
    {
        try { return new(window, resolve); }
        catch (Exception error) when (error is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        { return null; }
    }

    public Frame? Share(GRContext context, SKSurface source, int width, int height, RenderDiagnostics? diagnostics)
    {
        if (disposed || (long)width * height * 4 > MaxBytes / 2) return null;
        Slot? slot = slots.FirstOrDefault(item => item.Free && item.Width == width && item.Height == height);
        if (slot is null)
        {
            long bytes = (long)width * height * 4;
            while (slots.Count >= MaxSlots || slots.Sum(item => item.Bytes) + bytes > MaxBytes)
            {
                slot = slots.FirstOrDefault(item => item.Free);
                if (slot is null) return null;
                slots.Remove(slot);
                Release(slot);
            }
            using var timing = diagnostics?.Measure("GPU shared viewport allocation (CPU)");
            slot = Allocate(width, height);
            if (slot is null) return null;
            slots.Add(slot);
            diagnostics?.Count("GPU shared viewport allocated bytes", slot.Bytes);
        }

        IntPtr registration = slot.Registration;
        if (lockObjects(interop, 1, &registration) == 0) return null;
        bool rendered = false;
        try
        {
            // The interop lock may change GL state outside of Skia's state cache.
            context.ResetContext();
            using var backend = new GRBackendTexture(width, height, false, new GRGlTextureInfo(Texture2D, slot.Name, Rgba8));
            using var shared = SKSurface.Create(context, backend, GRSurfaceOrigin.TopLeft, SKColorType.Rgba8888);
            if (shared is not null)
            {
                using var image = source.Snapshot();
                using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
                shared.Canvas.DrawImage(image, 0, 0, replace);
                using var timing = diagnostics?.Measure("GPU viewport copy flush (CPU)");
                shared.Flush(submit: true, synchronous: false);
                rendered = true;
            }
        }
        finally
        {
            using var timing = diagnostics?.Measure("GPU viewport interop unlock (CPU)");
            if (unlockObjects(interop, 1, &registration) == 0) rendered = false;
            context.ResetContext();
        }

        if (!rendered) return null;
        slot.Free = false;
        diagnostics?.Count("GPU shared viewport frame");
        return new Frame(slot.Surface, () => slot.Free = true);
    }

    private Slot? Allocate(int width, int height)
    {
        IntPtr texture = IntPtr.Zero, surface = IntPtr.Zero, registration = IntPtr.Zero;
        uint name = 0;
        bool created = false;
        try
        {
            var create = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, uint, IntPtr*, IntPtr*, int>)Method(device, 23);
            IntPtr handle = IntPtr.Zero;
            if (create(device, (uint)width, (uint)height, 1, 1, 21, 0, &texture, &handle) < 0 ||
                setShareHandle(texture, handle) == 0) return null;
            var level = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Method(texture, 18);
            if (level(texture, 0, &surface) < 0) return null;
            glGenTextures(1, &name);
            if (name == 0) return null;
            registration = register(interop, texture, name, Texture2D, 2); // WGL_ACCESS_WRITE_DISCARD_NV
            if (registration == IntPtr.Zero) return null;
            created = true;
            return new(width, height, texture, surface, name, registration);
        }
        finally
        {
            if (!created)
            {
                if (name != 0) glDeleteTextures(1, &name);
                if (surface != IntPtr.Zero) Marshal.Release(surface);
                if (texture != IntPtr.Zero) Marshal.Release(texture);
            }
        }
    }

    internal sealed class Frame : IDisposable
    {
        private Action? release;
        public IntPtr Surface { get; }
        public Frame(IntPtr surface, Action release)
        {
            Surface = surface;
            this.release = release;
            Marshal.AddRef(surface);
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref release, null) is not { } action) return;
            Marshal.Release(Surface);
            action();
        }
    }

    private sealed record Slot(int Width, int Height, IntPtr Texture, IntPtr Surface, uint Name, IntPtr Registration)
    {
        public long Bytes => (long)Width * Height * 4;
        public volatile bool Free = true;
    }

    public void TrimFreeSurfaces()
    {
        foreach (var slot in slots.Where(item => item.Free).ToArray())
        {
            slots.Remove(slot);
            Release(slot);
        }
    }

    private void Release(Slot slot)
    {
        unregister(interop, slot.Registration);
        uint name = slot.Name;
        glDeleteTextures(1, &name);
        Marshal.Release(slot.Surface);
        Marshal.Release(slot.Texture);
    }

    public void Dispose()
    {
        disposed = true;
        foreach (var slot in slots) Release(slot);
        slots.Clear();
        close(interop);
        Marshal.Release(device);
    }

    private static IntPtr Method(IntPtr instance, int index) => ((IntPtr**)instance)[0][index];
    private static InvalidOperationException Unavailable() => new("OpenGL and WPF surface sharing is unavailable.");

    [StructLayout(LayoutKind.Sequential)]
    private struct PresentParameters
    {
        public uint Width, Height, BackBufferFormat, Count, Multisample, MultisampleQuality, SwapEffect;
        public IntPtr DeviceWindow;
        public int Windowed, AutoDepthStencil;
        public uint DepthFormat, Flags, RefreshRate, Interval;
    }

    [DllImport("d3d9.dll")] private static extern int Direct3DCreate9Ex(uint version, out IntPtr device);
    [DllImport("opengl32.dll")] private static extern void glGenTextures(int count, uint* names);
    [DllImport("opengl32.dll")] private static extern void glDeleteTextures(int count, uint* names);
}

/// <summary>Owns the WPF back buffer on the UI thread and releases old slots only after detaching them.</summary>
internal sealed class SharedViewportImage : IDisposable
{
    private WindowsGpuPresentation.Frame? bound;
    public D3DImage Image { get; } = new();

    public bool Attach(WindowsGpuPresentation.Frame frame, int width, int height)
    {
        if (!Image.IsFrontBufferAvailable || !Image.TryLock(new Duration(TimeSpan.FromMilliseconds(4)))) return false;
        var previous = bound;
        try
        {
            Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, frame.Surface, enableSoftwareFallback: false);
            bound = frame;
            Image.AddDirtyRect(new Int32Rect(0, 0, width, height));
        }
        finally { Image.Unlock(); }
        previous?.Dispose();
        return true;
    }

    public void Dispose()
    {
        if (bound is not { } previous) return;
        Image.Lock();
        try
        {
            Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero);
            bound = null;
        }
        finally { Image.Unlock(); }
        previous.Dispose();
    }
}
