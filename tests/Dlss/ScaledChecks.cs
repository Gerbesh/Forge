using Forge;
using System.Diagnostics;
using System.Numerics;

internal static class ScaledChecks
{
    internal static void Guided(FrameRenderer renderer,Guid project,string library,int w,int h,bool available)
    {
        var modules=new ReconstructionModules(library,project);
        using var view=new ScaledReconstruction(renderer,modules){RayReconstruction=true};
        var pixels=new byte[w*h*4];
        int frames=0,applied=0;
        var water=renderer.Reflectors;
        if(water.IsEmpty)throw new ArgumentException("Supply --reflections to the guided scale test");
        void Settle(int scale,bool dynamic=false,bool retain=false,bool uninterrupted=false)
        {
            bool requested=view.RayReconstruction &&
                (!renderer.Reflectors.IsEmpty || renderer.RayIndirect.Radius>0);
            bool guided=available && requested;
            var watch=Stopwatch.StartNew();
            for(int fresh=0;fresh<4;)
            {
                if(watch.Elapsed.TotalSeconds>60)throw new TimeoutException("Guided switch");
                var previous=view.Current.Settings;
                var input=view.Begin(ReconstructionMethod.Dlss,w,h,w*scale/100,h*scale/100,dynamic);
                if(uninterrupted && (view.Preparing || input.Settings!=previous))
                    throw new Exception("Unavailable ray feature interrupted ordinary DLSS");
                if(retain && (view.Preparing || input.Settings!=previous ||
                    (input.Width,input.Height)!=(w*scale/100,h*scale/100)))
                    throw new Exception($"Recreated an in-range feature at {scale}%");
                var camera=Matrix4x4.CreateLookAt(new(7+.01f*frames++,18.3f,24),new(0,1.3f,0),Vector3.UnitY);
                var lens=Matrix4x4.CreateOrthographic(27,27f*h/w,renderer.ReversedZ ? 150 : .1f,renderer.ReversedZ ? .1f : 150);
                renderer.RayCamera=(camera,lens);
                renderer.Submit(input.Width,input.Height,camera*lens);
                renderer.PresentScaled(w,h,0);
                renderer.Capture(pixels);
                if(view.Preparing)
                {
                    if(fresh!=0 || input.Settings.Method!=ReconstructionMethod.Taa)throw new Exception("Repeated feature preparation");
                    Thread.Sleep(5);
                    continue;
                }
                if(view.LastFrame!=new ReconstructionFrame(ReconstructionMethod.Dlss,NativePassStatus.Applied) ||
                   input.Settings.RayReconstruction!=guided || renderer.UsesRayGuides!=guided ||
                   (view.RayFallbackReason.Length!=0)!=(requested&&!available) ||
                   FrameRenderer.ActiveRayReflections!=!renderer.Reflectors.IsEmpty ||
                   FrameRenderer.ActiveRayIndirect!=(renderer.RayIndirect.Radius>0) ||
                   view.InputRange?.Contains(input.Width,input.Height)!=true ||
                   (input.Settings.Preset==ReconstructionPreset.Native)!=(scale==100 && !dynamic))
                    throw new Exception($"Guided switch {input} {view.LastFrame} {view.Reason} {view.RayFallbackReason}");
                if(fresh==0)
                    Console.WriteLine($"First applied {input.Settings.Preset} guided={guided} after {watch.Elapsed.TotalMilliseconds:F1} ms");
                applied++;
                fresh++;
            }
        }
        renderer.Reflectors=default;
        renderer.RayIndirect=new(2.4f);
        bool missing=!available && !File.Exists(Path.Combine(Path.GetDirectoryName(library)!,"nvngx_dlssd.dll"));
        if(missing)
        {
            view.RayReconstruction=false;
            Settle(67);
            view.RayReconstruction=true;
        }
        Settle(67,uninterrupted:missing);
        Settle(100);
        renderer.ReversedZ=true;
        Settle(67);
        renderer.Reflectors=water;
        Settle(67);
        renderer.RayIndirect=default;
        Settle(50);
        Settle(67,true);
        if(view.InputRange is { } range && range.Contains(w/2,h/2) && range.Contains(w,h))
        {
            Settle(50,true,true);
            Settle(100,true,true);
            Settle(67,true,true);
        }
        Settle(67);
        view.RayReconstruction=false;
        Settle(67);
        view.RayReconstruction=true;
        Settle(67,uninterrupted:missing);
        renderer.Reflectors=default;
        Settle(67);
        Console.WriteLine($"Guided support {available}, {applied} applied frames in {frames} presentations, {w}x{h}");
    }

    internal static void Run(FrameRenderer renderer, Guid project, string root,int w,int h)
    {
        static void Check(bool ok,string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
        string Module(string id)=>Path.Combine(root,id.ToLowerInvariant(),$"Forge{id}.dll");
        var modules=new ReconstructionModules(Module("Dlss"),project,Module("Xess"),Module("Fsr"));
        using var view=new ScaledReconstruction(renderer,modules);
        int frame=0,applied=0;
        var pixels=new byte[2560*1440*4];
        bool Draw(ReconstructionMethod method,int scale,bool auto=false)
        {
            int x=w*scale/100,y=h*scale/100;
            var input=view.Begin(method,w,h,x,y,auto);
            bool external=method is not (ReconstructionMethod.Taa or ReconstructionMethod.Off);
            var active=view.Preparing ? ReconstructionMethod.Taa : method;
            Check(input.Settings.Method==active,$"Requested {method}, got {input} {view.Reason}");
            Check((input.Width,input.Height)==(x,y),$"{method} {w} {scale}% chose {input}");
            if (!view.Preparing && external)
            {
                Check((input.Settings.Preset==ReconstructionPreset.Native)==(!auto && scale==100),"Wrong AA mode");
                Check(view.InputRange?.Contains(x,y)==true,"Outside device limits");
            }
            float offset=.01f*frame++;
            var camera=Matrix4x4.CreateLookAt(new(7+offset,18.3f,24),new(offset,1.3f,0),Vector3.UnitY)
                * Matrix4x4.CreateOrthographic(27,27f*h/w,renderer.ReversedZ ? 150 : .1f,renderer.ReversedZ ? .1f : 150);
            view.SetFrame(FsrCamera.Orthographic(.1f,150,27f*h/w,new Vector3(7,17,24).Length()),16);
            renderer.Submit(x,y,camera);
            renderer.PresentScaled(w,h,0);
            renderer.Capture(pixels.AsSpan(0,w*h*4));
            var status=external && !view.Preparing ? NativePassStatus.Applied : NativePassStatus.Disabled;
            Check(view.LastFrame==new ReconstructionFrame(active,status),$"Declined {input}: {view.LastFrame}");
            if (status==NativePassStatus.Applied) applied++;
            return !view.Preparing;
        }

        void Settle(ReconstructionMethod method,int scale,bool auto=false)
        {
            var watch=Stopwatch.StartNew();
            while (!Draw(method,scale,auto))
            {
                Check(watch.Elapsed.TotalSeconds<60,"View did not finish loading");
                Thread.Sleep(5);
            }
        }

        Draw(ReconstructionMethod.Dlss,85);
        Draw(ReconstructionMethod.Off,100);
        foreach (var method in new[]{ReconstructionMethod.Dlss,ReconstructionMethod.Fsr,ReconstructionMethod.Xess})
        {
            foreach (int percent in new[]{50,67,77,85,100}) Settle(method,percent);
            Settle(method,100,true);
            var selected=view.Current.Settings;
            foreach (int percent in new[]{85,77,67,77,85,100})
                Check(Draw(method,percent,true) && view.Current.Settings==selected,"Adaptive step recreated the feature");
            Console.WriteLine($"{method} manual and dynamic, {selected.Preset} {view.InputRange}");
        }
        Draw(ReconstructionMethod.Fsr,67);
        Draw(ReconstructionMethod.Xess,50);
        Draw(ReconstructionMethod.Taa,85);
        Settle(ReconstructionMethod.Dlss,77);
        renderer.ReversedZ=true;
        Settle(ReconstructionMethod.Dlss,85);
        Check(renderer.ReversedZ && view.Current.Settings.Method==ReconstructionMethod.Dlss,"Depth mode changed");
        h=h==1080 ? 1440 : 1080;
        w=h*16/9;
        Settle(ReconstructionMethod.Fsr,85);
        Check(view.InputRange?.MaxWidth==w,"Used stale dimensions");
        view.Dispose();
        Check(renderer.Dx12Effect.Record==0 && !renderer.TemporalReconstruction &&
            !renderer.DynamicTemporalResolution,"Leaked host state");

        using var missing=new ScaledReconstruction(renderer,new());
        var wait=Stopwatch.StartNew();
        do
        {
            var result=missing.Begin(ReconstructionMethod.Dlss,w,h,w/2,h/2);
            Check(result==new ReconstructionSize(new(ReconstructionMethod.Taa),w/2,h/2),"Invalid fallback");
            Check(wait.Elapsed.TotalSeconds<5,"Unavailable method never settled");
            Thread.Sleep(1);
        } while (missing.Preparing);
        Check(missing.Reason.Length!=0,"Missing fallback reason");
        missing.Dispose();
        var unavailable=new ReconstructionModules().Probe(w,h,true);
        using var filtered=new ScaledReconstruction(renderer,modules);
        var fallback=filtered.Begin(ReconstructionMethod.Fsr,w,h,w/2,h/2,catalog:unavailable);
        Check(!filtered.Preparing && fallback.Settings.Method==ReconstructionMethod.Taa &&
            filtered.Reason.Length!=0,"Explicit catalog ignored");
        renderer.ReversedZ=false;
        filtered.Begin(ReconstructionMethod.Fsr,w,h,w/2,h/2,catalog:unavailable);
        Check(filtered.Preparing,"Stale catalog prevented a fresh load");
        Console.WriteLine($"Verified {applied} SDK evaluations in {frame} presentations including resize and reverse depth");
    }
}
