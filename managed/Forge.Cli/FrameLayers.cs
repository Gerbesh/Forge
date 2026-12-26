using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Forge;

// Each strip is independently readable. Picking a point in a large historical frame
// must not inflate all the color, geometry and lighting data into memory.
internal static class FrameLayers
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

    public static object Write(string path, View view, uint[] visible)
    {
        int w = view.Width, h = view.Height;
        string archive = Path.Combine(path, "layers.zip");
        float near = 1, far = 0;
        int over = 0, unlit = 0;
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            var color = MemoryMarshal.Cast<byte, uint>(view.Bgra);
            Sample[] strip = new Sample[w * Rows];
            for (int y = 0; y < h; y += Rows)
            {
                int length = w * Math.Min(Rows, h - y);
                for (int j = 0; j < length; j++)
                {
                    int i = y * w + j;
                    var n = view.Normals[i];
                    float z = view.Depth[i];
                    var light = view.LightMap[i];
                    strip[j] = n.Covered ? new(visible[i], z, color[i], n, light) : new(0, 1, 0, default, default);
                    if (!n.Covered) continue;
                    near = Math.Min(near, z);
                    far = Math.Max(far, z);
                    if (n.Unlit) unlit++;
                    if ((float)light.Peak > 1) over++;
                }
                using var stream = zip.CreateEntry($"{y / Rows}.bin", CompressionLevel.Fastest).Open();
                stream.Write(MemoryMarshal.AsBytes(strip.AsSpan(0, length)));
            }
        }
        if (near > far) (near, far) = (0, 1);
        float range = Math.Max(far - near, 1e-7f);
        View preview = new() { Width = w, Height = h, Bgra = new byte[4 * w * h] };
        string Save(string name, Func<int, uint> pixel)
        {
            var data = MemoryMarshal.Cast<byte, uint>(preview.Bgra.AsSpan());
            for (int i = 0; i < data.Length; i++)
                data[i] = view.Normals[i].Covered ? pixel(i) : 0xff0a131c;
            string file = Path.Combine(path, name + ".png");
            preview.Png(file);
            return file;
        }
        return new
        {
            version = 1, archive, width = w, height = h, near, far, aboveOne = over, unlit,
            objects = Save("objects", i => ObjectColor(visible[i])),
            depth = Save("depth", i => Gray(255 - (int)(220 * (view.Depth[i] - near) / range))),
            normals = Save("normals", i => { var n = view.Normals[i]; return Rgb(n.X, n.Y, n.Z); }),
            sun = Save("sun", i => view.Normals[i].SunVisibility is float v ? Gray((int)(v * 255)) : 0xff694891),
            light = Save("light", i =>
            {
                var c = view.LightMap[i].Diffuse;
                return Rgb(Channel(c.X), Channel(c.Y), Channel(c.Z));
            }),
            peak = Save("peak", i =>
            {
                float p = (float)view.LightMap[i].Peak;
                if (p <= 1) return Gray((int)(p * 180));
                return view.Normals[i].Unlit ? 0xffbf88ff : 0xffff592d;
            })
        };
    }

    public static (uint, float, object?) Read(string path, Layout viewport, int x, int y)
    {
        using var zip = ZipFile.OpenRead(Path.Combine(path, "layers.zip"));
        var entry = zip.GetEntry($"{y / Rows}.bin") ?? throw new InvalidDataException("Missing layer strip");
        int count = viewport.Width * Math.Min(Rows, viewport.Height - y / Rows * Rows);
        var samples = new Sample[count];
        var bytes = MemoryMarshal.AsBytes(samples.AsSpan());
        if (entry.Length != bytes.Length) throw new InvalidDataException("Invalid layer strip size");
        using var input = entry.Open();
        input.ReadExactly(bytes);
        var s = samples[y % Rows * viewport.Width + x];
        if (!s.N.Covered) return (0, s.Depth, null);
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
        });
    }
}
