using System.Numerics;
using static Forge.SkinnedMesh;

namespace Forge;

/// <summary>One actor's reusable pose. Every sample is absolute, including after rewind.</summary>
public sealed class SkinPose
{
    readonly SkinnedMesh mesh;
    readonly Local[] locals, other;
    readonly Matrix4x4[] global, palette;
    readonly Matrix4x4?[] targets;
    readonly Vertex[] vertices;
    bool dirty;
    // The renderer and inspector can both visit one simulation sample many times.
    // Keep only the last placement in the actor's existing scratch buffer.
    (string? Name, float Time, bool Loop)? sample;
    (uint Id, BoneFrame Placement)? drawn;

    internal SkinPose(SkinnedMesh mesh)
    {
        this.mesh = mesh;
        locals = new Local[mesh.Rig.Length];
        other = new Local[locals.Length];
        global = new Matrix4x4[locals.Length];
        targets = new Matrix4x4?[locals.Length];
        palette = new Matrix4x4[mesh.Bones.Length];
        vertices = new Vertex[mesh.VertexCount];
        Reset();
    }

    void Read(Local[] result, string? name, float seconds, bool loop)
    {
        if (!float.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        var clip = name == null ? null : mesh.GetClip(name);
        for (int i = 0; i < result.Length; ++i) result[i] = mesh.Rig[i].Rest;
        if (clip == null) return;
        if (loop && clip.Duration > 0)
        {
            seconds %= clip.Duration;
            if (seconds < 0) seconds += clip.Duration;
        }
        foreach (var track in clip.Tracks) track.Sample(seconds, ref result[track.Node]);
    }

    public void Reset() => Sample(null, 0);

    public void Sample(string? name, float seconds, bool loop = false)
    {
        if (sample == (name, seconds, loop)) return;
        sample = null;
        Read(locals, name, seconds, loop);
        Array.Clear(targets);
        sample = (name, seconds, loop);
        dirty = true;
    }

    /// <summary>Blend local transforms, before applying hierarchy or IK constraints.</summary>
    public void Blend(string from, float firstTime, string to, float secondTime, float weight, bool loop = false)
    {
        if (!(weight >= 0 && weight <= 1)) throw new ArgumentOutOfRangeException(nameof(weight));
        Read(other, to, secondTime, loop);
        Sample(from, firstTime, loop);
        sample = null;
        dirty = true;
        for (int i = 0; i < locals.Length; ++i)
        {
            if (mesh.Rig[i].Fixed != null) continue;
            ref var a = ref locals[i];
            ref var b = ref other[i];
            a.Position = Vector3.Lerp(a.Position, b.Position, weight);
            a.Rotation = Quaternion.Slerp(a.Rotation, b.Rotation, weight);
            a.Scale = Vector3.Lerp(a.Scale, b.Scale, weight);
        }
    }

    /// <summary>Override an absolute model-space bone frame until the next sample. Children inherit it.</summary>
    public void Target(int joint, Matrix4x4 frame)
    {
        Check(float.IsFinite(frame.GetDeterminant()) && MathF.Abs(frame.GetDeterminant()) > 1e-10f &&
            frame.M14 == 0 && frame.M24 == 0 && frame.M34 == 0 && frame.M44 == 1, "Invalid bone target");
        targets[mesh.Bones[joint].Node] = frame;
        sample = null;
        dirty = true;
    }

    void Resolve()
    {
        if (!dirty) return;
        drawn = null;
        for (int i = 0; i < locals.Length; ++i)
        {
            ref readonly var node = ref mesh.Rig[i];
            ref readonly var t = ref locals[i];
            var m = node.Fixed ?? (Matrix4x4.CreateScale(t.Scale) * Matrix4x4.CreateFromQuaternion(t.Rotation)
                * Matrix4x4.CreateTranslation(t.Position));
            global[i] = targets[i] ?? (node.Parent < 0 ? m : m * global[node.Parent]);
        }
        for (int i = 0; i < palette.Length; ++i)
        {
            ref readonly var bone = ref mesh.Bones[i];
            palette[i] = bone.Inverse * global[bone.Node];
        }
        dirty = false;
    }

    public Matrix4x4 Joint(int index)
    {
        Resolve();
        return global[mesh.Bones[index].Node];
    }

    Matrix4x4 Weighted(in Point p)
    {
        var m = palette[p.A] * p.Weight.X;
        if (p.Weight.Y != 0) m += palette[p.B] * p.Weight.Y;
        if (p.Weight.Z != 0) m += palette[p.C] * p.Weight.Z;
        if (p.Weight.W != 0) m += palette[p.D] * p.Weight.W;
        return m;
    }

    public Vector3 Position(int index)
    {
        Resolve();
        ref readonly var p = ref mesh.Points[index];
        return Vector3.Transform(p.P, Weighted(in p));
    }

    static Vector3 Normal(Vector3 n, in Matrix4x4 m)
    {
        // Cofactor matrix is inverse transpose up to determinant. Avoid a 4x4 inverse per vertex.
        Vector3 x = new(m.M11, m.M12, m.M13), y = new(m.M21, m.M22, m.M23), z = new(m.M31, m.M32, m.M33);
        var a = Vector3.Cross(y, z);
        var v = n.X*a + n.Y*Vector3.Cross(z,x) + n.Z*Vector3.Cross(x,y);
        if (v.LengthSquared() < 1e-20f) return n;
        return Vector3.Normalize(Vector3.Dot(x,a) < 0 ? -v : v);
    }

    public void AppendTo(List<Vertex> output, uint id, BoneFrame placement)
    {
        Resolve();
        if (drawn != (id, placement))
        {
            for (int i = 0; i < vertices.Length; ++i)
            {
                ref readonly var p = ref mesh.Points[i];
                var m = Weighted(in p);
                vertices[i] = new(placement.Point(Vector3.Transform(p.P, m)),
                    Vector3.Transform(Normal(p.N, in m), placement.Rotation), p.Color, id);
            }
            drawn = (id, placement);
        }
        output.EnsureCapacity(checked(output.Count + mesh.Indices.Length));
        foreach (int i in mesh.Indices) output.Add(vertices[i]);
    }
}
