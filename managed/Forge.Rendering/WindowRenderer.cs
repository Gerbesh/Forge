using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
namespace Forge;

public enum PreparationStage : uint
{
    Idle, Device, World, Grade, Compositor, Motion, Temporal, Spatial, Deferred, Culling, Particles, RayShadows
}

/// <summary>Device-lifetime shader variants. Choose motion by shading and
/// depth direction. Deferred motion also uses the Deferred lighting pass.</summary>
[Flags]
public enum WarmupPipelines : uint
{
    None=0, ForwardMotion=1, ForwardMotionReversed=2,
    DeferredMotion=4, DeferredMotionReversed=8,
    Temporal=16, Spatial=32, Deferred=64, Culling=128, Particles=256, RayShadows=512, RayReflections=1024,
    MaterialMipmaps=2048
}

/// <summary>Centre, full width and height in clip space. Z is the depth mask
/// in grade_alpha units. Centre.W selects the application's pixel function.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct OverlayQuad(Vector4 Centre, Vector4 Across, Vector4 Down,
    Vector4 A, Vector4 B = default, Vector4 C = default, Vector4 D = default)
{
    /// <summary>Include this world plane in the native reconstruction input, e.g.
    /// glass to be interpolated with the scene. Put marked planes first, before
    /// any screen overlays. Built-in TAA also resolves these planes if
    /// TemporalWorldPlanes is enabled. Otherwise fallback uses normal compositing.
    /// Depth and motion still come from the opaque geometry behind the plane.</summary>
    public OverlayQuad BeforeReconstruction() => BeforeReconstruction(0);

    /// <summary>Bias temporal reconstruction toward the current sample for a
    /// translucent effect with no matching motion. Strength 0..1 scales the
    /// pixel opacity. Used by responsive DX12 and Vulkan recorders and
    /// built-in TAA with TemporalWorldPlanes.</summary>
    public OverlayQuad BeforeReconstruction(float reactivity)
    {
        if (!(Centre.W<0)) throw new InvalidOperationException("Expected a world plane");
        if (!(reactivity>=0 && reactivity<=1)) throw new ArgumentOutOfRangeException(nameof(reactivity));
        return this with { Down=new(Down.X,Down.Y,Down.Z,-1-reactivity) };
    }

    /// <summary>Include a translating world plane before native reconstruction.
    /// Supply the world centre from the last submission, using unchanged edge
    /// vectors. D is reserved for tracking and reads as zero in the pixel shader.
    /// Pixels below the opacity threshold retain the opaque motion behind them.
    /// At and above the threshold, reconstruction gets the plane's own
    /// depth and motion. Omit on spawn or discontinuity.</summary>
    public OverlayQuad TrackTranslation(Vector3 previousCentre,float opacityThreshold=.5f,float reactivity=0)
    {
        if (D!=default) throw new InvalidOperationException("Plane tracking needs a free D parameter");
        if (!(opacityThreshold>=0 && opacityThreshold<=1))
            throw new ArgumentOutOfRangeException(nameof(opacityThreshold));
        if (!float.IsFinite(previousCentre.X) || !float.IsFinite(previousCentre.Y) || !float.IsFinite(previousCentre.Z))
            throw new ArgumentOutOfRangeException(nameof(previousCentre));
        return BeforeReconstruction(reactivity) with
        {
            Down=new(Down.X,Down.Y,Down.Z,-3-reactivity), D=new(previousCentre,opacityThreshold)
        };
    }

    /// <summary>World-space plane with full edge vectors. The renderer clips and
    /// interpolates UVs in perspective and tests the opaque scene depth.
    /// Depth bias is a distance in world units. A negative value skips the test.</summary>
    public static OverlayQuad World(uint kind, Vector3 centre, Vector3 across, Vector3 down,
        Vector4 a, Vector4 b = default, Vector4 c = default, Vector4 d = default, float depthBias = 0)
    {
        if (kind >= 1u << 24) throw new ArgumentOutOfRangeException(nameof(kind));
        return new(new(centre, -(kind + 1f)), new(across, depthBias), new(down, 0), a, b, c, d);
    }
}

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
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_hud(WindowFrame* frame,ulong revision);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_filtered(WindowFrame* frame,
        byte* filter,int length,byte* foreground,Vector4* parameters);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_scaled(WindowFrame* frame,
        int worldWidth,int worldHeight,ulong revision,byte* filter,int length,byte* foreground,Vector4* parameters);
    /// <summary>Output size of the most recent presentation. Width and Height remain in world pixels.</summary>
    public int PresentedWidth { get; private set; }
    public int PresentedHeight { get; private set; }
    string filterSource="";
    byte[] filterBytes=[];
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_capture(byte* pixels,int w,int h);
    [DllImport("forge_renderer")] static extern void forge_renderer_detach();
    bool onGpu;
    string pixelSource = "";
    byte[] pixelBytes = [];
    static void CheckWindow(int status)
    {
        if (status != 0) throw new InvalidOperationException(Marshal.PtrToStringUTF8(forge_renderer_error()));
    }

    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_prepare(
        byte* grade,int gradeLength,byte* pixel,int pixelLength,out uint created);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_prepare_pipelines(
        byte* grade,int gradeLength,byte* pixel,int pixelLength,WarmupPipelines pipelines,out uint created);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_prepare_with_filter(
        byte* grade,int gradeLength,byte* pixel,int pixelLength,byte* filter,int filterLength,WarmupPipelines pipelines,out uint created);
    [DllImport("forge_renderer")] static extern WarmupPipelines forge_renderer_cached_pipelines();
    [DllImport("forge_renderer")] static extern PreparationStage forge_renderer_preparation_stage();

    /// <summary>Nonblocking diagnostic for loading screens. A sample can miss
    /// short phases. Wait for the worker itself to learn success or failure.</summary>
    public static PreparationStage Preparation => forge_renderer_preparation_stage();

    /// <summary>Optional pipelines already prepared or compiled on demand.
    /// Takes the renderer lock. Never read from inside a native effect.</summary>
    public static WarmupPipelines CachedPipelines => forge_renderer_cached_pipelines();

    /// <summary>Initialize the shared GPU, world grade and window pipelines
    /// without submitting a frame. Returns false if already initialized.
    /// May run on a startup worker. The first draw waits for any ongoing
    /// preparation. Join that worker before Shutdown.</summary>
    public static bool Prepare(string grade="",string pixelShader="") =>
        Prepare(WarmupPipelines.None,grade,pixelShader);

    /// <summary>Also compile selected optional passes without allocating
    /// history images. The first initializer owns the set. Later calls return
    /// false and leave the live renderer and its pending frame alone.</summary>
    public static bool Prepare(WarmupPipelines pipelines,string grade="",string pixelShader="") =>
        Prepare(pipelines,grade,pixelShader,"");

    /// <summary>Also compile a post-HUD filter before its first presentation.
    /// Pass the same body to Present or PresentScaled to reuse the program.
    /// The filter textures are allocated only when that pass is requested.</summary>
    public static bool Prepare(WarmupPipelines pipelines,string grade,string pixelShader,string filterShader) =>
        Prepare(pipelines,grade,pixelShader,filterShader,"");

    /// <summary>Include the same coating mask as ReflectionCoverage during RayReflections warmup.</summary>
    public static unsafe bool Prepare(WarmupPipelines pipelines,string grade,string pixelShader,string filterShader,
        string reflectionCoverage)
    {
        if(Encoding.UTF8.GetByteCount(pixelShader)>32768) throw new ArgumentOutOfRangeException(nameof(pixelShader));
        if(Encoding.UTF8.GetByteCount(filterShader)>32768) throw new ArgumentOutOfRangeException(nameof(filterShader));
        byte[] colour=MaterialBytes(grade,reflectionCoverage),pixel=Encoding.UTF8.GetBytes(pixelShader);
        byte[] filter=Encoding.UTF8.GetBytes(filterShader);
        fixed(byte* c=colour,p=pixel,f=filter)
        {
            uint created;
            CheckWindow(filter.Length!=0
                ? forge_renderer_prepare_with_filter(c,colour.Length,p,pixel.Length,f,filter.Length,pipelines,out created)
                : pipelines==WarmupPipelines.None
                    ? forge_renderer_prepare(c,colour.Length,p,pixel.Length,out created)
                    : forge_renderer_prepare_pipelines(c,colour.Length,p,pixel.Length,pipelines,out created));
            return created!=0;
        }
    }

    /// <summary>Submit the world without a CPU readback. Call Present on the same thread
    /// before any other renderer submits geometry. Pixels is empty in this mode.</summary>
    public void Submit(int width,int height,Matrix4x4 viewProjection,ReadOnlySpan<Vertex> dynamicVertices=default)
    {
        if (width is <=0 or >8192 || height is <=0 or >8192 || width*height>16_777_216)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (UsesRayGuides)
        {
            if (RayCamera is not { } camera || camera.View*camera.Projection!=viewProjection)
                throw new InvalidOperationException("Set RayCamera to match the submitted projection");
            submittedRayCamera=camera;
        }
        var vp=Matrix4x4.CreateScale(1/scale)*Matrix4x4.CreateTranslation(origin)*viewProjection;
        DrawFrame(width,height,viewProjection,vp,dynamicVertices,false,true);
    }

    /// <summary>Compose clipped quads and optional full-size premultiplied BGRA UI.
    /// Use zero for offscreen or a live HWND. Retain the HWND until DetachWindow.
    /// The optional atlas is straight RGBA8. Use a unique revision for immutable bytes.</summary>
    public void Present(nint handle, bool sync=false, ReadOnlySpan<byte> hud=default,
        ReadOnlySpan<OverlayQuad> quads=default, string pixelShader="",
        ReadOnlySpan<byte> atlas=default, int atlasWidth=0,int atlasHeight=0,ulong atlasRevision=0,
        string filterShader="",ReadOnlySpan<byte> foreground=default,ReadOnlySpan<Vector4> parameters=default,
        ulong hudRevision=0)
        => PresentScaled(Width,Height,handle,sync,hud,quads,pixelShader,atlas,atlasWidth,atlasHeight,
            atlasRevision,filterShader,foreground,parameters,hudRevision);

    /// <summary>Upscale the submitted world on the GPU. HUD, foreground, quads and
    /// Capture use output pixels. Project, ReadPicking and IdAt use world pixels.
    /// Equal sizes take the pixel-exact path unless temporal reconstruction is enabled.</summary>
    public unsafe void PresentScaled(int outputWidth,int outputHeight,nint handle, bool sync=false,
        ReadOnlySpan<byte> hud=default,ReadOnlySpan<OverlayQuad> quads=default, string pixelShader="",
        ReadOnlySpan<byte> atlas=default, int atlasWidth=0,int atlasHeight=0,ulong atlasRevision=0,
        string filterShader="",ReadOnlySpan<byte> foreground=default,ReadOnlySpan<Vector4> parameters=default,
        ulong hudRevision=0)
    {
        LastPresentation=null;
        var schedule=TakeSchedule(handle);
        if (!onGpu) throw new InvalidOperationException("Submit a world frame first");
        if (outputWidth<Width || outputWidth>8192) throw new ArgumentOutOfRangeException(nameof(outputWidth));
        if (outputHeight<Height || outputHeight>8192 || outputWidth*outputHeight>16_777_216)
            throw new ArgumentOutOfRangeException(nameof(outputHeight));
        int bytes=outputWidth*outputHeight*4;
        if (!hud.IsEmpty && hud.Length!=bytes) throw new ArgumentException("Expected a complete overlay",nameof(hud));
        if (atlasWidth is <0 or >4096 || atlasHeight is <0 or >4096 || (atlasWidth==0)!=(atlasHeight==0)
            || atlasWidth*atlasHeight*4!=atlas.Length) throw new ArgumentException("Invalid atlas size",nameof(atlas));
        if (pixelSource!=pixelShader)
        {
            if (Encoding.UTF8.GetByteCount(pixelShader)>32768) throw new ArgumentOutOfRangeException(nameof(pixelShader));
            pixelBytes=Encoding.UTF8.GetBytes(pixelShader);
            pixelSource=pixelShader;
        }
        bool filtered=filterShader.Length!=0;
        if (foreground.Length!=(filtered?bytes:0) || parameters.Length!=(filtered?4:0))
            throw new ArgumentException("A screen filter requires a full foreground plane and four parameters");
        if (filtered && filterSource!=filterShader)
        {
            if (Encoding.UTF8.GetByteCount(filterShader)>32768) throw new ArgumentOutOfRangeException(nameof(filterShader));
            filterBytes=Encoding.UTF8.GetBytes(filterShader);
            filterSource=filterShader;
        }
        fixed (byte* overlay=hud, code=pixelBytes, texels=atlas, filter=filterBytes, front=foreground)
        fixed (Vector4* args=parameters)
        fixed (OverlayQuad* sprites=quads)
        {
            var frame=new WindowFrame { Handle=handle, Width=outputWidth,Height=outputHeight,Sync=sync?1:0,
                Quads=sprites,Count=quads.Length,Shader=code,ShaderLength=pixelBytes.Length,
                Atlas=texels,AtlasWidth=atlasWidth,AtlasHeight=atlasHeight,AtlasRevision=atlasRevision,Hud=overlay };
            var sample=submittedTemporal;
            sample.Debug=TemporalFlags;
            bool vk=VulkanEffect.Record!=0;
            if(vk && Dx12Effect.Record!=0)
                throw new InvalidOperationException("Select only one native world pass per renderer.");
            bool reconstruct=vk?VulkanEffect.Reconstruct:Dx12Effect.Record!=0 && Dx12Effect.Reconstruct;
            if(reconstruct && sample.Current==0)
                throw new InvalidOperationException("Enable TemporalReconstruction before submitting a native reconstruction frame.");
            var native=new NativePass { Size=(uint)sizeof(NativePass),Version=PassVersion(reconstruct,handle,sync,!filtered && quads.IsEmpty),
                Record=vk?VulkanEffect.Record:Dx12Effect.Record,Context=vk?VulkanEffect.Context:Dx12Effect.Context };
            var descriptor=Descriptor(native);
            LastDx12Status=Dx12Status.Disabled;
            LastNativeStatus=NativePassStatus.Disabled;
            var observer=NextPresentationObserver;
            NextPresentationObserver=default;
            CheckWindow(NextDisplayUiQuads.HasValue || ProfilePresentation || observer!=default || schedule.Timer!=null
                ? PresentObserved(&frame,filtered?0:hudRevision,
                    filtered?filter:null,filtered?filterBytes.Length:0,filtered?front:null,filtered?args:null,
                    sample.Current!=0?&sample:null,native.Record!=0?&descriptor.Pass:null,vk?1u:0u,
                    native.Record==0?0:vk?VulkanSlotWaitMicros:Dx12SlotWaitMicros,null,observer,schedule)
                : vk && VulkanSlotWaitMicros!=0
                ? forge_renderer_present_vulkan_wait(&frame,Width,Height,filtered?0:hudRevision,
                    filtered?filter:null,filtered?filterBytes.Length:0,filtered?front:null,filtered?args:null,
                    sample.Current!=0?&sample:null,&descriptor.Pass,VulkanSlotWaitMicros)
                : vk
                ? forge_renderer_present_vulkan(&frame,Width,Height,filtered?0:hudRevision,
                    filtered?filter:null,filtered?filterBytes.Length:0,filtered?front:null,filtered?args:null,
                    sample.Current!=0?&sample:null,&descriptor.Pass)
                : native.Record!=0 && Dx12SlotWaitMicros!=0
                ? forge_renderer_present_dx12_wait(&frame,Width,Height,filtered?0:hudRevision,
                    filtered?filter:null,filtered?filterBytes.Length:0,filtered?front:null,filtered?args:null,
                    sample.Current!=0?&sample:null,&descriptor.Pass,Dx12SlotWaitMicros)
                : native.Record!=0
                ? forge_renderer_present_dx12(&frame,Width,Height,filtered?0:hudRevision,
                    filtered?filter:null,filtered?filterBytes.Length:0,filtered?front:null,filtered?args:null,
                    sample.Current!=0?&sample:null,&descriptor.Pass)
                : sample.Current!=0
                ? forge_renderer_present_temporal(&frame,Width,Height,filtered?0:hudRevision,
                    filtered?filter:null,filtered?filterBytes.Length:0,filtered?front:null,filtered?args:null,&sample)
                : outputWidth!=Width || outputHeight!=Height
                ? forge_renderer_present_scaled(&frame,Width,Height,filtered?0:hudRevision,
                    filtered?filter:null,filtered?filterBytes.Length:0,filtered?front:null,filtered?args:null)
                : filtered ? forge_renderer_present_filtered(&frame,filter,filterBytes.Length,front,args)
                : hudRevision!=0 ? forge_renderer_present_hud(&frame,hudRevision) : forge_renderer_present(&frame));
            PresentationNumber++;
            PresentedTemporal=sample.Current!=0;
            RecordPassResult(descriptor,vk);
            canvasWidth=canvasHeight=0;
            PresentedWidth=outputWidth;
            PresentedHeight=outputHeight;
        }
    }

    internal ReconstructionController? ReconstructionOwner { get; set; }
    internal ulong PresentationNumber { get; private set; }
    internal bool PresentedTemporal { get; private set; }

    /// <summary>Explicitly synchronize and download the most recently composed display frame.</summary>
    public unsafe void Capture(Span<byte> bgraPixels)
    {
        if (!onGpu || PresentedWidth==0 || bgraPixels.Length!=PresentedWidth*PresentedHeight*4)
            throw new ArgumentException("Expected a complete output plane");
        fixed (byte* pixels=bgraPixels) CheckWindow(forge_renderer_capture(pixels,PresentedWidth,PresentedHeight));
    }

    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_capture_depth(float* depth,int w,int h,ulong token);

    /// <summary>Synchronously read the scene depth used by the compositor, before any other submission.
    /// Use scene dimensions, even for scaled presentation. Does not replay geometry or alter picking.</summary>
    public unsafe RasterDepth CaptureDepth(Span<float> destination)
    {
        if (!onGpu || !canReplay || PresentedWidth==0 || destination.Length!=Width*Height)
            throw new ArgumentException("Expected a complete scene depth plane after presentation");
        fixed (float* samples=destination)
            CheckWindow(forge_renderer_capture_depth(samples,Width,Height,motionToken));
        return new RasterDepth(destination,Width,Height,inverse,submittedTemporal.Offset,lastReversedZ);
    }

    /// <summary>A view of caller-owned device depth, with the original camera and temporal sample shift.</summary>
    public readonly ref struct RasterDepth
    {
        public ReadOnlySpan<float> Samples { get; }
        public int Width { get; }
        public int Height { get; }
        public Vector2 Offset { get; }
        readonly Matrix4x4 inverse;
        readonly float clear;

        internal RasterDepth(ReadOnlySpan<float> data,int width,int height,Matrix4x4 inv,Vector2 shift,bool reversed)
        {
            Samples=data;
            Width=width;
            Height=height;
            Offset=shift;
            inverse=inv;
            clear=reversed?0:1;
        }

        public Vector3? SurfaceAt(int x,int y)
        {
            if ((uint)x>=Width || (uint)y>=Height) return null;
            float z=Samples[y*Width+x];
            if (z==clear) return null;
            return TransformPoint(new Vector3(2*(x+.5f-Offset.X)/Width-1,1-2*(y+.5f-Offset.Y)/Height,z),inverse);
        }
    }

    public static void DetachWindow()=>forge_renderer_detach();
    [DllImport("forge_renderer")] static extern int forge_renderer_queue_preview(int w,int h);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_poll_preview(byte* rgba,int w,int h,out uint ready);

    /// <summary>Reduce the last composed frame on the GPU. A new request
    /// supersedes any previous uncollected preview on this device.</summary>
    public static void QueuePreview(int width,int height)=>CheckWindow(forge_renderer_queue_preview(width,height));

    /// <summary>Poll once without waiting. The destination contains packed
    /// RGBA8 (opaque display colour) only when this method returns true.</summary>
    public static unsafe bool TryReadPreview(int width,int height,Span<byte> rgba)
    {
        if(width is <=0 or >8192 || height is <=0 or >8192 || rgba.Length!=width*height*4)
            throw new ArgumentException("Expected a complete preview plane");
        fixed(byte* ptr=rgba)
        {
            CheckWindow(forge_renderer_poll_preview(ptr,width,height,out uint ready));
            return ready!=0;
        }
    }
}
