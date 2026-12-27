using Forge;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Numerics;
using System.Text.Json;

if (args is ["--streamline" or "--streamline-foreground",var slModule,var slRoot,var slHeight,var slOutput,..] &&
    (args.Length==5 || args is [..,"--ray-reconstruction"] && args.Length==6))
{
    StreamlineChecks.Run(slModule,slRoot,int.Parse(slHeight),slOutput,args[0]=="--streamline-foreground",args.Length==6);
    return;
}

if (args is ["--pair-layers" or "--pair-fallback",var pairLibrary,var projectPath,var layerHeight,var destination])
{
    InterpolationChecks.Layers(pairLibrary,projectPath,int.Parse(layerHeight),destination,args[0]=="--pair-layers");
    return;
}

if (args is ["--pair-layers" or "--pair-fallback",var generator,var sampleRoot,var crossHeight,
    var crossOutput,var nvidiaPath,var intelPath,..] &&
    (args.Length==7 || args is [..,"--guided" or "--expect-guided-fallback" or "--expect-fixed-guides"] && args.Length==8))
{
    CrossGeneration.Run(generator,sampleRoot,int.Parse(crossHeight),crossOutput,nvidiaPath,intelPath,
        args[0]=="--pair-layers",args.Length==8,args[^1]=="--expect-guided-fallback",args[^1]=="--expect-fixed-guides");
    return;
}

if (args is ["--cadence",var fixturePath,var fixtureHeight])
{
    InterpolationChecks.Cadence(fixturePath,int.Parse(fixtureHeight));
    return;
}

if (args is ["--policy"])
{
    ReconstructionPolicy.Check();
    ReflexChecks.Policy();
    return;
}

if (args is ["--reflex-check",var reflexPath,var samplePath,var height])
{
    ReflexChecks.Run(reflexPath,samplePath,int.Parse(height));
    return;
}

bool guided = args.Contains("--ray-reconstruction");
if (guided && args.Any(a=>a is "--fsr" or "--xess" or "--reflection-pairs" or "--switch" or "--scaled" or "--lifecycle" or "--pressure"))
    throw new ArgumentException("Ray reconstruction requires the DLSS module and a preset, a preset sweep or --dynamic");
args=args.Where(a=>a!="--ray-reconstruction").ToArray();
bool indirectPairs=args.Contains("--indirect-pairs");
bool indirect=indirectPairs || args.Contains("--ray-gi");
args=args.Where(a=>a!="--indirect-pairs" && a!="--ray-gi").ToArray();
bool ambientPairs=args.Contains("--ambient-pairs");
bool ambient=ambientPairs || args.Contains("--ray-ao");
args=args.Where(a=>a!="--ambient-pairs" && a!="--ray-ao").ToArray();
bool night = args.Contains("--night");
bool mirrorPairs = args.Contains("--reflection-pairs");
bool mirrors = guided || mirrorPairs || args.Contains("--reflections");
args = args.Where(a=>a!="--reflections" && a!="--reflection-pairs").ToArray();
bool pairs = args.Contains("--ray-pairs");
bool rays = pairs || args.Contains("--rays");
args = args.Where(a=>a!="--rays" && a!="--ray-pairs" && a!="--night").ToArray();
bool intel = args.Contains("--xess");
bool amd = args.Contains("--fsr");
if (intel && amd) throw new ArgumentException("Choose one module");
bool visual = args.Contains("--visual");
args = args.Where(a=>a!="--xess" && a!="--fsr" && a!="--visual").ToArray();
if (args.Length is not (3 or 4) || !int.TryParse(args[2], out var h) || h is not (1080 or 1440))
    throw new ArgumentException("Expected module path, fresh output directory, 1080 or 1440, optional mode, --pressure, --vulkan, --dx12, --switch, --scaled, --dynamic, --lifecycle or --interpolation (FSR only), optional --xess or --fsr, --rays, --ray-pairs, --reflections, --reflection-pairs, --ray-ao, --ambient-pairs, --ray-gi, --indirect-pairs, --night and --visual");
if(new[]{pairs,mirrorPairs,ambientPairs,indirectPairs}.Count(p=>p)>1 || ((pairs || mirrorPairs || ambientPairs || indirectPairs) && (visual || args.Length!=4 || args[3].StartsWith("--"))))
    throw new ArgumentException("Choose one pair comparison and one reconstruction mode, without --visual");
var module = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[1]);
if (Directory.Exists(output)) throw new IOException("Use a fresh output directory");
Directory.CreateDirectory(output);
int w = h * 16 / 9;
var project = Guid.Parse("2585d5c9-cccb-4c8d-81ab-6e6871ad544a");
var game = new Coast.Service();
const string root = "samples/line";
game.Configure(new GameContent(root, "", "en",
    JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(root + "/localization/en.json"))!));
var geometry = game.BuildFrame(71, 0, 27);
var r = new FrameRenderer();
void ShadowMode(bool enabled)
{
    r.RayShadows=enabled && !night ? RayShadowMode.Soft : RayShadowMode.Off;
    r.RayPointShadows=enabled && night;
}
ShadowMode(rays);
if (ambient) r.RayAmbient=new(.85f);
if (indirect) r.RayIndirect=new(2.4f,.75f);
Reflector[] water = mirrors ? JsonSerializer.Deserialize<Reflector[]>(
    File.ReadAllText(root + "/materials/reflections.json"),JsonSerializerOptions.Web)! : [];
r.Reflectors=water;
if(mirrors) r.DeferredLighting=true;
if(night)
{
    // Same geometry as the daylight run. Warm lights at the two station signs,
    // a cool key over the tracks and a pair of luminaires by the upper arcade.
    r.DeferredLighting=true;
    r.Bloom=true;
    new float[] { .45f,.61f,1,.34f, .29f,.42f,.74f,1 }.CopyTo(r.Lighting,0);
    r.Lights=[
        new(new(-7.26f,3.8f,-2.16f),6,new(1,.58f,.24f),1.9f),
        new(new( 7.26f,3.8f,-2.16f),6,new(1,.58f,.24f),1.9f),
        new(new(-1,5,3),8,new(.38f,.71f,1),1.4f),
        new(new(-4,4.7f,-4.75f),6,new(1,.57f,.26f),1.7f),
        new(new( 4,4.7f,-4.75f),6,new(1,.57f,.26f),1.7f)
    ];
}
r.SetScene(geometry.Buffer.AsSpan(0,geometry.Count), new(0,1.3f,0), .3f);
if (args is [_,_,_,"--reactive"])
{
    try { ReactiveChecks.Run(r,project,module,w,h,output); }
    finally { FrameRenderer.Shutdown(); }
    return;
}
var hud = new byte[4*w*h];
var pixels = new byte[hud.Length];
int marker = 4*((h-3)*w+3);
hud[marker] = hud[marker+2] = hud[marker+3] = 255;
var reports = new List<object>();
ReconstructionSession? session = null;
string native = intel || amd ? "NativeAA" : "Dlaa";
string provider = amd ? "FSR" : intel ? "XeSS" : guided ? "DLSS-RR" : "DLSS";

bool Enable(string library, string mode, out string reason)
{
    if (amd)
    {
        bool ok = FsrSession.TryEnable(r,library,w,h,Enum.Parse<FsrMode>(mode),out var fsr,out reason);
        session=fsr;
        if (ok) Console.WriteLine(provider="FSR "+fsr!.Provider);
        return ok;
    }
    if (intel)
    {
        bool ok = XessSession.TryEnable(r,library,w,h,Enum.Parse<XessMode>(mode),out var xe,out reason);
        session=xe;
        return ok;
    }
    if (guided)
    {
        bool ok = DlssSession.TryEnableRayReconstruction(r,library,project,w,h,Enum.Parse<DlssMode>(mode),out var rr,out reason);
        session=rr;
        if (ok) Require(rr!.RayReconstruction && r.UsesRayGuides,"Guided mode was not installed");
        return ok;
    }
    bool installed = DlssSession.TryEnable(r,library,project,w,h,Enum.Parse<DlssMode>(mode),out var nv,out reason);
    session=nv;
    return installed;
}

bool Configure(int width,int height,string mode,out string reason) => session switch
{
    DlssSession nv => nv.TryConfigure(width,height,Enum.Parse<DlssMode>(mode),out reason),
    FsrSession fsr => fsr.TryConfigure(width,height,Enum.Parse<FsrMode>(mode),out reason),
    XessSession xe => xe.TryConfigure(width,height,Enum.Parse<XessMode>(mode),out reason),
    _ => throw new InvalidOperationException("No module")
};

static void Require(bool good, string message)
{
    if (!good) throw new InvalidOperationException(message);
}

unsafe void Snapshot(string name)
{
    fixed (byte* ptr = pixels)
    {
        using var bitmap = new Bitmap(w,h,4*w,PixelFormat.Format32bppRgb,(nint)ptr);
        bitmap.Save(Path.Combine(output,name+".png"),ImageFormat.Png);
    }
}

try
{
    FrameRenderer.Prepare(WarmupPipelines.Temporal |
        (mirrors ? WarmupPipelines.RayReflections : WarmupPipelines.None) | (rays || mirrors || ambient
        ? WarmupPipelines.RayShadows | WarmupPipelines.DeferredMotion
        : WarmupPipelines.ForwardMotion));
    if(rays || mirrors || ambient) Require(FrameRenderer.SupportsRayShadows,"Requested ray shadow test requires a ray-capable device");
    Console.WriteLine(FrameRenderer.Device);
    Require(!Enable(Path.Combine(output,"missing.dll"),"Quality",out _) && !r.TemporalReconstruction, "Missing runtime altered the renderer");
    if (args.Length == 4 && args[3] == "--interpolation" && amd)
    {
        InterpolationChecks.Run(r,module,output,w,h);
        return;
    }
    if (args is [_,_,_,"--vulkan" or "--dx12"] && !amd)
    {
        ReconstructionSwitchChecks.Run(r,project,module,w,h,guided,intel,
            args[3]=="--vulkan" ? GraphicsBackend.Vulkan : GraphicsBackend.Dx12);
        return;
    }
    if (args.Length == 4 && args[3] == "--dynamic")
    {
        Dynamic();
        return;
    }
    if (args.Length == 4 && args[3] == "--pressure")
    {
        Pressure();
        return;
    }
    if (args.Length == 4 && args[3] is "--scaled-guided" or "--scaled-ordinary")
    {
        ScaledChecks.Guided(r,project,module,w,h,args[3]=="--scaled-guided");
        return;
    }
    if (args.Length == 4 && args[3] == "--scaled")
    {
        ScaledChecks.Run(r,project,module,w,h);
        return;
    }
    if (args.Length == 4 && args[3] == "--switch")
    {
        ReconstructionPolicy.Switch(r,project,module,w,h);
        return;
    }
    if (args.Length == 4 && args[3] == "--lifecycle")
    {
        Lifecycle();
        return;
    }
    if (args.Length == 4) Run(args[3]);
    else
    {
        Run(null);
        foreach (var mode in amd ? Enum.GetNames<FsrMode>() : intel ? Enum.GetNames<XessMode>() : Enum.GetNames<DlssMode>()) Run(mode);
        Run("Quality", true);
    }
    Require(session != null, "Reconstruction was never installed");
    session!.Dispose();
    session.Dispose();
    Require(!r.TemporalReconstruction && r.Dx12Effect.Record==0 && r.VulkanEffect.Record==0, "Effect leaked after shutdown");
    File.WriteAllText(Path.Combine(output,"report.json"),
        JsonSerializer.Serialize(new { device=FrameRenderer.Device, provider, w,h, rays, night, mirrors, ambient, indirect, reports }, new JsonSerializerOptions{WriteIndented=true}));
}
finally { session?.Dispose(); FrameRenderer.Shutdown(); }

void PrepareFrame(int width,int height)
{
    if (session is FsrSession fsr && r.TemporalReconstruction)
        fsr.SetFrame(FsrCamera.Orthographic(.1f,150,27f*height/width,new Vector3(7,17,24).Length()),1000f/60);
}

// No readback between submissions. Exercise descriptor reuse, timeouts and
// fallback while the camera moves. Busy counts depend on the adapter load.
void Pressure()
{
    Require(Enable(module,"Quality",out var reason),reason);
    var live=session!;
    var focus=new Vector3(0,1.3f,0);
    var projection=Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
    void Draw(int i)
    {
        var eye=focus+Vector3.Transform(new Vector3(7,17,24),Matrix4x4.CreateRotationY(i*.003f));
        PrepareFrame(w,h);
        r.Submit(live.RenderWidth,live.RenderHeight,Matrix4x4.CreateLookAt(eye,focus,Vector3.UnitY)*projection);
        r.PresentScaled(w,h,0,hud:hud,hudRevision:1);
    }
    var range=live.InputRange;
    Draw(-1);
    r.Capture(pixels);
    Require(r.LastNativeStatus==NativePassStatus.Applied,"Warmup failed");
    foreach (uint budget in new uint[]{0,500,4000,8000,0})
    {
        r.ResetMotionHistory();
        r.Dx12SlotWaitMicros=r.VulkanSlotWaitMicros=budget;
        uint before=live.Statistics.Evaluations;
        const int submissions=32;
        int busy=0;
        for (int i=0;i<submissions;i++)
        {
            if (budget==4000)
            {
                var size=range.Scale(i%2==0 ? 100 : range.CanReduce ? 80 : 120);
                Require(live.TrySetRenderSize(size.Width,size.Height),"Rejected alternating input size");
            }
            Draw(i);
            if (r.LastNativeStatus==NativePassStatus.Busy) busy++;
            else Require(r.LastNativeStatus==NativePassStatus.Applied,"Unexpected refusal under load");
        }
        r.Capture(pixels);
        Require(pixels[marker]==255 && pixels[marker+1]==0 && pixels[marker+2]==255,"Lost the UI");
        uint applied=live.Statistics.Evaluations-before;
        Require(applied>0 && applied+busy==submissions,"Busy frame reached the recorder");
        Draw(submissions);
        r.Capture(pixels);
        Require(r.LastNativeStatus==NativePassStatus.Applied,"No recovery after GPU completion");
        Console.WriteLine($"{provider} {w}x{h} budget={budget} us applied={applied} busy={busy}");
    }

    // Render faster than display refresh with no per-present waiting. Probe
    // just the slot that the upcoming frame would recycle, before Submit.
    using var pacer=new WindowFramePacer();
    Require(FrameRenderer.PollNativeSlot(),"Readback left the recorder busy");
    r.Dx12SlotWaitMicros=r.VulkanSlotWaitMicros=0;
    var start=live.Statistics;
    const int gated=96;
    int waits=0;
    for (int i=0;i<gated;i++)
    {
        if (!FrameRenderer.PollNativeSlot())
        {
            waits++;
            long t=Stopwatch.GetTimestamp();
            while (!FrameRenderer.PollNativeSlot())
            {
                var left=TimeSpan.FromSeconds(1)-Stopwatch.GetElapsedTime(t);
                Require(left>TimeSpan.Zero,"Recorder did not release its next slot");
                if (pacer.WaitNativeSlotIdle(left)==IdleFrameWait.Dispatch)
                    System.Windows.Forms.Application.DoEvents();
            }
        }
        Draw(33+i);
        Require(r.LastNativeStatus==NativePassStatus.Applied,"A ready slot declined the next frame");
    }
    r.Capture(pixels);
    Require(FrameRenderer.PollNativeSlot() && live.Statistics.Evaluations==start.Evaluations+gated &&
        live.Statistics.Resets==start.Resets,"Slot polling changed reconstruction history");
    Console.WriteLine($"{provider} {w}x{h} gated={gated} waits={waits} busy=0");
}

void Dynamic()
{
    Require(Enable(module,"Quality",out var reason),reason);
    var live=session!;
    var focus=new Vector3(0,1.3f,0);
    var projection=Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
    foreach (var mode in amd ? Enum.GetNames<FsrMode>() : intel ? Enum.GetNames<XessMode>() : Enum.GetNames<DlssMode>())
    {
        Require(Configure(w,h,mode,out reason),reason);
        var limits=live.InputRange;
        Console.WriteLine($"{mode} {limits}");
        Require(live.RenderWidth==limits.OptimalWidth && live.RenderHeight==limits.OptimalHeight,
            "Incorrect initial dimensions");
        Require(mode!=native || (!limits.CanReduce && !limits.CanIncrease),"Native AA must remain native");
        var plan=new[]{limits.Scale(100),limits.Scale(limits.CanReduce ? 85 : 115),(limits.MinWidth,limits.MinHeight),
            limits.Scale(limits.CanReduce ? 77 : 125),(limits.MaxWidth,limits.MaxHeight),limits.Scale(100),limits.Scale(100)};
        for(int i=0;i<plan.Length;i++)
        {
            var (width,height)=plan[i];
            Require(live.TrySetRenderSize(width,height),"Valid render size rejected");
            Require(!live.TrySetRenderSize(limits.MinWidth-1,height) &&
                !live.TrySetRenderSize(width,limits.MaxHeight+1) &&
                live.RenderWidth==width && live.RenderHeight==height,"Failed update mutated active dimensions");
            bool cut=i==plan.Length-1;
            if (cut) r.ResetMotionHistory();
            PrepareFrame(w,h);
            var eye=focus+Vector3.Transform(new Vector3(7,17,24),Matrix4x4.CreateRotationY(i*.003f));
            var view=Matrix4x4.CreateLookAt(eye,focus,Vector3.UnitY);
            if (guided) r.RayCamera=(view,projection);
            r.Submit(width,height,view*projection);
            r.PresentScaled(w,h,0,hud:hud,hudRevision:1);
            r.Capture(pixels);
            Require(r.LastNativeStatus==NativePassStatus.Applied && live.Statistics.Evaluations==i+1 &&
                live.Statistics.Resets==(cut ? 2 : 1),$"{mode} frame {i} {width}x{height}: {r.LastNativeStatus}, {live.Statistics}");
            Require(pixels[marker]==255 && pixels[marker+1]==0 && pixels[marker+2]==255,"Resampled HUD");
            Require(pixels.Where((_,j)=>j%1024==0).Distinct().Count()>40,"Empty reconstructed image");
            if (i==1 && (limits.CanReduce || limits.CanIncrease))
            {
                var vectors=new Vector4[width*height];
                r.ReadMotion(vectors);
                Require(vectors.Count(v=>v.W>.5f && float.IsFinite(v.X) && float.IsFinite(v.Y))>width*height/10,
                    "Lost motion history on resolution change");
            }
            if (i==(limits.CanReduce ? 2 : 4) || i==5) Snapshot($"{mode}-{width}x{height}-{i}");
        }
        Console.WriteLine($"{mode} {live.Statistics}");
    }
}

void Lifecycle()
{
    Require(File.Exists(module), "Expected a compiled module");
    bool installed = Enable(module,"Quality",out string reason);
    bool vk=Path.GetFileName(module).Equals(intel ? "ForgeXessVulkan.dll" : "ForgeDlssVulkan.dll",StringComparison.OrdinalIgnoreCase);
    if (!FrameRenderer.Device.Contains(vk ? "/ Vulkan /" : "/ Dx12 /",StringComparison.Ordinal))
    {
        Require(!installed && session == null && !r.TemporalReconstruction, "Unsupported API took ownership");
        Console.WriteLine($"Unsupported backend declined: {reason}");
        return;
    }
    Require(installed && session != null, reason);
    var live = session!;
    if (vk)
    {
        Require(r.VulkanEffect.Reconstruct && r.Dx12Effect.Record==0, "Vulkan recorder missing");
        var other=new FrameRenderer();
        bool occupied = intel
            ? !XessSession.TryEnable(other,module,w,h,XessMode.Quality,out var xe,out _) && xe==null
            : !DlssSession.TryEnable(other,module,project,w,h,DlssMode.Quality,out var dl,out _) && dl==null;
        Require(occupied && other.VulkanEffect.Record==0,"A second Vulkan session took over the device");
        try { FrameRenderer.Shutdown(); throw new Exception("Premature Vulkan shutdown succeeded"); }
        catch (InvalidOperationException e) when (e.Message.Contains("Dispose Vulkan")) { }
    }
    var camera = Matrix4x4.CreateLookAt(new(7,18.3f,24),new(0,1.3f,0),Vector3.UnitY)
        * Matrix4x4.CreateOrthographic(27,27*9f/16,.1f,150);
    void Draw(int width, int height, int sw, int sh, NativePassStatus expected, bool perspective=false)
    {
        if (session is not FsrSession || !perspective) PrepareFrame(width,height);
        r.Submit(sw,sh,camera);
        r.PresentScaled(width,height,0);
        var image=new byte[4*width*height];
        r.Capture(image);
        if (perspective) Require(image.Where((_,i)=>i%256==0).Distinct().Count()>60,"Empty perspective");
        Require(r.LastNativeStatus == expected, $"Unexpected {r.LastNativeStatus}, wanted {expected}");
        Require(r.LastDx12Status==(vk ? Dx12Status.Disabled : (Dx12Status)expected), "Wrong DX12 status");
    }
    if (live is FsrSession unconfigured)
    {
        r.Submit(live.RenderWidth,live.RenderHeight,camera);
        r.PresentScaled(w,h,0);
        r.Capture(pixels);
        Require(r.LastNativeStatus==NativePassStatus.Declined && unconfigured.Statistics.Evaluations==0,
            "Uninitialized camera reached FSR");
        ReconstructionPolicy.CheckFrame(unconfigured);
        if (unconfigured.InterpolationProvider==null)
        {
            bool refused=false;
            try
            {
                unconfigured.SetInterpolationFrame(FsrCamera.Perspective(.1f,150,1),Matrix4x4.Identity,16);
            }
            catch (NotSupportedException) { refused=true; }
            Require(refused,"Standard provider accepted interpolation");
        }
    }
    Draw(w,h,live.RenderWidth,live.RenderHeight,NativePassStatus.Applied);
    Draw(w,h,w,h,NativePassStatus.Declined);
    Require(live.Statistics.Evaluations==1, "Invalid source reached reconstruction");
    Draw(w,h,live.RenderWidth,live.RenderHeight,NativePassStatus.Applied);
    Require(live.Statistics.Resets==2, "Fallback did not invalidate reconstruction history");
    int nextHeight = h==1080 ? 1440 : 1080;
    int nextWidth = nextHeight*16/9;
    Require(Configure(nextWidth,nextHeight,native,out reason), reason);
    Draw(nextWidth,nextHeight,nextWidth,nextHeight,NativePassStatus.Applied);
    Require(live.Statistics.Evaluations==1 && live.Statistics.Resets==1, "No fresh session after resize");
    if (live is FsrSession fsr)
    {
        float fov=2*MathF.Atan(27f*9/32/new Vector3(7,17,24).Length());
        camera=Matrix4x4.CreateLookAt(new(7,18.3f,24),new(0,1.3f,0),Vector3.UnitY)
            * Matrix4x4.CreatePerspectiveFieldOfView(fov,16f/9,.1f,150);
        r.ResetMotionHistory();
        fsr.SetFrame(FsrCamera.Perspective(.1f,150,fov),1000f/60,.25f);
        Draw(nextWidth,nextHeight,nextWidth,nextHeight,NativePassStatus.Applied,true);
        Require(fsr.Statistics.Resets==2 && fsr.Statistics.Evaluations==2, "FSR perspective cut failed");
    }
    live.Dispose();
    Draw(w,h,w,h,NativePassStatus.Disabled);
    Require(!r.TemporalReconstruction, "Effect leaked after shutdown");
    Console.WriteLine($"{provider} fallback, recovery, {native} resize and shutdown passed");
}

void Run(string? mode, bool reversed=false)
{
    string name = (mode ?? "TAA") + (reversed ? "-reversed" : "");
    r.ReversedZ = reversed;
    r.ResetMotionHistory();
    var start = Stopwatch.StartNew();
    if (mode != null)
    {
        string reason;
        if (!(session == null
            ? Enable(module,mode,out reason)
            : Configure(w,h,mode,out reason)))
            throw new Exception($"{name}: {reason}");
    }
    else r.TemporalReconstruction = true;
    double startupMs = start.Elapsed.TotalMilliseconds;
    {
        int sw = session?.RenderWidth ?? w, sh = session?.RenderHeight ?? h;
        int phases = session?.JitterPhases ?? 8;
        Console.WriteLine($"{name} {sw}x{sh} -> {w}x{h}, {phases} phases");
        Require(mode == null || mode == native ? sw == w && sh == h : sw < w && sh < h, "Incorrect dimensions");
        var gpu = new List<double>();
        var screen = new List<double>();
        var last = new byte[pixels.Length];
        double staticChange = 0;
        const int probe = 8;
        int warmup = visual ? 0 : 48, count = visual ? 16 : 64;
        var jitter = new HashSet<Vector2>();
        var focus = new Vector3(0,1.3f,0);
        Matrix4x4 Camera(float angle)
        {
            var eye = focus + Vector3.Transform(new Vector3(7,17,24), Matrix4x4.CreateRotationY(angle));
            var view=Matrix4x4.CreateLookAt(eye,focus,Vector3.UnitY);
            var projection=Matrix4x4.CreateOrthographic(27,27f*h/w,reversed?150:.1f,reversed?.1f:150);
            if (guided) r.RayCamera=(view,projection);
            return view*projection;
        }
        void Frame(float angle, bool capture=true, bool measure=false)
        {
            if (visual) Thread.Sleep(35);
            PrepareFrame(w,h);
            r.Submit(sw,sh,Camera(angle));
            if(rays) Require(FrameRenderer.ActiveRayShadows==r.RayShadows &&
                FrameRenderer.ActiveRayPointShadows==r.RayPointShadows,"Unexpected shadow mode");
            Require(FrameRenderer.ActiveRayIndirect==(r.RayIndirect.Radius>0),"Unexpected indirect mode");
            Require(FrameRenderer.ActiveRayAmbient==(r.RayAmbient.Radius>0),"Unexpected ambient mode");
            if(mirrors) Require(FrameRenderer.ActiveRayReflections==!r.Reflectors.IsEmpty,"Unexpected reflection mode");
            bool timed = !capture && r.TryRequestTiming(91);
            r.PresentScaled(w,h,0,hud:hud,hudRevision:1);
            Require(r.LastNativeStatus == (session == null ? NativePassStatus.Disabled : NativePassStatus.Applied),
                $"{name}: {r.LastNativeStatus} {session?.Statistics}");
            if (timed)
            {
                // Synchronize on the tiny query buffer, never a full image.
                long deadline = Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;
                ulong ticket;
                DirectTiming times;
                while (!FrameRenderer.TryReadTiming(out ticket,out times))
                {
                    if (Stopwatch.GetTimestamp()>deadline) throw new TimeoutException("GPU timestamps");
                    Thread.Yield();
                }
                Require(ticket==91 && times.World>0 && times.Screen>0, "Missing timestamps");
                if (measure) { gpu.Add(times.World+times.Screen); screen.Add(times.Screen); }
            }
            else
            {
                r.Capture(pixels);
                Require(pixels[marker]==255 && pixels[marker+1]==0 && pixels[marker+2]==255,
                    "One-pixel HUD marker filtered");
            }
        }
        for (int i=0;i<phases;i++)
        {
            Frame(0, i == phases-1);
            Require(jitter.Add(r.SampleOffset) && Math.Abs(r.SampleOffset.X)<=.5f &&
                Math.Abs(r.SampleOffset.Y)<=.5f, "Invalid sampling sequence");
        }
        for (int step=0;step<probe;step++)
        {
            pixels.CopyTo(last,0);
            Frame(0);
            long difference=0;
            for (int p=0;p<pixels.Length;p+=4) difference+=Math.Abs(pixels[p+1]-last[p+1]);
            staticChange+=difference/(double)(w*h*probe);
        }
        Snapshot(name);
        Require(staticChange<.5, $"Static jitter regression {staticChange:F4}");
        Require(pixels.Where((_,i)=>i%256==0).Distinct().Count()>60,"Empty or flat scene");
        // The last 16 poses match in both runs, including their velocities.
        for (int i=0;i<warmup+count;i++) Frame((112-warmup-count+i)*.001f, false, !visual && i>=warmup);
        Frame(.112f);
        Snapshot(name+"-move");
        if (session != null)
        {
            var before = session.Statistics;
            Require(before.Evaluations == phases+probe+warmup+count+1 && before.Resets == 1, $"History lost {before}");
            Require(Configure(w,h,mode!,out _) && session.Statistics == before,
                "Reapplying current settings destroyed temporal history");
            r.ResetMotionHistory();
            Frame(-.35f);
            Require(session.Statistics.Resets == 2, "Camera cut did not reset reconstruction");
            if (guided)
            {
                var ready=session.Statistics;
                r.Reflectors=default;
                r.Submit(sw,sh,Camera(.21f));
                r.PresentScaled(w,h,0);
                Require(r.LastNativeStatus==NativePassStatus.Declined && r.TemporalReconstruction && session.Statistics==ready,
                    "No guides must use TAA and leave the module idle");
                r.Capture(pixels);
                r.Reflectors=water;
                Frame(.22f);
                Require(session.Statistics.Resets==3,"Missing reset after losing reflection guides");
            }
        }
        gpu.Sort();
        screen.Sort();
        double? median = gpu.Count == 0 ? null : gpu[gpu.Count/2];
        var runs = new List<object>();
        // Interleave on one device to separate the shadow cost from GPU boost,
        // driver startup and the cost of loading a reconstruction runtime.
        if(pairs || mirrorPairs || ambientPairs || indirectPairs)
        {
            foreach(bool enable in new[]{ false,true, true,false, false,true })
            {
                if(indirectPairs) r.RayIndirect=enable ? new(2.4f,.75f) : default;
                else if(ambientPairs) r.RayAmbient=enable ? new(.85f) : default;
                else if(mirrorPairs) r.Reflectors=enable ? water : default;
                else ShadowMode(enable);
                r.ResetMotionHistory();
                int startIndex=gpu.Count;
                for(int i=0;i<warmup+count;i++)
                    Frame(i*.001f,false,i>=warmup);
                Require(gpu.Count-startIndex==count,"Missing GPU samples in paired comparison");
                var samples=gpu.GetRange(startIndex,count);
                gpu.RemoveRange(startIndex,count);
                screen.RemoveRange(startIndex,count);
                double ms=samples.Order().ElementAt(count/2);
                runs.Add(new { rays=pairs ? enable : rays, reflections=mirrorPairs ? enable : mirrors, ambient=ambientPairs ? enable : ambient,
                    indirect=indirectPairs ? enable : indirect, medianGpuMs=ms, gpuMs=samples });
                Console.WriteLine($"{name} {(indirectPairs ? "indirect" : ambientPairs ? "ambient" : mirrorPairs ? "reflections" : "rays")}={enable} {count} frames, median GPU {ms:F3} ms");
            }
        }
        var report = new { name,sw,sh,phases, startupMs, staticChange, runs, evaluations=session?.Statistics.Evaluations,
            resets=session?.Statistics.Resets, medianGpuMs=median, gpuMs=gpu, screenMs=screen };
        reports.Add(report);
        var timing = median.HasValue ? $" median GPU {median:F3} ms" : "";
        Console.WriteLine($"{name} evaluations={session?.Statistics.Evaluations ?? 0} static change {staticChange:F3} startup {startupMs:F0} ms{timing}");
    }
    if (mode == null) r.TemporalReconstruction = false;
}
