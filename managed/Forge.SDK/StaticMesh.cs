using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Forge;

/// <summary>Immutable model produced by tools/assets.py --pack. Does not require a renderer.</summary>
public sealed class StaticMesh
{
    readonly Dictionary<string, Vertex[]>[] levels;
    public string Source { get; }
    public string SourceSha256 { get; }
    public string GeometrySha256 { get; }
    public string ReviewStatus { get; }
    public int LevelCount => levels.Length;
    public int TriangleCount => TrianglesAt(0);
    public Vector3 Size { get; }
    public IReadOnlyDictionary<string, Vector3> InteractionPoints { get; }

    Dictionary<string, Vertex[]> Level(int lod) => (uint)lod < (uint)levels.Length ?
        levels[lod] : throw new ArgumentOutOfRangeException(nameof(lod));
    public int TrianglesAt(int lod) => Level(lod).Values.Sum(vertices => vertices.Length / 3);

    public static StaticMesh Load(string directory)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "manifest.json")));
            return new StaticMesh(json.RootElement, File.ReadAllBytes(Path.Combine(directory, "geometry.bin")));
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or ArgumentException or OverflowException
            or IndexOutOfRangeException)
        {
            throw new InvalidDataException($"Invalid static mesh in {directory}: {e.Message}", e);
        }
    }

    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    static string Text(JsonElement element, string key) =>
        element.GetProperty(key).GetString() ?? throw new InvalidDataException($"Missing {key}");

    static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    static Vector3 Number3(JsonElement array)
    {
        var value = new Vector3(array[0].GetSingle(), array[1].GetSingle(), array[2].GetSingle());
        Check(float.IsFinite(value.LengthSquared()), "Invalid vector");
        return value;
    }

    internal static Vector3 Color(JsonElement material)
    {
        static float Srgb(float c) => c <= .0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f/2.4f) - .055f;
        var factor = material.GetProperty("base_color");
        Vector3 color = Number3(factor);
        Check(Vector3.Clamp(color, Vector3.Zero, Vector3.One) == color && factor[3].GetSingle() == 1,
            "Expected opaque linear base color");
        return new(Srgb(color.X), Srgb(color.Y), Srgb(color.Z));
    }

    StaticMesh(JsonElement manifest, byte[] payload)
    {
        Check(manifest.GetProperty("version").GetInt32() == 2 && Text(manifest, "validation") == "ok",
            "Expected a validated v2 mesh");
        Source = Text(manifest, "source");
        SourceSha256 = Text(manifest, "source_sha256");
        GeometrySha256 = Text(manifest, "geometry_sha256");
        ReviewStatus = Text(manifest, "review_status");
        Check(SourceSha256.Length == 64 && SourceSha256.All(Uri.IsHexDigit), "Invalid model source digest");
        Check(Sha(payload) == GeometrySha256, "Geometry checksum mismatch");
        JsonElement options = manifest.GetProperty("sidecar");
        Check(Sha(Encoding.UTF8.GetBytes(options.GetRawText() + "\n")) == Text(manifest, "sidecar_sha256"),
            "Placement checksum mismatch");
        var bounds = manifest.GetProperty("bounds");
        var lo = Number3(bounds.GetProperty("min"));
        var hi = Number3(bounds.GetProperty("max"));
        Size = hi - lo;
        Check(Vector3.Distance(Size, Number3(bounds.GetProperty("size"))) < .001f, "Invalid mesh bounds");
        float tolerance = options.TryGetProperty("tolerance", out var tol) ? tol.GetSingle() : .001f;
        Check(tolerance >= 0 && float.IsFinite(tolerance), "Invalid tolerance");
        if (options.TryGetProperty("pivot", out var pivot))
        {
            var baseCenter = new Vector3((lo.X + hi.X) / 2, lo.Y, (lo.Z + hi.Z) / 2);
            Check(pivot.GetString() == "base_center" && MaxAbs(baseCenter) <= tolerance, "Invalid pivot");
        }
        if (options.TryGetProperty("expected_size", out var expected))
            Check(MaxAbs(Size - Number3(expected)) <= tolerance, "Unexpected mesh dimensions");
        var points = new Dictionary<string, Vector3>();
        if (options.TryGetProperty("interaction_points", out var interactions))
            foreach (var point in interactions.EnumerateArray())
                points.Add(Text(point, "id"), Number3(point.GetProperty("position")));
        if (options.TryGetProperty("collisions", out var collisions))
            foreach (var box in collisions.EnumerateArray())
            {
                var a = Number3(box.GetProperty("min"));
                var b = Number3(box.GetProperty("max"));
                Check(a.X < b.X && a.Y < b.Y && a.Z < b.Z, "Empty collision volume");
                foreach (var p in points.Values)
                    Check(p.X <= a.X || p.X >= b.X || p.Y <= a.Y || p.Y >= b.Y || p.Z <= a.Z || p.Z >= b.Z,
                        "Interaction inside collision");
            }
        InteractionPoints = points.AsReadOnly();
        var palette = manifest.GetProperty("materials").EnumerateArray().Select(Color).ToArray();
        var lods = manifest.GetProperty("lods");
        Check(lods.GetArrayLength() > 0, "Empty LOD set");
        levels = new Dictionary<string, Vertex[]>[lods.GetArrayLength()];
        int offset = 0;
        for (int i = 0; i < levels.Length; ++i)
        {
            var desc = lods[i];
            int size = desc.GetProperty("size").GetInt32();
            Check(desc.GetProperty("offset").GetInt32() == offset && size > 0 && size <= payload.Length - offset,
                "Invalid LOD span");
            var bytes = payload.AsSpan(offset, size);
            Check(Sha(bytes) == Text(desc, "sha256"), "LOD checksum mismatch");
            levels[i] = Decode(desc, bytes, palette, lo, hi);
            Check(TrianglesAt(i) == desc.GetProperty("triangles").GetInt32() &&
                (i == 0 || TrianglesAt(i) < TrianglesAt(i-1)), "Unexpected LOD triangle count");
            offset += size;
        }
        Check(offset == payload.Length && TriangleCount == manifest.GetProperty("triangles").GetInt32(),
            "Invalid total mesh length or triangle count");
    }

    static float MaxAbs(Vector3 v) => MathF.Max(Math.Abs(v.X), MathF.Max(Math.Abs(v.Y), Math.Abs(v.Z)));

    static Vector3 Read3(ReadOnlySpan<byte> data) =>
        new(BinaryPrimitives.ReadSingleLittleEndian(data), BinaryPrimitives.ReadSingleLittleEndian(data[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(data[8..]));

    static Dictionary<string, Vertex[]> Decode(JsonElement desc, ReadOnlySpan<byte> bytes,
        Vector3[] palette, Vector3 lo, Vector3 hi)
    {
        var parts = new Dictionary<string, List<Vertex>>();
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        int offset = 0;
        foreach (var primitive in desc.GetProperty("primitives").EnumerateArray())
        {
            var key = primitive.TryGetProperty("part", out var part) ? part.GetString() ?? "" : "";
            if (!parts.TryGetValue(key, out var output)) parts[key] = output = [];
            var material = primitive.GetProperty("material");
            var color = material.ValueKind == JsonValueKind.Null ? Vector3.One : palette[material.GetInt32()];
            int vertices = primitive.GetProperty("vertices").GetInt32();
            int indices = checked(primitive.GetProperty("triangles").GetInt32() * 3);
            int start = primitive.GetProperty("vertex_offset").GetInt32();
            int index = primitive.GetProperty("index_offset").GetInt32();
            Check(vertices >= 3 && indices > 0 && offset == start && index == checked(start + vertices * 32)
                && checked(index + indices * 4) <= bytes.Length, "Invalid primitive span");
            for (int i = 0; i < indices; i++)
            {
                int vertex = BinaryPrimitives.ReadInt32LittleEndian(bytes[(index + i*4)..]);
                Check((uint)vertex < (uint)vertices, "Invalid vertex index");
                var row = bytes[(start + vertex*32)..];
                Vector3 p = Read3(row), n = Read3(row[12..]);
                Check(float.IsFinite(p.LengthSquared()) && Math.Abs(n.LengthSquared() - 1) < .001f,
                    "Invalid position or normal");
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
                output.Add(new Vertex(p,n,color,0));
            }
            offset = index + indices*4;
        }
        Check(offset == bytes.Length && MaxAbs(min - lo) <= .001f && MaxAbs(max - hi) <= .001f,
            "Geometry disagrees with model bounds");
        return parts.ToDictionary(p => p.Key, p => p.Value.ToArray());
    }

    /// <summary>Instance one named part, or the whole model. All triangles get the world object's ID.</summary>
    public void AppendTo(List<Vertex> output, uint id, Vector3 position, int lod = 0,
                         string? part = null, float yaw = 0)
    {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        var layer = Level(lod);
        if (part != null && !layer.ContainsKey(part)) throw new InvalidDataException($"No mesh part {part}");
        foreach (var (name, vertices) in layer)
        {
            if (part != null && part != name) continue;
            foreach (var v in vertices)
                output.Add(new Vertex(Vector3.Transform(v.Position, rotation) + position,
                                      Vector3.Transform(v.Normal, rotation), v.Color, id));
        }
    }
}
