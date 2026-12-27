using Forge;
using System.Runtime.InteropServices;
using System.Drawing.Imaging;
using System.Numerics;

internal static class InterpolationChecks
{
    static void Check(bool success,string detail)
    {
        if (!success) throw new InvalidOperationException(detail);
    }

    internal static unsafe void Save(string file,int width,int height,byte[] pixels)
    {
        fixed (byte* ptr=pixels)
        {
            using var bitmap=new Bitmap(width,height,width*4,PixelFormat.Format32bppRgb,(nint)ptr);
            bitmap.Save(file,ImageFormat.Png);
        }
    }

    static byte Encode(Half value)
    {
        float c=(float)value;
        Check(float.IsFinite(c),"Non-finite generated colour");
        float srgb=c<=.0031308f ? 12.92f*c : 1.055f*MathF.Pow(c,1f/2.4f)-.055f;
        return (byte)Math.Clamp((int)(srgb*255+.5f),0,255);
    }

    [DllImport("user32.dll",ExactSpelling=true)]
    static extern nint SendMessageTimeoutW(nint hwnd,uint message,nint w,nint l,uint flags,uint timeout,out nuint result);

    [DllImport("user32.dll",ExactSpelling=true)]
    static extern uint GetQueueStatus(uint flags);

    static void CheckPacing(Form form)
    {
        using var pacer=new WindowFramePacer();
        Check(pacer.Wait(TimeSpan.Zero),"Expired frame budget");
        bool ran=false;
        form.BeginInvoke(new Action(()=>ran=true));
        Check(!pacer.Wait(TimeSpan.FromSeconds(1)) && !ran,"Wait must yield without consuming input");
        Application.DoEvents();
        Check(ran,"Lost queued event");
        Check(pacer.WaitIdle(TimeSpan.Zero)==IdleFrameWait.Ready,"Expired idle budget");
        ran=false;
        form.BeginInvoke(new Action(()=>ran=true));
        Check(pacer.WaitIdle(TimeSpan.FromSeconds(1))==IdleFrameWait.Dispatch && !ran,"Idle wait consumed input");
        Application.DoEvents();
        Check(ran,"Idle wait lost queued input");

        // A cross-thread WM_NULL wakes MsgWait but leaves no posted message
        // to restart an idle callback. No DoEvents until the sender returns.
        nint hwnd=form.Handle;
        bool rechecked=false;
        for(int i=0;i<5 && !rechecked;i++)
        {
            Application.DoEvents();
            var sent=Task.Run(()=>SendMessageTimeoutW(hwnd,0,0,0,2,2000,out _)!=0);
            const uint send=0x40; // QS_SENDMESSAGE
            Check(SpinWait.SpinUntil(()=>(GetQueueStatus(send)>>16 & send)!=0,1000),"Sender never reached queue");
            var outcome=pacer.WaitIdle(TimeSpan.FromMilliseconds(500));
            if(outcome==IdleFrameWait.Dispatch) Application.DoEvents();
            Check(sent.Wait(2500) && sent.Result,"Idle wait did not service synchronous send");
            rechecked=outcome==IdleFrameWait.Recheck;
        }
        Check(rechecked,"Empty wake returned to the message pump");
        bool elapsed=false;
        for(int i=0;i<20 && !elapsed;i++)
        {
            Application.DoEvents();
            var clock=System.Diagnostics.Stopwatch.StartNew();
            elapsed=pacer.Wait(TimeSpan.FromMilliseconds(12));
            if(elapsed)Check(clock.ElapsedMilliseconds>=10,"Early frame after rearming timer");
        }
        Check(elapsed,"Timer did not fire");
        pacer.Dispose();
        try { pacer.Wait(TimeSpan.Zero); throw new Exception("Disposed timer accepted wait"); }
        catch(ObjectDisposedException) { }
    }

    internal static void Cadence(string root,int h)
    {
        using var form=WindowFixture.Open(root,h,out var mesh);
        using var pacer=new WindowFramePacer();
        CheckPacing(form);
        try
        {
            int w=h*16/9;
            var r=new FrameRenderer();
            var focus=new Vector3(0,1.3f,0);
            var view=Matrix4x4.CreateLookAt(focus+new Vector3(7,17,24),focus,Vector3.UnitY);
            var projection=Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
            r.SetScene(mesh.Buffer.AsSpan(0,mesh.Count),focus,.3f);
            var bg=new byte[w*h*4];
            var pixels=new byte[w*h*4];
            var reference=new byte[w*h*4];
            void Draw(bool hold,bool canvas,nint hwnd)
            {
                r.Submit(w,h,view*projection);
                if (hold)
                {
                    Check(pacer.TrySchedulePresent(r,long.MaxValue),"Schedule");
                    Check(!pacer.TrySchedulePresent(r,long.MaxValue),"Overwrote deadline");
                }
                if (canvas) r.PresentCanvas(w,h,bg,0,0,w,h,hwnd);
                else r.PresentScaled(w,h,hwnd);
                Check((r.LastPresentDelay>TimeSpan.Zero)==(hold && hwnd!=0),"Wait on wrong boundary");
                if(r.ProfilePresentation)
                    Check(r.LastPresentation is { Present:>=0 } cost &&
                        Math.Abs(cost.Pace-r.LastPresentDelay.TotalMilliseconds)<.05,"Pacing attribution");
                if (canvas) r.CaptureCanvas(pixels);
                else r.Capture(pixels);
            }
            Check(!pacer.TrySchedulePresent(r,0),"Expired wait");
            r.PresentIntermediates=true;
            Check(!pacer.TrySchedulePresent(r,long.MaxValue),"Wait would disable interpolation");
            r.PresentIntermediates=false;
            r.NextPresentationObserver=new(1,0,12);
            Check(!pacer.TrySchedulePresent(r,long.MaxValue) && r.NextPresentationObserver.FrameId==12,
                "Replaced observer");
            r.NextPresentationObserver=default;
            foreach (bool canvas in new[] {false,true})
            {
                Draw(false,canvas,form.Handle);
                pixels.CopyTo(reference,0);
                foreach(bool profile in new[]{false,true})
                {
                    r.ProfilePresentation=profile;
                    Draw(true,canvas,form.Handle);
                    Check(pixels.AsSpan().SequenceEqual(reference),"Deadline changed output");
                    Draw(false,canvas,form.Handle);
                    Draw(true,canvas,0);
                    Draw(false,canvas,form.Handle);
                }
            }
            Check(pacer.TrySchedulePresent(r,long.MaxValue),"Cancel setup");
            r.CancelScheduledPresent();
            Draw(false,false,form.Handle);
            using (var retired=new WindowFramePacer())
                Check(retired.TrySchedulePresent(r,long.MaxValue),"Disposed timer setup");
            r.ProfilePresentation=false;
            Draw(false,false,form.Handle);
            Check(pacer.TrySchedulePresent(r,long.MaxValue),"Invalid input setup");
            try { r.PresentScaled(0,h,form.Handle); throw new Exception("Invalid dimensions accepted"); }
            catch (Exception e) when (e is ArgumentOutOfRangeException or InvalidOperationException) {}
            Draw(false,false,form.Handle);
            Console.WriteLine($"Window cadence, canvas, one-shot wait, pixels and timing passed at {w}x{h}");
        }
        finally { FrameRenderer.DetachWindow(); FrameRenderer.Shutdown(); }
    }

    internal static void Layers(string dll,string root,int h,string output,bool expectGenerator)
    {
        int w=h*16/9;
        using var form=WindowFixture.Open(root,h,out var mesh);
        CheckPacing(form);
        try
        {
            var r=new FrameRenderer { PresentIntermediates=true };
            var focus=new Vector3(0,1.3f,0);
            var offset=new Vector3(7,17,24);
            var projection=Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
            var camera=FsrCamera.Orthographic(.1f,150,27f*h/w,offset.Length());
            FrameRenderer.Prepare(WarmupPipelines.ForwardMotion|WarmupPipelines.Temporal);
            r.SetScene(mesh.Buffer.AsSpan(0,mesh.Count),focus,.3f);
            if (!FsrSession.TryEnable(r,dll,w,h,FsrMode.Quality,out var fsr,out string reason))
                throw new Exception(reason);
            using var session=fsr;
            if(!expectGenerator)
            {
                var view=Matrix4x4.CreateLookAt(focus+offset,focus,Vector3.UnitY);
                foreach(var mode in new[]{FsrMode.Quality,FsrMode.Performance,FsrMode.Quality})
                {
                    if(fsr.Mode!=mode) Check(fsr.TryConfigure(w,h,mode,out reason),reason);
                    Check(fsr.InterpolationProvider==null && !r.Dx12Effect.SupportsPairs &&
                        !r.Dx12Effect.SupportsDynamicPairs,"Advertised missing generator");
                    try
                    {
                        fsr.SetInterpolationFrame(camera,view,16,false);
                        throw new Exception("Unavailable generator accepted a pose");
                    }
                    catch(NotSupportedException) { }
                    fsr.SetFrame(camera,16);
                    r.Submit(fsr.RenderWidth,fsr.RenderHeight,view*projection);
                    r.PresentScaled(w,h,form.Handle,true);
                    Check(r.LastDx12Status==Dx12Status.Applied && !r.LastIntermediatePresented,
                        $"Expected ordinary FSR at {mode}, got {r.LastDx12Status}");
                }
                Console.WriteLine($"{w}x{h} FSR without interpolation, reconfiguration OK");
                return;
            }
            Check(fsr.InterpolationProvider!=null,"Missing interpolation provider");
            var hud=new byte[w*h*4];
            var front=new byte[hud.Length];
            var real=new byte[hud.Length];
            var extra=new byte[hud.Length];
            for(int y=16;y<64;y++)
            for(int x=16;x<64;x++)
            {
                int i=(y*w+x)*4;
                hud[i+2]=hud[i+3]=255;
                front[i+320+1]=front[i+320+3]=255;
            }
            OverlayQuad[] quads=[new(new(0,.84f,1,0),new(.25f,0,0,0),new(0,.08f,0,0),new(0,0,1,1))];
            const string filter="return select(base,base*a.x,pos.x<160.);";
            Vector4[] args=[new(.5f),default,default,default];
            void Verify(byte[] pixels,bool filtered)
            {
                int marker=(w*32+32)*4;
                Check(Math.Abs(pixels[marker+2]-(filtered?128:255))<=1 && pixels[marker]==0,"HUD or filter");
                if(filtered) Check(pixels[marker+321]==255 && pixels[marker+322]==0,"Foreground");
                int sprite=(w*(int)(h*.08f)+w/2)*4;
                Check(pixels[sprite]==255 && pixels[sprite+1]==0 && pixels[sprite+2]==0,"Lost decal");
            }
            for(int i=0;i<8;i++)
            {
                bool filtered=i>=3 && i<=6;
                bool request=i is 1 or 2 or 3 or 5 or 6;
                bool paired=i>=2 && i!=5;
                r.RepeatPairOverlays=i>=2;
                if(request) r.RequestPairCapture();
                if(i==3 && fsr.InputRange is { CanReduce:true } range)
                {
                    var reduced=range.Scale(85);
                    Check(fsr.TrySetRenderSize(reduced.Width,reduced.Height),"Rejected FSR input");
                }
                if(i==5) r.ResetMotionHistory();
                var eye=focus+Vector3.Transform(offset,Matrix4x4.CreateRotationY(i*.019f));
                var view=Matrix4x4.CreateLookAt(eye,focus,Vector3.UnitY);
                fsr.SetInterpolationFrame(camera,view,1000f/60,false);
                r.Submit(fsr.RenderWidth,fsr.RenderHeight,view*projection);
                r.PresentScaled(w,h,form.Handle,true,hud,quads,pixelShader:"return a;",filterShader:filtered?filter:"",
                    foreground:filtered?front:[],parameters:filtered?args:[]);
                Check(r.LastDx12Status==Dx12Status.Applied && r.LastIntermediatePresented==paired,
                    $"Pair {i} status {r.LastDx12Status}, generated {r.LastIntermediatePresented}");
                r.Capture(real);
                Verify(real,filtered);
                Check(r.TryCapturePair(extra)==(paired && request),$"Unexpected capture {i}");
                Check(!r.TryCapturePair(extra),"Repeated capture");
                if(!paired || !request) continue;
                Verify(extra,filtered);
                int changed=0;
                for(int j=w*h;j<real.Length;j+=4)
                    if(Math.Abs(real[j]-extra[j])>5) changed++;
                Check(changed>w*h/150,"Expected distinct views below HUD");
                Console.WriteLine($"{w}x{h} pair {i}, filtered={filtered}, {changed} differing pixels");
                if(i==3)
                {
                    Save(Path.Combine(output,$"source-{h}.png"),w,h,real);
                    Save(Path.Combine(output,$"middle-{h}.png"),w,h,extra);
                }
            }

            // The plane translates ~30 pixels per step. Repeating it on both
            // swaps would pin it to the current source, not the midpoint.
            r.ResetMotionHistory();
            var right=Vector3.Normalize(Vector3.Cross(Vector3.UnitY,offset));
            var up=Vector3.Normalize(Vector3.Cross(offset,right));
            OverlayQuad[] layered=[
                OverlayQuad.World(0,focus,right*2,-up*2,new(1,0,1,1),depthBias:-1).BeforeReconstruction(),
                quads[0]
            ];
            float Centre(byte[] pixels)
            {
                Verify(pixels,false);
                int n=0;
                long sum=0;
                for(int y=h/2-36;y<h/2+36;y++)
                for(int x=w/4;x<w*3/4;x++)
                {
                    int j=(w*y+x)*4;
                    if(pixels[j]>185 && pixels[j+1]<65 && pixels[j+2]>185) { n++; sum+=x; }
                }
                Check(n>4800,"Lost world layer");
                return (float)sum/n;
            }
            float previous=0;
            for (int i=0;i<7;i++)
            {
                var target=focus+right*(i*.4f);
                var view=Matrix4x4.CreateLookAt(target+offset,target,Vector3.UnitY);
                fsr.SetInterpolationFrame(camera,view,16,false);
                if(i>1) r.RequestPairCapture();
                r.Submit(fsr.RenderWidth,fsr.RenderHeight,view*projection);
                r.PresentScaled(w,h,form.Handle,true,hud,layered,pixelShader:"return a;");
                r.Capture(real);
                float current=Centre(real);
                if (i>1)
                {
                    Check(r.TryCapturePair(extra),"Missing world layer capture");
                    float middle=Centre(extra);
                    float ratio=(middle-previous)/(current-previous);
                    Console.WriteLine($"World plane {previous:F1} -> {middle:F1} -> {current:F1}");
                    Check(previous-current>20 && ratio>.18f && ratio<.82f,"World plane did not interpolate");
                }
                previous=current;
            }

            fsr.Dispose();
            using var scaled=new ScaledReconstruction(r,new ReconstructionModules(fsr:dll));
            int step=0;
            for (int i=0;i<18;i++)
            {
                if(i==10) r.ResetMotionHistory();
                bool moving=i is not (4 or 5 or 6);
                if(moving)step++;
                int percent=i>=12?63:68;
                var frame=scaled.Begin(ReconstructionMethod.Fsr,w,h,w*percent/100,h*percent/100,true);
                for (int wait=0;wait<500 && scaled.Preparing;wait++)
                {
                    Thread.Sleep(10);
                    frame=scaled.Begin(ReconstructionMethod.Fsr,w,h,w*percent/100,h*percent/100,true);
                }
                Check(scaled.InterpolationProvider!=null,"Missing scaled generator "+scaled.Reason);
                var target=focus+right*(step*.24f);
                var view=Matrix4x4.CreateLookAt(target+offset,target,Vector3.UnitY);
                r.Submit(frame.Width,frame.Height,view*projection);
                bool sync=i!=14;
                r.RepeatPairOverlays=i!=9;
                bool armed=scaled.SetWindowFrame(camera,view,16,form.Handle,sync,layered:true);
                bool expected=moving && i is not (0 or 9 or 10 or 14);
                Check(armed==expected,$"Unexpected generator request at {i}: {armed}");
                r.PresentScaled(w,h,form.Handle,sync,hud,layered,pixelShader:"return a;");
                Check(r.LastDx12Status==Dx12Status.Applied &&
                    r.LastIntermediatePresented==(i is 2 or 3 or 8 or 12 or 13 or 16 or 17),
                    $"Scaled pair {i}: {r.LastDx12Status} paired={r.LastIntermediatePresented}");
            }
            // SubmitTracked owns and releases its temporary vertex motion data.
            // A fixed camera must still produce pairs, without an animated hint.
            var fixedView=Matrix4x4.CreateLookAt(focus+offset,focus,Vector3.UnitY);
            r.ResetMotionHistory();
            for(int i=0;i<8;i++)
            {
                var size=scaled.Begin(ReconstructionMethod.Fsr,w,h,w*63/100,h*63/100,true);
                Vertex Point(float x,float y)=>new(focus+right*(x+i*.15f)+up*y,Vector3.UnitY,Vector3.One,77);
                Vertex[] vertices=[Point(-2,-2),Point(0,2),Point(2,-2)];
                if (i==5) r.ResetMotionHistory();
                if (i==7)
                {
                    r.SetScene(vertices);
                    r.Submit(size.Width,size.Height,fixedView*projection);
                }
                else if (i==3) r.SubmitTracked(size.Width,size.Height,fixedView*projection);
                else r.SubmitTracked(size.Width,size.Height,fixedView*projection,vertices);
                Check(r.PreviousPositions.IsEmpty,"Borrowed positions escaped submission");
                bool armed=scaled.SetWindowFrame(camera,fixedView,16,form.Handle,true);
                Check(armed==(i is 1 or 2 or 4 or 6),$"Incorrect tracked motion at {i}: {armed}");
                r.PresentScaled(w,h,form.Handle,true,hud);
                Check(r.LastDx12Status==Dx12Status.Applied && r.LastIntermediatePresented==(i==2),
                    $"Fixed-camera pair at {i}: {r.LastDx12Status} paired={r.LastIntermediatePresented}");
            }
            Console.WriteLine($"Scaled pairs at {h} OK, including tracked movement, idle, reset, unsynced and changing raster");
        }
        finally { FrameRenderer.DetachWindow(); FrameRenderer.Shutdown(); }
    }

    internal static void Run(FrameRenderer r,string library,string output,int w,int h)
    {
        if (!FsrSession.TryEnable(r,library,w,h,FsrMode.Quality,out var fsr,out string reason))
            throw new Exception(reason);
        using var session=fsr;
        Console.WriteLine($"FSR {fsr.Provider}, interpolation {fsr.InterpolationProvider}");
        Check(!string.IsNullOrEmpty(fsr.InterpolationProvider),"No interpolation provider");
        var focus=new Vector3(0,1.3f,0);
        var offset=new Vector3(7,17,24);
        var proj=Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
        var camera=FsrCamera.Orthographic(.1f,150,27f*h/w,offset.Length());
        var generated=new Half[w*h*4];
        var pixels=new byte[w*h*4];
        var hud=new byte[pixels.Length];
        for (int i=0;i<32*4;i+=4) hud[i]=hud[i+2]=hud[i+3]=255;
        byte[] before=[],after=[],mid=[];
        void Render(float step,bool capture,string? name,bool expectPair=false,bool interpolate=true)
        {
            var eye=focus+Vector3.Transform(offset,Matrix4x4.CreateRotationY(step*.008f));
            var view=Matrix4x4.CreateLookAt(eye,focus,Vector3.UnitY);
            if (interpolate) fsr.SetInterpolationFrame(camera,view,1000f/60,capture);
            else fsr.SetFrame(camera,1000f/60);
            r.Submit(fsr.RenderWidth,fsr.RenderHeight,view*proj);
            r.PresentScaled(w,h,0,hud:hud,hudRevision:1);
            // Synchronize the module's own readback before any screen download.
            bool got=fsr.TryCaptureIntermediate(generated);
            r.Capture(pixels);
            Check(r.LastDx12Status==Dx12Status.Applied,$"{step} {r.LastDx12Status} {fsr.Statistics}");
            Check(pixels[0]==255 && pixels[1]==0 && pixels[2]==255,"Lost final HUD");
            if (name is "before" or "variable-before") before=pixels.ToArray();
            if (name is "after" or "variable-after") after=pixels.ToArray();
            if (name!=null) Save(Path.Combine(output,name+".png"),w,h,pixels);
            Check(got==expectPair,$"Unexpected pair at {step} {fsr.Statistics}");
            Check(!fsr.TryCaptureIntermediate(generated),"Repeated readback");
            if (!got) return;
            for (int i=0;i<pixels.Length;i+=4)
            {
                pixels[i]=Encode(generated[i+2]);
                pixels[i+1]=Encode(generated[i+1]);
                pixels[i+2]=Encode(generated[i]);
                pixels[i+3]=255;
            }
            Check(pixels[0]!=255 || pixels[1]!=0 || pixels[2]!=255,"HUD leaked into interpolation");
            if (name is "after" or "variable-after") mid=pixels.ToArray();
            if (name!=null) Save(Path.Combine(output,name+"-middle.png"),w,h,pixels);
        }
        static void Reject(Action call)
        {
            try { call(); }
            catch (ArgumentException) { return; }
            throw new Exception("Invalid interpolation input");
        }
        Reject(()=>fsr.SetInterpolationFrame(camera,proj,16));
        Reject(()=>fsr.SetInterpolationFrame(camera,Matrix4x4.CreateScale(-1,1,1),16));
        Reject(()=>fsr.SetInterpolationFrame(camera,Matrix4x4.CreateTranslation(float.NaN,0,0),16));
        Reject(()=>fsr.TryCaptureIntermediate(generated.AsSpan(1)));

        Render(-6,true,null);
        for (int i=-5;i<0;i++) Render(i,false,null);
        Render(0,false,"before");
        Render(1,true,"after",true);
        Render(2,true,null,true);
        Render(3,true,null,true);
        r.ResetMotionHistory();
        // Render the actual midpoint from geometry with a matched warm-up.
        Render(-6.5f,true,null);
        for (int i=-5;i<=0;i++) Render(i-.5f,false,null);
        Render(.5f,false,"reference");
        var reference=pixels.ToArray();
        void Compare(string label)
        {
            long old=0,current=0,blend=0,middle=0;
            for (int i=4*w;i<pixels.Length;i++)
            {
                if ((i&3)==3) continue;
                old+=Math.Abs(before[i]-reference[i]);
                current+=Math.Abs(after[i]-reference[i]);
                blend+=Math.Abs((before[i]+after[i]+1)/2-reference[i]);
                middle+=Math.Abs(mid[i]-reference[i]);
            }
            double count=w*(h-1)*3;
            Console.WriteLine(FormattableString.Invariant(
                $"{label} RGB MAE before={old/count:F3} after={current/count:F3} blend={blend/count:F3} middle={middle/count:F3}"));
            Check(middle<Math.Min(Math.Min(old,current),blend),"Expected a reconstructed midpoint");
        }
        Compare("Fixed");

        var range=fsr.InputRange;
        if (range.CanReduce)
        {
            void Size(int percent)
            {
                var size=range.Scale(percent);
                Check(fsr.TrySetRenderSize(size.Width,size.Height),"Rejected FSR input");
                Console.WriteLine($"Input {size.Width}x{size.Height}");
            }

            r.ResetMotionHistory();
            Render(-6,true,null);
            for (int i=-5;i<0;i++) Render(i,false,null);
            Render(0,false,"variable-before");
            uint resets=fsr.Statistics.Resets;
            Size(85);
            Render(1,true,"variable-after",true);
            Compare("Variable");
            Size(67);
            Render(2,true,null,true);
            Size(100);
            Render(3,true,null,true);
            if (range.CanIncrease)
            {
                Check(range.MaxWidth==w && range.MaxHeight==h,"Incomplete FSR full range");
                Check(fsr.TrySetRenderSize(w,h),"Rejected full-resolution input");
                Render(3.25f,true,null,true);
                Check(fsr.TrySetRenderSize(w*85/100,h*85/100),"Rejected 85% input");
                Render(3.5f,true,null,true);
            }
            Check(fsr.Statistics.Resets==resets,"Input resize reset FSR history");
            Size(77);
            r.ResetMotionHistory();
            Render(4,true,null);
            Check(fsr.Statistics.Resets==resets+1,"Camera cut did not reset FSR");
            Size(100);
            Render(5,true,null,true);
        }
        // Omitting a pose breaks the pair. Captures must not survive the gap.
        Render(1.5f,false,null,interpolate:false);
        Render(2.5f,true,null);
        Render(3.5f,true,null,true);
        int nextHeight=h==1080 ? 1440 : 1080;
        h=nextHeight;
        w=h*16/9;
        pixels=new byte[w*h*4];
        generated=new Half[w*h*4];
        Array.Resize(ref hud,pixels.Length);
        r.ReversedZ=true;
        Check(fsr.TryConfigure(w,h,FsrMode.NativeAA,out reason),reason);
        proj=Matrix4x4.CreateOrthographic(27,27f*h/w,150,.1f);
        Render(4.5f,true,null);
        Render(5.5f,true,null,true);
        r.ResetMotionHistory();
        float fov=2*MathF.Atan(27f*h/w/2/offset.Length());
        proj=Matrix4x4.CreatePerspectiveFieldOfView(fov,16f/9,.1f,150);
        proj.M33=-proj.M33-1;
        proj.M43=-proj.M43;
        camera=FsrCamera.Perspective(.1f,150,fov);
        Render(6.5f,true,null);
        Render(7.5f,true,null,true);
        Console.WriteLine($"Captured after resize to {w}x{h} and reverse-Z camera cut");
    }
}
