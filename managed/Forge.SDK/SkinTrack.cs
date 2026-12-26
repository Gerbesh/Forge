using System.Numerics;
using System.Text.Json;
using static Forge.SkinnedMesh;

namespace Forge;

internal sealed class SkinTrack
{
    enum Curve { Linear, Step, Cubic }
    readonly Curve curve;
    readonly float[] times;
    readonly Vector4[] values;
    internal int Node { get; }
    internal string Path { get; }
    internal float End => times[^1];

    internal SkinTrack(JsonElement t, Node[] rig)
    {
        Node = t.GetProperty("node").GetInt32();
        Check((uint)Node < rig.Length && rig[Node].Fixed is null, "Invalid animation target");
        Path = t.GetProperty("path").GetString() ?? "";
        Check(Path is "rotation" or "translation" or "scale", "Invalid track path");
        curve = t.GetProperty("mode").GetString() switch
        {
            "LINEAR" => Curve.Linear, "STEP" => Curve.Step, "CUBICSPLINE" => Curve.Cubic,
            _ => throw new InvalidDataException("Unknown interpolation")
        };
        times = t.GetProperty("times").EnumerateArray().Select(v => v.GetSingle()).ToArray();
        values = t.GetProperty("values").EnumerateArray().Select(v => Vector(v, Path == "rotation" ? 4 : 3)).ToArray();
        Check(times.Length > 0 && values.Length == checked(times.Length * (curve == Curve.Cubic ? 3 : 1)),
            "Mismatched key count");
        for (int i = 0; i < times.Length; ++i)
        {
            Check(float.IsFinite(times[i]) && times[i] >= 0 && (i == 0 || times[i] > times[i-1]), "Invalid key time");
            var key = Key(i);
            if (Path == "rotation") Check(Math.Abs(key.Length()-1) < .001f, "Non-unit rotation");
            if (Path == "scale") Check(key.X != 0 && key.Y != 0 && key.Z != 0, "Singular scale");
        }
    }

    Vector4 Key(int i) => values[curve == Curve.Cubic ? 3*i+1 : i];

    Vector4 At(float time)
    {
        if (time <= times[0]) return Key(0);
        if (time >= End) return Key(times.Length-1);
        int index = Array.BinarySearch(times, time);
        if (index >= 0) return Key(index);
        int i = ~index - 1;
        if (curve == Curve.Step) return Key(i);
        float span = times[i+1] - times[i], u = (time - times[i])/span;
        if (curve == Curve.Cubic)
        {
            // glTF Hermite tangents are derivatives per second, including for quaternions.
            float s = 1-u;
            return (s*s*(1+2*u))*Key(i) + (u*u*(1+2*s))*Key(i+1)
                + (span*s*u)*(s*values[3*i+2] - u*values[3*i+3]);
        }
        if (Path == "rotation")
            return Quaternion.Slerp(values[i].AsQuaternion(), values[i+1].AsQuaternion(), u).AsVector4();
        return Vector4.Lerp(values[i], values[i+1], u);
    }

    internal void Sample(float time, ref Local local)
    {
        var v = At(time);
        switch (Path)
        {
            case "translation": local.Position = v.AsVector3(); break;
            case "scale": local.Scale = v.AsVector3(); break;
            case "rotation":
                Check(v.LengthSquared() > 1e-12f, "Zero interpolated quaternion");
                local.Rotation = Quaternion.Normalize(v.AsQuaternion());
                break;
        }
    }
}
