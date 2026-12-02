using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Input;

namespace PhotoChop;

internal static class ToolCursors
{
    public static Cursor Clipping => Load("clipping");
    public static Cursor Pen => Load("pen");
    public static Cursor LayoutOpen => Load("layout-open");
    public static Cursor LayoutGrab => Load("layout-grab");
    public static Cursor Eraser => Load("eraser");
    public static Cursor Masker => Load("masker");
    public static Cursor Bucket => Load("bucket");
    public static Cursor Eyedropper => Load("eyedropper");
    public static Cursor Wand => Load("wand");
    public static Cursor WandAdd => Load("wand-add");
    public static Cursor WandSubtract => Load("wand-subtract");
    public static Cursor Rotate => Load("rotate");
    public static Cursor SelectionAdd => Load("marquee-add");
    public static Cursor SelectionSubtract => Load("marquee-subtract");

    private static readonly Dictionary<(string Name, int Size), Cursor> customCursors = new();
    private static readonly Dictionary<(int Id, int Size), Cursor> systemCursors = new();
    private static int size = 32;
    public static int Size { get => size; set => size = Math.Clamp(value, 16, 64); }

    public static Cursor Scaled(Cursor cursor)
    {
        int id = cursor == Cursors.Arrow ? 32512 : cursor == Cursors.IBeam ? 32513 : cursor == Cursors.Wait ? 32514 :
            cursor == Cursors.Cross ? 32515 : cursor == Cursors.SizeNWSE ? 32642 : cursor == Cursors.SizeNESW ? 32643 :
            cursor == Cursors.SizeWE ? 32644 : cursor == Cursors.SizeNS ? 32645 :
            cursor == Cursors.SizeAll || cursor == Cursors.ScrollAll ? 32646 : cursor == Cursors.Hand ? 32649 : 0;
        if (id == 0) return cursor;
        if (systemCursors.TryGetValue((id, Size), out var cached)) return cached;
        var handle = LoadImage(IntPtr.Zero, (IntPtr)id, 2, Size, Size, 0);
        return systemCursors[(id, Size)] = Wrap(handle) ?? cursor;
    }

    private sealed class CursorHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public CursorHandle(IntPtr value) : base(true) => SetHandle(value);
        protected override bool ReleaseHandle() => DestroyCursor(handle);
    }

    private static Cursor? Wrap(IntPtr pointer) => pointer == IntPtr.Zero
        ? null : CursorInteropHelper.Create(new CursorHandle(pointer));

    [DllImport("user32.dll", EntryPoint = "LoadImageW")]
    private static extern IntPtr LoadImage(IntPtr instance, IntPtr name, uint type, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconFromResourceEx(byte[] data, uint size, bool icon, uint version,
        int width, int height, uint flags);

    private static readonly Dictionary<string, System.Windows.Media.ImageSource> Icons = new();

    public static System.Windows.Media.ImageSource Icon(string name)
    {
        if (!Icons.TryGetValue(name, out var icon))
        {
            icon = new System.Windows.Media.Imaging.BitmapImage(new Uri($"pack://application:,,,/Cursors/{name}.png"));
            Icons.Add(name, icon);
        }
        return icon;
    }

    private static Cursor Load(string name)
    {
        if (customCursors.TryGetValue((name, Size), out var cached)) return cached;
        var resource = Application.GetResourceStream(new Uri($"Cursors/{name}.cur", UriKind.Relative));
        using var stream = resource!.Stream;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var source = buffer.ToArray();
        int offset = BitConverter.ToInt32(source, 18);
        var resourceData = new byte[source.Length - offset + 4];
        Array.Copy(source, 10, resourceData, 0, 4);
        Array.Copy(source, offset, resourceData, 4, source.Length - offset);
        var pointer = CreateIconFromResourceEx(resourceData, (uint)resourceData.Length, false, 0x00030000, Size, Size, 0);
        using var original = new MemoryStream(source);
        return customCursors[(name, Size)] = Wrap(pointer) ?? new Cursor(original);
    }
}
