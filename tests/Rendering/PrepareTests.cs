using Forge;
using System.Numerics;

internal static class PrepareTests
{
    const string Grade="return vec3f(.68,.24,.05);";
    const string Pixel="return vec4f(0.,1.,0.,1.);";
    const string Filter="return a.rgb;";

    public static void Check()
    {
        static void Expect(WarmupPipelines expected)
        {
            if(FrameRenderer.Preparation!=PreparationStage.Idle)
                throw new Exception("Stale preparation phase after device initialization");
            var actual=FrameRenderer.CachedPipelines;
            if(actual!=expected)throw new Exception($"Cached pipelines {actual}, expected {expected}");
        }
        Expect(WarmupPipelines.None);
        try
        {
            FrameRenderer.Prepare((WarmupPipelines)4096);
            throw new Exception("Unknown warmup bit accepted");
        }
        catch(InvalidOperationException failure) when(failure.Message.Contains("mask")) { }
        try
        {
            FrameRenderer.Prepare(WarmupPipelines.Temporal,grade:"return broken_grade;");
            throw new Exception("Broken grade installed");
        }
        catch(InvalidOperationException failure) when(failure.Message.Contains("broken_grade")) { }
        Expect(WarmupPipelines.None);
        try
        {
            FrameRenderer.Prepare(grade:new string('A',16385));
            throw new Exception("Oversized grade accepted");
        }
        catch(ArgumentOutOfRangeException) { }
        try
        {
            FrameRenderer.Prepare(pixelShader:"return missing_name;");
            throw new Exception("Broken shader installed");
        }
        catch(InvalidOperationException failure) when(failure.Message.Contains("missing_name")) { }

        try
        {
            FrameRenderer.Prepare(WarmupPipelines.None,Grade,Pixel,new string('X',32769));
            throw new Exception("Oversized screen filter accepted");
        }
        catch(ArgumentOutOfRangeException) { }
        try
        {
            FrameRenderer.Prepare(WarmupPipelines.None,Grade,Pixel,"return invalid_filter;");
            throw new Exception("Broken screen filter installed");
        }
        catch(InvalidOperationException failure) when(failure.Message.Contains("invalid_filter")) { }
        Expect(WarmupPipelines.None);

        const WarmupPipelines selected=WarmupPipelines.ForwardMotion|WarmupPipelines.ForwardMotionReversed|
            WarmupPipelines.Temporal|WarmupPipelines.Spatial|WarmupPipelines.MaterialMipmaps;
        var first=Task.Run(()=>FrameRenderer.Prepare(selected,Grade,Pixel,Filter));
        var second=Task.Run(()=>FrameRenderer.Prepare(selected,Grade,Pixel,Filter));
        while(!Task.WaitAll([first,second],5))
            if(!Enum.IsDefined(FrameRenderer.Preparation))
                throw new Exception("Unknown preparation phase");
        if(first.Result==second.Result)throw new Exception("Concurrent startup installed the wrong number of devices");
        Expect(selected);
        string published=FrameRenderer.Device;
        if(string.IsNullOrEmpty(published) || published=="Not initialized" ||
            Task.Run(()=>FrameRenderer.Device).Result!=published)
            throw new Exception($"Host cannot see the background device: {published}");

        var backend=FrameRenderer.Backend;
        if(backend==GraphicsBackend.None || !published.Contains($" / {backend} / ") ||
            Task.Run(()=>FrameRenderer.Backend).Result!=backend)
            throw new Exception($"Incorrect device backend {backend} for {published}");

        var r=new FrameRenderer{Grade=Grade};
        var camera=Matrix4x4.CreateOrthographic(16,9,.5f,25);
        var quad=OverlayQuad.World(9,new(0,0,-2),new(2,0,0),new(0,2,0),Vector4.Zero,depthBias:-1);
        foreach(var (w,h) in new[]{ (1920,1080),(2560,1440),(1920,1080) })
        {
            r.Submit(w,h,camera);
            // Neither another application's settings nor a second start
            // request may invalidate a frame already submitted by the owner.
            if(FrameRenderer.Prepare("return vec3f(0.);"))throw new Exception("Replaced a live renderer");
            if(FrameRenderer.Prepare(WarmupPipelines.Deferred))throw new Exception("Prepared over an active frame");
            r.Present(0,quads:[quad],pixelShader:Pixel);
            var expected=new byte[w*h*4];
            r.Capture(expected);
            int i=4*(w*(h/2)+w/2);
            if(expected[i]!=0 || expected[i+1]!=255 || expected[i+2]!=0 || expected[2]<160 || expected[0]>110)
                throw new Exception($"Missing prepared shaders at {w}x{h}: {expected[2]} {expected[0]} {expected[i+1]}");
            r.Submit(w,h,camera);
            try
            {
                r.Present(0,pixelShader:"return missing_name;");
                throw new Exception("Invalid compositor accepted");
            }
            catch(InvalidOperationException failure) when(failure.Message.Contains("missing_name")) { }
            r.Present(0,quads:[quad],pixelShader:Pixel);
            var now=new byte[expected.Length];
            r.Capture(now);
            if(!expected.AsSpan().SequenceEqual(now))throw new Exception("Failed reload destroyed prepared state");
            // The compiled filter survives resizing. Bind a new foreground
            // and new parameters every time, then return to unfiltered frames.
            var front=new byte[expected.Length];
            front[2]=front[3]=255;
            r.Submit(w,h,camera);
            r.Present(0,pixelShader:Pixel,filterShader:Filter,foreground:front,
                parameters:[new(0,0,1,1),default,default,default]);
            r.Capture(now);
            if(now[2]!=255 || now[0]!=0 || now[i]!=255 || now[i+1]!=0)
                throw new Exception("Prepared filter or foreground did not survive resize");
            if(w==2560)
            {
                r.Submit(w,h,camera);
                try
                {
                    r.Present(0,pixelShader:Pixel,filterShader:"return bad_reload;",foreground:front,
                        parameters:[default,default,default,default]);
                    throw new Exception("Invalid filter reload accepted");
                }
                catch(InvalidOperationException failure) when(failure.Message.Contains("bad_reload")) { }
                r.Present(0,pixelShader:Pixel,filterShader:Filter,foreground:front,
                    parameters:[new(0,0,1,1),default,default,default]);
                r.Capture(expected);
                if(!now.AsSpan().SequenceEqual(expected))throw new Exception("Filter reload corrupted pending frame");
                r.Submit(w,h,camera);
                r.Present(0,pixelShader:Pixel,filterShader:"return b.rgb;",foreground:front,
                    parameters:[new(0,0,1,1),new(1,0,0,1),default,default]);
                r.Capture(now);
                if(now[i]!=0 || now[i+2]!=255)throw new Exception("Stale filter after replacement");
            }
            foreach(bool taa in new[]{true,false,true})
            {
                r.TemporalReconstruction=r.DebugTemporal=taa;
                r.Submit(w*67/100,h*67/100,camera);
                r.PresentScaled(w,h,0,pixelShader:Pixel);
                r.Capture(now);
                if(taa && (now[i]!=0 || now[i+1]!=0 || now[i+2]!=255))
                    throw new Exception("Warmup or a previous view leaked temporal history");
                Expect(selected);
            }
            r.TemporalReconstruction=r.DebugTemporal=false;
        }
        if(FrameRenderer.Device!=published)throw new Exception("Device changed after first draw");
        Task.Run(FrameRenderer.Shutdown).GetAwaiter().GetResult();
        if(FrameRenderer.Device!="Not initialized" || FrameRenderer.Backend!=GraphicsBackend.None)
            throw new Exception("Device survived worker shutdown");
        Expect(WarmupPipelines.None);
        const WarmupPipelines deferred=WarmupPipelines.DeferredMotion|WarmupPipelines.DeferredMotionReversed|
            WarmupPipelines.Deferred|WarmupPipelines.Particles;
        if(!FrameRenderer.Prepare(deferred|WarmupPipelines.Culling))throw new Exception("Cold deferred preparation failed");
        var warmed=deferred|(FrameRenderer.CachedPipelines&WarmupPipelines.Culling);
        Expect(warmed);
        var lazy=new FrameRenderer{TemporalReconstruction=true,DeferredLighting=true,GpuCulling=true};
        lazy.SetScene([new(new(-1,-1,-5),Vector3.UnitZ,Vector3.One,1),
            new(new(1,-1,-5),Vector3.UnitZ,Vector3.One,1), new(new(0,1,-5),Vector3.UnitZ,Vector3.One,1)]);
        lazy.Submit(1920,1080,camera);
        lazy.Present(0);
        if((FrameRenderer.LastVisibility.State==CullingState.Active)!=warmed.HasFlag(WarmupPipelines.Culling))
            throw new Exception("Cold culling selection differs from the active adapter path");
        Expect(warmed|WarmupPipelines.Temporal);
        lazy.TemporalReconstruction=false;
        lazy.Submit(1920,1080,camera);
        lazy.PresentScaled(2560,1440,0);
        Expect(warmed|WarmupPipelines.Temporal|WarmupPipelines.Spatial);
        Console.WriteLine("Cold initialization, retry, concurrent preparation, resize and reload passed");
    }
}
