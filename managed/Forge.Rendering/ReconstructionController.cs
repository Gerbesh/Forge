namespace Forge;

public enum ReconstructionMethod { Off, Taa, Dlss, Xess, Fsr }
public enum ReconstructionPreset { Native, Quality, Balanced, Performance, UltraPerformance, UltraQuality, UltraQualityPlus }

/// <summary>Native selects DLAA on NVIDIA and Native AA on Intel and AMD.
/// The host supplies the trusted absolute module path separately from settings.</summary>
public readonly record struct ReconstructionSettings(ReconstructionMethod Method,
    ReconstructionPreset Preset = ReconstructionPreset.Native)
{
    /// <summary>Use the reflection-guided NVIDIA feature. Requires ray-traced reflectors or indirect light, RayCamera
    /// and the dual-runtime module. This changes the feature even at the same preset.</summary>
    public bool RayReconstruction { get; init; }
    // The three Forge reconstruction adapters use the same zero-based ABI
    // order, including Native = 0. Only XeSS exposes entries 5 and 6.
    internal int ModeId=>(int)Preset;
    public bool IsValid => (!RayReconstruction || Method==ReconstructionMethod.Dlss) && Enum.IsDefined(Method) && Enum.IsDefined(Preset) && Method switch {
        ReconstructionMethod.Off or ReconstructionMethod.Taa => Preset==ReconstructionPreset.Native,
        ReconstructionMethod.Xess => true,
        _ => Preset is not (ReconstructionPreset.UltraQuality or ReconstructionPreset.UltraQualityPlus)
    };
}

public readonly record struct ReconstructionFrame(ReconstructionMethod Actual, NativePassStatus Status);

/// <summary>Single owner of reconstruction on one FrameRenderer. Select between frames,
/// then Submit at RenderWidth × RenderHeight and PresentScaled at the output size.
/// Dispose on the render thread before shutdown.</summary>
public sealed partial class ReconstructionController : IDisposable
{
    readonly FrameRenderer renderer;
    readonly bool previousTemporal;
    ReconstructionSession? session;
    ReconstructionSession.NativeLoad? loading;

    /// <summary>Prepare DLSS and rebuild presets on a worker. Select returns
    /// false with native TAA while PreparingDlss. Call Select again between frames
    /// when DlssReady is true. Poll on the render thread only. Dispose waits for
    /// outstanding GPU work and any unfinished initialization.</summary>
    public bool BackgroundDlss { get; init; }
    /// <summary>Prepare all standalone modules on a worker. Streamline must
    /// stay synchronous. Poll PreparationReady between frames, then Select
    /// again with the latest requested method, preset and output size.</summary>
    public bool BackgroundReconstruction { get; init; }

    /// <summary>Keep Streamline DLSS setup, reconfiguration and disposal on
    /// the presenting thread even when other providers use workers.</summary>
    public bool SynchronousDlss { get; init; }
    public bool Preparing { get; private set; }
    public bool PreparationReady=>Preparing && loading!.Ready;

    /// <summary>Poll between frames after selecting a built-in method with
    /// BackgroundReconstruction. Returns true once the old recorder has closed.
    /// No need to wait before drawing, changing methods or disposing.</summary>
    public bool PollRetirement()
    {
        CheckOwner();
        if (!BackgroundReconstruction || Preparing || loading==null) return true;
        if (!loading.TryClose()) return false;
        loading.Dispose();
        loading=null;
        return true;
    }
    public bool PreparingDlss=>Preparing && Requested.Method==ReconstructionMethod.Dlss;
    public bool DlssReady=>PreparingDlss && PreparationReady;
    Dx12Effect owned;
    VulkanEffect ownedVulkan;
    string? path;
    Guid project;
    ulong start;
    bool configured, disposed;

    public ReconstructionController(FrameRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        this.renderer=renderer;
        if (renderer.ReconstructionOwner!=null) throw new InvalidOperationException("Reconstruction already managed");
        CheckOwner();
        renderer.ReconstructionOwner=this;
        previousTemporal=renderer.TemporalReconstruction;
    }

    void CheckOwner()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if (renderer.Dx12Effect!=owned || renderer.VulkanEffect!=ownedVulkan)
            throw new InvalidOperationException("Another owner controls the native pass");
    }

    public ReconstructionSettings Requested { get; private set; }
    public ReconstructionMethod Active { get; private set; }
    public int RenderWidth { get; private set; }
    public int RenderHeight { get; private set; }
    public int OutputWidth { get; private set; }
    public int OutputHeight { get; private set; }
    public RenderResolutionRange? InputRange=>session?.InputRange;
    public DlssResolutionRange? DlssRange => (session as DlssSession)?.Range;

    /// <summary>Update the source resolution of an installed DLSS feature between frames.
    /// Returns false while loading, on other methods or outside the reported range.</summary>
    public bool TrySetDlssRenderSize(int width,int height)
    {
        CheckOwner();
        return session is DlssSession && TrySetRenderSize(width,height);
    }

    /// <summary>Set the input of an active native provider between frames.</summary>
    public bool TrySetRenderSize(int width,int height)
    {
        CheckOwner();
        if (session==null || !session.TrySetRenderSize(width,height)) return false;
        owned=renderer.Dx12Effect;
        ownedVulkan=renderer.VulkanEffect;
        RenderWidth=session.RenderWidth;
        RenderHeight=session.RenderHeight;
        return true;
    }

    public int JitterPhases => session?.JitterPhases ?? (Active==ReconstructionMethod.Off ? 1 : 8);
    public string Reason { get; private set; } = "";
    public string ProviderVersion { get; private set; } = "";
    public bool? ModulePresent { get; private set; }

    /// <summary>Null until a successful presentation since the latest Select.
    /// A busy or declined native pass falls back for that one frame.</summary>
    public ReconstructionFrame? LastFrame
    {
        get
        {
            CheckOwner();
            if (!configured || renderer.PresentationNumber==start) return null;
            var status=renderer.LastNativeStatus;
            return new(status==NativePassStatus.Applied ? Active :
                renderer.PresentedTemporal ? ReconstructionMethod.Taa : ReconstructionMethod.Off,status);
        }
    }

    /// <summary>Select a method, change the output size or follow a ReversedZ change.
    /// Invalid arguments throw before releasing the current feature. An unavailable
    /// optional feature selects native-size TAA and returns false. Call again to retry.</summary>
    public bool Select(ReconstructionSettings settings,int width,int height,string? module=null,Guid projectId=default)
    {
        CheckOwner();
        var method=settings.Method;
        if (!settings.IsValid)
            throw new ArgumentException("Unsupported method or preset",nameof(settings));
        if (width is <1 or >8192 || height is <1 or >8192 || width*height>16_777_216)
            throw new ArgumentOutOfRangeException(nameof(width));
        bool external=method is not (ReconstructionMethod.Off or ReconstructionMethod.Taa);
        if (module!=null && (!external || !Path.IsPathFullyQualified(module) || Path.GetFileName(module).Length==0))
            throw new ArgumentException("Expected an absolute native module path for an external method",nameof(module));
        if ((method==ReconstructionMethod.Dlss && module!=null && projectId==Guid.Empty) ||
            (method!=ReconstructionMethod.Dlss && projectId!=Guid.Empty))
            throw new ArgumentException("Only a DLSS module requires a stable project GUID",nameof(projectId));

        renderer.Generator=null;
        bool guided=settings.RayReconstruction;
        bool? present=external ? module!=null && File.Exists(module) : null;
        bool asyncLoad=method==ReconstructionMethod.Dlss
            ? !SynchronousDlss && (BackgroundReconstruction || BackgroundDlss)
            : BackgroundReconstruction;
        bool sameSession=session!=null && Requested.Method==method && module==path && projectId==project;
        nint switchGuides=sameSession && asyncLoad && session is DlssSession nvSession &&
            nvSession.RayReconstruction!=guided && present==true
            ? nvSession.GuidanceSwitch(module!,guided) : 0;
        bool reuse=sameSession && (Requested.RayReconstruction==guided || switchGuides!=0);
        // Never install a synchronous recorder over a retiring native pass.
        if (external && !asyncLoad && loading!=null && (SynchronousDlss || loading.Retiring))
        {
            loading.Dispose();
            loading=null;
        }
        if (!reuse && BackgroundReconstruction && session!=null && !(SynchronousDlss && session is DlssSession))
        {
            loading=new(Requested.Method,path!,project,OutputWidth,OutputHeight,Requested.ModeId,
                renderer.ReversedZ,session,Requested.RayReconstruction);
            session=null;
        }
        else if (!reuse) Release();
        Preparing=false;
        bool ok=true;
        string reason="";
        if (external && !reuse && present!=true)
        {
            ok=false;
            reason="Reconstruction module missing";
        }
        else if (external && asyncLoad && (switchGuides!=0 || session?.Matches(width,height,settings.ModeId)!=true))
        {
            // One outstanding job per controller. A changed provider may take
            // over only after the previous job and its retired frames finish.
            bool changed=loading!=null && (loading.Closing || loading.Method!=method ||
                loading.Library!=module || loading.Project!=projectId || loading.Guided!=guided);
            if (changed && (BackgroundReconstruction ? loading!.TryClose() : loading!.Ready))
            {
                loading.Dispose();
                loading=null;
                changed=false;
            }
            loading??=new(method,module!,projectId,width,height,settings.ModeId,renderer.ReversedZ,session,guided,switchGuides);
            session=null;
            if (changed || !loading.PreparedFor(width,height,settings.ModeId,renderer.ReversedZ))
            {
                Preparing=true;
                ok=false;
            }
            else
            {
                using var ready=loading;
                loading=null;
                session=ready.Take(renderer,out reason);
                ok=session!=null;
            }
        }
        else if (method==ReconstructionMethod.Dlss)
        {
            var mode=(DlssMode)settings.ModeId;
            if (session is DlssSession nv) ok=nv.TryConfigure(width,height,mode,out reason);
            else
            {
                ok=guided
                    ? DlssSession.TryEnableRayReconstruction(renderer,module!,projectId,width,height,mode,out var next,out reason)
                    : DlssSession.TryEnable(renderer,module!,projectId,width,height,mode,out next,out reason);
                session=next;
            }
        }
        else if (method==ReconstructionMethod.Xess)
        {
            var mode=(XessMode)settings.ModeId;
            if (session is XessSession xe) ok=xe.TryConfigure(width,height,mode,out reason);
            else
            {
                ok=XessSession.TryEnable(renderer,module!,width,height,mode,out var next,out reason);
                session=next;
            }
        }
        else if (method==ReconstructionMethod.Fsr)
        {
            var mode=(FsrMode)settings.ModeId;
            if (session is FsrSession amd) ok=amd.TryConfigure(width,height,mode,out reason);
            else
            {
                ok=FsrSession.TryEnable(renderer,module!,width,height,mode,out var next,out reason);
                session=next;
            }
        }
        if (!ok) Release();
        owned=renderer.Dx12Effect;
        ownedVulkan=renderer.VulkanEffect;
        renderer.TemporalReconstruction=method!=ReconstructionMethod.Off;
        Requested=settings;
        Active=ok ? method : ReconstructionMethod.Taa;
        OutputWidth=width;
        OutputHeight=height;
        RenderWidth=session?.RenderWidth ?? width;
        RenderHeight=session?.RenderHeight ?? height;
        ProviderVersion=(session as FsrSession)?.Provider ?? "";
        ModulePresent=present;
        Reason=reason;
        start=renderer.PresentationNumber;
        path=module;
        project=projectId;
        configured=true;
        PollRetirement();
        return ok;
    }

    /// <summary>Provide the camera and real frame time before Submit when using FSR.
    /// Other algorithms do not need these parameters.</summary>
    public void SetFrame(FsrCamera camera,float elapsedMilliseconds,float sharpness=0)
    {
        CheckOwner();
        if (!configured) throw new InvalidOperationException("Select a method before rendering");
        if (session is FsrSession fsr) fsr.SetFrame(camera,elapsedMilliseconds,sharpness);
    }

    /// <summary>Actual frame generation provider, independent of upscaler version.</summary>
    public string? InterpolationProvider => renderer.Generator?.Provider ?? (session as FsrSession)?.InterpolationProvider;

    /// <summary>Supply an unprojected camera view to a paired FSR recorder.
    /// The controller continues normal upscaling if the module lacks this feature.</summary>
    public void SetWindowFrame(FsrCamera camera,System.Numerics.Matrix4x4 view,float elapsedMilliseconds)
        =>SetWindowFrame(camera,view,elapsedMilliseconds,0);

    internal void SetWindowFrame(FsrCamera camera,System.Numerics.Matrix4x4 view,float elapsedMilliseconds,float sharpness)
    {
        CheckOwner();
        if (!configured) throw new InvalidOperationException("Select a method before rendering");
        if (session is not FsrSession fsr) return;
        if (renderer.PresentIntermediates && owned.SupportsPairs)
            fsr.SetInterpolationFrame(camera,view,elapsedMilliseconds,sharpness:sharpness);
        else fsr.SetFrame(camera,elapsedMilliseconds,sharpness);
    }

    void Release()
    {
        session?.Dispose();
        session=null;
        owned=default;
        ownedVulkan=default;
    }

    public void Dispose()
    {
        if (disposed) return;
        renderer.Generator=null;
        bool restore=renderer.Dx12Effect==owned && renderer.VulkanEffect==ownedVulkan;
        Release();
        loading?.Dispose();
        loading=null;
        Preparing=false;
        if (restore) renderer.TemporalReconstruction=previousTemporal;
        CloseGeneration();
        renderer.ReconstructionOwner=null;
        disposed=true;
    }
}
