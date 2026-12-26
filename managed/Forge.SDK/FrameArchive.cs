using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

namespace Forge;

/// <summary>One native-resolution frame, top-down. The optional BGRA HUD masks
/// geometry wherever its alpha reaches 50%. All spans are borrowed until Save returns.</summary>
public readonly ref struct FrameImage
{
    public readonly int Width, Height;
    public readonly ReadOnlySpan<byte> Bgra, Hud;
    public readonly ReadOnlySpan<uint> Ids;
    public readonly ReadOnlySpan<float> Depth;
    public readonly ReadOnlySpan<NormalVisibility> Normals;
    public readonly ReadOnlySpan<DiffusePeak> Light;
    public readonly bool ReversedZ;

    public FrameImage(int width, int height, ReadOnlySpan<byte> bgra, ReadOnlySpan<uint> ids,
        ReadOnlySpan<float> depth, ReadOnlySpan<NormalVisibility> normals, ReadOnlySpan<DiffusePeak> light,
        bool reversedZ = false, ReadOnlySpan<byte> hud = default)
    {
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || width * height > 12_000_000)
            throw new ArgumentOutOfRangeException(nameof(width));
        int size = width * height;
        if (bgra.Length != size * 4 || ids.Length != size || depth.Length != size || normals.Length != size ||
            light.Length != size || (!hud.IsEmpty && hud.Length != size * 4))
            throw new ArgumentException("All frame planes must match the capture dimensions");
        Width = width; Height = height; Bgra = bgra; Ids = ids; Depth = depth;
        Normals = normals; Light = light; ReversedZ = reversedZ; Hud = hud;
    }

    internal bool Masked(int i) => !Hud.IsEmpty && Hud[4*i+3] >= 128;
}

/// <summary>Screen coordinates in the output image. Submit topmost controls first.</summary>
public sealed record FrameControl(string Name, int X, int Y, int Width, int Height)
{
    internal bool Contains(int x, int y) => x >= X && y >= Y && (long)x-X < Width && (long)y-Y < Height;
}

public sealed record FramePoint(int X, int Y, int Count);
public sealed record SavedFrame(string Frame, string Directory, IReadOnlyDictionary<uint, FramePoint> Pixels);

/// <summary>Immutable local captures shared by standalone hosts, the CLI and the runner.</summary>
public static partial class FrameArchive
{
    static string Id(string value, int max = 96)
    {
        if (string.IsNullOrEmpty(value) || value.Length > max ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new ArgumentException("Expected letters, numbers, - or _");
        return value;
    }

    static string SessionRoot(string project, string session) =>
        Path.Combine(Path.GetFullPath(project), ".forge", "sessions", Id(session));

    /// <summary>Archive one game-owned snapshot. No live session, game assembly, or editor is needed for inspection.
    /// The callback is called once per visible nonzero ID. Supply observations from the same simulation tick.</summary>
    public static SavedFrame Save(string project, string session, string branch, long tick, Matrix4x4 matrix,
        FrameImage image, Func<uint, object?> observe, FrameControl[]? ui = null, object? context = null)
    {
        if (image.Width == 0 || !Matrix4x4.Invert(matrix, out _))
            throw new ArgumentException("A complete frame and invertible camera are required");
        string root = SessionRoot(project, session);
        string frame = $"{Id(branch)}-{tick}-{Guid.NewGuid():N}";
        string path = Path.Combine(root, "frames", frame);
        int width = image.Width, height = image.Height;
        if (image.Hud.IsEmpty && ui is { Length: > 0 })
        {
            // Rectangle-only clients still need visibility counts, samples and
            // geometry previews to agree with the inspector at occluded pixels.
            byte[] mask = new byte[width * height * 4];
            foreach (var b in ui)
            {
                int right = (int)Math.Clamp((long)b.X + b.Width, 0, width);
                int bottom = (int)Math.Clamp((long)b.Y + b.Height, 0, height);
                for (int y = Math.Max(0, b.Y); y < bottom; y++)
                for (int x = Math.Max(0, b.X); x < right; x++)
                    mask[(y * width + x) * 4 + 3] = 255;
            }
            image = new(width, height, image.Bgra, image.Ids, image.Depth, image.Normals, image.Light, image.ReversedZ, mask);
        }
        var counts = new Dictionary<uint, (int N, long X, long Y, int First)>();
        for (int i = 0; i < image.Ids.Length; i++)
        {
            uint key = image.Ids[i];
            if (key == 0 || !image.Normals[i].Covered || image.Masked(i)) continue;
            var a = counts.GetValueOrDefault(key);
            counts[key] = (a.N + 1, a.X + i % width, a.Y + i / width, a.N == 0 ? i : a.First);
        }
        var pixels = new Dictionary<uint, FramePoint>();
        var objects = new Dictionary<uint, object>();
        foreach (var (key, a) in counts)
        {
            int i = (int)(a.Y / a.N) * width + (int)(a.X / a.N);
            if (image.Ids[i] != key || image.Masked(i) || !image.Normals[i].Covered) i = a.First;
            pixels[key] = new(i % width, i / width, a.N);
            objects[key] = observe(key) ?? new { kind = "unknown", id = key };
        }
        // Only frame.json publishes a frame to readers. A cancelled capture never
        // replaces an earlier frame, including a capture at the same tick.
        Directory.CreateDirectory(path);
        try
        {
            string png = Path.Combine(path, "color.png");
            WritePng(png, width, height, image.Bgra);
            var layers = WriteLayers(path, image);
            var metadata = new { frame, session, branch, tick, width, height, png, ui = ui ?? [], layers, pixels, context };
            Wire.Atomic(Path.Combine(path, "frame.json"), JsonSerializer.SerializeToUtf8Bytes(new { metadata, matrix, objects }, Wire.Json));
            return new(frame, path, pixels);
        }
        catch
        {
            Directory.Delete(path, true);
            throw;
        }
    }

    static FrameControl? ControlAt(JsonElement meta, int x, int y)
    {
        if (meta.TryGetProperty("ui", out var ui))
            foreach (var item in ui.EnumerateArray())
                if (item.Deserialize<FrameControl>(Wire.Json) is { } b && b.Contains(x, y)) return b;
        return null;
    }

    public static object Inspect(string project, string session, string frame, int x, int y, string? branch = null) =>
        InspectSession(SessionRoot(project, session), frame, x, y, branch);

    sealed record Capture(string Path, JsonElement Doc, JsonElement Metadata, int Width, int Height,
        FrameControl Viewport, bool Layered, bool HasHud);

    static Capture OpenFrame(string root, string frame, string? branch)
    {
        string path = Path.Combine(root, "frames", Id(frame, 160));
        if (!File.Exists(Path.Combine(path, "frame.json"))) throw new FileNotFoundException("Frame unavailable in this session");
        var doc = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(path, "frame.json")));
        var meta = doc.GetProperty("metadata");
        if (meta.GetProperty("frame").GetString() != frame ||
            meta.GetProperty("session").GetString() != Path.GetFileName(root) ||
            (branch != null && meta.GetProperty("branch").GetString() != Id(branch)))
            throw new InvalidDataException("Frame does not belong to the requested session or branch");
        int w = meta.GetProperty("width").GetInt32(), h = meta.GetProperty("height").GetInt32();
        if (w is < 1 or > 4096 || h is < 1 or > 4096) throw new InvalidDataException("Invalid frame dimensions");
        var viewport = meta.TryGetProperty("viewport", out var vp) ? vp.Deserialize<FrameControl>(Wire.Json)! : new FrameControl("scene", 0, 0, w, h);
        if (viewport.Width is < 1 or > 4096 || viewport.Height is < 1 or > 4096 ||
            viewport.Width * viewport.Height > 12_000_000 || viewport.X < 0 || viewport.Y < 0 ||
            viewport.X > w - viewport.Width || viewport.Y > h - viewport.Height)
            throw new InvalidDataException("Invalid frame viewport");
        bool layered = meta.TryGetProperty("layers", out var layers) && layers.ValueKind == JsonValueKind.Object;
        if (layered && (layers.GetProperty("version").GetInt32() != 1 ||
            layers.GetProperty("width").GetInt32() != viewport.Width ||
            layers.GetProperty("height").GetInt32() != viewport.Height))
            throw new InvalidDataException("Unknown frame layer version or dimensions");
        bool hasHud = layered && layers.TryGetProperty("hasHud", out var hudFlag) && hudFlag.GetBoolean();
        return new(path, doc, meta, w, h, viewport, layered, hasHud);
    }

    public static object InspectSession(string root, string frame, int x, int y, string? branch = null)
    {
        var (path, doc, meta, w, h, viewport, layered, hasHud) = OpenFrame(root, frame, branch);
        if (x < 0 || y < 0 || x >= w || y >= h) throw new ArgumentOutOfRangeException("pixel");
        if (!hasHud && ControlAt(meta, x, y) is { } control)
            return Ui(control);
        object Ui(FrameControl bounds) => new { frame, branch = meta.GetProperty("branch"), tick = meta.GetProperty("tick"), x, y, id = 0, observation = new { kind = "ui", bounds } };
        int u = x - viewport.X, v = y - viewport.Y;
        if (u < 0 || u >= viewport.Width || v < 0 || v >= viewport.Height)
            return new { frame, branch = meta.GetProperty("branch"), tick = meta.GetProperty("tick"), x, y, id = 0, observation = new { kind = "background" } };
        uint key;
        float depth;
        object? surface = null;
        if (layered)
        {
            bool hud;
            (key, depth, surface, hud) = Read(path, viewport, u, v, hasHud);
            if (hud) return Ui(ControlAt(meta, x, y) ?? new FrameControl("hud", x, y, 1, 1));
        }
        else
        {
            using var stream = new BrotliStream(File.OpenRead(Path.Combine(path, "maps.br")), CompressionMode.Decompress);
            int at = v * viewport.Width + u; var bytes = new byte[checked(viewport.Width * viewport.Height * 4)];
            stream.ReadExactly(bytes);
            key = BitConverter.ToUInt32(bytes, at * 4);
            stream.ReadExactly(bytes);
            depth = BitConverter.ToSingle(bytes, at * 4);
        }
        float[]? position = null;
        if ((key != 0 || surface != null) && doc.TryGetProperty("matrix", out var matrix))
        {
            if (!Matrix4x4.Invert(matrix.Deserialize<Matrix4x4>(Wire.Json), out var inverse))
                throw new InvalidDataException("Captured camera is singular");
            var p = Vector4.Transform(new Vector4(2 * (u + .5f) / viewport.Width - 1,
                1 - 2 * (v + .5f) / viewport.Height, depth, 1), inverse);
            position = [p.X / p.W, p.Y / p.W, p.Z / p.W];
        }
        return new
        {
            frame,
            branch = meta.GetProperty("branch"),
            tick = meta.GetProperty("tick"),
            x,
            y,
            id = key,
            depth,
            position,
            surface,
            observation = key == 0 ? (object)new { kind = surface == null ? "background" : "unassigned" } : doc.GetProperty("objects").GetProperty(key.ToString())
        };
    }
}
