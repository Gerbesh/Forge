using Forge;
using System.Numerics;

namespace Depot;

/// <summary>Visual projection of the warehouse. Coordinates are in cells, with +Y up.</summary>
public static partial class Scene
{
    const int Ink = 0x193246, Steel = 0x345368, Trim = 0x54758A, Snow = 0xF5F6ED;
    const int Orange = 0xFF7325, Gold = 0xFFD05D, Cyan = 0x12CFDE, Green = 0x5EE2AB;
    // Bit 24 marks unlit paint. The renderer expects sRGB, with a value above 1 for emission.
    const int Ice = 0x197EDFF, Signal = 0x162FFCC, Lamp = 0x1FFDD84;

    [ThreadStatic] static Cache? threadCache;

    sealed class Cache
    {
        public StaticMesh? Rack;
        public int Lod;
        public readonly Mesh Fixed = new(), Live = new();
        public readonly List<(int X, int Z)> Cells = [];
        public Vertex[] Buffer = [];
        public int Used;
    }

    /// <summary>The returned triangle buffer is borrowed until the next Build on this thread.</summary>
    public static Vertex[] Build(World w, uint selected, StaticMesh? rack = null, int lod = 0)
        => Build(w, selected, rack, lod, CourierStyle.Default);

    internal static Vertex[] Build(World w, uint selected, StaticMesh? rack, int lod, CourierStyle style)
    {
        var c = threadCache;
        if (c == null || !ReferenceEquals(c.Rack,rack) || c.Lod != lod ||
            !c.Cells.SequenceEqual(w.Walls))
        {
            // Build separately so a rejected asset cannot corrupt the last valid scene.
            Cache next = new() { Rack = rack, Lod = lod };
            next.Cells.AddRange(w.Walls);
            Warehouse(next.Fixed, next.Cells, rack, lod);
            c = threadCache = next;
        }

        Mesh m = c.Live;
        m.Points.Clear();
        Guidance(m, w, selected);
        Freight(m, w.BoxX, w.BoxZ, selected == 18);
        Courier(m, w, style);

        int fixedCount = c.Fixed.Points.Count;
        int count = fixedCount + m.Points.Count;
        if (c.Buffer.Length < count)
        {
            c.Buffer = new Vertex[count + 768];
            c.Fixed.Points.CopyTo(c.Buffer);
        }
        if (count < c.Used) Array.Clear(c.Buffer, count, c.Used - count);
        m.Points.CopyTo(c.Buffer, fixedCount);
        c.Used = count;
        return c.Buffer;
    }

    static uint Tile(int x, int z) => (uint)(1000 + (z + 4) * 17 + x + 8);
}
