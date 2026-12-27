using Forge;
using System.Numerics;
using System.Text.Json;

internal static class StreamlineChecks
{
    internal static void Run(string dll, string root, int h, string output, bool interactive, bool guided)
    {
        int w = h * 16 / 9;
        var project = Guid.Parse("2585d5c9-cccb-4c8d-81ab-6e6871ad544a");
        using var s = new StreamlineSession(dll, project);
        using var form = WindowFixture.Open(root, h, out var mesh, interactive);
        try
        {
            using var session = s;
            var r = new FrameRenderer { TemporalReconstruction = true, Dx12SlotWaitMicros = 8000 };
            if (guided)
            {
                r.Reflectors = JsonSerializer.Deserialize<Reflector[]>(
                    File.ReadAllText(Path.Combine(root,"materials/reflections.json")),JsonSerializerOptions.Web)!;
                r.DeferredLighting = true;
            }
            FrameRenderer.Prepare(WarmupPipelines.Temporal | (guided ?
                WarmupPipelines.DeferredMotion | WarmupPipelines.RayReflections : WarmupPipelines.ForwardMotion));
            session.Attach(form.Handle, 16667);
            var focus = new Vector3(0, 1.3f, 0);
            var offset = new Vector3(7, 17, 24);
            var projection = Matrix4x4.CreateOrthographic(27, 27f * h / w, .1f, 150);
            r.SetScene(mesh.Buffer.AsSpan(0, mesh.Count), focus, .3f);
            var hud = new byte[w * h * 4];
            for (int y = 16; y < 64; y++)
            for (int x = 16; x < 128; x++)
            {
                int i = (y * w + x) * 4;
                hud[i + 2] = hud[i + 3] = 255;
            }
            // A translucent mark at the exact centre also tests the viewport overlay.
            int mid = 4 * (w * (h / 2) + w / 2);
            hud[mid + 1] = hud[mid + 3] = 128;
            var background = new byte[hud.Length];
            var layer = new DisplayLayerChecks(w,h);
            var indicator = new OverlayQuad(new(0,0,1,0), new(.5f,0,0,0), new(0,.5f,0,0), new(.5f,0,0,.5f));
            var frames = new List<StreamlineReport>();
            var depth = new float[w * h];
            var flow = new Half[depth.Length * 2];
            DlssSession? dlss = null;
            int nativeFrames = 0;
            try
            {
                for (int i = 0; i < 120; i++)
                {
                    bool on = i >= 10 && (i < 60 || i >= 80);
                    if (i == 60) session.Pause();
                    if (i == 86) r.ResetMotionHistory();
                    session.BeginFrame();
                    Application.DoEvents();
                    if (form.IsDisposed) throw new OperationCanceledException("Closed during display check");
                    // Hold the camera still while a translucent plane moves ten percent
                    // across the viewport, disappears, then returns on a declined frame.
                    int pose = i switch { >= 19 and <= 22 => 19, >= 63 and <= 68 => 63, _ => i };
                    var eye = focus + Vector3.Transform(offset, Matrix4x4.CreateRotationY(pose * .004f));
                    var view = Matrix4x4.CreateLookAt(eye, focus, Vector3.UnitY);
                    session.BeginRender();
                    int vw = i < 80 ? w : w * 7 / 8, vh = i < 80 ? h : h * 7 / 8;
                    if (i == 30)
                    {
                        bool ok = guided
                            ? DlssSession.TryEnableRayReconstruction(r, dll, project, w, h, DlssMode.Dlaa, out dlss, out var reason)
                            : DlssSession.TryEnable(r, dll, project, w, h, DlssMode.Dlaa, out dlss, out reason);
                        if (!ok || dlss!.RayReconstruction != guided) throw new Exception(reason);
                    }
                    if (i is 60 or 80 && !dlss!.TryConfigure(vw, vh, DlssMode.Quality, out var detail))
                        throw new Exception(detail);
                    if (i is 65 or 67 or 95 or 103 or 111 && dlss!.Range.CanReduce)
                    {
                        var reduced = dlss.Range.Scale(i is 67 or 103 ? 100 : 90);
                        if (!dlss.TrySetRenderSize(reduced.Width, reduced.Height)) throw new Exception("Dynamic size");
                    }
                    r.TemporalWorldPlanes = i < 30;
                    if (guided) r.RayCamera = (view, projection);
                    r.Submit(dlss?.RenderWidth ?? w, dlss?.RenderHeight ?? h, view * projection);
                    // Omitting the scene constants must decline just this frame, then recover.
                    if (guided && i == 31)
                    {
                        try
                        {
                            session.PrepareScene(r, Matrix4x4.Identity, .1f, 150);
                            throw new Exception("Accepted mismatched ray camera");
                        }
                        catch (ArgumentException) { }
                    }
                    if (dlss != null && i != 68) session.PrepareScene(r, view, .1f, 150);
                    r.ProfilePresentation = i is 52 or 94;
                    if (i is 20 or 21 or 64 or 65 or 68)
                    {
                        var forward = Vector3.Normalize(focus - eye);
                        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
                        var up = Vector3.Cross(right, forward);
                        var centre = eye + forward * 4;
                        var previous = centre - right * 2.7f;
                        var plane = OverlayQuad.World(0, i is 20 or 64 ? previous : centre, right*2, -up*2,
                            new(.8f,0,.8f,.9f)).TrackTranslation(previous,.5f,1);
                        r.NextDisplayUiQuads=1;
                        r.PresentScaled(w, h, 0, hud:layer.View(w,h), quads: [plane,indicator], pixelShader:"return a;");
                    }
                    else if (i is >= 40 and < 50)
                        r.PresentScaled(w, h, 0, quads: [
                            OverlayQuad.World(0,focus,Vector3.UnitX,Vector3.UnitY,new(.2f,.2f,.2f,.2f),depthBias:-1)
                                .BeforeReconstruction(1)], pixelShader:"return a;");
                    else if (i is 51 or 52)
                    {
                        r.NextDisplayUiQuads=0;
                        r.PresentScaled(w,h,0,hud:layer.View(w,h),hudRevision:732);
                    }
                    else if (i is 54 or 55)
                    {
                        if (i==54) r.NextDisplayUiQuads=0;
                        r.PresentScaled(w,h,0,filterShader:"return a.rgb;",foreground:layer.View(w,h),
                            parameters:[new(.125f,.375f,.875f,1),default,default,default]);
                    }
                    else if (i==56)
                    {
                        r.NextDisplayUiQuads=1;
                        r.PresentScaled(w,h,0,quads:[indicator],pixelShader:"return a;");
                    }
                    else if (i is 57 or 69)
                    {
                        var forward = Vector3.Normalize(focus - eye);
                        var right = Vector3.Normalize(Vector3.Cross(forward,Vector3.UnitY));
                        var up = Vector3.Cross(right,forward);
                        var tag=OverlayQuad.World(0,eye+forward*4,right*6.75f,-up*(6.75f*h/w),
                            new(.5f,0,0,.5f));
                        // Draw last, well inside the frustum, but behind the ground.
                        // A compositor without scene depth leaks green into the UI.
                        var hidden=OverlayQuad.World(0,eye+forward*100,right,-up,new(0,1,0,1));
                        r.NextDisplayUiQuads=1;
                        try
                        {
                            r.PresentScaled(w,h,0,quads:[tag.BeforeReconstruction()],pixelShader:"return a;");
                            throw new Exception("Reconstruction plane was accepted as UI");
                        }
                        catch(InvalidOperationException e) when (e.Message.Contains("reconstruction planes")) { }
                        r.NextDisplayUiQuads=2;
                        r.PresentScaled(w,h,0,quads:[tag,hidden],pixelShader:"return a;");
                    }
                    else if (i < 80) r.PresentScaled(w, h, 0);
                    else if (i is 93 or 94)
                    {
                        r.NextDisplayUiQuads=0;
                        r.PresentCanvas(w,h,background,w/16,h/16,vw,vh,0,revision:1,hud:layer.View(vw,vh));
                    }
                    else r.PresentCanvas(w, h, background, w / 16, h / 16, vw, vh, 0, revision: 1);
                    if (dlss != null)
                    {
                        var status = r.LastNativeStatus;
                        if (status != (i == 68 ? NativePassStatus.Declined : NativePassStatus.Applied))
                            throw new Exception($"Frame {i}: {status}, {dlss.Statistics}");
                        if (status == NativePassStatus.Applied) nativeFrames++;
                        if (guided && (!r.Dx12Effect.RayGuides || !FrameRenderer.ActiveRayReflections))
                            throw new Exception("Lost reflection guides");
                        if (i >= 86 && (dlss.Statistics.Evaluations != i-79 || dlss.Statistics.Resets != 2))
                            throw new Exception($"Unexpected scene restart at {i}: {dlss.Statistics}");
                        if (i == 113)
                        {
                            if (!dlss.Statistics.Stage.StartsWith("evaluation", StringComparison.Ordinal))
                                throw new Exception($"Invalid recorder stage: {dlss.Statistics}");
                            Console.WriteLine($"RR {guided}, {dlss.InputRange}, {dlss.Statistics}");
                        }
                    }
                    if (i == 15)
                    {
                        session.GeneratedFrames = session.Last.MaximumGenerated + 1;
                        try
                        {
                            session.Present(r, w, h, view, .1f, 150, true, hud);
                            throw new Exception("Accepted unsupported multiplier");
                        }
                        catch (ArgumentOutOfRangeException) { session.GeneratedFrames = 1; }
                    }
                    session.Present(r, w, h, view, .1f, 150, on, hud);
                    frames.Add(session.Last);
                    if (r.NextDisplayUiQuads!=null || r.LastPresentation.HasValue!=r.ProfilePresentation)
                        throw new Exception("Leaked display settings");
                    if (i is 21 or 22 or >=51 and <=58 or 65 or 68 or 69 or 70 or 94 or 95)
                        layer.Check(r,i,vw,vh);
                    if (i is 21 or 22 or 65 or 66 or 67 or 68)
                    {
                        r.CaptureDisplayGeometry(w, h, depth, flow);
                        int j = mid / 4;
                        float vx = (float)flow[2*j], vy = (float)flow[2*j+1], z = depth[j];
                        bool moving = i is 21 or 65;
                        Console.WriteLine($"Display {i}: z={z:F5} uv=({vx:F5},{vy:F5})");
                        // Pixel shader changes on removal recreate the compositor. Static
                        // geometry still needs the previous raster's exact sample offset.
                        if (!(MathF.Abs(vx - (moving ? -.1f : 0)) < (moving ? .00015f : .00001f) &&
                              MathF.Abs(vy) < .00001f &&
                              (moving ? MathF.Abs(z - 3.9f/149.9f) < .001f : z > .08f)))
                            throw new Exception($"Display geometry does not match reconstructed scene at frame {i}");
                    }
                    if (i is 50 or 113)
                    {
                        byte[] image = new byte[hud.Length], scene = new byte[hud.Length];
                        r.CaptureDisplay(w, h, image);
                        if (i == 50) r.Capture(scene);
                        else r.CaptureCanvas(scene);
                        int marker = (w * 32 + 32) * 4;
                        if (image[marker] != 255 || image[marker + 1] != 0 || image[marker + 2] != 0 ||
                            Math.Abs(image[mid + 1] - (128 + scene[mid + 1] * 127f / 255)) > 1)
                            throw new Exception("Invalid premultiplied HUD");
                        for (int j = 0; j < image.Length; j += 4)
                        {
                            (image[j], image[j + 2]) = (image[j + 2], image[j]);
                            if (hud[j + 3] == 0 && (image[j] != scene[j] || image[j+1] != scene[j+1] || image[j+2] != scene[j+2]))
                                throw new Exception($"Display changed scene at pixel {j/4}");
                        }
                        if (image.Where((_, j) => j%1024 == 0).Distinct().Count() < 40)
                            throw new Exception("Empty Streamline image");
                        InterpolationChecks.Save(Path.Combine(output, $"source-{h}-{i}.png"), w, h, image);
                    }
                }
            }
            finally { dlss?.Dispose(); }
            session.Pause();
            CheckScaled(session,r,w,h,focus,offset,projection,hud,guided);
            if (!interactive && session.CanSwitchWindow)
                CheckWindows(session,form,r,mesh,focus,offset,guided);
            if (nativeFrames != 89) throw new Exception("Incomplete Streamline reconstruction");
            Console.WriteLine($"Streamline DLSS/DLAA frames {nativeFrames}");
            File.WriteAllText(Path.Combine(output, $"fg-{h}.json"), JsonSerializer.Serialize(frames));
            if (frames.Any(f => f.Status != 0 || f.MaximumGenerated < 1 || f.Presented > 2) ||
                frames[70..80].Any(f => f.Presented > 1))
                throw new Exception("Unexpected DLSS Frame Generation state");
            int inserted = frames.Count(f => f.Presented == 2);
            Console.WriteLine($"Application frames {frames.Count}, SDK double presents {inserted}");
            if (interactive && (!frames[20..60].Any(f => f.Presented == 2) ||
                                !frames[96..].Any(f => f.Presented == 2)))
                throw new Exception("No double presents in one or both enabled intervals. Check window focus.");
            if (inserted == 0) Console.WriteLine("INCONCLUSIVE: no interpolation observed on the isolated desktop.");
            Console.WriteLine("Verified source UI, viewport, motion reset and mode changes.");
        }
        finally { FrameRenderer.Shutdown(); }
    }

    // Hand the same HWND to the ordinary DX12 presenter between 3D views,
    // resume with the same DLSS owner, then resize the real swap chain twice.
    static void CheckWindows(StreamlineSession session,Form form,FrameRenderer r,
        GeometrySlice mesh,Vector3 focus,Vector3 offset,bool guided)
    {
        var menu=new FrameRenderer();
        menu.SetScene(mesh.Buffer.AsSpan(0,mesh.Count),focus,.3f);
        using var scaled=session.CreateScaledReconstruction(r);
        scaled.RayReconstruction=guided;
        int original=form.ClientSize.Height;
        var depth=new float[2560*1440];
        var motion=new Half[2*depth.Length];
        var centreView=Matrix4x4.CreateLookAt(focus+offset,focus,Vector3.UnitY);
        var projection=Matrix4x4.CreatePerspectiveFieldOfView(.7f,16f/9,.1f,150);
        projection.M33=.1f/149.9f;
        projection.M43=150*projection.M33;
        r.ReversedZ=true;
        for(int i=0;i<12;i++)
        {
            int alternate=original==1080 ? 1440 : 1080;
            int h=i is >=4 and <8 ? alternate : original;
            var view=centreView*Matrix4x4.CreateTranslation(i%2==1 ? .3f : 0,0,0);
            int w=h*16/9;
            if (i==2 || i==10)
            {
                var last=session.Last;
                session.BeginFrame();
                if (i==10) session.BeginRender();
                session.CancelFrame();
                if (session.Last!=last) throw new Exception("Cancelled frame changed presentation report");
                try { session.CancelFrame(); throw new Exception("Cancelled frame twice"); }
                catch(InvalidOperationException) { }
                session.SetWindow(0);
                try { session.BeginFrame(); throw new Exception("Started without a window"); }
                catch(InvalidOperationException) { }
                try
                {
                    menu.Submit(w,h,view*Matrix4x4.CreateOrthographic(27,27*9f/16,.1f,150));
                    menu.Present(form.Handle);
                }
                finally { FrameRenderer.DetachWindow(); }
                session.SetWindow(form.Handle);
            }
            if(form.ClientSize.Height!=h) form.ClientSize=new(w,h);
            Application.DoEvents();
            if(form.ClientSize!=new Size(w,h)) throw new Exception("Unexpected client size");
            session.BeginFrame();
            try { session.SetWindow(0); throw new Exception("Switched window during a frame"); }
            catch(InvalidOperationException) { }
            session.BeginRender();
            var size=scaled.Begin(ReconstructionMethod.Dlss,w,h,w*67/100,h*67/100);
            r.RayCamera=(view,projection);
            r.Submit(size.Width,size.Height,view*projection);
            session.PrepareScene(r,view,.1f,150);
            bool moving=session.HasInterpolationMotion(r);
            if (moving!=(i%2==1 || i==6))
                throw new Exception($"Unexpected motion after handoff or resize at {i}: {moving}");
            r.PresentScaled(w,h,0);
            session.Present(r,w,h,view,.1f,150,moving);
            if (session.Last.Status!=0 || r.LastNativeStatus!=NativePassStatus.Applied ||
                scaled.LastFrame?.Actual!=ReconstructionMethod.Dlss || size.Settings.RayReconstruction!=guided)
                throw new Exception($"Display switch {i}: {session.Last}, {scaled.LastFrame}");
            r.CaptureDisplayGeometry(w,h,depth.AsSpan(0,w*h),motion.AsSpan(0,2*w*h));
            int centre=(h/2)*w+w/2;
            float z=depth[centre], x=(float)motion[2*centre], y=(float)motion[2*centre+1];
            // Reversed perspective gives view distance M43 / (z + M33).
            // Horizontal translation has no Y component even with jitter.
            float shift=i%2==1 ? -.3f : i==6 ? .3f : 0;
            float expected=shift*.5f*projection.M11*(z+projection.M33)/projection.M43;
            if (!(z>0 && z<.02f && Math.Abs(x-expected)<.00002f && Math.Abs(y)<.00002f))
                throw new Exception($"Unexpected depth or motion at {i}: {z} {x} {y}, expected X {expected}");
        }
        session.SetWindow(0);
        Console.WriteLine("Verified two display handoffs and two full-window resizes with reversed perspective.");
    }

    static void CheckScaled(StreamlineSession session,FrameRenderer r,int w,int h,Vector3 focus,
        Vector3 offset,Matrix4x4 projection,byte[] hud,bool guided)
    {
        static void Reject(Action call)
        {
            try { call(); }
            catch(InvalidOperationException) { return; }
            throw new Exception("Invalid Streamline ownership accepted");
        }
        using(var scaled=session.CreateScaledReconstruction(r))
        {
            Reject(()=>session.CreateScaledReconstruction(new FrameRenderer()));
            Reject(()=>scaled.Begin(ReconstructionMethod.Dlss,w,h,w,h));
            Reject(()=>Task.Run(()=>scaled.Dispose()).GetAwaiter().GetResult());
            scaled.RayReconstruction=guided;
            r.ResetMotionHistory();
            for(int i=0;i<16;i++)
            {
                session.BeginFrame();
                Application.DoEvents();
                session.BeginRender();
                if(i==0)
                {
                    scaled.CrossVendorGeneration=true;
                    Reject(()=>scaled.Begin(ReconstructionMethod.Dlss,w,h,w,h));
                    scaled.CrossVendorGeneration=false;
                }
                var method=i is 8 or 9 ? ReconstructionMethod.Taa : ReconstructionMethod.Dlss;
                int percent=i switch { <4=>100, <6=>67, <8=>80, <12=>67, _=>100 };
                var size=scaled.Begin(method,w,h,w*percent/100,h*percent/100,adaptive:i is >=4 and <8);
                if (scaled.Preparing || size.Settings.Method!=method ||
                    (method==ReconstructionMethod.Dlss && (size.Settings.RayReconstruction!=guided ||
                    (size.Settings.Preset==ReconstructionPreset.Native)!=(percent==100))))
                    throw new Exception($"Scaled selection failed {i}: {size}, {scaled.Reason}, {scaled.RayFallbackReason}");
                var view=Matrix4x4.CreateLookAt(focus+offset,focus,Vector3.UnitY);
                if(guided) r.RayCamera=(view,projection);
                r.Submit(size.Width,size.Height,view*projection);
                if(method==ReconstructionMethod.Dlss) session.PrepareScene(r,view,.1f,150);
                r.NextDisplayUiQuads=0;
                r.PresentScaled(w,h,0,hud:hud,hudRevision:762);
                // Short idle runs retain the generator. Explicit opt-out
                // while already idle must release it and still allow restart.
                session.RetainGenerationResources=i!=9;
                bool generate=i is not (2 or 5 or 8 or 9 or 12 or 14 or 15);
                var start=System.Diagnostics.Stopwatch.GetTimestamp();
                session.Present(r,w,h,view,.1f,150,generate);
                if(i is 3 or 6 or 10 or 13)
                    Console.WriteLine($"Resume {i} (cold={i==10}): {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");
                if (session.Last.Status!=0 || scaled.LastFrame?.Actual!=method ||
                    method==ReconstructionMethod.Dlss && r.LastNativeStatus!=NativePassStatus.Applied)
                    throw new Exception($"Scaled frame {i}: {session.Last}, {scaled.LastFrame}");
            }
            session.Pause();
        }
        using var again=session.CreateScaledReconstruction(r);
        Console.WriteLine($"Scaled {w}x{h}: 16 frames including DLAA, DRS and TAA, guided={guided}");
    }
}
