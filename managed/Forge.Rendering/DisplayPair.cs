using System.Numerics;
using System.Runtime.InteropServices;
using Config = Forge.ReconstructionSession.Config;
using State = Forge.ReconstructionSession.State;

namespace Forge;

// A generator never owns the upstream module. The renderer passes the
// upstream function to Bind again after every selection or scale change.
internal sealed unsafe class DisplayPair : IDisposable
{
    internal readonly record struct Size(int Width,int Height,bool Reversed);
    readonly nint module;
    readonly delegate* unmanaged[Cdecl]<nint,void> close;
    readonly delegate* unmanaged[Cdecl]<nint,nint,nint,State*,nint> bind;
    readonly delegate* unmanaged[Cdecl]<nint,FsrSession.FrameInfo*,FsrSession.Pose*,void> frame;
    internal nint Context { get; private set; }
    internal nint Record { get; }
    internal Dx12Effect Upstream { get; private set; }
    internal string? Provider { get; private set; }
    internal string Reason { get; private set; }="";
    internal bool Used { get; private set; }
    internal bool SupportsGuides { get; }
    internal bool SupportsDynamicGuides { get; }

    [DllImport("forge_renderer")] static extern uint forge_renderer_paired_guides();

    internal static bool GuidedPairAvailable(nint module)
    {
        if (!NativeLibrary.TryGetExport(module,"forge_fsr_display_guided_v7",out _)) return false;
        try { return forge_renderer_paired_guides()!=0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    internal static Task<DisplayPair> Start(string library,Size size)
    {
        nint device=ReconstructionSession.AcquireDevice();
        return Task.Run(()=>
        {
            try { return new DisplayPair(library,size,device); }
            finally { if(device!=0)Marshal.Release(device); }
        });
    }

    DisplayPair(string library,Size size,nint device)
    {
        if (device==0) { Reason="D3D12 device unavailable"; return; }
        try
        {
            module=NativeLibrary.Load(library);
            nint Symbol(string name)=>NativeLibrary.GetExport(module,"forge_fsr_display_"+name);
            var prepare=(delegate* unmanaged[Cdecl]<Config*,nint,void>)Symbol("prepare");
            close=(delegate* unmanaged[Cdecl]<nint,void>)Symbol("close");
            bind=(delegate* unmanaged[Cdecl]<nint,nint,nint,State*,nint>)Symbol("bind");
            frame=(delegate* unmanaged[Cdecl]<nint,FsrSession.FrameInfo*,FsrSession.Pose*,void>)Symbol("frame");
            Record=Symbol("record");
            SupportsGuides=GuidedPairAvailable(module);
            SupportsDynamicGuides=SupportsGuides && NativeLibrary.TryGetExport(module,"forge_fsr_display_guided_v10",out _);
            fixed (char* directory=Path.GetDirectoryName(library))
            {
                Config cfg=new() { Size=sizeof(Config),Width=size.Width,Height=size.Height,
                    Reversed=size.Reversed?1:0,Directory=directory };
                prepare(&cfg,device);
                Context=cfg.Session;
                if (Context==0) Reason=cfg.State.Describe();
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or IOException or UnauthorizedAccessException) { Reason=ex.Message; }
        finally { if (Context==0 && module!=0) NativeLibrary.Free(module); }
    }

    internal bool Bind(Dx12Effect source)
    {
        if (Reason.Length!=0 || Context==0 || source.Record==0 ||
            source.RayGuides && (!SupportsGuides || source.DynamicInput && !SupportsDynamicGuides)) return false;
        State state=default;
        nint name=bind(Context,source.Record,source.Context,&state);
        if (name==0) { Reason=state.Describe(); Provider=null; return false; }
        Upstream=source;
        Provider??=Marshal.PtrToStringUTF8(name);
        Used=true;
        return true;
    }

    internal void Arm(FsrCamera camera,Matrix4x4 view,float delta)
    {
        var input=FsrSession.Parameters(camera,delta,0);
        var pose=FsrSession.CameraPose(view,false);
        frame(Context,&input,&pose);
    }

    public void Dispose()
    {
        if (Context==0) return;
        close(Context);
        Context=0;
        NativeLibrary.Free(module);
    }
}
