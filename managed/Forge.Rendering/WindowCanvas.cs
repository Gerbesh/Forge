using System.Runtime.InteropServices;

namespace Forge;

public sealed partial class FrameRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct Canvas
    {
        public int Width, Height, X, Y;
        public ulong Revision;
        public byte* Background;
    }

    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_canvas(
        WindowFrame* frame, int worldWidth, int worldHeight, TemporalFrame* temporal,
        NativePass* effect, uint vulkan, uint waitMicros, Canvas* canvas);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_capture_canvas(
        byte* bgra,int width,int height,ulong token);
    [DllImport("forge_renderer")] static extern int forge_renderer_presented_id(
        ulong token,int x,int y,out uint id);

    int canvasWidth,canvasHeight;

    /// <summary>Present the reconstructed world at (x,y) inside an opaque window-size BGRA
    /// background. Overlay HUD pixels cover the viewport only. The optional nonzero revision
    /// identifies immutable background bytes across all hosts using the device. Pass a Win32
    /// handle until DetachWindow, or zero to render offscreen. PresentedWidth and
    /// PresentedHeight continue to describe the viewport in pixels.</summary>
    public unsafe void PresentCanvas(int width,int height,ReadOnlySpan<byte> background,
        int x,int y,int viewportWidth,int viewportHeight,nint handle,bool sync=false,
        ulong revision=0,ReadOnlySpan<byte> hud=default)
    {
        LastPresentation=null;
        var schedule=TakeSchedule(handle);
        if (!onGpu) throw new InvalidOperationException("Submit a world frame first");
        if (width is <1 or >8192 || height is <1 or >8192 || width*height>16_777_216 ||
            background.Length!=width*height*4) throw new ArgumentException("Expected a complete canvas");
        if (viewportWidth<Width || viewportHeight<Height || x<0 || y<0 ||
            x>width-viewportWidth || y>height-viewportHeight)
            throw new ArgumentException("Viewport outside canvas or smaller than source");
        if (!hud.IsEmpty && hud.Length!=viewportWidth*viewportHeight*4)
            throw new ArgumentException("Expected a viewport HUD",nameof(hud));
        fixed (byte* bytes=background, overlay=hud)
        {
            var canvas=new Canvas { Width=width,Height=height,X=x,Y=y,Revision=revision,Background=bytes };
            var frame=new WindowFrame { Handle=handle,Width=viewportWidth,Height=viewportHeight,
                Sync=sync?1:0,Hud=overlay };
            var sample=submittedTemporal;
            sample.Debug=TemporalFlags;
            bool vk=VulkanEffect.Record!=0;
            if (vk && Dx12Effect.Record!=0) throw new InvalidOperationException("Select only one native world pass");
            bool reconstruct=vk ? VulkanEffect.Reconstruct : Dx12Effect.Record!=0 && Dx12Effect.Reconstruct;
            if (reconstruct && sample.Current==0) throw new InvalidOperationException("Submit a temporal frame first");
            var native=new NativePass { Size=(uint)sizeof(NativePass),Version=PassVersion(reconstruct,handle,sync),
                Record=vk?VulkanEffect.Record:Dx12Effect.Record,Context=vk?VulkanEffect.Context:Dx12Effect.Context };
            var descriptor=Descriptor(native);
            LastDx12Status=Dx12Status.Disabled;
            LastNativeStatus=NativePassStatus.Disabled;
            var observer=NextPresentationObserver;
            NextPresentationObserver=default;
            uint wait=native.Record==0?0:vk?VulkanSlotWaitMicros:Dx12SlotWaitMicros;
            CheckWindow(NextDisplayUiQuads.HasValue || ProfilePresentation || observer!=default || schedule.Timer!=null
                ? PresentObserved(&frame,0,null,0,null,null,sample.Current!=0?&sample:null,
                    native.Record!=0?&descriptor.Pass:null,vk?1u:0u,wait,&canvas,observer,schedule)
                : forge_renderer_present_canvas(&frame,Width,Height,sample.Current!=0?&sample:null,
                    native.Record!=0?&descriptor.Pass:null,vk?1u:0u,wait,&canvas));
            PresentationNumber++;
            PresentedTemporal=sample.Current!=0;
            RecordPassResult(descriptor,vk);
            PresentedWidth=viewportWidth;
            PresentedHeight=viewportHeight;
            canvasWidth=width;
            canvasHeight=height;
        }
    }

    /// <summary>Read the entire window from the latest PresentCanvas, including its UI.</summary>
    public unsafe void CaptureCanvas(Span<byte> bgra)
    {
        if (!onGpu || PresentedWidth==0 || canvasWidth==0 || bgra.Length!=canvasWidth*canvasHeight*4)
            throw new ArgumentException("Expected a complete presented canvas",nameof(bgra));
        fixed (byte* pixels=bgra) CheckWindow(forge_renderer_capture_canvas(pixels,canvasWidth,canvasHeight,motionToken));
    }

    /// <summary>Read one visible ID without replaying geometry. Pass viewport-local display
    /// pixels. Requires a direct frame with motion vectors or temporal reconstruction.
    /// Background returns true with ID 0. Stale and out-of-bounds inputs return false.</summary>
    public bool TryPickPresented(int x,int y,out uint id)
    {
        id=0;
        if (!onGpu || motionToken==0 || (uint)x>=PresentedWidth || (uint)y>=PresentedHeight) return false;
        int sx=Math.Clamp((int)((x+.5)*Width/PresentedWidth+submittedTemporal.Offset.X),0,Width-1);
        int sy=Math.Clamp((int)((y+.5)*Height/PresentedHeight+submittedTemporal.Offset.Y),0,Height-1);
        return forge_renderer_presented_id(motionToken,sx,sy,out id)==0;
    }
}
