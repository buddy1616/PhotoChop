namespace Chop.Core;

public enum PuppetMode { Rig, Pose }

public sealed record PuppetJoint(PointD Position = default, double Rotation = 0, double ScaleX = 1, double ScaleY = 1, Projective? Affine = null)
{
    public const double MinScale = .001;
    public const double MaxScale = 1000;

    public Projective Matrix(PointD pivot, PointD attachment) =>
        (Affine ?? Projective.Identity).Then(PuppetRig.Translation(-pivot.X, -pivot.Y))
            .Then(new Transform(Position.X + attachment.X, Position.Y + attachment.Y, ScaleX, ScaleY, Rotation).NativeMatrix());
}

public sealed record PuppetPart(string? ParentId = null, PointD Pivot = default, PointD Attachment = default,
    PuppetJoint? Local = null, Projective? Binding = null, double? Minimum = null, double? Maximum = null,
    bool LockPosition = false, bool LockRotation = false, bool LockScale = false, string? ActiveVariant = null, PuppetMesh? Mesh = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public PuppetJoint Joint => Local ?? new();
    [System.Text.Json.Serialization.JsonIgnore] public Projective LocalMatrix => (Binding ?? Projective.Identity).Then(Joint.Matrix(Pivot, Attachment));
}

public sealed record PuppetPosePart(string Id, PuppetJoint Joint, string? Variant, bool Visible, double Opacity, PuppetMesh? Mesh = null);
public sealed record PuppetPose(PuppetPosePart[] Parts);
public sealed record PuppetGroup(PuppetMode Mode = PuppetMode.Rig, bool ShowRig = true,
    PuppetPose? Rest = null, Dictionary<string, PuppetPose>? Poses = null);
public sealed record PuppetCreate(string Id, string Name, string? Parent = null, string? Before = null);
public sealed record PuppetWrap(string Id, string GroupId, string? Name = null, PointD? CanvasPivot = null);
public sealed record PuppetReparent(string? ParentId);
public sealed record PuppetPoseAction(string Action, string? Name = null, string? Destination = null, string? PartId = null);
public sealed record PuppetOptions(PuppetMode Mode, bool ShowRig);

public static class PuppetRig
{
    internal static Projective Translation(double x, double y) => new(1, 0, x, 0, 1, y);

    public static Dictionary<string, Projective> Matrices(Layer group)
    {
        var parts = group.Children.ToDictionary(part => part.Id);
        var matrices = new Dictionary<string, Projective>(StringComparer.Ordinal);
        var path = new HashSet<string>(StringComparer.Ordinal);
        Projective Resolve(Layer layer)
        {
            if (matrices.TryGetValue(layer.Id, out var known)) return known;
            if (!path.Add(layer.Id)) throw new InvalidDataException("Puppet joints cannot form a cycle.");
            var part = layer.PuppetPart ?? throw new InvalidDataException("A puppet group can contain only puppet parts.");
            Validate(part);
            var matrix = part.LocalMatrix;
            if (part.ParentId is { } id)
            {
                if (!parts.TryGetValue(id, out var parent)) throw new InvalidDataException("The parent joint must belong to the same puppet.");
                matrix = matrix.Then(Resolve(parent));
            }
            path.Remove(layer.Id);
            return matrices[layer.Id] = matrix;
        }
        foreach (var part in group.Children) Resolve(part);
        return matrices;
    }

    internal static void Validate(PuppetPart part)
    {
        var joint = part.Joint;
        if (!(new[] { joint.Position.X, joint.Position.Y, part.Pivot.X, part.Pivot.Y, part.Attachment.X, part.Attachment.Y,
            joint.ScaleX, joint.ScaleY, joint.Rotation, part.Minimum ?? 0, part.Maximum ?? 0 }).All(double.IsFinite) ||
            joint.ScaleX is < PuppetJoint.MinScale or > PuppetJoint.MaxScale || joint.ScaleY is < PuppetJoint.MinScale or > PuppetJoint.MaxScale || part.Minimum > part.Maximum)
            throw new InvalidDataException("Invalid puppet joint coordinates, scale, or rotation limits.");
        part.Mesh?.Validate();
        part.LocalMatrix.Inverse();
    }

    internal static Layer Synchronize(Layer group)
    {
        var matrices = Matrices(group);
        var children = group.Children.Select(part =>
        {
            var transform = RenderTransform(matrices[part.Id]);
            string? active = part.PuppetPart!.ActiveVariant;
            if (active is not null && !part.Children.Any(art => art.Id == active))
                throw new InvalidDataException("The active variant must belong to this part.");
            var art = part.Children.Select(layer => layer.Visible && layer.Id != active
                ? layer with { Visible = false } : layer).ToArray();
            bool sameArtwork = art.SequenceEqual(part.Children, ReferenceEqualityComparer.Instance);
            return part.TransformsEnabled && part.Transform == transform && sameArtwork
                ? part : part with { Transform = transform, Children = sameArtwork ? part.Children : art, TransformsEnabled = true };
        }).ToArray();
        return children.SequenceEqual(group.Children, ReferenceEqualityComparer.Instance) ? group : group with { Children = children };
    }

    private static Transform RenderTransform(Projective matrix)
    {
        double scaleX = Math.Sqrt(matrix.A * matrix.A + matrix.D * matrix.D);
        if (scaleX < 1e-8 || Math.Abs(matrix.A * matrix.B + matrix.D * matrix.E) > 1e-7 ||
            Math.Abs(matrix.G) + Math.Abs(matrix.H) > 1e-10 || Math.Abs(matrix.I - 1) > 1e-10)
            return new(Warp: matrix);
        return new(matrix.C, matrix.F, scaleX, (matrix.A * matrix.E - matrix.B * matrix.D) / scaleX,
            Math.Atan2(matrix.D, matrix.A) * 180 / Math.PI);
    }

    internal static Layer ActivateVariant(Layer layer, string? variant)
    {
        if (layer.PuppetPart!.ActiveVariant == variant) return layer;
        return layer with
        {
            PuppetPart = layer.PuppetPart with { ActiveVariant = variant },
            Children = layer.Children.Select(art => art.Id == variant && !art.Visible ? art with { Visible = true } : art).ToArray()
        };
    }

    internal static PuppetPart Rebind(PuppetPart part, string? parentId, Projective before, Projective parent) =>
        part with { ParentId = parentId, Binding = before.Then(parent.Inverse())
            .Then(part.Joint.Matrix(part.Pivot, part.Attachment).Inverse()) };

    internal static PuppetPose Capture(Layer group) => new(group.Children.Select(part =>
        new PuppetPosePart(part.Id, part.PuppetPart!.Joint, part.PuppetPart.ActiveVariant, part.Visible, part.Opacity, part.PuppetPart.Mesh)).ToArray());

    internal static Layer Restore(Layer group, PuppetPose pose, string? only)
    {
        var entries = pose.Parts.ToDictionary(part => part.Id);
        var children = group.Children.Select(layer =>
        {
            if ((only is not null && layer.Id != only) || !entries.TryGetValue(layer.Id, out var saved)) return layer;
            var part = layer.PuppetPart!;
            string? variant = layer.Children.Any(art => art.Id == saved.Variant) ? saved.Variant : part.ActiveVariant;
            return ActivateVariant(layer with { Visible = saved.Visible, Opacity = saved.Opacity, PuppetPart = part with
            {
                Local = Constrain(part, saved.Joint, honorLocks: false), Mesh = saved.Mesh
            } }, variant);
        }).ToArray();
        if (only is null)
        {
            var order = pose.Parts.Select((part, index) => (part.Id, index)).ToDictionary(item => item.Id, item => item.index);
            children = children.OrderBy(part => order.GetValueOrDefault(part.Id, int.MaxValue)).ToArray();
        }
        return group with { Children = children };
    }

    internal static PuppetPart ApplyAffine(PuppetPart part, Projective transform)
    {
        var desired = part.Joint.Matrix(part.Pivot, part.Attachment).Then(transform);
        if (Math.Abs(desired.G) + Math.Abs(desired.H) > 1e-8 || Math.Abs(desired.I - 1) > 1e-8)
            throw new InvalidDataException("Puppet joints support affine transforms.");
        double scaleX = Math.Sqrt(desired.A * desired.A + desired.D * desired.D);
        double scaleY = (desired.A * desired.E - desired.B * desired.D) / scaleX;
        if (scaleX <= 0 || scaleY <= 0)
            throw new InvalidDataException("Puppet joint scales must be positive.");

        double angle = Math.Atan2(desired.D, desired.A) * 180 / Math.PI;
        double rotation = part.Joint.Rotation + Math.IEEERemainder(angle - part.Joint.Rotation, 360);
        var pivot = desired.Map(part.Pivot.X, part.Pivot.Y);
        var requested = new PuppetJoint(new(pivot.X - part.Attachment.X, pivot.Y - part.Attachment.Y), rotation, scaleX, scaleY);
        var limited = Constrain(part, requested, honorLocks: true);
        // Save shear with the pose so recalling an earlier pose also restores its local geometry.
        if (limited == requested && Math.Abs(desired.A * desired.B + desired.D * desired.E) > 1e-8)
            limited = limited with { Affine = desired.Then(limited.Matrix(part.Pivot, part.Attachment).Inverse()) };
        else if (limited != requested) limited = limited with { Affine = part.Joint.Affine };
        var result = part with { Local = limited };
        Validate(result);
        return result;
    }

    internal static PuppetJoint RestJoint(Layer layer, Document? document)
    {
        var part = layer.PuppetPart!;
        var rest = document?.AllLayers().FirstOrDefault(group => group.Puppet is not null &&
            group.Children.Any(child => child.Id == layer.Id))?.Puppet?.Rest;
        return rest?.Parts.FirstOrDefault(item => item.Id == layer.Id)?.Joint ??
            new PuppetJoint(new(part.Pivot.X - part.Attachment.X, part.Pivot.Y - part.Attachment.Y));
    }

    internal static PuppetJoint Constrain(PuppetPart part, PuppetJoint next, bool honorLocks) => next with
    {
        Position = honorLocks && part.LockPosition ? part.Joint.Position : next.Position,
        Rotation = honorLocks && part.LockRotation ? part.Joint.Rotation
            : Math.Clamp(next.Rotation, part.Minimum ?? double.NegativeInfinity, part.Maximum ?? double.PositiveInfinity),
        ScaleX = honorLocks && part.LockScale ? part.Joint.ScaleX : next.ScaleX,
        ScaleY = honorLocks && part.LockScale ? part.Joint.ScaleY : next.ScaleY
    };

    internal static Layer Remap(Layer layer, IReadOnlyDictionary<string, string> ids)
    {
        string? Id(string? old) => old is not null && ids.TryGetValue(old, out var id) ? id : null;
        PuppetPose RemapPose(PuppetPose pose) => new(pose.Parts.Where(part => ids.ContainsKey(part.Id))
            .Select(part => part with { Id = ids[part.Id], Variant = Id(part.Variant) }).ToArray());
        return layer with
        {
            PuppetPart = layer.PuppetPart is { } part ? part with { ParentId = Id(part.ParentId) ?? part.ParentId, ActiveVariant = Id(part.ActiveVariant) } : null,
            Puppet = layer.Puppet is { } group ? group with
            {
                Rest = group.Rest is { } rest ? RemapPose(rest) : null,
                Poses = group.Poses?.ToDictionary(item => item.Key, item => RemapPose(item.Value))
            } : null,
            Children = layer.Children.Select(item => Remap(item, ids)).ToArray()
        };
    }
}
