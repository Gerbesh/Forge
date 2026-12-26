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
        using var c=new ReconstructionController(r);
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
            string? library=native?null:Path.Combine(root,method.ToString().ToLowerInvariant(),$"Forge{method}.dll");
            foreach (var preset in native ? new[]{ReconstructionPreset.Native} :
                new[]{ReconstructionPreset.Native,ReconstructionPreset.Quality})
            {
                if (!c.Select(new(method,preset),w,h,library,method==ReconstructionMethod.Dlss ? project : default)
                    || c.LastFrame!=null || c.Active!=method) throw new Exception(c.Reason);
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
        if (c.Select(new(ReconstructionMethod.Fsr),w,h)) throw new Exception("Unexpected module");
        Draw(ReconstructionMethod.Taa,NativePassStatus.Disabled);
        c.Dispose();
        if (r.TemporalReconstruction || r.Dx12Effect.Record!=0) throw new Exception("Controller leaked");
    }

    // This check needs neither an adapter nor a vendor SDK.
    internal static void Check()
    {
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
