using Forge;
using System.Diagnostics;
using System.Numerics;

// Real NGX or XeSS on a compatible device. Keep presenting while the SDK
// probes the hardware. A worker that holds the renderer lock fails this test.
internal static class ReconstructionSwitchChecks
{
    internal static void Run(FrameRenderer renderer, Guid project, string module, int w, int h, bool guided, bool intel, GraphicsBackend api)
    {
        if (FrameRenderer.Backend!=api)
            throw new Exception($"Test requires a real {api} device");
        bool vk=api==GraphicsBackend.Vulkan;
        var vendor = intel ? ReconstructionMethod.Xess : ReconstructionMethod.Dlss;
        var modules = intel ? new ReconstructionModules(xess:module) : new ReconstructionModules(module,project);
        var focus = new Vector3(0,1.3f,0);
        var offset = new Vector3(7,17,24);
        var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY,offset));
        var up = Vector3.Normalize(Vector3.Cross(offset,right));
        var view = Matrix4x4.CreateLookAt(focus+offset,focus,Vector3.UnitY);
        var lens = Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
        if (guided) renderer.RayCamera=(view,lens);
        var pixels = new byte[w*h*4];
        var hud = new byte[pixels.Length];
        for (int i=0;i<32;i++) hud[i*4+1]=hud[i*4+3]=255;
        void Draw(int width,int height,int index,bool marked)
        {
            float x=index%7*.025f;
            var plane=OverlayQuad.World(0,focus+offset*.7f+right*x,right*2,-up*2,new(.8f,0,.8f,1))
                .TrackTranslation(focus+offset*.7f+right*(x-.025f),.5f,1);
            renderer.Submit(width,height,view*lens);
            renderer.PresentScaled(w,h,0,hud:hud,hudRevision:1,
                quads:marked ? [plane] : [],pixelShader:"return a;");
            renderer.Capture(pixels);
            if (pixels[0]!=0 || pixels[1]!=255 || pixels[2]!=0)
                throw new Exception($"{api} HUD at {width}x{height}, step {index}, marked={marked}, " +
                    $"{renderer.LastNativeStatus}: BGRA {Convert.ToHexString(pixels.AsSpan(0,16))}");
            int mid=(w*(h/2)+w/2)*4;
            if (marked && (pixels[mid]<160 || pixels[mid+1]>45 || pixels[mid+2]<160))
                throw new Exception($"Missing tracked world plane at {index}");
        }

        renderer.TemporalReconstruction=true;
        Draw(w,h,0,false);
        var timer=Stopwatch.StartNew();
        var probe=modules.ProbeWithRayReconstructionAsync(w,h);
        int concurrent=0;
        while (!probe.IsCompleted)
        {
            Draw(w,h,concurrent++,false);
            if (renderer.LastNativeStatus!=NativePassStatus.Disabled) throw new Exception("Probe leaked");
            if (timer.Elapsed.TotalSeconds>60) throw new TimeoutException($"{api} catalog");
        }
        var catalog=probe.GetAwaiter().GetResult();
        var options=catalog.Options.Where(o=>o.Settings.Method==vendor && o.Available).ToArray();
        if (options.Count(o=>!o.Settings.RayReconstruction)!=(intel?7:5) ||
            options.Count(o=>o.Settings.RayReconstruction)!=(guided?5:0) || concurrent<2)
            throw new Exception($"Probed {options.Length} {vendor} presets during {concurrent} built-in frames");
        Console.WriteLine($"{api} catalog: {options.Length} {vendor} modes, {concurrent} concurrent frames, {timer.ElapsedMilliseconds} ms");
        renderer.TemporalReconstruction=false;
        // A camera mode change can flip depth while the previous Native AA
        // frame is still using the same output, then immediately return to SR.
        (int Percent,bool Reverse)[] switches = intel
            ? [(67,false),(58,false),(77,false),(100,false),(100,true),(100,false),
               (67,true),(67,false),(100,false),(100,true),(100,false),(67,false),(0,false)]
            : [(67,false),(58,false),(77,false),(100,false),(67,false),(0,false)];
        int applied=0, preparing=0;
        using (var scale = new ScaledReconstruction(renderer,modules) { RayReconstruction=guided })
        {
            foreach (var (percent,reverse) in switches)
            {
                renderer.ReversedZ=reverse;
                lens=Matrix4x4.CreateOrthographic(27,27f*h/w,reverse?150:.1f,reverse?.1f:150);
                bool off=percent==0;
                var method=off ? ReconstructionMethod.Off : vendor;
                int sw=off?w:w*percent/100, sh=off?h:h*percent/100;
                Console.WriteLine($"{api} switch: {method} {sw}x{sh}, reverse Z {reverse}");
                timer.Restart();
                for(int i=0;i<12;)
                {
                    if (timer.Elapsed.TotalSeconds>60) throw new TimeoutException($"{api} settings");
                    var input=scale.Begin(method,w,h,sw,sh,!off && percent!=100);
                    if (input.Width!=sw || input.Height!=sh) throw new Exception($"Unexpected input: {input}");
                    Draw(sw,sh,i,!off && !scale.Preparing && i is >=1 and <=8);
                    if (scale.Preparing)
                    {
                        if (scale.LastFrame!=new ReconstructionFrame(ReconstructionMethod.Taa,NativePassStatus.Disabled))
                            throw new Exception("Loading lost TAA");
                        preparing++;
                        continue;
                    }
                    if (renderer.UsesRayGuides!=(guided && !off) ||
                        scale.LastFrame!=new ReconstructionFrame(method,off ? NativePassStatus.Disabled : NativePassStatus.Applied))
                        throw new Exception($"{percent}% {scale.Reason} {scale.LastFrame}");
                    if (!off) applied++;
                    i++;
                }
            }
        }
        if (renderer.VulkanEffect.Record!=0 || renderer.Dx12Effect.Record!=0 || renderer.TemporalReconstruction || preparing==0 || applied!=12*(switches.Length-1))
            throw new Exception("Activation or teardown failed");
        // Leave evaluations in flight, request a preset change and immediately
        // close the host. A retired feature must drain the GPU fences, even
        // when there is no subsequent frame to poll PreparationReady.
        using (var c = new ReconstructionController(renderer) { BackgroundDlss=!intel, BackgroundReconstruction=intel })
        {
            var quality=new ReconstructionSettings(vendor,ReconstructionPreset.Quality)
                { RayReconstruction=guided };
            timer.Restart();
            while (!modules.Select(c,quality,w,h))
            {
                if (!c.Preparing || timer.Elapsed.TotalSeconds>60) throw new Exception(c.Reason);
                Draw(w,h,0,false);
                while (!c.PreparationReady)
                {
                    if (timer.Elapsed.TotalSeconds>60) throw new TimeoutException($"{api} retirement");
                    Draw(w,h,0,false);
                }
            }
            renderer.Submit(c.RenderWidth,c.RenderHeight,view*lens);
            renderer.PresentScaled(w,h,0);
            if (c.LastFrame?.Status!=NativePassStatus.Applied) throw new Exception($"No {api} evaluation");
            modules.Select(c,new(vendor),w,h);
            if (!c.Preparing) throw new Exception($"{api} did not retire the old preset");
        }
        if (renderer.VulkanEffect.Record!=0 || renderer.Dx12Effect.Record!=0 ||
            !(vk ? FrameRenderer.TryDrainVulkan() : FrameRenderer.TryDrainDx12()))
            throw new Exception($"Busy {api} recorder after controller disposal");
        Console.WriteLine($"{api} scaled: {applied} applied, {preparing} concurrent during switches");
    }
}
