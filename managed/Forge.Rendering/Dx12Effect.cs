using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

/// <summary>A trusted native callback and its context. See ForgeDx12Record in
/// forge_renderer.h. The caller owns the module and all effect resources.</summary>
public readonly record struct Dx12Effect(nint Record, nint Context)
{
    /// <summary>Request ABI v2 to replace the temporal pass. Enable TemporalReconstruction
    /// before Submit. Use only with a ForgeDx12Reconstruction-aware recorder.</summary>
    public bool Reconstruct { get; init; }
    /// <summary>The recorder accepts ForgeDx12Pair (ABI v3) as well as v2.</summary>
    public bool SupportsPairs { get; init; }
    /// <summary>ABI v4 (v9 with RayGuides) accepts input resolution changes. The recorder must
    /// understand prior depth at the previous frame's dimensions.</summary>
    public bool DynamicInput { get; init; }
    /// <summary>Allow ABI v5 only on an explicit opt-in recorder that supports
    /// variable raster dimensions and a synchronized pair in the same frame.</summary>
    public bool SupportsDynamicPairs { get; init; }
    /// <summary>Request reflectance, normal and hit distance buffers at the current raster size (v6 or v9).
    /// The caller sets RayCamera before submitting the unjittered view-projection.</summary>
    public bool RayGuides { get; init; }
}

public enum Dx12Status : uint { Disabled, Unsupported, Busy, Declined, Applied }

public sealed partial class FrameRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    struct NativePass
    {
        public uint Size, Version;
        public nint Record, Context;
        public Dx12Status Status;
    }

    /// <summary>Optional pre-overlay pass. By default consumes TAA output when enabled,
    /// otherwise scene colour. A successful pass also handles spatial scaling.
    /// Clear the property and drain before releasing the callback or context.</summary>
    public Dx12Effect Dx12Effect { get; set; }
    /// <summary>Maximum requested wait on the oldest busy DX12 descriptor
    /// slot (0..8000 microseconds). Zero keeps nonblocking fallback.</summary>
    public uint Dx12SlotWaitMicros { get; set; }
    public Dx12Status LastDx12Status { get; private set; }

    /// <summary>Allow an additional swap for a v3/v5/v7 recorder on a synchronized
    /// window with no presentation observer. Default false.</summary>
    public bool PresentIntermediates { get; set; }
    /// <summary>Allow pairs to draw the same quads and screen filter on both
    /// images. Overlay shaders see source camera and depth on both. Leave off
    /// when a moving overlay needs its own intermediate transforms.</summary>
    public bool RepeatPairOverlays { get; set; }

    [DllImport("forge_renderer")] static extern int forge_renderer_request_pair_capture(ulong token);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_capture_pair(
        byte* pixels,int width,int height,ulong token,out uint available);

    /// <summary>After a motion-enabled presentation, request an extra GPU
    /// copy of the next intermediate with its UI. Diagnostics only.</summary>
    public void RequestPairCapture()
    {
        if (!onGpu || motionToken==0 || PresentedWidth==0)
            throw new InvalidOperationException("Present a frame with motion data first");
        CheckWindow(forge_renderer_request_pair_capture(motionToken));
    }

    /// <summary>Synchronously read the requested intermediate once before
    /// the next Submit. Supply the entire window in BGRA, including canvas.</summary>
    public unsafe bool TryCapturePair(Span<byte> pixels)
    {
        if (!onGpu || !LastIntermediatePresented || motionToken==0) return false;
        int w=canvasWidth==0?PresentedWidth:canvasWidth;
        int h=canvasHeight==0?PresentedHeight:canvasHeight;
        if (pixels.Length!=w*h*4) throw new ArgumentException("Expected a complete output plane",nameof(pixels));
        uint available;
        fixed (byte* ptr=pixels)
            CheckWindow(forge_renderer_capture_pair(ptr,w,h,motionToken,out available));
        return available!=0;
    }
    /// <summary>Requested gap between the intermediate and real present calls.
    /// 0..32000 microseconds. A nonzero request may delay the real frame.</summary>
    public uint PairIntervalMicros { get; set; }
    public uint LastPairIntervalMicros { get; private set; }
    /// <summary>Interval requested after deadline adjustment. Zero if no extra swap occurred.</summary>
    public uint LastPairTargetMicros { get; private set; }

    [DllImport("forge_renderer")]
    static extern uint forge_renderer_pair_budget();
    bool? budgetSupported;
    (long Start,TimeSpan Remaining,uint Minimum)? nextBudget;

    /// <summary>Use the remaining frame time to shorten the next pair gap, down to
    /// minimumMicros. Call just before Present. Consumed even on a single swap.
    /// Nonpositive time requests the minimum. Older renderers return false and
    /// keep the fixed PairIntervalMicros. Does not control display scan-out.</summary>
    public bool SetNextPairBudget(TimeSpan remaining,uint minimumMicros)
    {
        if (minimumMicros>PairIntervalMicros || minimumMicros>32000)
            throw new ArgumentOutOfRangeException(nameof(minimumMicros));
        if (remaining>TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(remaining));
        if (!budgetSupported.HasValue)
        {
            try { budgetSupported=forge_renderer_pair_budget()!=0; }
            catch (EntryPointNotFoundException) { budgetSupported=false; }
        }
        if (!budgetSupported.Value) return false;
        nextBudget=(Stopwatch.GetTimestamp(),remaining>TimeSpan.Zero?remaining:TimeSpan.Zero,minimumMicros);
        return true;
    }

    /// <summary>Whether the current native recorder requests ray guides.
    /// Check LastNativeStatus after Present to verify that the frame was accepted.</summary>
    public bool UsesRayGuides => Dx12Effect.Record!=0 && Dx12Effect.RayGuides ||
        VulkanEffect.Record!=0 && VulkanEffect.Reconstruct && VulkanEffect.RayGuides;

    /// <summary>Unjittered world-to-view and view-to-clip for a guided DX12 or Vulkan pass.
    /// Set before Submit. Their product must be the submitted world-space matrix.</summary>
    public (Matrix4x4 View, Matrix4x4 Projection)? RayCamera { get; set; }
    (Matrix4x4 View,Matrix4x4 Projection) submittedRayCamera;

    [StructLayout(LayoutKind.Explicit)]
    struct Extra
    {
        [FieldOffset(0)] public uint Target;
        [FieldOffset(4)] public uint Measured;
        [FieldOffset(8)] public uint Remaining;
        [FieldOffset(12)] public uint Minimum;
        [FieldOffset(0)] public Matrix4x4 View;
        [FieldOffset(64)] public Matrix4x4 Projection;
        [FieldOffset(128)] public uint GuidedTarget;
        [FieldOffset(132)] public uint GuidedMeasured;
        [FieldOffset(136)] public uint GuidedRemaining;
        [FieldOffset(140)] public uint GuidedMinimum;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativePair
    {
        public NativePass Pass;
        public Extra Data;
    }

    // Keep ownership, statistics and reconfiguration on the original
    // reconstruction session. Only the submitted callback gains a second stage.
    internal DisplayPair? Generator;
    internal bool Chained => Generator!=null && Generator.Upstream==Dx12Effect;

    unsafe NativePair Descriptor(NativePass pass)
    {
        LastPairIntervalMicros=LastPairTargetMicros=0;
        var budget=nextBudget;
        nextBudget=null;
        if (Chained && pass.Version is >=2 and <=7 or 9 or 10)
        {
            pass.Record=Generator!.Record;
            pass.Context=Generator.Context;
        }
        if (pass.Version is 3 or 5 or 7 or 10 && PairIntervalMicros>32000)
            throw new ArgumentOutOfRangeException(nameof(PairIntervalMicros));
        var descriptor=new NativePair { Pass=pass };
        if (pass.Version is 6 or 7 or 9 or 10 or 12)
        {
            descriptor.Pass.Size+=128;
            descriptor.Data.View=submittedRayCamera.View;
            descriptor.Data.Projection=submittedRayCamera.Projection;
        }
        if (pass.Version is not (3 or 5 or 7 or 10)) return descriptor;
        bool guided=pass.Version is 7 or 10;
        descriptor.Pass.Size+=8;
        if (guided) descriptor.Data.GuidedTarget=PairIntervalMicros;
        else descriptor.Data.Target=PairIntervalMicros;
        if (budget is { } b)
        {
            if (b.Minimum>PairIntervalMicros)
                throw new InvalidOperationException("Pair interval changed below the pending minimum.");
            uint left=(uint)Math.Max(0,(b.Remaining-Stopwatch.GetElapsedTime(b.Start)).TotalMicroseconds);
            descriptor.Pass.Size+=8;
            if (guided) (descriptor.Data.GuidedRemaining,descriptor.Data.GuidedMinimum)=(left,b.Minimum);
            else (descriptor.Data.Remaining,descriptor.Data.Minimum)=(left,b.Minimum);
        }
        return descriptor;
    }

    /// <summary>True only after an extra swap succeeded for the latest source frame.</summary>
    public bool LastIntermediatePresented { get; private set; }

    internal bool CanPresentPair(nint window,bool sync,bool simple) =>
        PresentIntermediates && window!=0 && sync && (simple || RepeatPairOverlays) &&
        NextPresentationObserver==default && (Chained || Dx12Effect.SupportsPairs &&
            (!Dx12Effect.DynamicInput || Dx12Effect.SupportsDynamicPairs));

    uint PassVersion(bool reconstruct,nint window,bool sync,bool simple=true)
    {
        LastIntermediatePresented=false;
        if (!reconstruct) return 1;
        if (VulkanEffect.Record!=0) return VulkanEffect.RayGuides ? 12u :
            VulkanEffect.DynamicInput ? 11u : VulkanEffect.ReactiveMask ? 8u : 2u;
        bool paired=CanPresentPair(window,sync,simple);
        if (Dx12Effect.Record!=0 && Dx12Effect.RayGuides)
        {
            bool pair=paired && Chained;
            if (Dx12Effect.DynamicInput) return pair ? 10u : 9u;
            return pair ? 7u : 6u;
        }
        if (Dx12Effect.Record!=0 && Dx12Effect.DynamicInput)
            return paired ? 5u : 4u;
        return paired ? 3u : 2u;
    }

    void RecordPassResult(NativePair descriptor,bool vk)
    {
        var pass=descriptor.Pass;
        LastPairIntervalMicros=pass.Version switch
        {
            3 or 5 => descriptor.Data.Measured,
            7 or 10 => descriptor.Data.GuidedMeasured,
            _ => 0
        };
        LastIntermediatePresented=!vk && pass.Version is 3 or 5 or 7 or 10 && (uint)pass.Status==5;
        if (LastIntermediatePresented)
            LastPairTargetMicros=pass.Version is 7 or 10 ? descriptor.Data.GuidedTarget : descriptor.Data.Target;
        var status=LastIntermediatePresented ? Dx12Status.Applied : pass.Status;
        LastNativeStatus=(NativePassStatus)status;
        if (!vk) LastDx12Status=status;
    }

    /// <summary>Wait for in-flight native commands on the shared renderer.
    /// Only call when releasing plugin resources, never inside a callback.</summary>
    public static void DrainDx12() => CheckWindow(forge_renderer_drain_dx12());

    /// <summary>Wait for commands recorded by the current D3D12 or Vulkan effect
    /// without discarding history. Use for synchronous tool readback only, outside
    /// the callback. Still drain the appropriate backend before unloading.</summary>
    public static void WaitForNativeEffect() => CheckWindow(forge_renderer_wait_native());

    [DllImport("forge_renderer")] static extern int forge_renderer_wait_native();

    /// <summary>After detaching a recorder, poll between frames. Keep all module
    /// resources alive until true. A false result leaves the pass untouched.</summary>
    public static bool TryDrainDx12()
    {
        int code=forge_renderer_try_drain_dx12();
        if (code==2) return false;
        CheckWindow(code);
        return true;
    }

    [DllImport("forge_renderer")] static extern int forge_renderer_try_drain_dx12();
    [DllImport("forge_renderer")] static extern int forge_renderer_drain_dx12();
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_dx12(
        WindowFrame* frame, int width, int height, ulong revision, byte* filter, int length,
        byte* foreground, Vector4* parameters, TemporalFrame* temporal, NativePass* pass);
    [DllImport("forge_renderer")] static extern unsafe int forge_renderer_present_dx12_wait(
        WindowFrame* frame, int width, int height, ulong revision, byte* filter, int length,
        byte* foreground, Vector4* parameters, TemporalFrame* temporal, NativePass* pass, uint waitMicros);
}
