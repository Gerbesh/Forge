using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Forge.UI;

namespace Forge;

// One GPU presentation path for windows owned by either SDL or WinForms.
internal sealed partial class DirectWindow : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left,Top,Right,Bottom; }
    [DllImport("user32.dll")] static extern int GetClientRect(nint window,out Rect bounds);

    readonly nint handle;
    readonly bool sync;
    readonly StreamlineOutput? stream;
    readonly FrameRenderer r;
    readonly ReconstructionController control;
    internal GraphicsMenu? Menu { get; }
    internal ReconstructionSettings Requested=>requested;

    internal RayLightingSettings Lighting=>new(r.RayShadows,r.RayAmbient.Radius>0,r.RayIndirect.Radius>0,useReflections);

    internal bool PollGraphics(UiRect view)
    {
        if (Menu==null) return false;
        if (!Menu.Visible) snapshotPolls=0;
        else if (snapshotPolls>0 && Environment.TickCount64>=nextSnapshot)
        {
            snapshotPolls--;
            nextSnapshot=Environment.TickCount64+(40L << (4-snapshotPolls));
            ReadLatencySnapshot();
        }
        if (!Menu.Poll(view,out var restore)) return false;
        if (restore.HasValue) ApplyGraphics(restore.Value);
        return true;
    }

    internal void ApplyGraphics(GraphicsProfile selected)
    {
        if (Lighting!=selected.Light)
        {
            var next=selected.Light;
            r.RayShadows=next.Shadows;
            r.RayAmbient=next.Ambient ? Reconstruct.AmbientPreset : default;
            r.RayIndirect=next.Indirect ? Reconstruct.IndirectPreset : default;
            useReflections=next.Reflections;
            r.Reflectors=useReflections ? coatings : default;
            Invalidate();
        }
        if (Menu!.SupportsReflex) SetMenuLatency(selected.Reflex);
        Menu.SetGeneration(selected.Reflex==ReflexMode.Off && selected.FrameGeneration && Menu.CanGenerate(selected.Mode));
        SelectMode(selected.Mode);
    }

    void SelectMode(ReconstructionSettings setting)
    {
        if (Menu is { Generate:true } && !Menu.CanGenerate(setting)) Menu.SetGeneration(false);
        rayReconstruction=setting.RayReconstruction;
        if (requested==setting && (control.Preparing || control.Active==setting.Method)) return;
        requested=setting;
        configured=false;
    }

    readonly Reflector[] coatings;
    bool useReflections, reflectionsActive, rayAmbientActive, rayIndirectActive;
    bool rayReconstruction;
    int guidedFrames;
    readonly string? module;
    readonly Guid app;
    readonly ReconstructionMethod vendor;
    ReconstructionSettings requested;
    readonly string? menuReflex;
    ReflexController? latency;
    readonly uint latencyInterval;
    readonly Queue<LatencyPeriod> latencyHistory=new();
    sealed record LatencyPeriod(string Mode,bool Confirmed,ReflexStatistics SimulationToGpu);
    ReflexMode? desired;
    ReflexMode enabledMode;
    string reason="";
    bool sampling;
    const int MaxConfirmationFrames=32;
    int width,height;
    byte[] background=[];
    ulong revision;
    static long nextRevision;
    long lastTime;
    int outstanding, fallback, applied, busy, changes, picks, hits;
    bool configured, dirty=true;
    double firstConfigureMs, maxReconfigureMs, maxDlssPollMs;
    long firstSelect;
    double? firstAppliedMs;
    int preparingFrames;
    int gpuRequests, gpuResolved;
    int queueWaits, queueEvents;
    readonly string renderAhead;
    readonly FrameQueuePolicy? queuePolicy;
    double longestPumpMs, pumpMs;
    int queueLimitedFrames;
    internal bool LimitQueue=>renderAhead=="0" || queuePolicy?.LimitQueue==true;

    internal void RecordQueueWait(int inputs,double elapsedMs)
    {
        pumpMs=elapsedMs;
        queueWaits++;
        queueEvents+=inputs;
        longestPumpMs=Math.Max(elapsedMs,longestPumpMs);
    }

    readonly ResolutionBudget? budget;
    int pendingScale, sourceWidth, sourceHeight;
    ulong pendingTiming;
    (long Tick,uint Selected,float Angle,float Zoom,Shot Shot,int Sample) prior;
    internal int MotionSamples { get; }
    int fractionalFrames, betweenSteps;
    bool sameStep;
    ReadOnlyMemory<Vertex>? mesh;
    long movedVertices;
    int animatedFrames;
    Matrix4x4 projection,viewMatrix;
    int intermediates, requestedPairs, pacedPairs, scaledPairs, transitionPairs;
    bool scaleTransition;
    ulong pairMicros;
    uint minPair=uint.MaxValue,maxPair;
    bool moving;
    string? generator;
    FsrCamera camera;
    float frameMs;

    internal DirectWindow(nint window,Args args,StudioDesign design,StreamlineOutput? stream,
        Func<GraphicsBackend,ReconstructionModules>? resolveModules=null,string? reflexLibrary=null)
    {
        (requested,module,app)=Reconstruct.Parse(args);
        rayReconstruction=requested.RayReconstruction;
        budget=ResolutionBudget.Parse(args);
        MotionSamples=args.Int("motion-samples",1);
        vendor=requested.Method;
        vendorPreset=requested.Preset;
        sync=args.Get("vsync")!="off";
        renderAhead=args.Get("render-ahead")??"auto";
        if (renderAhead=="adaptive") queuePolicy=new FrameQueuePolicy();
        handle=window;
        coatings=design.Reflectors;
        var rays=Reconstruct.RayOptions(args);
        useReflections=rays.Reflections;
        r=new FrameRenderer {
            Reflectors=useReflections ? coatings : default,
            RayShadows=rays.Shadows,
            RayAmbient=rays.Ambient, RayIndirect=rays.Indirect,
            PresentIntermediates=stream==null && args.Get("frame-generation")=="on",
            DynamicTemporalResolution=budget!=null,
            MotionVectors=true, Grade=Encoding.UTF8.GetString(design.Grade), Bloom=design.Bloom,
            DeferredLighting=design.Overrides.Shading=="deferred",
            Dx12SlotWaitMicros=(uint)args.Int("slot-wait-us",0),
            VulkanSlotWaitMicros=(uint)args.Int("slot-wait-us",0)
        };
        design.Lighting.CopyTo(r.Lighting,0);
        FrameRenderer.Prepare(Reconstruct.Pipelines(r),r.Grade);
        this.stream=stream;
        stream?.Attach(handle,sync);
        if (stream!=null && vendor==ReconstructionMethod.Dlss)
            module=stream.Live==null ? null : stream.Library;
        if (GraphicsMenu.Enabled(args))
        {
            if (stream?.Live==null && reflexLibrary!=null && FrameRenderer.Backend==GraphicsBackend.Dx12 &&
                !args.Has("reflex") && ReflexSession.TryProbe(reflexLibrary,out _))
                menuReflex=reflexLibrary;
            Menu=new GraphicsMenu(args,app,design.Locale,coatings.Length>0,
                resolveModules?.Invoke(FrameRenderer.Backend),stream?.Live!=null ? stream : null) { SupportsReflex=menuReflex!=null };
        }
        bool background=args.Get("background-dlss")=="on";
        control=new ReconstructionController(r) {
            BackgroundReconstruction=Menu!=null || (rayReconstruction && background), BackgroundDlss=background,
            SynchronousDlss=stream?.Live!=null
        };
        desired=LatencyOptions(args);
        if (desired is { } mode)
        {
            enabledMode=mode==ReflexMode.Boost ? mode : ReflexMode.On;
            int fps=args.Int("reflex-limit",0);
            latencyInterval=fps==0 ? 0u : (uint)((1_000_000+fps-1)/fps);
            if (args.Get("reflex-module") is string library)
                latency=new ReflexController(r,Path.GetFullPath(library));
            else reason="Reflex module missing";
        }
    }

    internal static ReflexMode? LatencyOptions(Args args)
    {
        StreamlineOutput.Validate(args);
        if (args.Get("render-ahead") is not (null or "0" or "auto" or "adaptive"))
            throw new ArgumentException("Expected --render-ahead auto|0|adaptive");
        if (args.Get("render-ahead") is ("0" or "adaptive") && (args.Has("reflex") || args.Get("frame-generation")=="on"))
            throw new ArgumentException("Render queue control requires independent pacing without Reflex or frame generation");
        if (args.Has("background-dlss") && (args.Get("method") is not ("dlss" or "dlaa") ||
            args.Get("background-dlss") is not ("off" or "on")))
            throw new ArgumentException("Expected --method dlss|dlaa --background-dlss on|off");
        if (!args.Has("streamline-module") && args.Has("frame-generation") && (args.Get("method")!="fsr" ||
            args.Get("frame-generation") is not ("off" or "on")))
            throw new ArgumentException("Expected --method fsr --frame-generation on|off");
        if (!args.Has("streamline-module") && args.Get("frame-generation")=="on" && (args.Get("vsync")=="off" || args.Has("reflex")))
            throw new ArgumentException("Paired FSR output requires VSync and no Reflex observer");
        if ((args.Has("reflex-module") || args.Has("reflex-limit")) && !args.Has("reflex"))
            throw new ArgumentException("Specify --reflex for latency options");
        if (args.Has("reflex") && !args.Has("method"))
            throw new ArgumentException("Reflex requires direct --method");
        if (args.Int("reflex-limit",0) is <0 or >1000)
            throw new ArgumentException("Expected --reflex-limit 0..1000 FPS");
        return args.Get("reflex") switch {
            null=>null, "off"=>ReflexMode.Off, "on"=>ReflexMode.On, "boost"=>ReflexMode.Boost,
            _=>throw new ArgumentException("Expected --reflex off|on|boost")
        };
    }

    internal bool Pacing=>latency!=null || stream?.Live!=null;
    internal void ToggleLatency()
    {
        stream?.Toggle();
        if (latency!=null) desired=desired==ReflexMode.Off ? enabledMode : ReflexMode.Off;
    }

    // The menu releases the driver session entirely on Off. The explicit
    // --reflex off benchmark keeps measuring its baseline as before.
    void SetMenuLatency(ReflexMode mode)
    {
        snapshotPolls=0;
        if (mode==ReflexMode.Off || sampling && desired!=mode)
        {
            latency?.Dispose();
            latency=null;
            sampling=false;
        }
        reason="";
        desired=mode==ReflexMode.Off ? null : mode;
        if (desired!=null)
        {
            r.PresentIntermediates=false;
            latency??=new ReflexController(r,menuReflex!);
        }
        Menu!.ReflexState(mode,latency?.Active==mode && latency.Confirmed,false);
    }

    bool LatencyPending=>latency!=null &&
        (desired!=latency.Active || (!latency.Confirmed && latency.Frames<MaxConfirmationFrames));

    void DisableLatency(string operation)
    {
        reason=latency!.Reason.Length==0 ? operation : $"{operation} failed ({latency.Reason})";
        latency.Dispose();
        latency=null;
        sampling=false;
    }

    internal void BeforeInput()
    {
        if (sampling) return;
        if (stream?.Live is { } api)
        {
            api.BeginFrame();
            sampling=true;
        }
        else if (latency!=null)
        {
            if (latency.Active!=null && latency.Active!=desired && latency.Frames>0)
            {
                if (!latency.Refresh()) { DisableLatency("Refresh"); return; }
                if (latencyHistory.Count==16) latencyHistory.Dequeue();
                latencyHistory.Enqueue(CurrentPeriod());
            }
            if (latency.BeginFrame(desired!.Value,latencyInterval)) sampling=true;
            else DisableLatency("BeginFrame");
        }
    }

    internal bool Sampled=>sampling;

    internal void BeginRender()
    {
        BeforeInput();
        stream?.Live?.BeginRender();
        if (latency!=null && !latency.BeginRender()) DisableLatency("BeginRender");
        sampling=false;
    }

    internal string LatencyTitle=>latency==null ? (desired!=null ? "   /   Reflex unavailable" : "") :
        latency.Confirmed ? $"   /   Reflex {latency.Active}" :
        latency.Frames<MaxConfirmationFrames ? $"   /   Reflex pending {latency.Active}" :
        $"   /   Reflex unconfirmed {latency.Active}";

    LatencyPeriod CurrentPeriod()=>new(latency!.Active.ToString()!,latency.Confirmed,latency.Statistics());

    int snapshotPolls;
    long nextSnapshot;

    internal void SnapshotLatency()
    {
        if (menuReflex==null || latency?.Active==null) return;
        // The driver can deliver the first GPU timestamps after the menu
        // opened. Poll briefly from the window timer without forcing swaps.
        snapshotPolls=5;
        nextSnapshot=Environment.TickCount64+20;
        ReadLatencySnapshot();
    }

    void ReadLatencySnapshot()
    {
        if (latency?.Active is not { } mode || latency.InFrame) return;
        if (!latency.Refresh())
        {
            DisableLatency("Refresh");
            Menu!.ReflexState(mode,false,true);
            return;
        }
        Menu!.UpdateGameLatency(latency.Statistics());
    }

    internal object? LatencyReport()
    {
        if (desired==null) return null;
        if (latency is { InFrame:false } && !latency.Refresh()) DisableLatency("Refresh");
        return new {
            requested=desired.ToString(), active=latency?.Active?.ToString(), reason, driver=latency?.Latest,
            current=latency?.Active!=null ? CurrentPeriod() : null, previous=latencyHistory.ToArray()
        };
    }

    internal void GetSize(out int w,out int h)
    {
        if (GetClientRect(handle,out var bounds)==0) throw new InvalidOperationException("Lost Win32 window");
        w=bounds.Right-bounds.Left;
        h=bounds.Bottom-bounds.Top;
    }

    internal void Resize(int w,int h)
    {
        if (w>8192 || h>8192 || (long)w*h>16_777_216) throw new InvalidOperationException("Canvas exceeds renderer limits");
        width=w;
        height=h;
        background=new byte[4*w*h];
        MemoryMarshal.Cast<byte,uint>(background.AsSpan()).Fill(0xff060d12u);
        Changed();
        Invalidate();
    }

    void Changed()=>revision=(ulong)Interlocked.Increment(ref nextRevision);

    internal void Paint(UiRect region,ReadOnlySpan<byte> pixels,int w,int h)
    {
        if (region.Width!=w || region.Height!=h || pixels.Length!=w*h*4 || region.X<0 || region.Y<0 ||
            region.X+w>width || region.Y+h>height) throw new InvalidOperationException("Panel outside window");
        for (int line=0;line<h;line++)
            pixels.Slice(line*w*4,w*4).CopyTo(background.AsSpan(((line+region.Y)*width+region.X)*4,w*4));
        Changed();
    }

    internal void Invalidate()
    {
        dirty=true;
        r.ResetMotionHistory();
    }

    RayShadowMode activeRays;

    internal void ToggleIndirect()
    {
        r.RayIndirect=r.RayIndirect.Radius>0 ? default : Reconstruct.IndirectPreset;
        Invalidate();
    }

    internal void ToggleAmbient()
    {
        r.RayAmbient=r.RayAmbient.Radius>0 ? default : Reconstruct.AmbientPreset;
        Invalidate();
    }

    internal void ToggleReflections()
    {
        if(coatings.Length==0) return;
        useReflections=!useReflections;
        r.Reflectors=useReflections ? coatings : default;
        if (rayReconstruction && requested.Method==ReconstructionMethod.Dlss) configured=false;
        Invalidate();
    }

    internal void CycleShadows()
    {
        r.RayShadows=r.RayShadows switch {
            RayShadowMode.Off=>RayShadowMode.Hard,
            RayShadowMode.Hard=>RayShadowMode.Soft,
            _=>RayShadowMode.Off
        };
        Invalidate();
    }

    // Only switch between built-ins and the explicitly supplied library.
    internal void Toggle()
    {
        if (Menu!=null) { SelectMode(Menu.Next(requested,false)); return; }
        requested=requested.Method switch {
            ReconstructionMethod.Off when vendor is ReconstructionMethod.Taa or ReconstructionMethod.Off =>
                new(ReconstructionMethod.Taa),
            ReconstructionMethod.Off=>new(vendor,vendorPreset),
            ReconstructionMethod.Taa=>new(ReconstructionMethod.Off),
            _=>new(ReconstructionMethod.Taa)
        };
        configured=false;
    }

    ReconstructionPreset vendorPreset;
    internal void CyclePreset()
    {
        if (Menu!=null) { SelectMode(Menu.Next(requested,true)); return; }
        if (vendor is ReconstructionMethod.Taa or ReconstructionMethod.Off) { Toggle(); return; }
        var preset=vendorPreset switch {
            ReconstructionPreset.Native=>ReconstructionPreset.Quality,
            ReconstructionPreset.Quality=>ReconstructionPreset.Balanced,
            ReconstructionPreset.Balanced=>ReconstructionPreset.Performance,
            ReconstructionPreset.Performance=>ReconstructionPreset.UltraPerformance,
            ReconstructionPreset.UltraPerformance when vendor==ReconstructionMethod.Xess=>ReconstructionPreset.UltraQuality,
            ReconstructionPreset.UltraQuality=>ReconstructionPreset.UltraQualityPlus,
            _=>ReconstructionPreset.Native
        };
        // Input can deliver several F7 presses before the next Configure.
        vendorPreset=preset;
        requested=new(vendor,preset);
        configured=false;
    }

    internal bool ReconstructionReady
    {
        get
        {
            if (!control.Preparing)
            {
                if (control.BackgroundReconstruction) control.PollRetirement();
                return false;
            }
            long start=Stopwatch.GetTimestamp();
            bool ready=control.PreparationReady;
            maxDlssPollMs=Math.Max(maxDlssPollMs,Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return ready;
        }
    }

    void Configure(UiRect view)
    {
        if (configured && !ReconstructionReady && control.OutputWidth==view.Width && control.OutputHeight==view.Height) return;
        if (rayReconstruction && requested.Method==ReconstructionMethod.Dlss)
            requested=requested with { RayReconstruction=useReflections };
        bool external=requested.Method is not (ReconstructionMethod.Off or ReconstructionMethod.Taa);
        long start=Stopwatch.GetTimestamp();
        if (Menu!=null)
        {
            Menu.Start(view);
            Menu.Modules.Select(control,requested,view.Width,view.Height);
        }
        else control.Select(requested,view.Width,view.Height,external?module:null,requested.Method==ReconstructionMethod.Dlss ? app : default);
        double ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (changes==0) { firstSelect=start; firstConfigureMs=ms; }
        else maxReconfigureMs=Math.Max(maxReconfigureMs,ms);
        generator=r.PresentIntermediates && r.Dx12Effect.SupportsPairs ? control.InterpolationProvider : null;
        pendingScale=0;
        budget?.Configure(control);
        changes++;
        configured=true;
        lastTime=0;
        Invalidate();
    }

    internal bool Prepare(IGame game,UiRect view,uint selected,float angle,float zoom,int sample)
    {
        Configure(view);
        int priorScale=budget?.Percent ?? 100;
        (sourceWidth,sourceHeight)=budget?.Begin(control) ?? (control.RenderWidth,control.RenderHeight);
        scaleTransition=budget!=null && budget.Percent!=priorScale;
        if (Menu!=null)
        {
            control.UpdateFrameGeneration(Menu.Generate && stream?.Live==null ? Menu.Modules : null);
            if (!Menu.Generate) generator=null;
            else if (stream?.Live!=null) generator=Menu.CanGenerate(requested) ? "DLSS" : null;
            else if (control.Active!=ReconstructionMethod.Fsr) generator=control.InterpolationProvider;
            else if (r.Dx12Effect.SupportsPairs) generator??=control.InterpolationProvider;
            else generator=null;
        }
        var shot=game.Info.Camera;
        float fraction=sample/(float)MotionSamples;
        if (sample!=0) shot=((ISampledScene)game).SampleCamera(shot,fraction);
        var key=(game.Tick,selected,angle,zoom,shot,sample);
        sameStep=false;
        moving=dirty || prior!=key;
        if (!moving) return true;
        if (!dirty && (Math.Abs(angle-prior.Angle)>.4f || Math.Abs(zoom-prior.Zoom)>.3f))
            Invalidate();
        sameStep=!dirty && game.Tick==prior.Tick && sample>prior.Sample;
        bool geometry=dirty || prior.Tick!=game.Tick || prior.Sample!=sample || prior.Selected!=selected || prior.Zoom!=zoom || prior.Shot!=shot;
        float span=shot.Span*Math.Max(1f,(float)view.Width/view.Height/1.82f)/zoom;
        if (geometry)
        {
            int lod=zoom<.82f?1:0;
            if (game is IStreamedScene stream)
            {
                var scene=sample==0 ? stream.BuildFrame(selected,lod,span)
                    : ((ISampledScene)stream).SampleFrame(selected,lod,span,fraction);
                if (sample!=0) fractionalFrames++;
                mesh=scene.Buffer.AsMemory(0,scene.Count);
            }
            else mesh=game.Triangles(selected,lod);
        }
        float extent=span*view.Height/view.Width;
        var offset=Vector3.Transform(shot.Offset,Matrix4x4.CreateRotationY(angle));
        viewMatrix=Matrix4x4.CreateLookAt(shot.Focus+offset,shot.Focus,Vector3.UnitY);
        var lens=Matrix4x4.CreateOrthographic(span,extent,.1f,150);
        if (rayReconstruction) r.RayCamera=(viewMatrix,lens);
        projection=viewMatrix*lens;
        camera=FsrCamera.Orthographic(.1f,150,extent,offset.Length());
        dirty=false;
        prior=key;
        outstanding=control.JitterPhases;
        return false;
    }

    internal void Submit()
    {
        long now=Stopwatch.GetTimestamp();
        float ms=lastTime==0?1000f/60:(float)Stopwatch.GetElapsedTime(lastTime,now).TotalMilliseconds;
        lastTime=now;
        frameMs=Math.Max(ms,.001f);
        if (Menu==null && moving && generator!=null)
            control.SetWindowFrame(camera,viewMatrix,frameMs);
        else if (stream?.Live!=null || Menu?.Generate!=true) control.SetFrame(camera,frameMs);
        if (mesh is { } geometry)
        {
            var shot=prior.Shot;
            r.SubmitTracked(sourceWidth,sourceHeight,projection,geometry.Span,
                shot.Focus,Math.Min(1,10/shot.Span));
            mesh=null;
            if (r.TrackedMovingVertices>0)
            {
                movedVertices+=r.TrackedMovingVertices;
                animatedFrames++;
                if (sameStep) betweenSteps++;
            }
        }
        else r.SubmitTracked(sourceWidth,sourceHeight,projection);
        if (control.Active==ReconstructionMethod.Dlss)
            stream?.Live?.PrepareScene(r,viewMatrix,.1f,150);
        rayAmbientActive=r.RayAmbient.Radius>0 && FrameRenderer.ActiveRayAmbient;
        rayIndirectActive=r.RayIndirect.Radius>0 && FrameRenderer.ActiveRayIndirect;
        reflectionsActive=useReflections && FrameRenderer.ActiveRayReflections;
        activeRays=r.RayShadows==RayShadowMode.Off ? RayShadowMode.Off : FrameRenderer.ActiveRayShadows;
    }

    // Only poll completed frames. Never wait for a sample or reuse another frame's result.
    internal void Collect(FrameTimeline? trace)
    {
        if (pendingTiming==0 || !FrameRenderer.TryReadTiming(out ulong ticket,out var timing)) return;
        if (ticket!=pendingTiming) throw new InvalidOperationException("Unexpected GPU timing ticket");
        pendingTiming=0;
        gpuResolved++;
        trace?.AttachGpu(ticket,timing);
        budget?.Observe(pendingScale,timing);
    }

    void Measure(FrameTimeline? trace,ulong ticket)
    {
        Collect(trace);
        bool tracking=moving && budget is { Active:true };
        if (pendingTiming!=0 || (!tracking && trace==null) || !r.TryRequestTiming(ticket)) return;
        pendingScale=tracking ? budget!.Percent : 0;
        pendingTiming=ticket;
        gpuRequests++;
    }

    internal bool Settling=>outstanding>0 || control.GenerationPreparing || LatencyPending;

    internal string MenuKey { get; init; }="F2";
    internal string Title { get; private set; }="";
    internal void Present(UiRect view,uint gapMicros,FrameTimeline? trace,ulong ticket,ReadOnlySpan<byte> hud=default,bool measureLatency=true)
    {
        r.ProfilePresentation=trace!=null || queuePolicy!=null;
        double poll=0;
        if (trace!=null || pendingTiming!=0 || budget is { Active:true })
        {
            long start=Stopwatch.GetTimestamp();
            Measure(trace,ticket);
            poll=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        bool external=stream?.Live!=null;
        if (Menu!=null && !external)
        {
            // Menus, pause, camera cuts and static poses never generate a swap.
            r.PresentIntermediates=Menu.Generate && gapMicros!=0 && !Menu.Visible && moving;
            if (Menu.Generate && control.TrySetWindowFrame(camera,viewMatrix,frameMs,handle,sync))
                requestedPairs++;
        }
        r.PairIntervalMicros=external ? 0u : gapMicros;
        if (external && !hud.IsEmpty) r.NextDisplayUiQuads=0;
        r.PresentCanvas(width,height,background,view.X,view.Y,view.Width,view.Height,external ? 0 : handle,
            sync:!external && sync,revision:revision,hud:hud);
        stream?.Present(r,width,height,viewMatrix,gapMicros!=0 && (Menu==null ||
            (moving && !Menu.Visible && !control.Preparing && generator!=null && r.LastNativeStatus==NativePassStatus.Applied)));
        trace?.RecordPresentation(r,poll);
        if (LimitQueue) queueLimitedFrames++;
        queuePolicy?.Observe(r.LastPresentation!.Value.Acquire,pumpMs);
        pumpMs=0;
        // F8 is processed after Sleep. Only advertise the new mode after
        // presenting a frame that actually started in that mode, even on pause.
        if (latency!=null && !latency.EndFrame(includeInStatistics:measureLatency)) DisableLatency("EndFrame");
        if (menuReflex!=null && desired is { } mode)
        {
            if (latency is { Confirmed:false, Frames:>=MaxConfirmationFrames })
                DisableLatency("Driver did not confirm Reflex");
            Menu!.ReflexState(mode,latency?.Confirmed==true,latency==null);
        }
        if (r.LastIntermediatePresented)
        {
            intermediates++;
            if (budget is { Percent:not 100 }) scaledPairs++;
            if (scaleTransition) transitionPairs++;
            if (gapMicros>0)
            {
                pacedPairs++;
                pairMicros+=r.LastPairIntervalMicros;
                minPair=Math.Min(minPair,r.LastPairIntervalMicros);
                maxPair=Math.Max(maxPair,r.LastPairIntervalMicros);
            }
        }
        var result=control.LastFrame!.Value;
        Menu?.GenerationState(control.Preparing || control.GenerationPreparing,generator!=null,
            external ? stream!.Extra : r.LastIntermediatePresented ? 1 : 0);
        if (!control.Preparing && !control.GenerationPreparing && (menuReflex==null || !LatencyPending) &&
            Menu?.Profile is { NeedsConfirmation:true } slot)
        {
            bool builtIn=requested.Method is ReconstructionMethod.Taa or ReconstructionMethod.Off;
            bool appliedMode=result.Actual==requested.Method &&
                (builtIn || result.Status==NativePassStatus.Applied && r.UsesRayGuides==requested.RayReconstruction);
            slot.Confirm(new(requested,Lighting) { FrameGeneration=Menu.Generate, Reflex=Menu.Reflex },
                (Menu.Reflex==ReflexMode.Off || latency?.Confirmed==true) &&
                appliedMode && (!Menu.Generate || generator!=null) &&
                Lighting==new RayLightingSettings(activeRays,rayAmbientActive,rayIndirectActive,reflectionsActive));
        }
        if (result.Actual!=requested.Method && pendingTiming==ticket) pendingScale=0;
        if (control.Preparing) preparingFrames++;
        else if (result.Actual!=requested.Method) fallback++;
        if (result.Status==NativePassStatus.Busy) busy++;
        if (result.Status==NativePassStatus.Applied)
        {
            firstAppliedMs??=Stopwatch.GetElapsedTime(firstSelect).TotalMilliseconds;
            applied++;
            if (r.UsesRayGuides) guidedFrames++;
        }
        if (outstanding>0) outstanding--;
        string label=result.Actual switch {
            ReconstructionMethod.Dlss when requested.Preset==ReconstructionPreset.Native=>"DLAA",
            ReconstructionMethod.Dlss=>"DLSS "+requested.Preset,
            ReconstructionMethod.Xess=>"XeSS "+requested.Preset,
            ReconstructionMethod.Fsr=>"FSR "+requested.Preset,
            ReconstructionMethod.Taa=>"TAA",
            _=>"Off"
        };
        if (r.UsesRayGuides && result.Status==NativePassStatus.Applied) label+=" RR";
        Title="   /   "+label+(control.Preparing ? requested.Method switch {
            ReconstructionMethod.Fsr=>" (loading FSR)",
            ReconstructionMethod.Xess=>" (loading XeSS)",
            _=>" (loading DLSS)"
        } :
            result.Actual==requested.Method?"":" (fallback)");
        if (budget is { Active:true } && result.Actual==requested.Method)
            Title+="   /   DRS "+budget.Percent+"%";
        if (r.RayShadows!=RayShadowMode.Off)
            Title+=activeRays==RayShadowMode.Off ? "   /   RT fallback" : "   /   RT "+activeRays;
        if (r.RayAmbient.Radius>0)
            Title+=rayAmbientActive ? "   /   RTAO" : "   /   AO fallback";
        if (r.RayIndirect.Radius>0)
            Title+=rayIndirectActive ? "   /   RTGI" : "   /   GI unavailable";
        if (useReflections)
            Title+=reflectionsActive ? "   /   RT reflections" :
                coatings.Length==0 ? "   /   No reflective materials" : "   /   Reflections unavailable";
        if (Menu!=null)
            Title+=Menu.Checking ? "   /   Checking GPU" : Menu.Visible ? "   /   Graphics" : "   /   "+MenuKey;
        if (stream?.Live!=null || Menu==null && stream!=null) Title+="   /   "+stream.Title;
        else if (Menu?.Generate==true)
            Title+=control.Preparing || control.GenerationPreparing ? "   /   FG loading" :
                generator==null ? "   /   FG unavailable" : "   /   FG "+Menu.Generated;
        else if (r.PresentIntermediates && requested.Method==ReconstructionMethod.Fsr)
            Title+=generator==null ? "   /   FG unavailable" : "   /   FG "+intermediates;
    }

    internal void Screenshot(Span<byte> pixels)
    {
        if (stream?.Live==null) { r.CaptureCanvas(pixels); return; }
        // CaptureCanvas omits the viewport HUD deferred to Streamline.
        r.CaptureDisplay(width,height,pixels);
        for (int i=0;i<pixels.Length;i+=4) (pixels[i],pixels[i+2])=(pixels[i+2],pixels[i]);
    }

    internal bool Pick(int x,int y,out uint id)
    {
        if (!r.TryPickPresented(x,y,out id)) return false;
        picks++;
        if (id!=0) hits++;
        return true;
    }

    internal object Report()=>new {
        requested=requested.Method.ToString(), preset=requested.Preset.ToString(), vsyncRequested=sync,
        rayAmbientRequested=r.RayAmbient.Radius>0, rayAmbientActive,
        rayIndirectRequested=r.RayIndirect.Radius>0, rayIndirectActive,
        reflectionsRequested=useReflections, reflectionsActive, reflectorCount=coatings.Length,
        rayReconstructionRequested=requested.RayReconstruction, guidedFrames,
        rayReconstructionActive=r.UsesRayGuides && control.LastFrame?.Status==NativePassStatus.Applied,
        rayShadowsRequested=r.RayShadows.ToString(), rayShadowsActive=activeRays.ToString(),
        graphics=Menu?.Report(requested),backgroundReconstruction=control.BackgroundReconstruction,
        preparing=control.Preparing,backgroundDlss=control.BackgroundDlss, preparingFrames, preparingDlss=control.PreparingDlss,
        renderAhead, queueLimitedFrames, queueWaits, queueEvents, longestPumpMs,
        timings=new { firstConfigureMs, maxReconfigureMs, maxDlssPollMs, firstAppliedMs, gpuRequests, gpuResolved },
        motionSamples=MotionSamples, fractionalFrames, betweenSteps,
        generationRequested=(Menu?.Generate ?? r.PresentIntermediates) || stream?.Wanted==true,
        generationReason=control.GenerationReason,streamline=stream?.Report(),
        generator,intermediates,requestedPairs,scaledPairs,transitionPairs,
        pairIntervals= pacedPairs==0 ? null : new {
            count=pacedPairs,minimumUs=minPair,meanUs=(double)pairMicros/pacedPairs,maximumUs=maxPair
        },
        active=control.Active.ToString(), actual=control.LastFrame?.Actual.ToString(), label=Title.Trim(' ','/'),
        modulePresent=control.ModulePresent,
        reason=control.Reason, providerVersion=control.ProviderVersion, sourceWidth, sourceHeight,
        resolutionBudget=budget?.Report(), viewportWidth=control.OutputWidth, viewportHeight=control.OutputHeight,
        applied, fallback, busy, changes, picks, hits, animatedFrames, movedVertices, slotWaitMicros=r.Dx12SlotWaitMicros
    };

    public void Dispose()
    {
        Menu?.Dispose();
        latency?.Dispose();
        control.Dispose();
        FrameRenderer.DetachWindow();
    }
}
