using Forge;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal static class ReflexChecks
{
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern bool GetUserObjectInformationW(nint obj,int index,StringBuilder buffer,int bytes,out int needed);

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
        Reject<ArgumentException>(()=>ReflexSession.TryEnable(r,"relative.dll",ReflexMode.On,0,out _,out _));
        Reject<ArgumentException>(()=>ReflexSession.TryEnable(r,dll,(ReflexMode)9,0,out _,out _));
        Reject<ArgumentException>(()=>ReflexSession.TryEnable(r,dll,ReflexMode.Boost,1_000_001,out _,out _));
        Check(!ReflexSession.TryEnable(r,dll,ReflexMode.On,0,out var session,out string error) &&
            session==null && error.Length>0 && r.NextPresentationObserver==default,"Missing module changed renderer");
        Check(default(ReflexTiming).SimulationToGpuMs==null,"Unmeasured latency must be absent");
        Console.WriteLine("Reflex validation and missing module passed");
    }

    internal static void Run(string dll,string root,int h)
    {
        int w=h*16/9;
        var name=new StringBuilder(128);
        Check(GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()),2,name,256,out _) &&
            name.ToString().StartsWith("Forge-QA-",StringComparison.Ordinal) &&
            Environment.GetEnvironmentVariable("FORGE_QA_SILENT")=="1" &&
            Environment.GetEnvironmentVariable("FORGE_QA_RESOLUTION")==$"{w}x{h}" && h is 1080 or 1440,
            "Use tests/reflex_test.py on a private desktop");
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var game=new Coast.Service();
        game.Configure(new GameContent(root,"","en",
            JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(Path.Combine(root,"localization/en.json")))!));
        var mesh=game.BuildFrame(71,0,27);
        var reports=new List<object>();
        using var form=new Form { FormBorderStyle=FormBorderStyle.None, ShowInTaskbar=false,
            StartPosition=FormStartPosition.Manual, AutoScaleMode=AutoScaleMode.None, ClientSize=new(w,h) };
        form.Show();
        Application.DoEvents();
        Check(form.ClientSize==new Size(w,h),"Window size");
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
                if (!ReflexSession.TryEnable(r,dll,ReflexMode.Off,0,out session,out string reason))
                    throw new Exception(reason);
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
