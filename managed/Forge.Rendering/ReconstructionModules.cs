using System.Runtime.InteropServices;

namespace Forge;

public sealed partial class FrameRenderer
{
    // Only the private scratch renderer in ProbeAsync has a value. Its native
    // sessions never record or submit frames and must never drain the live queue.
    internal nint? ProbeDevice { get; init; }
}

public enum ReconstructionAvailability { BuiltIn, NotConfigured, Missing, Unavailable, Ready }

/// <summary>One tested mode at a fixed output size. Ready means the SDK created
/// the feature. Use ReconstructionController.LastFrame to check actual execution.</summary>
public readonly record struct ReconstructionOption(ReconstructionSettings Settings,
    ReconstructionAvailability Availability, int RenderWidth, int RenderHeight,
    RenderResolutionRange? InputRange, string Reason)
{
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

    string? Library(ReconstructionMethod method)=>method switch {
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
    /// any reconstruction session. May load SDKs and drain DX12. Uses one
    /// transient controller and releases all native resources before returning.
    /// For Streamline call after Attach on its presentation thread.</summary>
    public ReconstructionCatalog Probe(int width,int height,bool reversedZ=false) =>
        Probe(width,height,reversedZ,null,default);

    /// <summary>Start on the render thread with standalone modules. The worker
    /// keeps its own reference to the prepared device. Use built-in TAA or Off
    /// until completion. Join before enabling any SDK or shutting down. Checks
    /// cancellation between presets. Streamline requires synchronous Probe.</summary>
    public Task<ReconstructionCatalog> ProbeAsync(int width,int height,bool reversedZ=false,
        CancellationToken cancellationToken=default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<ReconstructionCatalog>(cancellationToken);
        nint device=ReconstructionSession.AcquireDevice();
        try
        {
            // Always start the delegate, even if canceled before scheduling.
            return Task.Run(() =>
            {
                try { return Probe(width,height,reversedZ,device,cancellationToken); }
                finally { if (device!=0) Marshal.Release(device); }
            });
        }
        catch
        {
            if (device!=0) Marshal.Release(device);
            throw;
        }
    }

    ReconstructionCatalog Probe(int width,int height,bool reversedZ,nint? device,CancellationToken cancel)
    {
        var options=new List<ReconstructionOption>();
        using var control=new ReconstructionController(new FrameRenderer { ReversedZ=reversedZ,ProbeDevice=device });
        foreach (var method in Enum.GetValues<ReconstructionMethod>())
        foreach (var preset in Enum.GetValues<ReconstructionPreset>())
        {
            var setting=new ReconstructionSettings(method,preset);
            if (!setting.IsValid) continue;
            cancel.ThrowIfCancellationRequested();
            bool builtIn=method is ReconstructionMethod.Taa or ReconstructionMethod.Off;
            bool ok=Select(control,setting,width,height);
            var state=builtIn ? ReconstructionAvailability.BuiltIn :
                ok ? ReconstructionAvailability.Ready :
                Library(method)==null ? ReconstructionAvailability.NotConfigured :
                control.ModulePresent==false ? ReconstructionAvailability.Missing : ReconstructionAvailability.Unavailable;
            options.Add(new(setting,state,ok ? control.RenderWidth : 0,ok ? control.RenderHeight : 0,
                control.InputRange,control.Reason));
        }
        return new(width,height,reversedZ,options);
    }
}
