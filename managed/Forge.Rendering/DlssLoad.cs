using System.Runtime.InteropServices;

namespace Forge;

public abstract unsafe partial class ReconstructionSession
{
    // The D3D12 worker holds an AddRef across setup. Vulkan uses a dedicated
    // setup queue and a synchronous device lease on the worker instead.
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

    internal bool Matches(int width,int height,int mode) =>
        width==OutputWidth && height==OutputHeight && mode==ModeId && renderer.ReversedZ==reversed;

    static string DlssRuntime(bool guided) => guided ? "nvngx_dlssd.dll" : "nvngx_dlss.dll";

    internal static bool HasDlssRuntime(string library,bool guided) =>
        File.Exists(Path.Combine(Path.GetDirectoryName(library)!,DlssRuntime(guided)));

    internal nint GuidanceSwitch(string library,bool guided) =>
        (!vulkan || !guided || FrameRenderer.VulkanGuidesAvailable) &&
        NativeLibrary.TryGetExport(module,vulkan ? "forge_vk_dlss_switch" : "forge_dlss_switch",out var address) &&
        HasDlssRuntime(library,guided)
            ? address : 0;

    // The controller owns this session exclusively. Retire queued work before
    // handing its module, device and native feature to the loader. No renderer
    // state or borrowed strings are accessed by the worker. Vulkan setup
    // uses a separate queue and never submits on wgpu's graphics queue.
    Binding DetachForLoad()
    {
        if (module==0 || !Installed)
            throw new InvalidOperationException("Reconstruction recorder is not active");
        if (vulkan) renderer.VulkanEffect=default;
        else renderer.Dx12Effect=default;
        renderer.SetReconstructionJitter(0);
        Config cfg=new() { Size=sizeof(Config), Session=effect.Context, Mode=ModeId,
            Width=OutputWidth, Height=OutputHeight, Reversed=reversed ? 1 : 0,
            State=new() { Width=OptimalWidth, Height=OptimalHeight } };
        Binding binding=new(module,cfg,effect.Record,(nint)read,(nint)close,configure) { Vulkan=vulkan };
        module=0; // CloseUnused or the next session now owns it.
        return binding;
    }

    internal sealed class NativeLoad : IDisposable
    {
        Task<(Binding Binding,string Reason)> task;
        internal readonly ReconstructionMethod Method;
        internal readonly string Library;
        internal readonly Guid Project;
        internal readonly bool Guided;
        nint switchGuides;
        bool consumed;
        internal bool Retiring { get; private set; }
        internal bool Closing { get; private set; }

        internal NativeLoad(ReconstructionMethod method,string library,Guid project,int width,int height,
            int mode,bool reversed,ReconstructionSession? active,bool guided=false,nint switchGuides=0)
        {
            Guided=guided;
            Method=method;
            Library=library;
            Project=project;
            if (active!=null)
            {
                this.switchGuides=switchGuides;
                task=Task.FromResult((active.DetachForLoad(),""));
                Retiring=true;
                return;
            }
            nint device=AcquireDevice();
            if (device==0 && !FrameRenderer.VulkanSetupAvailable)
            {
                task=Task.FromResult((default(Binding),"Requires a prepared Windows x64 DX12 or Vulkan device"));
                return;
            }
            try
            {
                task=Task.Run(() =>
                {
                    try
                    {
                        Load(library,method==ReconstructionMethod.Dlss ? project : null,method,width,height,mode,reversed,
                            device,out var binding,out string reason,guided);
                        return (binding,reason);
                    }
                    finally { if (device!=0) Marshal.Release(device); }
                });
            }
            catch { if (device!=0) Marshal.Release(device); throw; }
        }

        // Poll the old native fence between frames. The renderer is free to
        // draw TAA, but the worker must not replace the old SDK feature yet.
        internal bool Ready
        {
            get
            {
                if (Retiring)
                {
                    bool drained=task.GetAwaiter().GetResult().Binding.Vulkan
                        ? FrameRenderer.TryDrainVulkan() : FrameRenderer.TryDrainDx12();
                    if (!drained) return false;
                    Retiring=false;
                }
                return task.IsCompleted;
            }
        }

        // Once the last GPU reference has retired, driver teardown can take
        // longer than a frame. Keep the module loaded until CloseUnused exits.
        internal bool TryClose()
        {
            if (!Ready) return false;
            if (Closing) return true;
            var binding=task.GetAwaiter().GetResult().Binding;
            if (binding.Library==0) return true;
            task=Task.Run(() =>
            {
                binding.CloseUnused();
                return (default(Binding),"");
            });
            Closing=true;
            return false;
        }

        // Keep only one configuration in flight. If a resize or another
        // preset arrived meanwhile, never install the stale dimensions.
        internal bool PreparedFor(int width,int height,int mode,bool reversed)
        {
            if (!Ready) return false;
            var binding=task.GetAwaiter().GetResult().Binding;
            var previous=binding.Config;
            int depth=reversed ? 1 : 0;
            if (binding.Library==0 || (switchGuides==0 && previous.Width==width && previous.Height==height &&
                previous.Mode==mode && previous.Reversed==depth)) return true;

            // A switch and a resize can arrive together. Switch exactly once,
            // then use ordinary configure for subsequent pending resizes.
            nint change=switchGuides;
            switchGuides=0;
            task=Task.Run(() =>
            {
                Config next=new() { Size=sizeof(Config), Session=binding.Config.Session,
                    Width=width, Height=height, Mode=mode, Reversed=depth };
                int ok=binding.Vulkan
                    ? (forge_renderer_visit_vulkan(change!=0 ? change : binding.Configure,&next)==0 && next.Session!=0 ? 1 : 0)
                    : change!=0
                    ? ((delegate* unmanaged[Cdecl]<Config*,int,int>)change)(&next,Guided ? 1 : 0)
                    : ((delegate* unmanaged[Cdecl]<Config*,int>)binding.Configure)(&next);
                if (ok!=0)
                    return (binding with { Config=next },"");
                binding.CloseUnused();
                return (default(Binding),next.State.Describe());
            });
            return false;
        }

        internal ReconstructionSession? Take(FrameRenderer renderer,out string reason)
        {
            if (consumed || !Ready) throw new InvalidOperationException("Reconstruction preparation not ready");
            var result=task.GetAwaiter().GetResult();
            consumed=true;
            reason=result.Reason;
            if (result.Binding.Library==0) return null;
            try
            {
                return Method switch {
                    ReconstructionMethod.Dlss=>new DlssSession(renderer,result.Binding,Guided),
                    ReconstructionMethod.Xess=>new XessSession(renderer,result.Binding),
                    ReconstructionMethod.Fsr=>FsrSession.FromBinding(renderer,result.Binding),
                    _=>throw new InvalidOperationException("Unexpected reconstruction method")
                };
            }
            catch { result.Binding.CloseUnused(); throw; }
        }

        public void Dispose()
        {
            if (consumed) return;
            if (Retiring)
            {
                if (task.GetAwaiter().GetResult().Binding.Vulkan) FrameRenderer.DrainVulkan();
                else FrameRenderer.DrainDx12();
            }
            consumed=true;
            // Exit may have arrived before the driver returned. Never unload
            // the module or tear down the renderer underneath the worker.
            task.GetAwaiter().GetResult().Binding.CloseUnused();
        }
    }
}
