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

    static nint AcquireDevice()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture!=Architecture.X64)
            return 0;
        nint device=0;
        return VisitDevice(&RetainDevice,&device)==0 ? device : 0;
    }

    internal sealed class DlssLoad : IDisposable
    {
        readonly Task<(Binding Binding,string Reason)> task;
        internal readonly string Library;
        internal readonly Guid Project;
        bool consumed;

        internal DlssLoad(string library,Guid project,int width,int height,DlssMode mode,bool reversed)
        {
            Library=library;
            Project=project;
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

        internal bool Ready=>task.IsCompleted;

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
            consumed=true;
            // Exit may have arrived before the driver returned. Never unload
            // the module or tear down the renderer underneath the worker.
            task.GetAwaiter().GetResult().Binding.CloseUnused();
        }
    }
}
