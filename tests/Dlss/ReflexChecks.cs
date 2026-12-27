using Forge;
using System.Numerics;
using System.Text.Json;

internal static class ReflexChecks
{
    static void Check(bool ok,string detail)
    {
        if (!ok) throw new Exception(detail);
    }

    static void Reject<T>(Action action) where T:Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    internal static void Policy()
    {
        var r=new FrameRenderer();
        string dll=Path.GetFullPath("missing-reflex-"+Guid.NewGuid()+".dll");
        Reject<ArgumentException>(()=>ReflexSession.TryProbe("relative.dll",out _));
        Check(!ReflexSession.TryProbe(dll,out string probe) && probe.Length>0,"Missing probe");
        Reject<ArgumentException>(()=>ReflexSession.TryEnable(r,"relative.dll",ReflexMode.On,0,out _,out _));
        Reject<ArgumentException>(()=>ReflexSession.TryEnable(r,dll,(ReflexMode)9,0,out _,out _));
        Reject<ArgumentException>(()=>ReflexSession.TryEnable(r,dll,ReflexMode.Boost,1_000_001,out _,out _));
        Check(!ReflexSession.TryEnable(r,dll,ReflexMode.On,0,out var session,out string error) &&
            session==null && error.Length>0 && r.NextPresentationObserver==default,"Missing module changed renderer");
        Check(default(ReflexTiming).SimulationToGpuMs==null,"Unmeasured latency must be absent");
        using var controller=new ReflexController(r,dll);
        Check(controller.Statistics().MedianMs==null && !controller.Confirmed,"Empty window");
        Check(!controller.BeginFrame(ReflexMode.On) && !controller.InFrame && controller.Reason.Length!=0,"Missing module");
        controller.Suspend();
        r.NextPresentationObserver=new(123,456,7);
        Check(!controller.BeginFrame(ReflexMode.On) && r.NextPresentationObserver.FrameId==7,"Foreign observer");
        r.NextPresentationObserver=default;
        controller.Suspend();
        r.PresentIntermediates=true;
        Check(!controller.BeginFrame(ReflexMode.On) && controller.Reason.Contains("single-frame"),"Paired presentation");
        Reject<ArgumentOutOfRangeException>(()=>controller.BeginFrame(ReflexMode.On,1_000_001));
        Reject<InvalidOperationException>(()=>controller.BeginRender());
        controller.Dispose();
        Reject<ObjectDisposedException>(()=>controller.BeginFrame(ReflexMode.Boost));
        Console.WriteLine("Reflex validation and missing module passed");
    }

    internal static void Run(string dll,string root,int h)
    {
        int w=h*16/9;
        var reports=new List<object>();
        using var form=WindowFixture.Open(root,h,out var mesh);
        var focus=new Vector3(0,1.3f,0);
        string device="";
        for (int pass=0;pass<2;pass++)
        {
            var r=new FrameRenderer { TemporalReconstruction=true };
            ReflexSession? session;
            try
            {
                FrameRenderer.Prepare(WarmupPipelines.ForwardMotion|WarmupPipelines.Temporal);
                device=FrameRenderer.Device;
                r.SetScene(mesh.Buffer.AsSpan(0,mesh.Count),focus,.3f);
                Check(ReflexSession.TryProbe(dll,out var issue) && issue=="" &&
                    ReflexSession.TryProbe(dll,out _) && r.NextPresentationObserver==default,"Device probe: "+issue);
                if (!ReflexSession.TryEnable(r,dll,ReflexMode.Off,0,out session,out string reason))
                    throw new Exception(reason);
                Check(!ReflexSession.TryProbe(dll,out var busy) && busy.Length!=0,"Probe racing live session");
                Check(!ReflexSession.TryEnable(r,dll,ReflexMode.On,0,out _,out _),"Multiple owners");
                Reject<InvalidOperationException>(()=>session.BeginRender());
                var modes=new[]{ReflexMode.Off,ReflexMode.On,ReflexMode.Boost};
                if (pass==1) Array.Reverse(modes);
                ulong presented=0;
                foreach (var mode in modes)
                {
                    Check(session.TryConfigure(mode),"Mode switch");
                    const int count=256;
                    for (int i=0;i<count;i++)
                    {
                        Check(session.BeginFrame(),"Sleep or simulation");
                        Application.DoEvents();
                        if (i==0)
                        {
                            Reject<InvalidOperationException>(()=>session.BeginFrame());
                            Reject<InvalidOperationException>(()=>session.TryConfigure(ReflexMode.Off));
                        }
                        var eye=focus+Vector3.Transform(new Vector3(7,17,24),Matrix4x4.CreateRotationY(i*.001f));
                        var camera=Matrix4x4.CreateLookAt(eye,focus,Vector3.UnitY) *
                            Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
                        Check(session.BeginRender(),"Submission");
                        r.Submit(w,h,camera);
                        r.Present(form.Handle,sync:false);
                        presented++;
                    }
                    var stats=session.Report();
                    Check(stats.Mode==mode && stats.Frames==presented && stats.Sleeps==presented &&
                        stats.Markers==presented*6 && stats.Stage==0 && stats.Error==0 &&
                        stats.SleepQuery==0 && stats.LatencyQuery==0 && stats.GameSleep==true &&
                        stats.DriverEnabled==(mode!=ReflexMode.Off),
                        $"Unexpected driver state {stats}");
                    Check(stats.Timings.Any(t=>t.SimulationToGpuMs.HasValue) &&
                        stats.Timings.All(t=>t.Ordered && t.Id>stats.LastFrame-count &&
                        t.Id<=stats.LastFrame) && stats.Timings.Select(t=>t.Id).Distinct().Count()==stats.Timings.Length,
                        "Missing, unordered or stale driver data");
                    reports.Add(new {pass,mode=mode.ToString(),stats});
                }
                if (pass==0)
                {
                    session.Dispose();
                    Reject<ObjectDisposedException>(()=>session.Report());
                    Check(ReflexSession.TryEnable(r,dll,ReflexMode.On,0,out var retry,out _),"Reopen session");
                    retry!.Dispose();
                    using var controller=new ReflexController(r,dll);
                    Check(controller.BeginFrame(ReflexMode.On),"Begin abandoned frame");
                    controller.Suspend();
                    Check(controller.BeginFrame(ReflexMode.On) && controller.BeginRender(),"Begin abandoned present");
                    controller.Suspend();
                    Check(!controller.InFrame && r.NextPresentationObserver==default,"Stale abandoned observer");
                    var matrix=Matrix4x4.CreateLookAt(new Vector3(7,17,24),focus,Vector3.UnitY) *
                        Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
                    foreach(var next in modes)
                    {
                        for(int k=0;k<117;k++)
                        {
                            Check(controller.BeginFrame(next),controller.Reason);
                            if(k==0)
                            {
                                Check(controller.Frames==0 && !controller.Confirmed,"Previous feedback survived switch");
                                Reject<InvalidOperationException>(()=>controller.Refresh());
                            }
                            Application.DoEvents();
                            Check(controller.BeginRender(),controller.Reason);
                            r.Submit(w,h,matrix);
                            r.Present(form.Handle,sync:false);
                            // Only frames 37..108 are game frames. The final menu frames
                            // can still deliver late GPU timestamps for the last game frames.
                            Check(controller.EndFrame(includeInStatistics:k is >=37 and <=108),controller.Reason);
                            if (k==36)
                                Check(controller.Refresh() && controller.Statistics() is { Frames:24, Samples:0 },
                                    "Menu samples leaked into the window");
                            if(k==12)
                            {
                                controller.ResetStatistics();
                                Check(controller.Refresh() && controller.Statistics().Samples==0,"Late frame crossed reset");
                            }
                        }
                        Check(controller.Refresh() && controller.Refresh() && controller.Confirmed,"Driver feedback");
                        var sample=controller.Statistics();
                        Check(sample.Frames==104 && sample.Samples is >=60 and <=72 &&
                            sample.Measured==(ulong)sample.Samples && sample.MedianMs>0 &&
                            sample.P95Ms>=sample.MedianMs && sample.P99Ms>=sample.P95Ms,
                            $"Unexpected sample window {sample}");
                    }
                    Check(controller.Latest is { Frames:351, Markers:2106, Sleeps:351 },"Marker counts");
                    Check(controller.BeginFrame(ReflexMode.On) && controller.BeginRender() &&
                        !controller.EndFrame() && !controller.InFrame && r.NextPresentationObserver==default,
                        "Detect missing present");
                }
            }
            finally
            {
                FrameRenderer.DetachWindow();
                FrameRenderer.Shutdown();
            }
            Reject<ObjectDisposedException>(()=>session.BeginFrame());
            Check(r.NextPresentationObserver==default,"Stale frame observer");
        }
        Console.WriteLine(JsonSerializer.Serialize(new {device,w,h,reports},JsonSerializerOptions.Web));
    }
}
