using System.Windows;
using System.Windows.Input;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;

namespace PhotoChop;

public partial class MainWindow
{
    private string? meshEditing;
    private sealed record MeshDrag(string Id, int Index, PuppetMesh Initial, SKRect Bounds, SKMatrix Inverse);
    private MeshDrag? meshDrag;

    private void EditPuppetMesh(string id)
    {
        meshEditing = id;
        UpdateCanvas();
        canvas.Focus();
        Say("Drag the mesh handles. Press Esc to finish mesh editing.");
    }

    private (Layer Part, SKMatrix World, SKRect Bounds)? MeshGeometry(Document doc)
    {
        if (meshEditing is null || active?.ActiveId != meshEditing ||
            doc.AllLayers().FirstOrDefault(layer => layer.Id == meshEditing && layer.PuppetPart is not null) is not { } part ||
            part.Children.FirstOrDefault(art => art.Id == part.PuppetPart!.ActiveVariant && art.Kind == LayerKind.Raster) is not { } art ||
            renderer.PuppetMeshBounds(art) is not { } bounds ||
            SkiaRenderer.WorldMatrix(doc.Layers, art.Id, SKMatrix.Identity) is not { } world)
            return null;
        return (part, world, bounds);
    }

    private void RefreshMeshOverlay(Document doc)
    {
        if (MeshGeometry(doc) is not { } mesh)
        {
            canvas.MeshHandles = [];
            return;
        }
        var offsets = (mesh.Part.PuppetPart!.Mesh ?? PuppetMesh.Flat()).Offsets;
        canvas.MeshHandles = offsets.Select((offset, index) =>
        {
            var point = mesh.World.MapPoint(mesh.Bounds.Left + (float)(index % 3 / 2d + offset.X) * mesh.Bounds.Width,
                mesh.Bounds.Top + (float)(index / 3 / 2d + offset.Y) * mesh.Bounds.Height);
            return new PointD(point.X, point.Y);
        }).ToArray();
    }

    private bool BeginMeshDrag(Document doc, Point point, MouseButton button)
    {
        if (button != MouseButton.Left || MeshGeometry(doc) is not { } geometry || !Editable(doc, geometry.Part.Id) ||
            !geometry.World.TryInvert(out var inverse)) return false;
        int handle = Array.FindIndex(canvas.MeshHandles, p => (new Point(p.X, p.Y) - point).Length * canvas.Zoom <= 9);
        if (handle < 0) return false;
        meshDrag = new(geometry.Part.Id, handle, geometry.Part.PuppetPart!.Mesh ?? PuppetMesh.Flat(), geometry.Bounds, inverse);
        gesture = "Puppet mesh";
        canvas.CaptureMouse();
        return true;
    }

    private PuppetMesh MeshAt(Point point, MeshDrag drag)
    {
        var local = drag.Inverse.MapPoint((float)point.X, (float)point.Y);
        var offsets = drag.Initial.Offsets.ToArray();
        offsets[drag.Index] = new(Math.Clamp((local.X - drag.Bounds.Left) / drag.Bounds.Width - drag.Index % 3 / 2d, -1, 1),
            Math.Clamp((local.Y - drag.Bounds.Top) / drag.Bounds.Height - (drag.Index / 3) / 2d, -1, 1));
        return new(offsets);
    }

    private bool PreviewMesh(Point point)
    {
        if (meshDrag is not { } drag || active?.Engine.Current is not { } doc) return false;
        preview = active.Engine.Preview(doc, Command.Of("puppet.mesh", MeshAt(point, drag), drag.Id));
        UpdateCanvas();
        return true;
    }

    private bool EndMeshDrag(Point point, MouseButton button)
    {
        if (meshDrag is not { } drag || button != MouseButton.Left) return false;
        var mesh = MeshAt(point, drag);
        CancelGesture();
        Run("puppet.mesh", mesh, drag.Id);
        return true;
    }
}
