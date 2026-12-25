using System.Numerics;

namespace Forge;

/// <summary>Rigid joint transform. Compose child offsets in the parent's local axes.</summary>
public readonly record struct BoneFrame(Vector3 Position, Quaternion Rotation)
{
    public Vector3 Point(Vector3 local) => Position + Vector3.Transform(local, Rotation);
    public BoneFrame Child(Vector3 offset, Quaternion rotation) =>
        new(Point(offset), Quaternion.Normalize(Rotation * rotation));
}

public readonly record struct TwoBoneChain(Vector3 Root, Vector3 Joint, Vector3 Tip, bool Limited);

public static class Skeleton
{
    /// <summary>
    /// Solve two rigid links in one coordinate system. The bend direction selects the elbow
    /// or knee side. A target outside the reachable interval is projected to its nearest end.
    /// </summary>
    public static TwoBoneChain Solve(Vector3 root, Vector3 target, Vector3 bend, float upper, float lower)
    {
        var delta = target - root;
        float distance = delta.Length();
        if (!(upper > 0 && lower > 0) || !float.IsFinite(upper + lower)
            || !float.IsFinite(distance) || !float.IsFinite(bend.LengthSquared()))
            throw new ArgumentException("Expected finite joint inputs and positive link lengths.");

        var axis = distance > 0 ? delta / distance : Vector3.UnitZ;
        float span = Math.Clamp(distance, MathF.Abs(upper - lower), upper + lower);
        var lateral = bend - axis * Vector3.Dot(bend, axis);
        if (lateral.LengthSquared() < 1e-10f)
            lateral = Vector3.Cross(axis, MathF.Abs(axis.Y) < .9f ? Vector3.UnitY : Vector3.UnitX);
        lateral = Vector3.Normalize(lateral);

        // The middle joint lies on the intersection circle of the two reach spheres.
        // Equal lengths with a fully folded chain have no unique axial direction.
        double along = span == 0 ? 0 : ((double)upper * upper - (double)lower * lower
            + (double)span * span) / (2 * span);
        float radius = (float)Math.Sqrt(Math.Max(0, (double)upper * upper - along * along));
        var joint = root + axis * (float)along + lateral * radius;
        return new(root, joint, span == distance ? target : root + axis * span, span != distance);
    }
}
