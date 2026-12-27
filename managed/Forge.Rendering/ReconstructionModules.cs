using System.Runtime.InteropServices;

namespace Forge;

public sealed partial class FrameRenderer
{
    // Only the private scratch renderer in ProbeAsync has a value. Its native
    // sessions never record or submit frames and must never drain the live queue.
    internal nint? ProbeDevice { get; init; }
}

public enum ReconstructionAvailability { BuiltIn, NotConfigured, Missing, Unavailable, Ready }

[Flags]
internal enum GenerationPaths
{
    None=0, Fsr=1, DynamicFsr=2, Chained=4, Guided=8, DynamicGuides=16
}

/// <summary>One tested mode at a fixed output size. Ready means the SDK created
/// the feature. Use ReconstructionController.LastFrame to check actual execution.</summary>
public readonly record struct ReconstructionOption(ReconstructionSettings Settings,
    ReconstructionAvailability Availability, int RenderWidth, int RenderHeight,
    RenderResolutionRange? InputRange, string Reason)
{
    internal GenerationPaths Generation { get; init; }
    public bool Available => Availability is ReconstructionAvailability.BuiltIn or ReconstructionAvailability.Ready;
}

public sealed class ReconstructionCatalog
{
    internal ReconstructionCatalog(int width,int height,bool reversed,List<ReconstructionOption> options)
    {
        OutputWidth=width;
        OutputHeight=height;
        ReversedZ=reversed;
        Options=options.AsReadOnly();
    }

    public int OutputWidth { get; }
    public int OutputHeight { get; }
    public bool ReversedZ { get; }
    public IReadOnlyList<ReconstructionOption> Options { get; }

    /// <summary>Checks an actual FSR interpolation provider from this probe and
    /// the required bridge exports. Confirm live attachment and presentation separately.</summary>
    public bool SupportsFrameGeneration(ReconstructionSettings settings,bool adaptive=false)
    {
        if (!Supports(settings)) return false;
        var required=settings.Method switch {
            ReconstructionMethod.Fsr=>adaptive ? GenerationPaths.DynamicFsr : GenerationPaths.Fsr,
            ReconstructionMethod.Dlss when settings.RayReconstruction=>
                adaptive ? GenerationPaths.DynamicGuides : GenerationPaths.Guided,
            ReconstructionMethod.Dlss or ReconstructionMethod.Xess=>GenerationPaths.Chained,
            _=>GenerationPaths.None
        };
        if (required==GenerationPaths.None) return false;
        foreach (var option in Options)
        {
            if (option.Settings.Method!=ReconstructionMethod.Fsr || !option.Available ||
                (option.Generation & required)==0) continue;
            if (settings.Method!=ReconstructionMethod.Fsr || option.Settings==settings) return true;
        }
        return false;
    }

    public bool Supports(ReconstructionSettings settings)
    {
        for (int i=0;i<Options.Count;i++)
            if (Options[i].Settings==settings) return Options[i].Available;
        return false;
    }
}

/// <summary>Trusted paths supplied by the host. Keep these separate from player
/// preferences. No directory search or automatic loading of project plugins.</summary>
public sealed class ReconstructionModules
{
    readonly string? dlss, xess, fsr;
    readonly Guid project;

    public ReconstructionModules(string? dlss=null, Guid project=default, string? xess=null, string? fsr=null)
    {
        static void ValidatePath(string? file)
        {
            if (file!=null && (!Path.IsPathFullyQualified(file) || Path.GetFileName(file).Length==0))
                throw new ArgumentException("Expected an absolute native module path");
        }
        ValidatePath(dlss);
        ValidatePath(xess);
        ValidatePath(fsr);
        if (dlss!=null && project==Guid.Empty)
            throw new ArgumentException("Expected a stable project GUID for DLSS",nameof(project));
        this.dlss=dlss;
        this.project=project;
        this.xess=xess;
        this.fsr=fsr;
    }

    /// <summary>A DLSS module path was supplied. Probe for mode availability on this device.</summary>
    public bool HasDlss=>dlss!=null;

    internal string? Library(ReconstructionMethod method)=>method switch {
        ReconstructionMethod.Dlss=>dlss,
        ReconstructionMethod.Fsr=>fsr,
        ReconstructionMethod.Xess=>xess,
        _=>null
    };

    /// <summary>Revalidates the requested mode on the live renderer. A device
    /// reset or a resize may change support since the last Probe.</summary>
    public bool Select(ReconstructionController controller,ReconstructionSettings settings,int width,int height)
    {
        ArgumentNullException.ThrowIfNull(controller);
        return controller.Select(settings,width,height,Library(settings.Method),
            settings.Method==ReconstructionMethod.Dlss ? project : default);
    }

    /// <summary>Run during loading after FrameRenderer.Prepare, before starting
    /// any reconstruction session. May load SDKs and drain the recorder. Uses one
    /// transient controller and releases all native resources before returning.
    /// For Streamline call after Attach on its presentation thread.</summary>
    public ReconstructionCatalog Probe(int width,int height,bool reversedZ=false) =>
        Probe(width,height,reversedZ,null,default,null);

    /// <summary>Start on the render thread with standalone modules. The worker
    /// uses a private setup queue on the prepared device. Use built-in TAA or Off
    /// until completion. Join before enabling any SDK or shutting down. Checks
    /// cancellation between presets. Streamline requires synchronous Probe.</summary>
    public Task<ReconstructionCatalog> ProbeAsync(int width,int height,bool reversedZ=false,
        CancellationToken cancellationToken=default) =>
        BeginProbe(width,height,reversedZ,cancellationToken,null);

    /// <summary>Include the five reflection-guided DLSS settings in addition
    /// to the ordinary modes. Capture device limits on the render thread, then
    /// check the actual dual-runtime module on the same worker as SR.</summary>
    public Task<ReconstructionCatalog> ProbeWithRayReconstructionAsync(int width,int height,bool reversedZ=false,
        CancellationToken cancellationToken=default) =>
        BeginProbe(width,height,reversedZ,cancellationToken,FrameRenderer.SupportsRayGuides);

    /// <summary>For a DLSS module owned by an attached Streamline session.
    /// Call on its presentation thread before activating any recorder. DLSS
    /// stays on this thread while standalone providers probe in the background.</summary>
    public async Task<ReconstructionCatalog> ProbeStreamlineAsync(int width,int height,bool includeGuides,
        bool reversedZ=false,CancellationToken cancellationToken=default)
    {
        if (dlss==null) throw new InvalidOperationException("Missing Streamline module");
        var local=new ReconstructionModules(dlss,project).Probe(width,height,reversedZ,null,
            cancellationToken,includeGuides ? FrameRenderer.SupportsRayGuides : null);
        if (xess==null && fsr==null) return local;
        var others=await new ReconstructionModules(xess:xess,fsr:fsr)
            .ProbeAsync(width,height,reversedZ,cancellationToken).ConfigureAwait(false);
        var options=local.Options.ToList();
        for (int i=0;i<options.Count;i++)
        {
            var setting=options[i].Settings;
            if (setting.Method is ReconstructionMethod.Fsr or ReconstructionMethod.Xess)
                options[i]=others.Options.Single(option=>option.Settings==setting);
        }
        return new(width,height,reversedZ,options);
    }

    Task<ReconstructionCatalog> BeginProbe(int width,int height,bool reversedZ,
        CancellationToken cancellationToken,bool? guides)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<ReconstructionCatalog>(cancellationToken);
        nint device=ReconstructionSession.AcquireDevice();
        try
        {
            // Always start the delegate, even if canceled before scheduling.
            return Task.Run(() =>
            {
                try { return Probe(width,height,reversedZ,device,cancellationToken,guides); }
                finally { if (device!=0) Marshal.Release(device); }
            });
        }
        catch
        {
            if (device!=0) Marshal.Release(device);
            throw;
        }
    }

    ReconstructionCatalog Probe(int width,int height,bool reversedZ,nint? device,CancellationToken cancel,bool? guides)
    {
        var options=new List<ReconstructionOption>();
        using var control=new ReconstructionController(new FrameRenderer { ReversedZ=reversedZ,ProbeDevice=device });
        void Check(ReconstructionSettings setting)
        {
            if (!setting.IsValid) return;
            cancel.ThrowIfCancellationRequested();
            var method=setting.Method;
            if (setting.RayReconstruction && guides==false)
            {
                options.Add(new(setting,ReconstructionAvailability.Unavailable,0,0,null,
                    "Device cannot render reflection guides"));
                return;
            }
            bool builtIn=method is ReconstructionMethod.Taa or ReconstructionMethod.Off;
            bool ok=Select(control,setting,width,height);
            var state=builtIn ? ReconstructionAvailability.BuiltIn :
                ok ? ReconstructionAvailability.Ready :
                Library(method)==null ? ReconstructionAvailability.NotConfigured :
                control.ModulePresent==false ? ReconstructionAvailability.Missing : ReconstructionAvailability.Unavailable;
            options.Add(new(setting,state,ok ? control.RenderWidth : 0,ok ? control.RenderHeight : 0,
                control.InputRange,control.Reason) { Generation=control.Generation });
        }
        foreach (var method in Enum.GetValues<ReconstructionMethod>())
        foreach (var preset in Enum.GetValues<ReconstructionPreset>())
            Check(new(method,preset));
        if (guides.HasValue)
            foreach (var preset in Enum.GetValues<ReconstructionPreset>())
                Check(new(ReconstructionMethod.Dlss,preset) { RayReconstruction=true });
        return new(width,height,reversedZ,options);
    }
}
