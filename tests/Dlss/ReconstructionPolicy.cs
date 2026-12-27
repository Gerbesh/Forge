using Forge;
using System.Numerics;

internal static class ReconstructionPolicy
{
    static void Invalid(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new Exception("Invalid reconstruction settings accepted");
    }

    internal static void CheckFrame(FsrSession session)
    {
        var camera=FsrCamera.Perspective(.1f,150,1);
        Invalid(()=>session.SetFrame(default,16));
        Invalid(()=>session.SetFrame(camera,0));
        Invalid(()=>session.SetFrame(camera,float.NaN));
        Invalid(()=>session.SetFrame(camera,16,1.1f));
    }

    // Exercise all three SDKs on one prepared device, without tearing down the scene.
    internal static void Switch(FrameRenderer r,Guid project,string root,int w,int h)
    {
        var pixels=new byte[w*h*4];
        var camera=Matrix4x4.CreateLookAt(new(7,18.3f,24),new(0,1.3f,0),Vector3.UnitY)
            * Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
        string Module(string id)=>Path.Combine(root,id.ToLowerInvariant(),$"Forge{id}.dll");
        var modules=new ReconstructionModules(Module("Dlss"),project,Module("Xess"),Module("Fsr"));
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var probe=modules.ProbeAsync(w,h);
        int concurrent=0;
        using var c=new ReconstructionController(r);
        c.Select(new(ReconstructionMethod.Taa),w,h);
        while (!probe.IsCompleted)
        {
            r.Submit(w,h,camera);
            r.PresentScaled(w,h,0);
            if (c.LastFrame?.Actual!=ReconstructionMethod.Taa || r.Dx12Effect.Record!=0)
                throw new Exception("Probe took over the live renderer");
            concurrent++;
            Thread.Sleep(15);
        }
        var catalog=probe.GetAwaiter().GetResult();
        Console.WriteLine($"Probed {catalog.Options.Count} modes in {timer.ElapsedMilliseconds} ms alongside {concurrent} frames");
        if (catalog.Options.Count!=19 || catalog.Options.Any(o=>!o.Available) ||
            catalog.Options.DistinctBy(o=>o.Settings).Count()!=19)
            throw new Exception(string.Join(", ",catalog.Options.Where(o=>!o.Available)));
        if (concurrent==0) throw new Exception("Expected frames during discovery");
        foreach (var item in catalog.Options)
        {
            var match=ScaledReconstruction.Choose(catalog,item.Settings.Method,item.RenderWidth,item.RenderHeight);
            if (match.Width!=item.RenderWidth || match.Height!=item.RenderHeight ||
                match.Settings.Method!=item.Settings.Method || !catalog.Supports(match.Settings))
                throw new Exception($"Scale mapping mismatch {item} -> {match}");
        }
        void Draw(ReconstructionMethod actual, NativePassStatus expected, bool wrongSize=false)
        {
            c.SetFrame(FsrCamera.Orthographic(.1f,150,27f*h/w,new Vector3(7,17,24).Length()),1000f/60);
            r.Submit(wrongSize ? w : c.RenderWidth,wrongSize ? h : c.RenderHeight,camera);
            r.PresentScaled(w,h,0);
            r.Capture(pixels);
            if (c.LastFrame!=new ReconstructionFrame(actual,expected))
                throw new Exception($"Requested {c.Requested}, actual {c.LastFrame}");
        }
        foreach (var method in new[]{ReconstructionMethod.Taa,ReconstructionMethod.Dlss,
            ReconstructionMethod.Fsr,ReconstructionMethod.Xess,ReconstructionMethod.Dlss,ReconstructionMethod.Off})
        {
            bool native=method is ReconstructionMethod.Off or ReconstructionMethod.Taa;
            foreach (var item in catalog.Options.Where(o=>o.Settings.Method==method))
            {
                var preset=item.Settings.Preset;
                if (!catalog.Supports(item.Settings) || !modules.Select(c,item.Settings,w,h)
                    || c.LastFrame!=null || c.Active!=method || c.RenderWidth!=item.RenderWidth ||
                    c.RenderHeight!=item.RenderHeight || c.InputRange!=item.InputRange)
                    throw new Exception($"Catalog mismatch {item} {c.Reason}");
                if (method==ReconstructionMethod.Fsr &&
                    (catalog.SupportsFrameGeneration(item.Settings)!=r.Dx12Effect.SupportsPairs ||
                     catalog.SupportsFrameGeneration(item.Settings,true)!=r.Dx12Effect.SupportsDynamicPairs))
                    throw new Exception($"Interpolation catalog mismatch {item}");
                var status=native?NativePassStatus.Disabled:NativePassStatus.Applied;
                Draw(method,status);
                if (preset==ReconstructionPreset.Quality)
                {
                    Invalid(()=>c.Select(new(ReconstructionMethod.Taa,ReconstructionPreset.Performance),w,h));
                    Draw(ReconstructionMethod.Taa,NativePassStatus.Declined,true);
                    Draw(method,status);
                }
                Console.WriteLine($"{method} {preset} {c.RenderWidth}x{c.RenderHeight} {c.LastFrame}");
            }
        }
        // A preloaded generator may be detached, then rebound to a new upstream.
        // Capture without a window must never attempt an extra swap.
        foreach (var method in new[]{ReconstructionMethod.Dlss,ReconstructionMethod.Xess})
        {
            var setting=new ReconstructionSettings(method,ReconstructionPreset.Quality);
            if (!catalog.SupportsFrameGeneration(setting)) continue;
            if (!modules.Select(c,setting,w,h)) throw new Exception(c.Reason);
            r.PresentIntermediates=true;
            var start=System.Diagnostics.Stopwatch.StartNew();
            do
            {
                c.UpdateFrameGeneration(modules);
                if (c.GenerationPreparing) Thread.Sleep(2);
            } while(c.GenerationPreparing && start.Elapsed.TotalSeconds<15);
            if (c.InterpolationProvider==null) throw new Exception($"Failed to attach to {method}: {c.GenerationReason}");
            Draw(method,NativePassStatus.Applied);
            if (r.LastIntermediatePresented) throw new Exception("Extra offscreen swap");
            c.UpdateFrameGeneration(null);
            r.PresentIntermediates=false;
            if (c.InterpolationProvider!=null) throw new Exception("Stale generator");
            Draw(method,NativePassStatus.Applied);
            Console.WriteLine($"Generator attached and detached on {method}");
        }
        if (c.Select(new(ReconstructionMethod.Fsr),w,h)) throw new Exception("Unexpected module");
        Draw(ReconstructionMethod.Taa,NativePassStatus.Disabled);
        c.Dispose();
        if (r.TemporalReconstruction || r.Dx12Effect.Record!=0) throw new Exception("Controller leaked");

        using var asyncControl=new ReconstructionController(r) { BackgroundReconstruction=true };
        int waiting=0;
        void WaitFor(ReconstructionSettings setting)
        {
            timer.Restart();
            bool ready=modules.Select(asyncControl,setting,w,h);
            while (!ready)
            {
                if (!asyncControl.Preparing || asyncControl.Active!=ReconstructionMethod.Taa ||
                    timer.Elapsed.TotalSeconds>45 || r.Dx12Effect.Record!=0)
                    throw new Exception($"Load failed for {setting} {asyncControl.Reason}");
                r.Submit(w,h,camera);
                r.PresentScaled(w,h,0);
                if (asyncControl.LastFrame?.Actual!=ReconstructionMethod.Taa)
                    throw new Exception("Stale provider published while loading");
                waiting++;
                if (asyncControl.PreparationReady) ready=modules.Select(asyncControl,setting,w,h);
                else Thread.Sleep(8);
            }
            if (asyncControl.Preparing || asyncControl.Active!=setting.Method || asyncControl.Requested!=setting)
                throw new Exception($"Stale setting installed instead of {setting}");
            asyncControl.SetFrame(FsrCamera.Orthographic(.1f,150,27f*h/w,30),16);
            r.Submit(asyncControl.RenderWidth,asyncControl.RenderHeight,camera);
            r.PresentScaled(w,h,0);
            r.Capture(pixels);
            if (asyncControl.LastFrame!=new ReconstructionFrame(setting.Method,NativePassStatus.Applied))
                throw new Exception($"Expected {setting}, actual {asyncControl.LastFrame}");
        }

        // Replace a pending provider, then resize and change quality while
        // a native reconfiguration is still outstanding. Only the last wins.
        modules.Select(asyncControl,new(ReconstructionMethod.Fsr),w,h);
        WaitFor(new(ReconstructionMethod.Xess,ReconstructionPreset.UltraQuality));
        modules.Select(asyncControl,new(ReconstructionMethod.Xess),w-32,h-18);
        WaitFor(new(ReconstructionMethod.Xess,ReconstructionPreset.Quality));
        WaitFor(new(ReconstructionMethod.Dlss,ReconstructionPreset.Quality));
        WaitFor(new(ReconstructionMethod.Fsr,ReconstructionPreset.Native));
        WaitFor(new(ReconstructionMethod.Fsr,ReconstructionPreset.Performance));
        asyncControl.Select(new(ReconstructionMethod.Off),w,h);
        timer.Restart();
        while (!asyncControl.PollRetirement())
        {
            if (timer.Elapsed.TotalSeconds>10) throw new TimeoutException("Provider retirement");
            Thread.Sleep(1);
        }
        if (r.TemporalReconstruction || r.Dx12Effect.Record!=0 || waiting==0)
            throw new Exception("Unexpected background session state");
        Console.WriteLine($"Async provider switching passed with {waiting} TAA frames");
    }

    // This check needs neither an adapter nor a vendor SDK.
    static void Preferences(ReconstructionCatalog catalog)
    {
        static void Expect(bool ok)
        {
            if (!ok) throw new Exception("Invalid graphics profile or restore behavior");
        }
        string dir=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        Expect(GraphicsProfile.Read(dir,out _)==GraphicsProfileStatus.Missing && !Directory.Exists(dir));
        try
        {
            var light=new RayLightingSettings(RayShadowMode.Soft,true,true,true);
            var guided=new GraphicsProfile(new(ReconstructionMethod.Dlss) { RayReconstruction=true },light);
            int count=0;
            foreach (var method in Enum.GetValues<ReconstructionMethod>())
            foreach (var preset in Enum.GetValues<ReconstructionPreset>())
            foreach (bool rr in new[]{true,false})
            {
                var value=new GraphicsProfile(new(method,preset) { RayReconstruction=rr },light);
                Expect(value.TrySave(dir)==value.IsValid);
                if (!value.IsValid) continue;
                count++;
                Expect(GraphicsProfile.Read(dir,out var copy)==GraphicsProfileStatus.Loaded && copy==value);
            }
            Expect(count==24 && guided.TrySave(dir));
            string file=Directory.GetFiles(dir).Single();
            Expect(!(guided with { Light=default }).TrySave(dir));
            Expect(!(guided with { Light=light with { Shadows=(RayShadowMode)7 } }).TrySave(dir));
            Expect(!guided.TrySave(file));
            Expect(GraphicsProfile.Read(dir,out var saved)==GraphicsProfileStatus.Loaded && saved==guided);
            var taa=new ReconstructionSettings(ReconstructionMethod.Taa);
            Expect(saved.Resolve(catalog,false,true,true)==new GraphicsProfile(taa,default));
            Expect(saved.Resolve(catalog,true,true,true)==new GraphicsProfile(taa,light));
            Expect(saved.Resolve(catalog,true,false,true)==new GraphicsProfile(taa,light with { Reflections=false }));
            Expect(default(GraphicsProfile).Resolve(catalog,false,false,false)==default);
            string valid=File.ReadAllText(file);
            foreach (var bad in new[]{"","null","{}",valid[..^1],valid.Replace("Dlss","Other"),
                valid.Replace("Native","UltraQuality"),valid.Replace("\"Soft\"","16"),
                valid.Replace("{","{\"Library\":\"foreign.dll\","),
                valid.Replace("{","{\"Method\":\"Dlss\","),valid+new string(' ',4096)})
            {
                File.WriteAllText(file,bad);
                Expect(GraphicsProfile.Read(dir,out _)==GraphicsProfileStatus.Invalid);
            }
            Expect(guided.TrySave(dir) && File.ReadAllText(file)==valid);
            var pair=guided with { FrameGeneration=true };
            Expect(!(pair with { Mode=taa }).TrySave(dir));
            Expect(pair.TrySave(dir) && File.ReadAllText(file)==valid);
            Expect(GraphicsProfile.Read(dir,out var paired)==GraphicsProfileStatus.Loaded && paired==pair);
            Expect(paired.Resolve(catalog,true,true)==new GraphicsProfile(taa,light));
            string v2=Directory.GetFiles(dir).Single(f=>f!=file);
            File.WriteAllText(v2,valid);
            Expect(GraphicsProfile.Read(dir,out _)==GraphicsProfileStatus.Invalid);
            Expect(new GraphicsProfile(taa,light).TrySave(dir) && File.ReadAllText(file)==valid);
            Expect(GraphicsProfile.Read(dir,out var disabled)==GraphicsProfileStatus.Loaded && disabled==new GraphicsProfile(taa,light));
            string previous=File.ReadAllText(v2);
            var lowLatency=guided with { Reflex=ReflexMode.Boost };
            Expect(!(pair with { Reflex=ReflexMode.On }).TrySave(dir));
            Expect(!(lowLatency with { Reflex=(ReflexMode)9 }).TrySave(dir));
            Expect(lowLatency.TrySave(dir) && File.ReadAllText(v2)==previous && File.ReadAllText(file)==valid);
            Expect(GraphicsProfile.Read(dir,out var boost)==GraphicsProfileStatus.Loaded && boost==lowLatency);
            Expect(boost.Resolve(catalog,true,true)==(disabled with { Reflex=ReflexMode.Boost }));
            string v3=Directory.GetFiles(dir).Single(f=>f!=file && f!=v2);
            File.WriteAllText(v3,previous);
            Expect(GraphicsProfile.Read(dir,out _)==GraphicsProfileStatus.Invalid);
            Expect(pair.TrySave(dir) && GraphicsProfile.Read(dir,out var again)==GraphicsProfileStatus.Loaded && again==pair);
            Expect(File.ReadAllText(v2)==previous && File.ReadAllText(file)==valid);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                foreach (string file in Directory.GetFiles(dir)) File.Delete(file);
                Directory.Delete(dir);
            }
        }
    }

    internal static void Check()
    {
        foreach (var modes in new[]{Enum.GetNames<DlssMode>(),Enum.GetNames<XessMode>(),Enum.GetNames<FsrMode>()})
            if (!modes.Skip(1).SequenceEqual(Enum.GetNames<ReconstructionPreset>()[1..modes.Length]))
                throw new Exception("Preset order must match the native mode IDs");
        foreach (var method in Enum.GetValues<ReconstructionMethod>())
        {
            var ordinary=new ReconstructionSettings(method);
            var guided=ordinary with { RayReconstruction=true };
            if (guided==ordinary || guided.IsValid!=(method==ReconstructionMethod.Dlss))
                throw new Exception("Guided settings must select a distinct NVIDIA feature");
        }
        Invalid(()=>new ReconstructionModules("relative.dll",Guid.NewGuid()));
        Invalid(()=>new ReconstructionModules(Path.GetFullPath("local.dll")));
        var absent=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".dll");
        var modules=new ReconstructionModules(xess:absent);
        Invalid(()=>modules.Probe(0,1080));
        if (!modules.ProbeAsync(1920,1080,cancellationToken:new(true)).IsCanceled)
            throw new Exception("Pre-canceled catalog started loading");
        var extended=modules.ProbeWithRayReconstructionAsync(1920,1080,true).GetAwaiter().GetResult();
        var guidedModes=extended.Options.Where(o=>o.Settings.RayReconstruction).ToArray();
        if (extended.Options.Count!=24 || guidedModes.Length!=5 || guidedModes.Any(o=>
            o.Available || o.Settings.Method!=ReconstructionMethod.Dlss || o.Reason.Length==0 ||
            o.RenderWidth!=0 || o.RenderHeight!=0 || extended.Supports(o.Settings)))
            throw new Exception("Unavailable guided settings advertised to the host");
        var catalog=modules.Probe(1920,1080,true);
        Preferences(catalog);
        if (extended.Options.Any(o=>extended.SupportsFrameGeneration(o.Settings) ||
                                    extended.SupportsFrameGeneration(o.Settings,true)))
            throw new Exception("Missing generator advertised by catalog");
        Invalid(()=>ScaledReconstruction.Choose(catalog,ReconstructionMethod.Dlss,1921,1080));
        foreach (var method in new[]{ReconstructionMethod.Fsr,ReconstructionMethod.Dlss,ReconstructionMethod.Xess})
            if (ScaledReconstruction.Choose(catalog,method,1280,720)!=new ReconstructionSize(new(ReconstructionMethod.Taa),1280,720))
                throw new Exception("Missing module must preserve the requested source dimensions");
        if (!catalog.ReversedZ || catalog.OutputWidth!=1920 || catalog.OutputHeight!=1080 ||
            catalog.Options.Count!=19 || catalog.Options.Count(o=>o.Available)!=2 ||
            !catalog.Supports(new(ReconstructionMethod.Taa)) || !catalog.Supports(new(ReconstructionMethod.Off)) ||
            catalog.Supports(new(ReconstructionMethod.Fsr)) ||
            catalog.Options.Count(o=>o.Availability==ReconstructionAvailability.Missing)!=7 ||
            catalog.Options.Count(o=>o.Availability==ReconstructionAvailability.NotConfigured)!=10 ||
            catalog.Options.Any(o=>!o.Available && (o.RenderWidth!=0 || o.RenderHeight!=0 || o.Reason=="")))
            throw new Exception("Unavailable modules must not advertise fallback as native support");
        Invalid(()=>FsrCamera.Perspective(-1,150,1));
        Invalid(()=>FsrCamera.Perspective(1,1,1));
        Invalid(()=>FsrCamera.Perspective(.1f,150,MathF.PI));
        Invalid(()=>FsrCamera.Perspective(.1f,150,1,float.NaN));
        Invalid(()=>FsrCamera.Orthographic(.1f,150,0,30));
        Invalid(()=>FsrCamera.Orthographic(.1f,150,27,float.PositiveInfinity));

        var view = new FrameRenderer { TemporalReconstruction = true, TemporalCycles = 2 };
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "absent.dll");
        var project = Guid.NewGuid();
        foreach (var mode in Enum.GetValues<FsrMode>())
            if (FsrSession.TryEnable(view,path,1920,1080,mode,out var fsr,out var reason) ||
                fsr != null || string.IsNullOrEmpty(reason))
                throw new Exception($"Missing FSR module accepted for {mode}");
        foreach (var mode in Enum.GetValues<XessMode>())
            if (XessSession.TryEnable(view,path,1920,1080,mode,out var xe,out var reason) ||
                xe != null || string.IsNullOrEmpty(reason))
                throw new Exception($"Missing XeSS module accepted for {mode}");
        foreach (var mode in Enum.GetValues<DlssMode>())
            if (DlssSession.TryEnable(view,path,project,2560,1440,mode,out var nv,out var reason) ||
                nv != null || string.IsNullOrEmpty(reason))
                throw new Exception($"Missing DLSS module accepted for {mode}");
        if (DlssSession.TryEnableRayReconstruction(view,path,project,1920,1080,DlssMode.Quality,out var rr,out var why)
            || rr!=null || string.IsNullOrEmpty(why) || view.Dx12Effect.Record!=0)
            throw new Exception("Missing DLSS ray reconstruction module altered the live renderer");
        Invalid(()=>DlssSession.TryEnable(view,path,Guid.Empty,1920,1080,DlssMode.Dlaa,out _,out _));
        Invalid(()=>XessSession.TryEnable(view,"relative.dll",1920,1080,XessMode.NativeAA,out _,out _));
        Invalid(()=>XessSession.TryEnable(view,path,0,1080,XessMode.NativeAA,out _,out _));
        Invalid(()=>DlssSession.TryEnable(view,path,project,8192,8192,DlssMode.Quality,out _,out _));
        Invalid(()=>XessSession.TryEnable(view,path,1920,1080,(XessMode)17,out _,out _));
        if (view.Dx12Effect.Record!=0 || !view.TemporalReconstruction || view.TemporalCycles!=2)
            throw new Exception("Fallback changed renderer state");
        using (var control=new ReconstructionController(view))
        {
            Invalid(()=>control.Select(new(ReconstructionMethod.Taa,ReconstructionPreset.Balanced),1920,1080));
            Invalid(()=>control.Select(new(ReconstructionMethod.Dlss),1920,1080,path));
            Invalid(()=>control.Select(new(ReconstructionMethod.Fsr,ReconstructionPreset.UltraQuality),1920,1080,path));
            Invalid(()=>control.Select(new(ReconstructionMethod.Xess),1920,1080,"relative.dll"));
            Invalid(()=>control.Select(new(ReconstructionMethod.Off),8192,8192));
            if (control.Select(new(ReconstructionMethod.Fsr),1920,1080,path) ||
                control.Active!=ReconstructionMethod.Taa || control.ModulePresent!=false ||
                control.Reason=="" || control.RenderWidth!=1920 || control.LastFrame!=null)
                throw new Exception("Unavailable module took ownership");
            if (!control.Select(new(ReconstructionMethod.Off),1920,1080) || view.TemporalReconstruction)
                throw new Exception("Failed to turn off TAA");
        }
        if (!view.TemporalReconstruction) throw new Exception("Lost original TAA setting");
        Console.WriteLine("Reconstruction configuration and missing-module fallback passed");
    }
}
