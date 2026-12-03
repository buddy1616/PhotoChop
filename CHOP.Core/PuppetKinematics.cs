namespace Chop.Core;

public sealed record PuppetIkArgs(PointD Anchor, PointD Target);

internal static class PuppetKinematics
{
    public static Layer Solve(Layer group, string effector, PointD anchor, PointD target)
    {
        var joints = group.Children.ToDictionary(layer => layer.Id);
        var chain = new List<string>();
        for (string? current = effector; current is not null; current = joints[current].PuppetPart!.ParentId)
            chain.Add(current);
        if (chain.Count > 64) throw new InvalidDataException("Inverse kinematics supports up to 64 joints in one chain.");

        var result = group;
        var matrices = PuppetRig.Matrices(result);
        for (int pass = 0; pass < 16; pass++)
        {
            var tip = matrices[effector].Map(anchor.X, anchor.Y);
            if (Math.Abs(tip.X - target.X) + Math.Abs(tip.Y - target.Y) < .05) break;
            bool changed = false;
            foreach (string id in chain)
            {
                var node = joints[id];
                var part = node.PuppetPart!;
                if (node.Locked || part.LockRotation) continue;
                var joint = part.Joint;
                var basis = part.ParentId is { } parent ? matrices[parent] : Projective.Identity;
                var inverse = basis.Inverse();
                tip = matrices[effector].Map(anchor.X, anchor.Y);
                var before = inverse.Map(tip.X, tip.Y);
                var desired = inverse.Map(target.X, target.Y);
                double x = joint.Position.X + part.Attachment.X, y = joint.Position.Y + part.Attachment.Y;
                if (Math.Abs(before.X - x) + Math.Abs(before.Y - y) < 1e-8 ||
                    Math.Abs(desired.X - x) + Math.Abs(desired.Y - y) < 1e-8) continue;
                double angle = (Math.Atan2(desired.Y - y, desired.X - x) - Math.Atan2(before.Y - y, before.X - x)) * 180 / Math.PI;
                var next = PuppetRig.Constrain(part, joint with { Rotation = joint.Rotation + Math.IEEERemainder(angle, 360) }, honorLocks: true);
                if (Math.Abs(next.Rotation - joint.Rotation) < 1e-7) continue;
                joints[id] = node with { PuppetPart = part with { Local = next } };
                result = group with { Children = group.Children.Select(layer => joints[layer.Id]).ToArray() };
                matrices = PuppetRig.Matrices(result);
                changed = true;
            }
            if (!changed) break;
        }
        return result;
    }
}
