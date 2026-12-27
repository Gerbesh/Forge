using System.Runtime.InteropServices;

namespace Forge;

public abstract unsafe partial class ReconstructionSession
{
    // One device reference spans the off-thread NGX initialization and its
    // private D3D12 queue. The original visitor may only borrow the device.
    [DllImport("forge_renderer", EntryPoint="forge_renderer_visit_dx12")]
    static extern int VisitDevice(delegate* unmanaged[Cdecl]<nint*,nint,void> visitor,nint* context);

    [UnmanagedCallersOnly(CallConvs=[typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    static void RetainDevice(nint* result,nint device)
    {
        Marshal.AddRef(device);
        *result=device;
    }

    internal static nint AcquireDevice()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture!=Architecture.X64)
            return 0;
        nint device=0;
        return VisitDevice(&RetainDevice,&device)==0 ? device : 0;
    }

    internal bool Matches(int width,int height,DlssMode mode) =>
        width==OutputWidth && height==OutputHeight && (int)mode==ModeId && renderer.ReversedZ==reversed;

    // The controller owns this session exclusively. Retire queued work before
    // handing its module, device and NGX feature to the loader. No renderer
    // state, callbacks or borrowed strings are accessed by the worker.
    Binding DetachDlss()
    {
        if (this is not DlssSession || module==0 || renderer.Dx12Effect!=effect)
            throw new InvalidOperationException("DLSS recorder is not active");
        renderer.Dx12Effect=default;
        renderer.SetReconstructionJitter(0);
        Config cfg=new() { Size=sizeof(Config), Session=effect.Context, Mode=ModeId,
            Width=OutputWidth, Height=OutputHeight, Reversed=reversed ? 1 : 0,
            State=new() { Width=OptimalWidth, Height=OptimalHeight } };
        Binding binding=new(module,cfg,effect.Record,(nint)read,(nint)close,(nint)configure);
        module=0; // CloseUnused or the next DlssSession now owns it.
        return binding;
    }

    internal sealed class DlssLoad : IDisposable
    {
        Task<(Binding Binding,string Reason)> task;
        internal readonly string Library;
        internal readonly Guid Project;
        bool consumed;
        internal bool Retiring { get; private set; }

        internal DlssLoad(string library,Guid project,int width,int height,DlssMode mode,bool reversed,
            DlssSession? active=null)
        {
            Library=library;
            Project=project;
            if (active!=null)
            {
                task=Task.FromResult((active.DetachDlss(),""));
                Retiring=true;
                return;
            }
            nint device=AcquireDevice();
            if (device==0)
            {
                task=Task.FromResult((default(Binding),"Requires a prepared Windows x64 DX12 device"));
                return;
            }
            try
            {
                task=Task.Run(() =>
                {
                    try
                    {
                        Load(library,project,"forge_dlss_","nvngx_dlss.dll",width,height,(int)mode,reversed,
                            device,out var binding,out string reason);
                        return (binding,reason);
                    }
                    finally { Marshal.Release(device); }
                });
            }
            catch { Marshal.Release(device); throw; }
        }

        // Poll the old native fence between frames. The renderer is free to
        // draw TAA, but the worker must not replace the old NGX feature yet.
        internal bool Ready
        {
            get
            {
                if (Retiring)
                {
                    if (!FrameRenderer.TryDrainDx12()) return false;
                    Retiring=false;
                }
                return task.IsCompleted;
            }
        }

        // Keep only one configuration in flight. If a resize or another
        // preset arrived meanwhile, never install the stale dimensions.
        internal bool PreparedFor(int width,int height,DlssMode mode,bool reversed)
        {
            if (!Ready) return false;
            var binding=task.GetAwaiter().GetResult().Binding;
            var previous=binding.Config;
            int depth=reversed ? 1 : 0;
            if (binding.Library==0 || (previous.Width==width && previous.Height==height &&
                previous.Mode==(int)mode && previous.Reversed==depth)) return true;

            task=Task.Run(() =>
            {
                Config next=new() { Size=sizeof(Config), Session=binding.Config.Session,
                    Width=width, Height=height, Mode=(int)mode, Reversed=depth };
                if (((delegate* unmanaged[Cdecl]<Config*,int>)binding.Configure)(&next)!=0)
                    return (binding with { Config=next },"");
                binding.CloseUnused();
                return (default(Binding),next.State.Describe());
            });
            return false;
        }

        internal DlssSession? Take(FrameRenderer renderer,out string reason)
        {
            if (consumed || !Ready) throw new InvalidOperationException("DLSS preparation not ready");
            var result=task.GetAwaiter().GetResult();
            consumed=true;
            reason=result.Reason;
            if (result.Binding.Library==0) return null;
            try { return new DlssSession(renderer,result.Binding); }
            catch { result.Binding.CloseUnused(); throw; }
        }

        public void Dispose()
        {
            if (consumed) return;
            if (Retiring) FrameRenderer.DrainDx12();
            consumed=true;
            // Exit may have arrived before the driver returned. Never unload
            // the module or tear down the renderer underneath the worker.
            task.GetAwaiter().GetResult().Binding.CloseUnused();
        }
    }
}
