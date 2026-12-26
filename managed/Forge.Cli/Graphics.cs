using System.Drawing;
#if WINDOWS
using System.Drawing.Imaging;
#endif
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
namespace Forge;

internal sealed partial class View
{
    [DllImport("forge_renderer")] static extern unsafe int forge_render_layers(uint w, uint h, Vertex* v, uint count,
        float* camera, byte* pixels, uint* ids, float* depth, float* light, uint flags, byte* grade, uint gradeLength,
        float* originScale, float* sun, float* points, uint pointCount, uint fixedCount, ulong revision, float* parameters,
        uint texWidth, uint texHeight, byte* rgba, ulong textureRevision, void* transforms, uint transformCount,
        float* lens, void* ranges, uint rangeCount, NormalVisibility* normals, DiffusePeak* lightMap);
    static readonly float[] Neutral = [1, 1, 1, 1, 1, 1, 1, 1];
    internal StudioDesign? Design { get; set; }
    public int Lod { get; private set; }
    [DllImport("forge_renderer")] static extern IntPtr forge_renderer_info();
    [DllImport("forge_renderer")] static extern IntPtr forge_renderer_error();
    [DllImport("forge_renderer")] static extern double forge_gpu_ms();
    [DllImport("forge_renderer")] static extern double forge_gpu_pass_ms(uint pass);
    [DllImport("forge_renderer")] internal static extern void forge_renderer_shutdown();
    public static string Device => Marshal.PtrToStringUTF8(forge_renderer_info()) ?? "";
    public static double GPU => forge_gpu_ms();
    public static object Passes => new { shadow = forge_gpu_pass_ms(0), scene = forge_gpu_pass_ms(1), composite = forge_gpu_pass_ms(2),
        bloomExtract = forge_gpu_pass_ms(3), bloomHorizontal = forge_gpu_pass_ms(4), bloomVertical = forge_gpu_pass_ms(5),
        focus = forge_gpu_pass_ms(6), lighting = forge_gpu_pass_ms(7) };
    public object? Streaming { get; private set; }
    public byte[] Bgra = []; public uint[] Ids = []; public float[] Depth = [];
    internal NormalVisibility[] Normals = [];
    internal DiffusePeak[] LightMap = [];
    public int Width, Height, Triangles;
    public Matrix4x4 Matrix;
    public unsafe void Render(IGame game, int width, int height, uint selected = 0, float angle = 0, float zoom = 1, bool ids = true, bool depth = true, float elevation = 0, bool layers = false)
    {
        if (width is < 16 or > 4096 || height is < 16 or > 4096 || width * height > 12_000_000) throw new ArgumentOutOfRangeException(nameof(width));
        if (game.Flat && Design?.Overrides.Shading=="deferred")
            throw new InvalidDataException("Deferred lighting requires a 3D project");
        var n = width * height;
        if (layers && (game.Flat || Design?.Mode != 0 || !ids || !depth))
            throw new InvalidDataException("--layers all requires a 3D color capture");
        Normals = layers ? new NormalVisibility[n] : [];
        LightMap = layers ? new DiffusePeak[n] : [];
        if (Bgra.Length != n * 4) Bgra = new byte[n * 4];
        if (ids && Ids.Length != n) Ids = new uint[n];
        if (depth && Depth.Length != n) Depth = new float[n];
        Width = width; Height = height;
        var shot = game.Info.Camera;
        var offset = Vector3.Transform(shot.Offset, Matrix4x4.CreateRotationY(angle));
        offset.Y += elevation;
        float w = shot.Span * Math.Max(1f, (float)width / height / 1.82f) / zoom;
        Matrix = Matrix4x4.CreateLookAt(shot.Focus + offset, shot.Focus, Vector3.UnitY) * Matrix4x4.CreateOrthographic(w, w * height / width, 0.1f, 150f);
        if (game.Flat)
            Matrix = Matrix4x4.CreateLookAt(shot.Focus + new Vector3(0,0,20), shot.Focus, Vector3.UnitY)
                * Matrix4x4.CreateOrthographic(w, w * height / width, .1f, 150f);
        var mat = Matrix;
        Lod = zoom < .82f ? 1 : 0;
        Vertex[] vertices;
        int count;
        if (game is IStreamedScene scene)
        {
            var geometry = scene.BuildFrame(selected,Lod,w);
            (vertices,count,Streaming) = (geometry.Buffer,geometry.Count,geometry.Metrics);
            if (vertices == null || (uint)count > vertices.Length || count % 3 != 0)
                throw new InvalidDataException("Streamed geometry does not fit its vertex buffer");
        }
        else
        {
            vertices=game.Triangles(selected,Lod);
            count=vertices.Length;
            Streaming=null;
        }
        Triangles = count / 3;
        fixed (Vertex* v = vertices) fixed (byte* px = Bgra) fixed (uint* map = Ids) fixed (float* z = Depth)
        {
            byte[] grade=Design?.Grade??[];
            uint flags=(uint)(Design?.Mode??0) | (game.Flat?256u:0u) | (Design?.Bloom==true?512u:0u) |
                (Design?.Overrides.Shading=="deferred" ? 32768u : 0u);
            fixed (float* light = Design?.Lighting ?? Neutral) fixed(byte* effect=grade)
            fixed (NormalVisibility* normals = Normals) fixed (DiffusePeak* hdr = LightMap)
                if (forge_render_layers((uint)width, (uint)height, v, (uint)count, (float*)&mat, px,
                    ids ? map : null, depth ? z : null, light, flags, effect, (uint)grade.Length,
                    null, null, null, 0, 0, 0, null, 0, 0, null, 0, null, 0, null, null, 0, normals, hdr) != 0)
                    throw new InvalidOperationException(Marshal.PtrToStringUTF8(forge_renderer_error()));
        }
    }
#if WINDOWS
    public unsafe void Draw(Graphics g, Rectangle dest)
    {
        fixed (byte* data = Bgra)
        {
            using var image = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppArgb, (IntPtr)data);
            if (dest.Width == Width && dest.Height == Height) g.DrawImageUnscaled(image, dest.X, dest.Y);
            else g.DrawImage(image, dest);
        }
    }
    public unsafe void Png(string file)
    {
        fixed (byte* data = Bgra)
        {
            using var image = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppArgb, (IntPtr)data);
            image.Save(file, ImageFormat.Png);
        }
    }
#endif
    public uint Pick(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height ? Ids[y * Width + x] : 0;
}

// A capture is immutable. It can still be inspected when the game and camera have moved.
internal record Layout(string Name, int X, int Y, int Width, int Height);
internal record FrameOverlay(int Width, int Height, Action<string> Save);
internal static class Frames
{
    public static object Capture(Session s, string root, int w, int h, StudioDesign design, float angle = 0, float zoom = 1, uint selected = 0, bool layers = false)
    {
        View view = new() { Design = design };
        view.Render(s.Game, w, h, selected, angle, zoom, layers: layers);
        return Store(s, root, s.Game, view, angle, zoom, selected, null, new(0, 0, w, h), []);
    }
    internal static object Store(Session s, string root, IGame game, View view, float angle, float zoom, uint selected,
        FrameOverlay? canvas, Rectangle viewport, Layout[] ui)
    {
        int w = view.Width, h = view.Height;
        var id = $"{s.Branch}-{game.Tick}-{Guid.NewGuid():N}";
        var path = Path.Combine(root, "frames", id);
        Directory.CreateDirectory(path);
        string png = Path.Combine(path, "color.png");
        if (canvas == null) view.Png(png);
        else canvas.Save(png);
        // A covered object is not selectable. Never return a sample location
        // that resolves to the comparison panel or a toolbar button.
        var visible = ui.Length == 0 ? view.Ids : (uint[])view.Ids.Clone();
        foreach (var b in ui)
        {
            var covered = Rectangle.Intersect(viewport, new Rectangle(b.X, b.Y, b.Width, b.Height));
            for (int y = covered.Top; y < covered.Bottom; y++)
            {
                int start = (y - viewport.Top) * w + covered.Left - viewport.Left;
                Array.Clear(visible, start, covered.Width);
                if (view.Normals.Length != 0) Array.Clear(view.Normals, start, covered.Width);
            }
        }
        var objects = new Dictionary<uint, object>(); var counts = new Dictionary<uint, (int n, long x, long y)>();
        for (int i = 0; i < visible.Length; i++)
        {
            uint key = visible[i];
            if (key == 0) continue;
            var a = counts.GetValueOrDefault(key);
            counts[key] = (a.n + 1, a.x + i % w, a.y + i / w);
        }
        var pixels = new Dictionary<uint, object>();
        foreach (var (key, a) in counts)
        {
            int x = (int)(a.x / a.n), y = (int)(a.y / a.n);
            if (visible[y * w + x] != key) { int i = Array.IndexOf(visible, key); x = i % w; y = i / w; }
            try { objects[key] = game.Inspect(key); } catch (ArgumentException) { objects[key] = new { id = key, kind = "unknown" }; }
            pixels[key] = new { x = x + viewport.Left, y = y + viewport.Top, count = a.n };
        }
        var mapPath = Path.Combine(path, "maps.br");
        using (var stream = new BrotliStream(File.Create(mapPath), CompressionLevel.Fastest))
        {
            stream.Write(MemoryMarshal.AsBytes(visible.AsSpan()));
            stream.Write(MemoryMarshal.AsBytes(view.Depth.AsSpan()));
        }
        var layers = view.Normals.Length == 0 ? null : FrameLayers.Write(path, view, visible);
        var common = new
        {
            frame = id,
            session = s.Name,
            branch = s.Branch,
            tick = game.Tick,
            revision = ReferenceEquals(game, s.Game) ? s.Revision : (long?)null,
            width = canvas?.Width ?? w,
            height = canvas?.Height ?? h,
            angle,
            zoom,
            viewport = new Layout("scene", viewport.Left, viewport.Top, w, h),
            ui,
            selected,
            worldHash = game.Hash(),
            contract = s.Contract,
            design = view.Design?.Report,
            renderer = game.Flat?"2d":"3d",
            lod = view.Lod,
            png,
            layers,
            device = View.Device,
            gpuMs = View.GPU,
            passesMs = View.Passes,
            triangles = view.Triangles,
            streaming = view.Streaming,
            pixels
        };
        Wire.Atomic(Path.Combine(path, "frame.json"), JsonSerializer.SerializeToUtf8Bytes(new { metadata = common, view.Matrix, objects }, Wire.Json));
        return common;
    }
    public static object Pixel(string root, Args request)
    {
        string frame = Check.Id(request.Get("frame") ?? throw new ArgumentException("Missing --frame"), 160);
        int x = int.Parse(request[2]), y = int.Parse(request[3]);
        string path = Path.Combine(root, "frames", frame);
        if (!File.Exists(Path.Combine(path, "frame.json"))) throw new FileNotFoundException("Frame unavailable in this session");
        var doc = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(path, "frame.json")));
        var meta = doc.GetProperty("metadata");
        if (meta.GetProperty("frame").GetString() != frame ||
            meta.GetProperty("session").GetString() != Path.GetFileName(root) ||
            (request.Get("branch") is string branch && meta.GetProperty("branch").GetString() != Check.Id(branch)))
            throw new InvalidDataException("Frame does not belong to the requested session or branch");
        int w = meta.GetProperty("width").GetInt32(), h = meta.GetProperty("height").GetInt32();
        if (x < 0 || y < 0 || x >= w || y >= h || w > 4096 || h > 4096) throw new ArgumentOutOfRangeException("pixel");
        var viewport = meta.TryGetProperty("viewport", out var vp) ? vp.Deserialize<Layout>(Wire.Json)! : new Layout("scene", 0, 0, w, h);
        if (viewport.Width is < 1 or > 4096 || viewport.Height is < 1 or > 4096 ||
            viewport.Width * viewport.Height > 12_000_000 || viewport.X < 0 || viewport.Y < 0 ||
            viewport.X > w - viewport.Width || viewport.Y > h - viewport.Height)
            throw new InvalidDataException("Invalid frame viewport");
        if (meta.TryGetProperty("ui", out var ui))
        {
            foreach (var item in ui.EnumerateArray())
            {
                var b = item.Deserialize<Layout>(Wire.Json)!;
                if (new Rectangle(b.X, b.Y, b.Width, b.Height).Contains(x, y))
                    return new { frame, branch = meta.GetProperty("branch"), tick = meta.GetProperty("tick"), x, y, id = 0, observation = new { kind = "ui", bounds = b } };
            }
        }
        int u = x - viewport.X, v = y - viewport.Y;
        if (u < 0 || u >= viewport.Width || v < 0 || v >= viewport.Height)
            return new { frame, branch = meta.GetProperty("branch"), tick = meta.GetProperty("tick"), x, y, id = 0, observation = new { kind = "background" } };
        uint key;
        float depth;
        object? surface = null;
        if (meta.TryGetProperty("layers", out var layers) && layers.ValueKind == JsonValueKind.Object)
        {
            if (layers.GetProperty("version").GetInt32() != 1) throw new InvalidDataException("Unknown frame layer version");
            (key, depth, surface) = FrameLayers.Read(path, viewport, u, v);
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
