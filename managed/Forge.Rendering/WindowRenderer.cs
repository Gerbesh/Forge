using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
namespace Forge;

/// <summary>Centre, full width and height in clip space. Z is the depth mask
/// in grade_alpha units. Centre.W selects the application's pixel function.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct OverlayQuad(Vector4 Centre, Vector4 Across, Vector4 Down,
    Vector4 A, Vector4 B = default, Vector4 C = default, Vector4 D = default);

public sealed partial class FrameRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct WindowFrame
    {
        public nint Handle;
        public int Width, Height, Sync, Count;
        public OverlayQuad* Quads;
        public byte* Shader;
        public int ShaderLength, AtlasWidth, AtlasHeight;
        public byte* Atlas;
        public ulong AtlasRevision;
        public byte* Hud;
    }
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present(WindowFrame* frame);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_capture(byte* pixels,int w,int h);
    [DllImport("forge_renderer")] static extern void forge_renderer_detach();
    bool onGpu;
    string pixelSource = "";
    byte[] pixelBytes = [];
    static void CheckWindow(int status)
    {
        if (status != 0) throw new InvalidOperationException(Marshal.PtrToStringUTF8(forge_renderer_error()));
    }

    /// <summary>Submit the world without a CPU readback. Call Present on the same thread
    /// before any other renderer submits geometry. Pixels is empty in this mode.</summary>
    public void Submit(int width,int height,Matrix4x4 viewProjection,ReadOnlySpan<Vertex> dynamicVertices=default)
    {
        if (width is <=0 or >8192 || height is <=0 or >8192 || width*height>16_777_216)
            throw new ArgumentOutOfRangeException(nameof(width));
        var vp=Matrix4x4.CreateScale(1/scale)*Matrix4x4.CreateTranslation(origin)*viewProjection;
        DrawFrame(width,height,viewProjection,vp,dynamicVertices,false,true);
    }

    /// <summary>Compose clipped quads and optional full-size premultiplied BGRA UI.
    /// Use zero for offscreen or a live HWND. Retain the HWND until DetachWindow.
    /// The optional atlas is straight RGBA8. Use a unique revision for immutable bytes.</summary>
    public unsafe void Present(nint handle, bool sync=false, ReadOnlySpan<byte> hud=default,
        ReadOnlySpan<OverlayQuad> quads=default, string pixelShader="",
        ReadOnlySpan<byte> atlas=default, int atlasWidth=0,int atlasHeight=0,ulong atlasRevision=0)
    {
        if (!onGpu) throw new InvalidOperationException("Submit a world frame first");
        if (!hud.IsEmpty && hud.Length!=Width*Height*4) throw new ArgumentException("Expected a complete overlay",nameof(hud));
        if (atlasWidth is <0 or >4096 || atlasHeight is <0 or >4096 || (atlasWidth==0)!=(atlasHeight==0)
            || atlasWidth*atlasHeight*4!=atlas.Length) throw new ArgumentException("Invalid atlas size",nameof(atlas));
        if (pixelSource!=pixelShader)
        {
            if (Encoding.UTF8.GetByteCount(pixelShader)>32768) throw new ArgumentOutOfRangeException(nameof(pixelShader));
            pixelBytes=Encoding.UTF8.GetBytes(pixelShader);
            pixelSource=pixelShader;
        }
        fixed (byte* overlay=hud, code=pixelBytes, texels=atlas)
        fixed (OverlayQuad* sprites=quads)
        {
            var frame=new WindowFrame { Handle=handle, Width=Width,Height=Height,Sync=sync?1:0,
                Quads=sprites,Count=quads.Length,Shader=code,ShaderLength=pixelBytes.Length,
                Atlas=texels,AtlasWidth=atlasWidth,AtlasHeight=atlasHeight,AtlasRevision=atlasRevision,Hud=overlay };
            CheckWindow(forge_renderer_present(&frame));
        }
    }

    /// <summary>Explicitly synchronize and download the most recently composed display frame.</summary>
    public unsafe void Capture(Span<byte> bgraPixels)
    {
        if (!onGpu || bgraPixels.Length!=Width*Height*4) throw new ArgumentException("Expected a complete output plane");
        fixed (byte* pixels=bgraPixels) CheckWindow(forge_renderer_capture(pixels,Width,Height));
    }

    public static void DetachWindow()=>forge_renderer_detach();
}
