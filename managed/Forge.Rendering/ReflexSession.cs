using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
namespace Forge;

public enum ReflexMode : uint { Off, On, Boost }

/// <summary>NVAPI timestamps in microseconds. Missing stages may be zero.
/// This report does not include physical input devices or display scan-out.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ReflexTiming(ulong Id, ulong SimulationStart, ulong SimulationEnd,
    ulong SubmitStart, ulong SubmitEnd, ulong PresentStart, ulong PresentEnd, ulong DriverStart,
    ulong DriverEnd, ulong QueueStart, ulong QueueEnd, ulong GpuStart, ulong GpuEnd)
{
    public bool Ordered => SimulationStart>0 && SimulationStart<=SimulationEnd && SimulationEnd<=SubmitStart &&
        SubmitStart<=SubmitEnd && SubmitEnd<=PresentStart && PresentStart<=PresentEnd;
    public double? SimulationToGpuMs => Ordered && GpuEnd>=SimulationStart && GpuStart>0 && GpuEnd>=GpuStart
        ? (GpuEnd-SimulationStart)/1000d : null;
}

public sealed record ReflexReport(ReflexMode Mode, uint MinimumIntervalUs, ulong LastFrame, ulong Sleeps,
    ulong Frames, ulong Markers, uint Stage, int Error, int SleepQuery, int LatencyQuery, bool? DriverEnabled,
    bool? GameSleep, bool? DriverVSync, bool? FullscreenVrr, uint DriverIntervalUs, ReflexTiming[] Timings);

/// <summary>Optional low latency for one live D3D12 window. Use from the presentation
/// thread. Dispose before releasing that window, then call FrameRenderer.Shutdown.</summary>
public sealed unsafe class ReflexSession : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Config
    {
        public int Size;
        public ReflexMode Mode;
        public uint Interval,Version;
        public nint Session;
        public fixed byte Reason[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct State
    {
        public int Size;
        public ReflexMode Mode;
        public uint Interval,Stage;
        public int Error,SleepQuery,LatencyQuery;
        public uint Flags;
        public ulong Id,Sleeps,Frames,Markers;
        public uint DriverInterval,Count;
    }

    [DllImport("forge_renderer")]
    static extern int forge_renderer_visit_dx12(nint visitor, void* context);

    sealed class Driver
    {
        public readonly string Path;
        readonly nint module;
        public readonly nint Prepare, Boundary, Probe;
        public readonly delegate* unmanaged[Cdecl]<nint,ReflexMode,uint,int> Configure;
        public readonly delegate* unmanaged[Cdecl]<nint,ulong,int> Begin;
        public readonly delegate* unmanaged[Cdecl]<nint,int> Submit;
        public readonly delegate* unmanaged[Cdecl]<nint,State*,ReflexTiming*,uint,int> Read;
        public readonly delegate* unmanaged[Cdecl]<nint,void> Close;
        readonly delegate* unmanaged[Cdecl]<int> shutdown;

        public Driver(string path)
        {
            Path=path;
            module=NativeLibrary.Load(path);
            nint Entry(string suffix)=>NativeLibrary.GetExport(module,"forge_reflex_"+suffix);
            try
            {
                Prepare=Entry("prepare");
                NativeLibrary.TryGetExport(module,"forge_reflex_probe",out Probe);
                Boundary=Entry("boundary");
                Configure=(delegate* unmanaged[Cdecl]<nint,ReflexMode,uint,int>)Entry("configure");
                Begin=(delegate* unmanaged[Cdecl]<nint,ulong,int>)Entry("begin");
                Submit=(delegate* unmanaged[Cdecl]<nint,int>)Entry("submit");
                Read=(delegate* unmanaged[Cdecl]<nint,State*,ReflexTiming*,uint,int>)Entry("read");
                Close=(delegate* unmanaged[Cdecl]<nint,void>)Entry("close");
                shutdown=(delegate* unmanaged[Cdecl]<int>)Entry("shutdown");
                int code=((delegate* unmanaged[Cdecl]<int>)Entry("initialize"))();
                if (code!=0) throw new InvalidOperationException($"NvAPI_Initialize failed ({code})");
            }
            catch { NativeLibrary.Free(module); throw; }
        }

        public bool Release()
        {
            if (shutdown()!=0) return false;
            NativeLibrary.Free(module);
            return true;
        }
    }

    // The D3D device can hold driver callbacks after a session is closed.
    // Unloading NVAPI before wgpu releases that device can fault on shutdown.
    static readonly object gate=new();
    static Driver? resident;
    static ReflexSession? owner;
    static ulong sequence;
    readonly Driver driver;
    readonly FrameRenderer renderer;
    readonly int thread=Environment.CurrentManagedThreadId;
    nint handle;
    ulong id;
    internal ulong FrameId=>id;
    bool simulating;

    ReflexSession(FrameRenderer r, Driver api, Config config)
    {
        renderer=r;
        driver=api;
        handle=config.Session;
        Mode=config.Mode;
        MinimumIntervalUs=config.Interval;
    }

    public ReflexMode Mode { get; private set; }
    public uint MinimumIntervalUs { get; private set; }
    public int LastError { get; private set; }

    static void Validate(ReflexMode mode,uint interval)
    {
        if (mode>ReflexMode.Boost) throw new ArgumentOutOfRangeException(nameof(mode));
        if (interval>1_000_000) throw new ArgumentOutOfRangeException(nameof(interval));
    }

    /// <summary>Query NVAPI on the prepared D3D12 device without changing sleep policy.
    /// The library remains resident until device shutdown. Use a trusted absolute path.
    /// Successful discovery does not confirm that an enabled mode took effect.</summary>
    public static bool TryProbe(string library,out string reason)=>
        TryOpen(null,library,ReflexMode.Off,0,out _,out reason);

    public static bool TryEnable(FrameRenderer renderer,string library,ReflexMode mode,uint minimumIntervalUs,
        [NotNullWhen(true)] out ReflexSession? session,out string reason)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        Validate(mode,minimumIntervalUs);
        return TryOpen(renderer,library,mode,minimumIntervalUs,out session,out reason) && session!=null;
    }

    static bool TryOpen(FrameRenderer? renderer,string library,ReflexMode mode,uint minimumIntervalUs,
        out ReflexSession? session,out string reason)
    {
        session=null;
        if (!Path.IsPathFullyQualified(library)) throw new ArgumentException("Expected absolute module path",nameof(library));
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture!=Architecture.X64)
        { reason="Reflex requires Windows x64"; return false; }
        if (!File.Exists(library)) { reason="Reflex module missing"; return false; }
        string path=Path.GetFullPath(library);
        lock (gate)
        {
            if (owner!=null || renderer!=null && renderer.NextPresentationObserver!=default)
            { reason="A latency session or presentation observer is already active"; return false; }
            if (resident!=null && !StringComparer.OrdinalIgnoreCase.Equals(resident.Path,path))
            { reason="Shut down the current device before changing the Reflex library"; return false; }
            try
            {
                var api=resident??=new Driver(path);
                if (renderer==null)
                {
                    if (api.Probe==0) { reason="Reflex module lacks device discovery"; return false; }
                    int status=-1;
                    if (forge_renderer_visit_dx12(api.Probe,&status)!=0)
                    { reason="Reflex requires a prepared Direct3D 12 device"; return false; }
                    reason=status==0 ? "" : $"GetSleepStatus failed ({status})";
                    return status==0;
                }
                Config c=new() { Size=sizeof(Config),Mode=mode,Interval=minimumIntervalUs,Version=1 };
                if (forge_renderer_visit_dx12(api.Prepare,&c)!=0)
                { reason="Reflex requires a prepared Direct3D 12 device"; return false; }
                if (c.Session==0)
                {
                    reason=Marshal.PtrToStringUTF8((nint)c.Reason) is {Length:>0} error ? error : "Reflex ABI mismatch";
                    return false;
                }
                owner=session=new ReflexSession(renderer,api,c);
                reason="";
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
                BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            { reason=ex.Message; return false; }
        }
    }

    void Check()
    {
        ObjectDisposedException.ThrowIf(handle==0,this);
        if (thread!=Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Use Reflex on its presentation thread");
    }

    void BetweenFrames()
    {
        Check();
        if (simulating || renderer.NextPresentationObserver!=default)
            throw new InvalidOperationException("Finish the current frame first");
    }

    public bool TryConfigure(ReflexMode mode,uint minimumIntervalUs=0)
    {
        Validate(mode,minimumIntervalUs);
        BetweenFrames();
        LastError=driver.Configure(handle,mode,minimumIntervalUs);
        if (LastError!=0) return false;
        Mode=mode;
        MinimumIntervalUs=minimumIntervalUs;
        return true;
    }

    /// <summary>Call once just before polling input and advancing simulation, even in Off mode.</summary>
    public bool BeginFrame()
    {
        BetweenFrames();
        id=++sequence;
        LastError=driver.Begin(handle,id);
        return simulating=LastError==0;
    }

    /// <summary>Call after simulation, before the first render work. The next
    /// Present or PresentCanvas must target a real window on this renderer.</summary>
    public bool BeginRender()
    {
        Check();
        if (!simulating || renderer.NextPresentationObserver!=default)
            throw new InvalidOperationException("Expected one simulation and an available observer");
        simulating=false;
        LastError=driver.Submit(handle);
        if (LastError!=0) return false;
        renderer.NextPresentationObserver=new(driver.Boundary,handle,id);
        return true;
    }

    public ReflexReport Report()
    {
        Check();
        State s=new() { Size=sizeof(State) };
        ReflexTiming* samples=stackalloc ReflexTiming[64];
        if (driver.Read(handle,&s,samples,64)!=0 || s.Count>64)
            throw new InvalidOperationException("Invalid Reflex report");
        static bool? Flag(State value,uint bit)=>value.SleepQuery!=0 ? null : (value.Flags & bit)!=0;
        return new(s.Mode,s.Interval,s.Id,s.Sleeps,s.Frames,s.Markers,s.Stage,s.Error,s.SleepQuery,s.LatencyQuery,
            Flag(s,1),Flag(s,2),Flag(s,4),Flag(s,8),s.DriverInterval,new ReadOnlySpan<ReflexTiming>(samples,(int)s.Count).ToArray());
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (handle==0) return;
            Check();
            if (renderer.NextPresentationObserver==new PresentationObserver(driver.Boundary,handle,id))
                renderer.NextPresentationObserver=default;
            driver.Close(handle);
            handle=0;
            owner=null;
        }
    }

    internal static void ShutdownDevice(Action release)
    {
        lock (gate)
        {
            owner?.Dispose();
            release();
            if (resident?.Release()==true) resident=null;
        }
    }
}
