namespace Forge;

/// <summary>Milliseconds from simulation start to GPU completion for at most
/// the last 4096 valid samples. Does not include input hardware or scan-out.</summary>
public readonly record struct ReflexStatistics(ulong Frames, ulong Measured, int Samples,
    double? MedianMs, double? P95Ms, double? P99Ms);

/// <summary>Presentation-thread adapter for a direct D3D12 window. Call BeginFrame,
/// poll input and simulate, call BeginRender, present once, then call EndFrame.
/// Call Suspend instead of EndFrame for an abandoned frame or loss of the window.
/// A failed driver call disables the adapter until Suspend, without stopping rendering.</summary>
public sealed class ReflexController : IDisposable
{
    enum Phase { Idle, Simulation, Rendering }
    readonly FrameRenderer renderer;
    readonly string module;
    readonly int thread=Environment.CurrentManagedThreadId;
    readonly double[] times=new double[4096];
    readonly ulong[] seen=new ulong[64];
    ReflexSession? session;
    Phase phase;
    bool disposed;
    ulong first, last, measured;

    public ReflexController(FrameRenderer renderer,string module)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (!Path.IsPathFullyQualified(module))
            throw new ArgumentException("Expected an absolute module path",nameof(module));
        this.renderer=renderer;
        this.module=module;
    }

    /// <summary>Mode requested of the active session. Check Confirmed for driver feedback.</summary>
    public ReflexMode? Active=>session?.Mode;
    public bool InFrame=>phase!=Phase.Idle;
    public string Reason { get; private set; }="";
    public ReflexReport? Latest { get; private set; }
    public bool Confirmed=>session!=null && Latest is { GameSleep:true, Error:0, SleepQuery:0 } report &&
        report.DriverEnabled==(session.Mode!=ReflexMode.Off);
    public ulong Frames { get; private set; }

    void Check()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if (Environment.CurrentManagedThreadId!=thread)
            throw new InvalidOperationException("Use Reflex on its presentation thread");
    }

    void BetweenFrames()
    {
        Check();
        if (InFrame) throw new InvalidOperationException("Finish or suspend the current frame first");
    }

    /// <summary>Off still collects a baseline. To stop measuring, suspend the controller
    /// and omit BeginFrame. Leave the interval at zero when using a separate FPS limiter.</summary>
    public bool BeginFrame(ReflexMode mode,uint minimumIntervalUs=0)
    {
        BetweenFrames();
        if (mode>ReflexMode.Boost) throw new ArgumentOutOfRangeException(nameof(mode));
        if (minimumIntervalUs>1_000_000) throw new ArgumentOutOfRangeException(nameof(minimumIntervalUs));
        if (Reason.Length!=0) return false;
        if (renderer.NextPresentationObserver!=default || renderer.PresentIntermediates)
            return Disable("Reflex requires exclusive single-frame presentation");
        if (session==null)
        {
            if (!ReflexSession.TryEnable(renderer,module,mode,minimumIntervalUs,out session,out var reason))
                return Disable(reason);
        }
        else if (session.Mode!=mode || session.MinimumIntervalUs!=minimumIntervalUs)
        {
            if (!session.TryConfigure(mode,minimumIntervalUs)) return Disable($"Configure ({session.LastError})");
            Latest=null;
            ResetStatistics();
        }
        if (!session.BeginFrame()) return Disable($"BeginFrame ({session.LastError})");
        phase=Phase.Simulation;
        return true;
    }

    public bool BeginRender()
    {
        Check();
        if (phase!=Phase.Simulation) throw new InvalidOperationException("Begin a frame first");
        if (renderer.NextPresentationObserver!=default || renderer.PresentIntermediates)
            return Disable("Another pass owns presentation");
        if (!session!.BeginRender()) return Disable($"BeginRender ({session.LastError})");
        phase=Phase.Rendering;
        return true;
    }

    /// <summary>Only after a successful window Present. Reports overlap and can lag by several frames.</summary>
    public bool EndFrame()=>EndFrame(includeInStatistics:true);

    /// <summary>Finish all markers and update driver status. Exclude menus or warm-up
    /// frames from latency percentiles without stopping pacing or losing earlier samples.</summary>
    public bool EndFrame(bool includeInStatistics)
    {
        Check();
        if (phase!=Phase.Rendering) throw new InvalidOperationException("Begin rendering first");
        if (renderer.NextPresentationObserver!=default) return Disable("Missing window presentation");
        phase=Phase.Idle;
        last=session!.FrameId;
        if (first==0) first=last;
        // The driver can report this frame again after the host resumes play.
        // Treat excluded IDs as already seen, even before the first timestamp.
        if (!includeInStatistics) seen[last%64]=last;
        Frames++;
        return Frames%24==0 || (!Confirmed && Frames<=32) ? Refresh() : true;
    }

    /// <summary>Poll immediately, for example after the last Present of a benchmark.
    /// No waiting for unfinished GPU samples. Query failure does not fabricate zero latency.</summary>
    public bool Refresh()
    {
        BetweenFrames();
        if (session==null) return false;
        var report=session.Report();
        if (report.Error!=0 || report.Stage!=0)
            return Disable($"Incomplete Reflex markers (stage {report.Stage}, error {report.Error})");
        Latest=report;
        if (first==0 || report.LatencyQuery!=0) return true;
        foreach (var t in report.Timings)
        {
            if (t.Id<first || t.Id>last || t.SimulationToGpuMs is not double duration) continue;
            // Each driver window covers at most 64 contiguous frame IDs.
            // A late timestamp can complete a previously incomplete record.
            ref ulong previous=ref seen[t.Id%64];
            if (previous>=t.Id) continue;
            previous=t.Id;
            times[measured++%(ulong)times.Length]=duration;
        }
        return true;
    }

    /// <summary>Exclude all earlier frame IDs, including reports still in flight.</summary>
    public void ResetStatistics()
    {
        BetweenFrames();
        first=last=measured=Frames=0;
        Array.Clear(seen);
    }

    /// <summary>Sorts a copy of the rolling sample window. Call outside the hot path.</summary>
    public ReflexStatistics Statistics()
    {
        Check();
        int n=(int)Math.Min(measured,(ulong)times.Length);
        if (n==0) return new(Frames,0,0,null,null,null);
        var sorted=times[..n];
        Array.Sort(sorted);
        double Rank(int p)=>sorted[(n*p-1)/100];
        return new(Frames,measured,n,(sorted[(n-1)/2]+sorted[n/2])*.5,Rank(95),Rank(99));
    }

    bool Disable(string reason)
    {
        Suspend();
        Reason=reason;
        return false;
    }

    /// <summary>Release all markers and the driver session. The next BeginFrame may retry.</summary>
    public void Suspend()
    {
        Check();
        session?.Dispose();
        session=null;
        phase=Phase.Idle;
        Latest=null;
        Reason="";
        ResetStatistics();
    }

    public void Dispose()
    {
        if (disposed) return;
        Suspend();
        disposed=true;
    }
}
