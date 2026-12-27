using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Forge;

public enum FsrMode { NativeAA, Quality, Balanced, Performance, UltraPerformance }

/// <summary>Camera distances are positive and in world units, including for
/// reverse Z. Use the same values that produced the view projection.</summary>
public readonly record struct FsrCamera
{
    internal readonly float Near, Far, Fov, Meters;
    internal readonly bool Ortho;

    FsrCamera(float near, float far, float verticalFov, float metersPerUnit, bool ortho)
    {
        if (!(near > 0 && far > near && float.IsFinite(far))) throw new ArgumentOutOfRangeException(nameof(near));
        if (!(verticalFov > 0 && verticalFov < MathF.PI)) throw new ArgumentOutOfRangeException(nameof(verticalFov));
        if (!(metersPerUnit > 0 && float.IsFinite(metersPerUnit))) throw new ArgumentOutOfRangeException(nameof(metersPerUnit));
        (Near, Far, Fov, Meters, Ortho) = (near, far, verticalFov, metersPerUnit, ortho);
    }

    public static FsrCamera Perspective(float near, float far, float verticalFovRadians, float metersPerUnit = 1)
        => new(near, far, verticalFovRadians, metersPerUnit, false);

    /// <summary>For orthographic scenes use the vertical field of view of a
    /// perspective camera matching the visible height at the focus plane.</summary>
    public static FsrCamera Orthographic(float near, float far, float viewHeight,
        float focusDistance, float metersPerUnit = 1)
    {
        if (!(viewHeight > 0 && float.IsFinite(viewHeight))) throw new ArgumentOutOfRangeException(nameof(viewHeight));
        if (!(focusDistance > 0 && float.IsFinite(focusDistance))) throw new ArgumentOutOfRangeException(nameof(focusDistance));
        return new(near,far,2*MathF.Atan(.5f*viewHeight/focusDistance),metersPerUnit,true);
    }
}

/// <summary>AMD FSR SDK upscaling. The actual provider is selected by the
/// runtime for the active adapter. Set camera and timing before rendering.</summary>
public sealed unsafe partial class FsrSession : ReconstructionSession
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct FrameInfo
    {
        public float Near, Far, Fov, Meters, DeltaMs, Sharpening;
        public uint Orthographic;
    }

    readonly delegate* unmanaged[Cdecl]<nint, FrameInfo*, void> frame;
    readonly delegate* unmanaged[Cdecl]<nint, nint> provider;

    FsrSession(FrameRenderer renderer, Binding binding, nint frame, nint provider) : base(renderer,binding,"forge_fsr_range")
    {
        source=renderer;
        BindInterpolation(binding.Library);
        pairs=NativeLibrary.TryGetExport(binding.Library,"forge_fsr_present_pair_v3",out _);
        dynamicPairs=NativeLibrary.TryGetExport(binding.Library,"forge_fsr_present_pair_v5",out _);
        if (NativeLibrary.TryGetExport(binding.Library,"forge_fsr_display_prepare",out _) &&
            NativeLibrary.TryGetExport(binding.Library,"forge_fsr_display_close",out _) &&
            NativeLibrary.TryGetExport(binding.Library,"forge_fsr_display_bind",out _) &&
            NativeLibrary.TryGetExport(binding.Library,"forge_fsr_display_frame",out _) &&
            NativeLibrary.TryGetExport(binding.Library,"forge_fsr_display_record",out _))
        {
            chain=GenerationPaths.Chained;
            if (DisplayPair.GuidedPairAvailable(binding.Library))
            {
                chain|=GenerationPaths.Guided;
                if (NativeLibrary.TryGetExport(binding.Library,"forge_fsr_display_guided_v10",out _))
                    chain|=GenerationPaths.DynamicGuides;
            }
        }
        UpdateInterpolation();
        this.frame = (delegate* unmanaged[Cdecl]<nint, FrameInfo*, void>)frame;
        this.provider = (delegate* unmanaged[Cdecl]<nint, nint>)provider;
    }

    readonly bool pairs,dynamicPairs;
    readonly GenerationPaths chain;
    internal GenerationPaths Generation=>available && pairs
        ? chain | GenerationPaths.Fsr | (dynamicPairs ? GenerationPaths.DynamicFsr : 0)
        : GenerationPaths.None;
    bool available;

    void UpdateInterpolation()
    {
        requested=false;
        available=interpolationProvider!=null && interpolationProvider(Context)!=0;
        SetPairSupport(available && pairs,available && dynamicPairs);
    }

    public FsrMode Mode => (FsrMode)ModeId;
    public string Provider => Marshal.PtrToStringUTF8(provider(Context)) ?? "";

    public static bool TryEnable(FrameRenderer renderer, string library, int width, int height,
        FsrMode mode, [NotNullWhen(true)] out FsrSession? session, out string reason)
        => Start(renderer,library,null,ReconstructionMethod.Fsr,width,height,mode,
            FromBinding,out session,out reason);

    internal static FsrSession FromBinding(FrameRenderer r,Binding b) =>
        new(r,b,NativeLibrary.GetExport(b.Library,"forge_fsr_frame"),
            NativeLibrary.GetExport(b.Library,"forge_fsr_provider"));

    public bool TryConfigure(int width,int height,FsrMode mode,out string reason)
    {
        if (!Configure(width,height,mode,out reason)) return false;
        UpdateInterpolation();
        return true;
    }

    /// <summary>Supply actual time between rendered frames, independent of
    /// simulation speed. Zero sharpness disables RCAS. Values persist until
    /// changed. Reset motion history on a camera cut.</summary>
    public void SetFrame(FsrCamera camera,float elapsedMilliseconds,float sharpness = 0)
    {
        var data=Parameters(camera,elapsedMilliseconds,sharpness);
        requested=false;
        frame(Context,&data);
    }

    internal static FrameInfo Parameters(FsrCamera camera,float elapsedMilliseconds,float sharpness)
    {
        if (camera.Near <= 0) throw new ArgumentException("Uninitialized camera",nameof(camera));
        if (!(elapsedMilliseconds > 0 && float.IsFinite(elapsedMilliseconds)))
            throw new ArgumentOutOfRangeException(nameof(elapsedMilliseconds));
        if (!(sharpness >= 0 && sharpness <= 1)) throw new ArgumentOutOfRangeException(nameof(sharpness));
        return new() {
            Near=camera.Near, Far=camera.Far, Fov=camera.Fov, Meters=camera.Meters,
            DeltaMs=elapsedMilliseconds, Sharpening=sharpness, Orthographic=camera.Ortho?1u:0u
        };
    }
}
