namespace Forge;

public enum ReconstructionMethod { Off, Taa, Dlss, Xess, Fsr }
public enum ReconstructionPreset { Native, Quality, Balanced, Performance, UltraPerformance, UltraQuality, UltraQualityPlus }

/// <summary>Native selects DLAA on NVIDIA and Native AA on Intel and AMD.
/// The host supplies the trusted absolute module path separately from settings.</summary>
public readonly record struct ReconstructionSettings(ReconstructionMethod Method,
    ReconstructionPreset Preset = ReconstructionPreset.Native)
{
    public bool IsValid => Enum.IsDefined(Method) && Enum.IsDefined(Preset) && Method switch {
        ReconstructionMethod.Off or ReconstructionMethod.Taa => Preset==ReconstructionPreset.Native,
        ReconstructionMethod.Xess => true,
        _ => Preset is not (ReconstructionPreset.UltraQuality or ReconstructionPreset.UltraQualityPlus)
    };
}

public readonly record struct ReconstructionFrame(ReconstructionMethod Actual, NativePassStatus Status);

/// <summary>Single owner of reconstruction on one FrameRenderer. Select between frames,
/// then Submit at RenderWidth × RenderHeight and PresentScaled at the output size.
/// Dispose on the render thread before shutdown.</summary>
public sealed class ReconstructionController : IDisposable
{
    readonly FrameRenderer renderer;
    readonly bool previousTemporal;
    ReconstructionSession? session;
    ReconstructionSession.DlssLoad? loading;

    /// <summary>Prepare DLSS and rebuild presets on a worker. Select returns
    /// false with native TAA while PreparingDlss. Call Select again between frames
    /// when DlssReady is true. Poll on the render thread only. Dispose waits for
    /// outstanding GPU work and any unfinished initialization.</summary>
    public bool BackgroundDlss { get; init; }
    public bool PreparingDlss { get; private set; }
    public bool DlssReady=>PreparingDlss && loading!.Ready;
    Dx12Effect owned;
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
        if (renderer.Dx12Effect!=owned || renderer.VulkanEffect.Record!=0)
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
        var (method,preset)=settings;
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

        bool reuse=session!=null && Requested.Method==method && module==path && projectId==project;
        bool? present=external ? module!=null && File.Exists(module) : null;
        // A different native recorder must not submit into the DLSS pass
        // while it is being retired. TAA and Off can present throughout.
        if (external && method!=ReconstructionMethod.Dlss && loading is { Retiring:true })
        {
            loading.Dispose();
            loading=null;
        }
        if (!reuse) Release();
        PreparingDlss=false;
        bool ok=true;
        string reason="";
        if (external && !reuse && present!=true)
        {
            ok=false;
            reason="Reconstruction module missing";
        }
        else if (method==ReconstructionMethod.Dlss)
        {
            var mode=preset==ReconstructionPreset.Native ? DlssMode.Dlaa : Enum.Parse<DlssMode>(preset.ToString());
            if (session is DlssSession nv && (!BackgroundDlss || nv.Matches(width,height,mode)))
                ok=nv.TryConfigure(width,height,mode,out reason);
            else if (BackgroundDlss)
            {
                // Retain the runtime for size, depth and quality changes.
                if (loading is { Ready:true } && (loading.Library!=module || loading.Project!=projectId))
                {
                    loading.Dispose();
                    loading=null;
                }
                loading??=new(module!,projectId,width,height,mode,renderer.ReversedZ,session as DlssSession);
                session=null;
                if (loading.Library!=module || loading.Project!=projectId ||
                    !loading.PreparedFor(width,height,mode,renderer.ReversedZ))
                {
                    PreparingDlss=true;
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
            else
            {
                ok=DlssSession.TryEnable(renderer,module!,projectId,width,height,mode,out var next,out reason);
                session=next;
            }
        }
        else if (method==ReconstructionMethod.Xess)
        {
            var mode=preset==ReconstructionPreset.Native ? XessMode.NativeAA : Enum.Parse<XessMode>(preset.ToString());
            if (session is XessSession xe) ok=xe.TryConfigure(width,height,mode,out reason);
            else
            {
                ok=XessSession.TryEnable(renderer,module!,width,height,mode,out var next,out reason);
                session=next;
            }
        }
        else if (method==ReconstructionMethod.Fsr)
        {
            var mode=preset==ReconstructionPreset.Native ? FsrMode.NativeAA : Enum.Parse<FsrMode>(preset.ToString());
            if (session is FsrSession amd) ok=amd.TryConfigure(width,height,mode,out reason);
            else
            {
                ok=FsrSession.TryEnable(renderer,module!,width,height,mode,out var next,out reason);
                session=next;
            }
        }
        if (!ok) Release();
        owned=renderer.Dx12Effect;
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
    public string? InterpolationProvider => (session as FsrSession)?.InterpolationProvider;

    /// <summary>Supply an unprojected camera view to a paired FSR recorder.
    /// The controller continues normal upscaling if the module lacks this feature.</summary>
    public void SetWindowFrame(FsrCamera camera,System.Numerics.Matrix4x4 view,float elapsedMilliseconds)
    {
        CheckOwner();
        if (!configured) throw new InvalidOperationException("Select a method before rendering");
        if (session is not FsrSession fsr) return;
        if (renderer.PresentIntermediates && owned.SupportsPairs)
            fsr.SetInterpolationFrame(camera,view,elapsedMilliseconds);
        else fsr.SetFrame(camera,elapsedMilliseconds);
    }

    void Release()
    {
        session?.Dispose();
        session=null;
        owned=default;
    }

    public void Dispose()
    {
        if (disposed) return;
        bool restore=renderer.Dx12Effect==owned && renderer.VulkanEffect.Record==0;
        Release();
        loading?.Dispose();
        loading=null;
        PreparingDlss=false;
        if (restore) renderer.TemporalReconstruction=previousTemporal;
        renderer.ReconstructionOwner=null;
        disposed=true;
    }
}
