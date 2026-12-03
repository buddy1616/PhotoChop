using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;

namespace PhotoChop;

internal sealed record PuppetHandle(string Id, PointD Point, PointD? Parent, bool Selected);

public partial class MainWindow
{
    private sealed record PuppetDrag(Document Document, Layer Group, Layer Part, MouseButton Button,
        Projective ToJointSpace, PointD Start, PointD? IkAnchor = null);
    private PuppetDrag? puppetDrag;
    private long lastPuppetPreview;

    private static Layer? ActivePuppet(Document doc, string? id) => doc.AllLayers()
        .FirstOrDefault(group => group.Puppet is not null && (group.Id == id || group.Children
            .Any(part => part.Id == id || part.Children.Any(variant => variant.Id == id))));

    private static PuppetHandle[] PuppetHandles(Document doc, Layer group, string? selected)
    {
        var parts = group.Children.ToDictionary(part => part.Id);
        PointD? Pivot(Layer layer)
        {
            if (SkiaRenderer.WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) is not { } world) return null;
            var part = layer.PuppetPart!;
            var original = (part.Binding ?? Projective.Identity).Inverse().Map(part.Pivot.X, part.Pivot.Y);
            var projected = world.MapPoint((float)original.X, (float)original.Y);
            return new(projected.X, projected.Y);
        }
        return group.Children.Where(layer => layer.Visible).Select(layer =>
            new PuppetHandle(layer.Id, Pivot(layer) ?? default,
                layer.PuppetPart!.ParentId is { } id ? Pivot(parts[id]) : null, layer.Id == selected)).ToArray();
    }

    private void RefreshPuppetOverlay(Document doc)
    {
        var selected = active?.ActiveId;
        canvas.PuppetHandles = ActivePuppet(doc, selected) is { Visible: true, Puppet: { ShowRig: true } } group
            ? PuppetHandles(doc, group, selected) : [];
    }

    private bool BeginPuppetDrag(Document doc, Point point, MouseButton button)
    {
        if (interactiveTransform is not null || button is not (MouseButton.Left or MouseButton.Right) ||
            ActivePuppet(doc, active?.ActiveId) is not { Visible: true, Puppet.ShowRig: true } group) return false;
        var handle = canvas.PuppetHandles.Where(item => Editable(doc, item.Id))
            .OrderBy(item => (new Point(item.Point.X, item.Point.Y) - point).LengthSquared)
            .FirstOrDefault(item => (new Point(item.Point.X, item.Point.Y) - point).Length * canvas.Zoom <= 9);
        bool ik = button == MouseButton.Left && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        var layer = handle is not null ? group.Children.Single(part => part.Id == handle.Id)
            : ik && ActiveLayer() is { PuppetPart: not null } selected && Editable(doc, selected.Id) &&
                SkiaRenderer.MoveBounds(doc, selected) is { } box && box.Contains((float)point.X, (float)point.Y) ? selected : null;
        if (layer is null) return false;
        var part = layer.PuppetPart!;
        if (SkiaRenderer.WorldMatrix(doc.Layers, layer.Id, SKMatrix.Identity) is not { } world) return false;
        var canvasMatrix = new Projective(world.ScaleX, world.SkewX, world.TransX,
            world.SkewY, world.ScaleY, world.TransY, world.Persp0, world.Persp1, world.Persp2);
        var inverse = part.LocalMatrix.Inverse().Then(canvasMatrix).Inverse();
        puppetDrag = new(doc, group, layer, button, inverse, inverse.Map(point.X, point.Y),
            ik ? canvasMatrix.Inverse().Map(point.X, point.Y) : null);
        SelectLayer(layer.Id, updateCanvas: false);
        gesture = "Puppet joint";
        lastPuppetPreview = 0;
        canvas.CaptureMouse();
        return true;
    }

    private Command? PuppetGestureCommand(Point point)
    {
        if (puppetDrag is not { } drag) return null;
        var part = drag.Part.PuppetPart!;
        var current = drag.ToJointSpace.Map(point.X, point.Y);
        var delta = new PointD(current.X - drag.Start.X, current.Y - drag.Start.Y);
        if (Math.Abs(delta.X) + Math.Abs(delta.Y) < 1e-6) return null;
        if (drag.IkAnchor is { } anchor)
            return Command.Of("puppet.ik", new PuppetIkArgs(anchor, new(point.X, point.Y)), drag.Part.Id);
        var joint = part.Joint;
        if (drag.Button == MouseButton.Left && drag.Group.Puppet!.Mode == PuppetMode.Rig)
        {
            var inverse = joint.Matrix(part.Pivot, part.Attachment).Inverse();
            var pivot = inverse.Map(joint.Position.X + part.Attachment.X + delta.X, joint.Position.Y + part.Attachment.Y + delta.Y);
            return Command.Of("puppet.configure", part with { Pivot = new(pivot.X, pivot.Y) }, drag.Part.Id);
        }
        if (drag.Button == MouseButton.Right)
        {
            if (part.LockRotation) return null;
            double x = joint.Position.X + part.Attachment.X, y = joint.Position.Y + part.Attachment.Y;
            double radians = Math.Atan2(current.Y - y, current.X - x) - Math.Atan2(drag.Start.Y - y, drag.Start.X - x);
            double rotation = joint.Rotation + Math.IEEERemainder(radians * 180 / Math.PI, 360);
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) rotation = Math.Round(rotation / 45) * 45;
            return Command.Of("puppet.joint", joint with { Rotation = rotation }, drag.Part.Id);
        }
        if (part.LockPosition) return null;
        if (part.ParentId is null)
        {
            var start = drag.ToJointSpace.Inverse().Map(drag.Start.X, drag.Start.Y);
            return Command.Of("layer.moveContent", new PointD(point.X - start.X, point.Y - start.Y), drag.Group.Id);
        }
        return Command.Of("puppet.joint", joint with { Position = new(joint.Position.X + delta.X, joint.Position.Y + delta.Y) }, drag.Part.Id);
    }

    private bool PreviewPuppetDrag(Point point)
    {
        if (puppetDrag is not { } drag || active is not { } session) return false;
        if (Stopwatch.GetElapsedTime(lastPuppetPreview).TotalMilliseconds < 12) return true;
        lastPuppetPreview = Stopwatch.GetTimestamp();
        var command = PuppetGestureCommand(point);
        try
        {
            using var timing = renderer.Diagnostics?.Measure("Interactive puppet pose edit");
            preview = command is null ? null : session.Engine.Preview(drag.Document, command);
            UpdateCanvas();
        }
        catch (InvalidDataException error) { Say(error.Message); }
        return true;
    }

    private bool EndPuppetDrag(Point point, MouseButton button)
    {
        if (puppetDrag is not { } drag || button != drag.Button) return false;
        var command = PuppetGestureCommand(point);
        if (active?.Engine.Current == drag.Document && command is not null)
        {
            active.KeepMoveFrame = true;
            Guard(() => active.Engine.Execute(command));
        }
        CancelGesture();
        Refresh();
        return true;
    }
}
