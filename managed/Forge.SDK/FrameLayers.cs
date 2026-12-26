using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Forge;

// Each strip is independently readable. Picking a point in a large historical frame
// must not inflate all the color, geometry and lighting data into memory.
public static partial class FrameArchive
{
    const int Rows = 16;
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    readonly record struct Sample(uint Id, float Depth, uint Bgra, NormalVisibility N, DiffusePeak Light);

    static int Channel(float linear)
    {
        float c = Math.Clamp(linear, 0, 1);
        return (int)(255 * (c <= .0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1/2.4f) - .055f) + .5f);
    }

    static uint Rgb(int r, int g, int b) => 0xff000000u | (uint)(r << 16 | g << 8 | b);
    static uint Gray(int v) => Rgb(v, v, v);
    static uint ObjectColor(uint id)
    {
        if (id == 0) return 0xff253140;
        uint hash = unchecked(id * 2654435761u);
        return 0xff404040 | (hash ^ (hash >> 11)) & 0x00bfbfbf;
    }

    /// <summary>Write geometry strips and diagnostic previews into a fresh frame directory.</summary>
    public static object WriteLayers(string path, FrameImage image)
    {
        int w = image.Width, h = image.Height;
        string archive = Path.Combine(path, "layers.zip");
        float near = 1, far = 0;
        int over = 0, unlit = 0;
        var color = MemoryMarshal.Cast<byte, uint>(image.Bgra);
        var mask = image.Hud.IsEmpty ? null : new byte[w * Rows];
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            Sample[] strip = new Sample[w * Rows];
            for (int y = 0; y < h; y += Rows)
            {
                int length = w * Math.Min(Rows, h - y);
                for (int j = 0; j < length; j++)
                {
                    int i = y * w + j;
                    var n = image.Normals[i];
                    float z = image.Depth[i];
                    var light = image.Light[i];
                    bool hud = image.Masked(i);
                    if (mask != null) mask[j] = hud ? (byte)1 : (byte)0;
                    if (!n.Covered || hud)
                    {
                        strip[j] = new(0, image.ReversedZ ? 0 : 1, 0, default, default);
                        continue;
                    }
                    if (!float.IsFinite(z) || z is < 0 or > 1)
                        throw new InvalidDataException("Depth outside the device range");
                    strip[j] = new(image.Ids[i], z, color[i], n, light);
                    near = Math.Min(near, z);
                    far = Math.Max(far, z);
                    if (n.Unlit) unlit++;
                    if ((float)light.Peak > 1) over++;
                }
                using (var stream = zip.CreateEntry($"{y / Rows}.bin", CompressionLevel.Fastest).Open())
                    stream.Write(MemoryMarshal.AsBytes(strip.AsSpan(0, length)));
                if (mask != null)
                {
                    using var stream = zip.CreateEntry($"{y / Rows}.hud", CompressionLevel.Fastest).Open();
                    stream.Write(mask.AsSpan(0, length));
                }
            }
        }
        if (near > far) (near, far) = (0, 1);
        if (image.ReversedZ) (near, far) = (far, near);
        byte[] preview = new byte[w * h * 4];
        return new
        {
            version = 1, archive, width = w, height = h, near, far, aboveOne = over, unlit,
            image.ReversedZ, hasHud = mask != null,
            objects = Preview(path, image, preview, "objects", near, far),
            depth = Preview(path, image, preview, "depth", near, far),
            normals = Preview(path, image, preview, "normals", near, far),
            sun = Preview(path, image, preview, "sun", near, far),
            light = Preview(path, image, preview, "light", near, far),
            peak = Preview(path, image, preview, "peak", near, far)
        };
    }

    static string Preview(string path, FrameImage image, byte[] preview, string name, float near, float far)
    {
        float range = far == near ? 1 : far - near;
        var data = MemoryMarshal.Cast<byte, uint>(preview.AsSpan());
        for (int i = 0; i < data.Length; i++)
        {
            var n = image.Normals[i];
            if (!n.Covered || image.Masked(i)) { data[i] = 0xff0a131c; continue; }
            var c = image.Light[i].Diffuse;
            float peak = (float)image.Light[i].Peak;
            data[i] = name switch
            {
                "objects" => ObjectColor(image.Ids[i]),
                "depth" => Gray(255 - (int)(220 * (image.Depth[i] - near) / range)),
                "normals" => Rgb(n.X, n.Y, n.Z),
                "sun" => n.SunVisibility is float v ? Gray((int)(v * 255)) : 0xff694891,
                "light" => Rgb(Channel(c.X), Channel(c.Y), Channel(c.Z)),
                "peak" => peak <= 1 ? Gray((int)(peak * 180)) : n.Unlit ? 0xffbf88ff : 0xffff592d,
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };
        }
        string file = Path.Combine(path, name + ".png");
        WritePng(file, image.Width, image.Height, preview);
        return file;
    }

    static (uint, float, object?, bool) Read(string path, FrameControl viewport, int x, int y, bool hasHud)
    {
        using var zip = ZipFile.OpenRead(Path.Combine(path, "layers.zip"));
        var entry = zip.GetEntry($"{y / Rows}.bin") ?? throw new InvalidDataException("Missing layer strip");
        int count = viewport.Width * Math.Min(Rows, viewport.Height - y / Rows * Rows);
        var samples = new Sample[count];
        var bytes = MemoryMarshal.AsBytes(samples.AsSpan());
        if (entry.Length != bytes.Length) throw new InvalidDataException("Invalid layer strip size");
        using var input = entry.Open();
        input.ReadExactly(bytes);
        int index = y % Rows * viewport.Width + x;
        var s = samples[index];
        if (!s.N.Covered)
        {
            bool hud = false;
            if (hasHud)
            {
                var mask = zip.GetEntry($"{y / Rows}.hud") ?? throw new InvalidDataException("Missing HUD strip");
                if (mask.Length != count) throw new InvalidDataException("Invalid HUD strip size");
                using var buffer = mask.Open();
                byte[] coverage = new byte[count];
                buffer.ReadExactly(coverage);
                hud = coverage[index] != 0;
            }
            return (0, s.Depth, null, hud);
        }
        var n = s.N.Normal;
        var light = s.Light;
        // A saturated FP16 value is out of range for JSON. Preserve it as a missing reading.
        static float? Finite(Half value) => Half.IsFinite(value) ? (float)value : null;
        return (s.Id, s.Depth, new
        {
            rgb = new[] { s.Bgra >> 16 & 255, s.Bgra >> 8 & 255, s.Bgra & 255 },
            normal = new[] { n.X, n.Y, n.Z }, s.N.SunVisibility, s.N.Unlit,
            diffuse = new[] { Finite(light.Red), Finite(light.Green), Finite(light.Blue) },
            peak = Finite(light.Peak)
        }, false);
    }
}
