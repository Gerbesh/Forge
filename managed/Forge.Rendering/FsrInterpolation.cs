using System.Numerics;
using System.Runtime.InteropServices;

namespace Forge;

public sealed unsafe partial class FsrSession
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Pose
    {
        public Vector3 Position, Up, Right, Forward;
        public uint Capture;
    }

    readonly FrameRenderer source;
    delegate* unmanaged[Cdecl]<nint,nint> interpolationProvider;
    delegate* unmanaged[Cdecl]<nint,Pose*,int> setPose;
    delegate* unmanaged[Cdecl]<nint,Half*,ulong,int> capture;
    bool requested;

    void BindInterpolation(nint library)
    {
        if (!NativeLibrary.TryGetExport(library,"forge_fsr_interpolation_provider",out nint name) ||
            !NativeLibrary.TryGetExport(library,"forge_fsr_interpolation_pose",out nint pose) ||
            !NativeLibrary.TryGetExport(library,"forge_fsr_interpolation_capture",out nint read)) return;
        interpolationProvider=(delegate* unmanaged[Cdecl]<nint,nint>)name;
        setPose=(delegate* unmanaged[Cdecl]<nint,Pose*,int>)pose;
        capture=(delegate* unmanaged[Cdecl]<nint,Half*,ulong,int>)read;
    }

    /// <summary>Null when the current FSR configuration has no generator.</summary>
    public string? InterpolationProvider => interpolationProvider==null ? null :
        Marshal.PtrToStringUTF8(interpolationProvider(Context));

    static void ValidateView(Matrix4x4 view)
    {
        static bool Unit(Vector3 v)=>MathF.Abs(v.LengthSquared()-1)<.0001f;
        Vector3 right=new(view.M11,view.M21,view.M31);
        Vector3 up=new(view.M12,view.M22,view.M32);
        Vector3 back=new(view.M13,view.M23,view.M33);
        if (!Unit(right) || !Unit(up) || !Unit(back) || !(Vector3.DistanceSquared(Vector3.Cross(right,up),back)<1e-8f)
            || !(MathF.Abs(Vector3.Dot(right,up))<.0001f) ||
            !float.IsFinite(view.M41) || !float.IsFinite(view.M42) || !float.IsFinite(view.M43) ||
            view.M14!=0 || view.M24!=0 || view.M34!=0 || view.M44!=1)
            throw new ArgumentException("Expected a finite right-handed rigid view without projection",nameof(view));
    }

    /// <summary>Set camera, right-handed view (without projection) and frame time
    /// together. Call once per real frame in place of SetFrame. An optional
    /// linear FP16 readback is reserved only when explicitly requested.</summary>
    public void SetInterpolationFrame(FsrCamera camera,Matrix4x4 view,float elapsedMilliseconds,
        bool captureIntermediate=false,float sharpness=0)
    {
        nint context=Context;
        if (!available) throw new NotSupportedException("FSR interpolation unavailable for this configuration");
        var pose=CameraPose(view,captureIntermediate);
        SetFrame(camera,elapsedMilliseconds,sharpness);
        if (setPose(context,&pose)==0) throw new InvalidOperationException("Could not reserve GPU capture");
        requested=captureIntermediate;
    }

    internal static Pose CameraPose(Matrix4x4 view,bool captureIntermediate)
    {
        ValidateView(view);
        if (!Matrix4x4.Invert(view,out var world) || !float.IsFinite(world.Translation.LengthSquared()))
            throw new ArgumentException("Invalid camera transform",nameof(view));
        return new() {
            Position=world.Translation,Up=new(world.M21,world.M22,world.M23),
            Right=new(world.M11,world.M12,world.M13),Forward=new(-world.M31,-world.M32,-world.M33),
            Capture=captureIntermediate ? 1u : 0u
        };
    }

    /// <summary>Blocking capture for tools. Linear RGBA16F at output resolution without UI.
    /// False on reset, skipped generation, missing module or an already consumed frame.</summary>
    public bool TryCaptureIntermediate(Span<Half> rgba)
    {
        nint context=Context;
        if (rgba.Length!=OutputWidth*OutputHeight*4) throw new ArgumentException("Expected one RGBA16F image",nameof(rgba));
        if (!requested || capture==null || source.LastDx12Status!=Dx12Status.Applied) return false;
        requested=false;
        FrameRenderer.WaitForNativeEffect();
        fixed (Half* data=rgba) return capture(context,data,(ulong)rgba.Length*2)!=0;
    }
}
