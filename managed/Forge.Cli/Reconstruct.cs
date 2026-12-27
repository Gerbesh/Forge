using System.Numerics;
using System.Text;
namespace Forge;

// Direct command only. Neither MCP requests nor game data can specify DLLs.
internal static class Reconstruct
{
    internal const string Usage="reconstruct --method off|taa|dlaa|dlss|xess|fsr [--preset native|quality|balanced|performance|ultraperformance|ultraquality|ultraqualityplus] [--module PATH] [--app-id GUID] [--ray-shadows off|hard|soft] [--reflections on|off] [--ray-ao on|off] [--ray-gi on|off] [--ray-reconstruction on|off] [--output FILE]";

    internal static (ReconstructionSettings Settings,string? Module,Guid Project) Parse(Args a)
    {
        string? algorithm=a.Get("method");
        var method=algorithm switch
        {
            "off"=>ReconstructionMethod.Off, "taa"=>ReconstructionMethod.Taa,
            "dlss" or "dlaa"=>ReconstructionMethod.Dlss, "xess"=>ReconstructionMethod.Xess,
            "fsr"=>ReconstructionMethod.Fsr, _=>throw new ArgumentException(Usage)
        };
        var preset=a.Get("preset") switch
        {
            null when algorithm is "off" or "taa" or "dlaa"=>ReconstructionPreset.Native,
            "native"=>ReconstructionPreset.Native, null or "quality"=>ReconstructionPreset.Quality,
            "balanced"=>ReconstructionPreset.Balanced, "performance"=>ReconstructionPreset.Performance,
            "ultraperformance"=>ReconstructionPreset.UltraPerformance, "ultraquality"=>ReconstructionPreset.UltraQuality,
            "ultraqualityplus"=>ReconstructionPreset.UltraQualityPlus, _=>throw new ArgumentException(Usage)
        };
        if (algorithm=="dlaa" && preset!=ReconstructionPreset.Native) throw new ArgumentException("DLAA requires native size");
        string? module=a.Get("module") is string dll ? Path.GetFullPath(dll) : null;
        Guid id=a.Get("app-id") is string text && Guid.TryParse(text,out var guid) && guid!=Guid.Empty
            ? guid : a.Has("app-id") ? throw new ArgumentException("Expected a non-empty app GUID") : Guid.Empty;
        if (method==ReconstructionMethod.Dlss && module!=null && id==Guid.Empty)
            throw new ArgumentException("Expected a stable --app-id GUID for DLSS");
        if (method!=ReconstructionMethod.Dlss && id!=Guid.Empty && !a.Has("streamline-module") && !a.Has("dlss-module"))
            throw new ArgumentException("--app-id applies to DLSS only");
        if (method is ReconstructionMethod.Taa or ReconstructionMethod.Off &&
            (module!=null || preset!=ReconstructionPreset.Native))
            throw new ArgumentException("Built-in methods require native size and no module");
        if (method!=ReconstructionMethod.Xess && preset is ReconstructionPreset.UltraQuality or ReconstructionPreset.UltraQualityPlus)
            throw new ArgumentException("Ultra Quality presets require XeSS");
        return (new(method,preset){RayReconstruction=a.Get("ray-reconstruction")=="on"},module,id);
    }

    internal static readonly RayAmbientOcclusion AmbientPreset=new(.85f);
    internal static readonly RayIndirectLighting IndirectPreset=new(2.4f,.75f);

    internal static (RayShadowMode Shadows, bool Reflections, RayAmbientOcclusion Ambient, RayIndirectLighting Indirect) RayOptions(Args args)
    {
        if (args.Get("ray-reconstruction") is not (null or "on" or "off") ||
            (args.Has("ray-reconstruction") && !args.Has("method")))
            throw new ArgumentException("Expected direct --method and --ray-reconstruction on|off");
        if (args.Get("ray-reconstruction")=="on" &&
            (args.Get("method") is not ("dlss" or "dlaa") || args.Get("reflections")!="on" ||
             args.Has("streamline-module") || args.Has("gpu-budget-ms")))
            throw new ArgumentException("Ray reconstruction requires standalone --method dlss|dlaa --reflections on without a dynamic budget");
        if(args.Has("ray-ao") && (!args.Has("method") || args.Get("ray-ao") is not ("on" or "off")))
            throw new ArgumentException("Expected direct --method and --ray-ao on|off");
        if(args.Has("ray-gi") && (!args.Has("method") || args.Get("ray-gi") is not ("on" or "off")))
            throw new ArgumentException("Expected direct --method and --ray-gi on|off");
        if(args.Has("reflections") && (!args.Has("method") || args.Get("reflections") is not ("on" or "off")))
            throw new ArgumentException("Expected direct --method and --reflections on|off");
        if(args.Has("ray-shadows") && !args.Has("method"))
            throw new ArgumentException("Specify --method for direct ray shadows");
        var shadows=args.Get("ray-shadows") switch {
            "hard"=>RayShadowMode.Hard, "soft"=>RayShadowMode.Soft, null or "off"=>RayShadowMode.Off,
            _=>throw new ArgumentException("Expected --ray-shadows off|hard|soft")
        };
        return (shadows,args.Get("reflections")=="on",args.Get("ray-ao")=="on" ? AmbientPreset : default,
            args.Get("ray-gi")=="on" ? IndirectPreset : default);
    }

    internal static WarmupPipelines Pipelines(FrameRenderer r)
    {
        var passes=r.DeferredLighting ? WarmupPipelines.DeferredMotion | WarmupPipelines.Deferred
                                      : WarmupPipelines.ForwardMotion;
        if (r.RayShadows!=RayShadowMode.Off || r.RayAmbient.Radius>0) passes|=WarmupPipelines.RayShadows | WarmupPipelines.DeferredMotion;
        if (!r.Reflectors.IsEmpty || r.RayIndirect.Radius>0) passes|=WarmupPipelines.RayReflections | WarmupPipelines.DeferredMotion;
        return passes | WarmupPipelines.Temporal;
    }

#if !PLAYER
    internal static object Run(Args a,IGame game,StudioDesign design)
    {
        a.Expect(1,"project","session","locale","light","bloom","method","preset","module","app-id",
            "output","width","height","frames","angle","shading","ray-shadows","reflections","ray-ao","ray-gi","ray-reconstruction");
        if (game.Flat) throw new NotSupportedException("Reconstruction requires a 3D project");
        string? algorithm=a.Get("method");
        var (settings,module,id)=Parse(a);
        var (method,preset)=settings;
        var (shadows,reflections,ambient,indirect)=RayOptions(a);
        int w=a.Int("width",1920), h=a.Int("height",1080);
        if (w is <16 or >8192 || h is <16 or >8192 || w*h>16_777_216)
            throw new ArgumentException("Frame size out of range");
        int count=a.Int("frames",0);
        if (a.Has("frames") && count is <1 or >256) throw new ArgumentException("Expected 1..256 frames");
        string? output=a.Get("output") is string file ? Path.GetFullPath(file) : null;
        if (output!=null && (!output.EndsWith(".png",StringComparison.OrdinalIgnoreCase) || File.Exists(output) ||
            !Directory.Exists(Path.GetDirectoryName(output)))) throw new IOException("Expected a new PNG in an existing directory");

        var r=new FrameRenderer {
            RayShadows=shadows, RayAmbient=ambient, RayIndirect=indirect, Reflectors=reflections ? design.Reflectors : default,
            Grade=Encoding.UTF8.GetString(design.Grade), Bloom=design.Bloom,
            DeferredLighting=design.Overrides.Shading=="deferred" };
        design.Lighting.CopyTo(r.Lighting,0);
        var shot=game.Info.Camera;
        float span=shot.Span*Math.Max(1f,(float)w/h/1.82f);
        float angle=a.Int("angle",0)*MathF.PI/180;
        var offset=Vector3.Transform(shot.Offset,Matrix4x4.CreateRotationY(angle));
        var view=Matrix4x4.CreateLookAt(shot.Focus+offset,shot.Focus,Vector3.UnitY);
        var projection=Matrix4x4.CreateOrthographic(span,span*h/w,.1f,150);
        var camera=view*projection;
        if (settings.RayReconstruction) r.RayCamera=(view,projection);
        var lens=FsrCamera.Orthographic(.1f,150,span*h/w,offset.Length());
        float scale=Math.Min(1,10/span);
        if (game is IStreamedScene scene)
        {
            var frame=scene.BuildFrame(0,0,span);
            r.SetScene(frame.Buffer.AsSpan(0,frame.Count),shot.Focus,scale);
        }
        else r.SetScene(game.Triangles(0,0),shot.Focus,scale);
        try
        {
            FrameRenderer.Prepare(Pipelines(r),r.Grade);
            using var control=new ReconstructionController(r);
            bool enabled=control.Select(settings,w,h,module,id);
            if (count==0) count=control.JitterPhases+8;
            var frames=new List<object>(count);
            var pixels=new byte[4*w*h];
            string Label(ReconstructionMethod actual) =>
                actual==ReconstructionMethod.Dlss && preset==ReconstructionPreset.Native ? "Dlaa" : actual.ToString();
            int fallback=0;
            for (int i=0;i<count;i++)
            {
                control.SetFrame(lens,1000f/60);
                r.Submit(control.RenderWidth,control.RenderHeight,camera);
                r.PresentScaled(w,h,0);
                var frame=control.LastFrame!.Value;
                if (frame.Actual!=method) fallback++;
                frames.Add(new { actual=Label(frame.Actual), pass=frame.Status.ToString() });
                // Offline capture has no swap chain to pace the CPU. Finish each
                // batch of four descriptor slots before starting another one.
                if (i==count-1 || (control.ModulePresent==true && i%4==3)) r.Capture(pixels);
            }
            if (output!=null) FrameArchive.WritePng(output,w,h,pixels);
            return new { device=FrameRenderer.Device, tick=game.Tick, requested=algorithm,
                preset=preset.ToString(), modulePresent=control.ModulePresent, enabled,
                active=Label(control.Active), providerVersion=control.ProviderVersion, reason=control.Reason,
                width=w, height=h, sourceWidth=control.RenderWidth, sourceHeight=control.RenderHeight,
                rayShadowsRequested=shadows.ToString(), rayShadowsActive=FrameRenderer.ActiveRayShadows.ToString(),
                rayAmbientRequested=ambient.Radius>0, rayAmbientActive=FrameRenderer.ActiveRayAmbient,
                rayIndirectRequested=indirect.Radius>0, rayIndirectActive=FrameRenderer.ActiveRayIndirect,
                reflectionsRequested=reflections, reflectionsActive=FrameRenderer.ActiveRayReflections,
                reflectorCount=design.Reflectors.Length, rayReconstructionRequested=settings.RayReconstruction,
                rayReconstructionActive=r.Dx12Effect.RayGuides && control.LastFrame?.Status==NativePassStatus.Applied,
                actual=Label(control.LastFrame!.Value.Actual), fallbackFrames=fallback, frames, output };
        }
        finally { FrameRenderer.Shutdown(); }
    }
#endif
}
