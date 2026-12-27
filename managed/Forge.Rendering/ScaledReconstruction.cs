namespace Forge;

/// <summary>Source dimensions and preset selected for the next frame.</summary>
public readonly record struct ReconstructionSize(ReconstructionSettings Settings, int Width, int Height);

/// <summary>One view whose host controls the input resolution. Call Begin between
/// frames after device preparation. Keep the output aspect for the projection,
/// Submit at the returned size and PresentScaled at the output size. The host
/// owns its settings, UI and timing policy. For Streamline use
/// StreamlineSession.CreateScaledReconstruction after attaching the window.</summary>
public sealed class ScaledReconstruction : IDisposable
{
    readonly FrameRenderer renderer;
    readonly ReconstructionModules modules;
    readonly ReconstructionController controller;
    readonly StreamlineSession? stream;
    readonly bool previousDynamic;
    bool reversed;
    bool configured, disposed;
    ReconstructionSettings? unavailable;
    string guideError="";
    Task<DisplayPair>? generation;
    DisplayPair.Size generationSize;

    /// <summary>Load the optional FSR generator alongside standalone DLSS,
    /// DLAA or XeSS. The integrated FSR path does not need this switch.
    /// Also set renderer.PresentIntermediates to allow additional swaps.</summary>
    public bool CrossVendorGeneration { get; set; }
    public bool GenerationPreparing { get; private set; }
    public string GenerationReason { get; private set; }="";

    /// <summary>Prefer DLSS Ray Reconstruction when Reflectors or RayIndirect
    /// is enabled. Set the unjittered RayCamera before Submit. If the guided feature is
    /// unavailable, try ordinary DLSS once and keep it until the request changes.</summary>
    public bool RayReconstruction { get; set; }
    public string RayFallbackReason { get; private set; }="";

    public ScaledReconstruction(FrameRenderer renderer, ReconstructionModules modules)
        : this(renderer,modules,null) { }

    internal ScaledReconstruction(FrameRenderer renderer, ReconstructionModules modules, StreamlineSession? stream)
    {
        ArgumentNullException.ThrowIfNull(modules);
        this.stream=stream;
        controller=new(renderer) { BackgroundReconstruction=stream==null };
        this.renderer=renderer;
        this.modules=modules;
        previousDynamic=renderer.DynamicTemporalResolution;
    }

    public bool Preparing { get; private set; }
    public string Reason { get; private set; }="";
    public ReconstructionFrame? LastFrame=>controller.LastFrame;
    public RenderResolutionRange? InputRange=>controller.InputRange;
    public ReconstructionSize Current { get; private set; }

    /// <summary>Match a host's requested dimensions to the actual SDK limits.
    /// Manual 100% requires native AA. Auto stays in a scalable preset even at
    /// 100% and keeps the current one while the requested size remains in range.
    /// A fixed-size adapter can report a nearby size instead of the exact request.</summary>
    public static ReconstructionSize Choose(ReconstructionCatalog catalog, ReconstructionMethod method,
        int width, int height, bool adaptive=false, ReconstructionSettings? current=null)
        => Choose(catalog,method,width,height,adaptive,current,false);

    static ReconstructionSize Choose(ReconstructionCatalog catalog, ReconstructionMethod method,
        int width, int height, bool adaptive, ReconstructionSettings? current, bool guided)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        int w=catalog.OutputWidth,h=catalog.OutputHeight;
        Validate(method,w,h,width,height);
        if (method is ReconstructionMethod.Taa or ReconstructionMethod.Off)
            return new(new(method),width,height);
        bool native=!adaptive && width==w && height==h;
        ReconstructionSize best=new(new(ReconstructionMethod.Taa),width,height);
        (long Error,long Span,long Distance) score=(long.MaxValue,0,0);
        static long Distance(int x,int y)=>(long)x*x+(long)y*y;
        for (int i=0;i<catalog.Options.Count;i++)
        {
            var option=catalog.Options[i];
            var settings=option.Settings;
            if (settings.Method!=method || settings.RayReconstruction!=guided || !option.Available ||
                (settings.Preset==ReconstructionPreset.Native)!=native || option.InputRange is not { } range)
                continue;
            if (adaptive && settings==current && range.Contains(width,height))
                return new(settings,width,height);
            var (x,y)=Fit(range,width,height);
            long span=adaptive ? (long)range.MaxWidth*range.MaxHeight-(long)range.MinWidth*range.MinHeight : 0;
            var next=(Distance(x-width,y-height),-span,Distance(range.OptimalWidth-width,range.OptimalHeight-height));
            if (next.CompareTo(score)>=0) continue;
            score=next;
            best=new(settings,x,y);
        }
        return best;
    }

    static void Validate(ReconstructionMethod method,int w,int h,int width,int height)
    {
        if (!Enum.IsDefined(method)) throw new ArgumentOutOfRangeException(nameof(method));
        if (w is <1 or >8192 || h is <1 or >8192 || w*h>16_777_216)
            throw new ArgumentOutOfRangeException(nameof(w));
        if (width<1 || height<1 || width>w || height>h)
            throw new ArgumentOutOfRangeException(nameof(width));
    }

    // Clamp the two axes together at fractional SDK boundaries.
    static (int Width,int Height) Fit(RenderResolutionRange range,int width,int height)
    {
        if (range.Contains(width,height)) return (width,height);
        double min=Math.Max((double)range.MinWidth/width,(double)range.MinHeight/height);
        double max=Math.Min((double)range.MaxWidth/width,(double)range.MaxHeight/height);
        if (min>max) return (range.OptimalWidth,range.OptimalHeight);
        double scale=Math.Clamp(1.0,min,max);
        return ((int)Math.Round(width*scale),(int)Math.Round(height*scale));
    }

    // Without a completed host probe, open just one preset. Percentages
    // are initial hints only. The live adapter decides the exact dimensions.
    ReconstructionSettings Initial(ReconstructionMethod method,int w,int h,int width,int height,bool adaptive)
    {
        if (method is ReconstructionMethod.Taa or ReconstructionMethod.Off ||
            !adaptive && (width,height)==(w,h)) return new(method);
        if (adaptive && controller.Requested.Method==method &&
            controller.Requested.Preset!=ReconstructionPreset.Native &&
            (controller.Preparing || controller.InputRange?.Contains(width,height)==true))
            return controller.Requested with { RayReconstruction=false };
        int percent=Math.Min(100*width/w,100*height/h);
        return new(method,percent switch {
            <45=>ReconstructionPreset.UltraPerformance,
            <55=>ReconstructionPreset.Performance,
            <61=>ReconstructionPreset.Balanced,
            _=>ReconstructionPreset.Quality
        });
    }

    /// <summary>Poll once per frame. Optionally supply a completed host probe.
    /// Stale catalogs are ignored. While the selected feature loads, TAA uses
    /// the requested input size. Read LastFrame after presentation to distinguish
    /// an actual native frame from fallback. Never save a fallback as a preference.</summary>
    public ReconstructionSize Begin(ReconstructionMethod method,int outputWidth,int outputHeight,
        int width,int height,bool adaptive=false,ReconstructionCatalog? catalog=null)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if (stream!=null)
        {
            stream.CheckScaled(renderer);
            if (CrossVendorGeneration || renderer.PresentIntermediates)
                throw new InvalidOperationException("Streamline owns the display chain. Disable paired presentation.");
            if (method is not (ReconstructionMethod.Off or ReconstructionMethod.Taa or ReconstructionMethod.Dlss))
                throw new ArgumentException("Expected DLSS, TAA or Off for this Streamline view.",nameof(method));
        }
        Validate(method,outputWidth,outputHeight,width,height);
        bool depth=renderer.ReversedZ;
        bool resize=controller.OutputWidth!=outputWidth || controller.OutputHeight!=outputHeight || reversed!=depth;
        if (catalog!=null && (catalog.OutputWidth,catalog.OutputHeight,catalog.ReversedZ)!=
            (outputWidth,outputHeight,depth)) catalog=null;
        var settings=catalog!=null ? Choose(catalog,method,width,height,adaptive,Current.Settings).Settings
            : Initial(method,outputWidth,outputHeight,width,height,adaptive);
        RayFallbackReason="";
        bool request=RayReconstruction && method==ReconstructionMethod.Dlss &&
            (!renderer.Reflectors.IsEmpty || renderer.RayIndirect is { Radius:>0, Strength:>0 });
        if (request)
        {
            if (!FrameRenderer.SupportsRayGuides) RayFallbackReason="Ray guides unavailable";
            else if (catalog==null) settings=settings with { RayReconstruction=true };
            else
            {
                var guided=Choose(catalog,method,width,height,adaptive,Current.Settings,true).Settings;
                if (guided.RayReconstruction) settings=guided;
                else RayFallbackReason="No guided preset on this device";
            }
        }
        if (resize || unavailable!=settings) unavailable=null;
        // Check the optional runtime before Select retires ordinary DLSS.
        // Cache a miss for this request, keeping file I/O out of steady frames.
        if (settings.RayReconstruction && unavailable==null &&
            (!configured || resize || settings!=controller.Requested) &&
            modules.Library(method) is string library && !ReconstructionSession.HasDlssRuntime(library,true))
        {
            unavailable=settings;
            guideError="Ray Reconstruction runtime missing";
        }
        if (unavailable!=null)
        {
            settings=settings with { RayReconstruction=false };
            RayFallbackReason=guideError;
        }
        renderer.DynamicTemporalResolution=adaptive || previousDynamic;
        if (!configured || settings!=controller.Requested || resize || controller.PreparationReady)
        {
            if (!modules.Select(controller,settings,outputWidth,outputHeight) && settings.RayReconstruction &&
                !controller.Preparing)
            {
                unavailable=settings;
                RayFallbackReason=guideError=controller.Reason;
                settings=settings with { RayReconstruction=false };
                modules.Select(controller,settings,outputWidth,outputHeight);
            }
            configured=true;
            reversed=depth;
        }
        controller.PollRetirement();
        Preparing=controller.Preparing;
        Reason=settings.Method!=method ? "No matching preset on this device" : controller.Reason;
        if (controller.Active!=settings.Method)
        {
            UpdateGeneration(settings,outputWidth,outputHeight,false);
            return Current=new(new(ReconstructionMethod.Taa),width,height);
        }
        if (controller.InputRange is { } range)
        {
            var size=Fit(range,width,height);
            if ((controller.RenderWidth,controller.RenderHeight)!=size)
                controller.TrySetRenderSize(size.Width,size.Height);
            width=controller.RenderWidth;
            height=controller.RenderHeight;
        }
        UpdateGeneration(settings,outputWidth,outputHeight,true);
        return Current=new(settings,width,height);
    }

    /// <summary>Call before Submit with the current camera and real time for FSR.</summary>
    public void SetFrame(FsrCamera camera,float elapsedMilliseconds,float sharpness=0)=>
        controller.SetFrame(camera,elapsedMilliseconds,sharpness);

    void UpdateGeneration(ReconstructionSettings settings,int width,int height,bool active)
    {
        renderer.Generator=null;
        GenerationReason="";
        GenerationPreparing=false;
        var size=new DisplayPair.Size(width,height,renderer.ReversedZ);
        string? path=modules.Library(ReconstructionMethod.Fsr);
        bool desired=CrossVendorGeneration &&
            settings.Method is ReconstructionMethod.Dlss or ReconstructionMethod.Xess;
        if (desired && path==null)
        {
            GenerationReason="No FSR generation module configured";
            desired=false;
        }
        if (generation!=null && (!desired || size!=generationSize))
        {
            // Poll after detaching. Never unload descriptors still in flight.
            if (!generation.IsCompleted || generation.Result.Used && !FrameRenderer.TryDrainDx12())
            {
                GenerationPreparing=desired;
                return;
            }
            generation.Result.Dispose();
            generation=null;
        }
        if (!desired) return;
        generation??=DisplayPair.Start(path!,generationSize=size);
        GenerationPreparing=!generation.IsCompleted;
        if (GenerationPreparing) return;
        var pair=generation.Result;
        if (settings.RayReconstruction && !pair.SupportsGuides && pair.Reason.Length==0)
        {
            GenerationReason="Ray reconstruction pairs require renderer and FSR module ABI v7";
            return;
        }
        if (active && settings.RayReconstruction && renderer.Dx12Effect.DynamicInput &&
            !pair.SupportsDynamicGuides && pair.Reason.Length==0)
        {
            GenerationReason="Variable ray reconstruction pairs require FSR module ABI v10";
            return;
        }
        if (active && pair.Bind(renderer.Dx12Effect)) renderer.Generator=pair;
        GenerationReason=pair.Reason;
    }

    /// <summary>Available FSR generator for the active configuration.</summary>
    public string? InterpolationProvider=>renderer.Generator?.Provider ?? controller.InterpolationProvider;

    /// <summary>Call once after Submit and before PresentScaled instead of SetFrame.
    /// Pass the actual window, sync mode and a right-handed view without projection.
    /// Mark layered views (quads or filter) and opt into RepeatPairOverlays to pair them.
    /// Animated permits motion unknown to the renderer, e.g. shader animation.
    /// True means a pose was requested. Check LastIntermediatePresented after Present
    /// for the actual result. Unsupported or idle frames use ordinary reconstruction.</summary>
    public bool SetWindowFrame(FsrCamera camera,System.Numerics.Matrix4x4 view,float elapsedMilliseconds,
        nint window,bool sync,bool layered=false,bool animated=false,float sharpness=0)
    {
        if ((Current.Settings.Method==ReconstructionMethod.Fsr || renderer.Chained) &&
            renderer.CanPresentPair(window,sync,!layered) && renderer.InterpolationMotion(animated))
        {
            if (renderer.Chained) renderer.Generator!.Arm(camera,view,elapsedMilliseconds);
            else controller.SetWindowFrame(camera,view,elapsedMilliseconds,sharpness);
            return true;
        }
        controller.SetFrame(camera,elapsedMilliseconds,sharpness);
        return false;
    }

    public void Dispose()
    {
        if (disposed) return;
        stream?.ReleaseScaled(this);
        disposed=true;
        renderer.Generator=null;
        controller.Dispose();
        if (generation!=null)
        {
            var pair=generation.GetAwaiter().GetResult();
            if (pair.Used) FrameRenderer.DrainDx12();
            pair.Dispose();
        }
        renderer.DynamicTemporalResolution=previousDynamic;
    }
}
