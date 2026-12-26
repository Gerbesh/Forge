using System.Numerics;
using System.Runtime.InteropServices;
using Forge.UI;

namespace Forge;

/// <summary>Composite a physical UI layout independently of scene lighting or the camera.</summary>
public sealed class UiRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Item(Vector4 Rect,Vector4 Clip,Vector4 Color,Vector4 Detail,Vector4 Style);

    [DllImport("forge_renderer")] static extern unsafe int forge_render_ui(int width,int height,
        Item* items,int count,byte* mask,int maskWidth,int maskHeight,byte* pixels);
    [DllImport("forge_renderer")] static extern int forge_renderer_prepare(
        nint grade,uint gradeSize,nint pixel,uint pixelSize,out uint created);
    [DllImport("forge_renderer")] static extern nint forge_renderer_error();

    readonly List<Item> commands = [];

    static void Check(int result)
    {
        if (result != 0) throw new InvalidOperationException(Marshal.PtrToStringUTF8(forge_renderer_error()));
    }

    /// <summary>
    /// Supply one byte of glyph coverage per layout pixel, in top-down row order. Text must
    /// stay inside the corresponding Content bounds. Output is premultiplied BGRA.
    /// Hosts should cache the result until the layout, text or focus changes.
    /// </summary>
    public unsafe void Render(UiLayout layout, ReadOnlySpan<byte> coverage, Span<byte> pixels,
        string? focus = null, int focusColor = 0xffb05d)
    {
        int count = layout.Width*layout.Height;
        if (coverage.Length != count || pixels.Length != 4*count || coverage.Overlaps(pixels))
            throw new ArgumentException("Expected disjoint UI coverage and BGRA planes at layout size");
        if (focus != null && !layout.Focus.Contains(focus)) throw new ArgumentException("Invalid UI focus");
        commands.Clear();
        static Vector4 Color(int c) => new Vector4(c>>16 & 255,c>>8 & 255,c & 255,255)/255;
        static Vector4 Bounds(UiRect r) => new(r.X,r.Y,r.Width,r.Height);
        static Vector4 Clip(UiRect r) => new(r.X,r.Y,r.X+r.Width,r.Y+r.Height);
        foreach (var e in layout.Elements)
        {
            var n = e.Node;
            var bounds = Bounds(e.Bounds);
            var clip = Clip(e.Bounds);
            var r = e.Content;
            float radius = n.Radius*layout.Scale;
            if (e.Fill is int fill)
                commands.Add(new(bounds,clip,Color(fill),default,new(0,radius,0,0)));
            if (!string.IsNullOrEmpty(e.Text))
                commands.Add(new(Bounds(r),Clip(r),Color(e.Color!.Value),Bounds(r),new(1,0,0,0)));
            if (n.Kind=="path")
            {
                foreach (var line in n.Lines)
                {
                    Vector4 ends = new(r.X+line[0]*r.Width,r.Y+line[1]*r.Height,
                                       r.X+line[2]*r.Width,r.Y+line[3]*r.Height);
                    commands.Add(new(bounds,clip,Color(e.Color!.Value),ends,new(2,0,n.Stroke*layout.Scale,0)));
                }
            }
            if (focus != null && n.Action == focus)
            {
                float stroke = Math.Max(2,2*layout.Scale);
                commands.Add(new(bounds,clip,Color(0x071921),default,new(0,radius,stroke*2,0)));
                commands.Add(new(bounds,clip,Color(focusColor),default,new(0,radius,stroke,0)));
            }
        }
        if (commands.Count == 0) { pixels.Clear(); return; }
        Check(forge_renderer_prepare(0,0,0,0,out _));
        fixed (byte* mask = coverage, destination = pixels)
        fixed (Item* list = CollectionsMarshal.AsSpan(commands))
            Check(forge_render_ui(layout.Width,layout.Height,list,commands.Count,mask,layout.Width,layout.Height,destination));
    }
}
