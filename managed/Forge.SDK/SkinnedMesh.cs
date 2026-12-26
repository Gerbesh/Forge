using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Forge;

/// <summary>Shared, immutable rig, clips and indexed geometry from tools/skin.py.</summary>
public sealed class SkinnedMesh
{
    internal record struct Local(Vector3 Position, Quaternion Rotation, Vector3 Scale);
    internal readonly record struct Node(int Parent, Local Rest, Matrix4x4? Fixed);
    internal readonly record struct Bone(int Node, Matrix4x4 Inverse);
    internal readonly record struct Point(Vector3 P, Vector3 N, Vector3 Color,
        int A, int B, int C, int D, Vector4 Weight);
    internal sealed record Clip(float Duration, SkinTrack[] Tracks);

    internal readonly Node[] Rig;
    internal readonly Bone[] Bones;
    internal readonly Point[] Points;
    internal readonly int[] Indices;
    readonly Dictionary<string, int> joints = new(StringComparer.Ordinal);
    readonly Dictionary<string, Clip> clips = new(StringComparer.Ordinal);

    public IEnumerable<string> JointNames => joints.Keys;
    public IEnumerable<string> ClipNames => clips.Keys;
    public int VertexCount => Points.Length;
    public int TriangleCount => Indices.Length / 3;
    public int JointIndex(string name) => joints[name];
    public float Duration(string name) => clips[name].Duration;
    public SkinPose CreatePose() => new(this);
    internal Clip GetClip(string name) => clips[name];

    public static SkinnedMesh Load(string directory)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "manifest.json")),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            return new(json.RootElement, File.ReadAllBytes(Path.Combine(directory, "geometry.bin")));
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or ArgumentException or OverflowException
            or IndexOutOfRangeException)
        {
            throw new InvalidDataException($"Invalid skin in {directory}: {e.Message}", e);
        }
    }

    internal static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    internal static Vector4 Vector(JsonElement array, int size)
    {
        Check(array.GetArrayLength() == size, "Invalid vector size");
        Vector4 v = new(array[0].GetSingle(), array[1].GetSingle(), array[2].GetSingle(),
            size == 4 ? array[3].GetSingle() : 0);
        Check(float.IsFinite(v.LengthSquared()), "Invalid vector");
        return v;
    }

    static Matrix4x4 Matrix(JsonElement array)
    {
        // glTF column-major floats are already in row-vector order for System.Numerics.
        Check(array.GetArrayLength() == 16, "Invalid matrix size");
        var m = array.EnumerateArray().Select(v => v.GetSingle()).ToArray();
        Matrix4x4 matrix = new(m[0],m[1],m[2],m[3],m[4],m[5],m[6],m[7],
            m[8],m[9],m[10],m[11],m[12],m[13],m[14],m[15]);
        Check(m.All(float.IsFinite) && m[3] == 0 && m[7] == 0 && m[11] == 0 && m[15] == 1
            && MathF.Abs(matrix.GetDeterminant()) > 1e-10f, "Invalid bone matrix");
        return matrix;
    }

    static Node ReadNode(JsonElement item, int index)
    {
        int parent = item.GetProperty("parent").GetInt32();
        Check(parent >= -1 && parent < index, "Parents must precede children");
        if (item.TryGetProperty("matrix", out var matrix))
        {
            Check(item.GetPropertyCount() == 2, "Mixed TRS and matrix node");
            return new(parent, default, Matrix(matrix));
        }
        Vector3 Read(string key, Vector3 fallback) => item.TryGetProperty(key, out var a)
            ? Vector(a, 3).AsVector3() : fallback;
        var q = item.TryGetProperty("rotation", out var r) ? Vector(r, 4).AsQuaternion() : Quaternion.Identity;
        var scale = Read("scale", Vector3.One);
        Check(MathF.Abs(q.LengthSquared()-1) < .001f && MathF.Abs(scale.X*scale.Y*scale.Z) > 1e-10f,
            "Invalid rest rotation or scale");
        return new(parent, new(Read("translation", Vector3.Zero), Quaternion.Normalize(q), scale), null);
    }

    SkinnedMesh(JsonElement m, byte[] payload)
    {
        Check(m.GetProperty("version").GetInt32() == 2 && m.GetProperty("kind").GetString() == "skin"
            && m.GetProperty("skin_version").GetInt32() == 1 && m.GetProperty("validation").GetString() == "ok",
            "Expected a validated v1 skin");
        Check(Convert.ToHexStringLower(SHA256.HashData(payload)) == m.GetProperty("geometry_sha256").GetString(),
            "Geometry checksum mismatch");
        Rig = m.GetProperty("rig").EnumerateArray().Select(ReadNode).ToArray();
        var bones = new List<Bone>();
        var seen = new HashSet<int>();
        foreach (var b in m.GetProperty("bones").EnumerateArray())
        {
            var name = b.GetProperty("name").GetString();
            int node = b.GetProperty("node").GetInt32();
            Check(!string.IsNullOrWhiteSpace(name) && joints.TryAdd(name, bones.Count)
                && (uint)node < Rig.Length && seen.Add(node), "Invalid or duplicate joint");
            bones.Add(new(node, Matrix(b.GetProperty("inverse"))));
        }
        Bones = bones.ToArray();
        Check(Bones.Length is > 0 and <= 65536, "Invalid bone count");
        foreach (var entry in m.GetProperty("clips").EnumerateObject())
        {
            var tracks = entry.Value.EnumerateArray().Select(t => new SkinTrack(t, Rig)).ToArray();
            Check(!string.IsNullOrWhiteSpace(entry.Name) && tracks.Length > 0 &&
                tracks.DistinctBy(t => (t.Node, t.Path)).Count() == tracks.Length, "Invalid clip or duplicate track");
            clips.Add(entry.Name, new(tracks.Max(t => t.End), tracks));
        }
        var palette = m.GetProperty("materials").EnumerateArray().Select(StaticMesh.Color).ToArray();
        (Points, Indices) = Geometry(m.GetProperty("primitives"), payload, palette);
    }

    (Point[], int[]) Geometry(JsonElement parts, ReadOnlySpan<byte> bytes, Vector3[] palette)
    {
        static float F(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadSingleLittleEndian(b);
        static Vector3 V(ReadOnlySpan<byte> b) => new(F(b), F(b[4..]), F(b[8..]));
        static int J(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16LittleEndian(b);
        var points = new List<Point>();
        var indices = new List<int>();
        int offset = 0;
        foreach (var part in parts.EnumerateArray())
        {
            int start = points.Count;
            int count = part.GetProperty("vertices").GetInt32();
            int corners = checked(3 * part.GetProperty("triangles").GetInt32());
            Check(offset == part.GetProperty("offset").GetInt32() && count > 0 && corners > 0
                && checked(offset + 48*count + 4*corners) <= bytes.Length, "Invalid primitive span");
            var mat = part.GetProperty("material");
            var color = mat.ValueKind == JsonValueKind.Null ? Vector3.One : palette[mat.GetInt32()];
            for (int i = 0; i < count; ++i, offset += 48)
            {
                var row = bytes[offset..];
                var p = V(row);
                var n = V(row[12..]);
                int a = J(row[24..]), b = J(row[26..]), c = J(row[28..]), d = J(row[30..]);
                Vector4 w = new(V(row[32..]), F(row[44..]));
                Check(float.IsFinite(p.LengthSquared()) && Math.Abs(n.LengthSquared()-1) < .001f &&
                    Math.Max(Math.Max(a,b), Math.Max(c,d)) < Bones.Length &&
                    Vector4.Min(w, Vector4.Zero) == Vector4.Zero && Math.Abs(Vector4.Dot(w, Vector4.One)-1) < .0001f,
                    "Invalid skin vertex or weights");
                points.Add(new(p, n, color, a,b,c,d, w));
            }
            for (int i = 0; i < corners; ++i, offset += 4)
            {
                int index = BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
                Check((uint)index < count, "Invalid vertex index");
                indices.Add(start + index);
            }
        }
        Check(offset == bytes.Length && indices.Count > 0, "Empty or trailing geometry");
        return (points.ToArray(), indices.ToArray());
    }
}
