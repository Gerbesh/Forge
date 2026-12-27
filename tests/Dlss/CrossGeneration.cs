using Forge;
using System.Diagnostics;
using System.Numerics;

internal static class CrossGeneration
{
    static void Check(bool ok,string reason)
    {
        if(!ok) throw new InvalidOperationException(reason);
    }

    const float Step=.26f, Span=27;

    // A lateral orthographic pan moves every stationary surface the same
    // distance at output resolution. Match a sparse central patch, away
    // from the HUD and disoccluded edges, without using the motion buffer.
    static void CheckPan(byte[] first,byte[] middle,byte[] last,int w,int h)
    {
        float travel=w*Step/Span;
        int Shift(byte[] a,byte[] b)
        {
            long best=long.MaxValue;
            int shift=0;
            for(int dx=0;dx<=Math.Ceiling(travel)+3;dx++)
            {
                long error=0;
                for(int y=h/4;y<3*h/4;y+=4)
                    for(int x=w/4;x<3*w/4;x+=4)
                    {
                        int green=4*(w*y+x)+1;
                        error+=Math.Abs(a[green]-b[green-4*dx]);
                    }
                if(error<best) { best=error; shift=dx; }
            }
            return shift;
        }
        int full=Shift(first,last),left=Shift(first,middle),right=Shift(middle,last);
        Check(Math.Abs(full-travel)<=1.5f && Math.Abs(left-travel/2)<=1.5f &&
            Math.Abs(right-travel/2)<=1.5f,$"Pan expected {travel:F1}px, got {full}px via {left}px + {right}px");
    }

    // Fit the orientation and length of a translucent rectangle by colour only.
    static (double Angle,double Width) Bar(byte[] image,int w,int h)
    {
        double n=0,xx=0,xy=0,yy=0;
        for(int y=h/4;y<3*h/4;y++)
        for(int x=w/4;x<3*w/4;x++)
        {
            int k=4*(y*w+x);
            if(image[k]<155 || image[k+2]<155 || image[k+1]>85)continue;
            double dx=x+.5-w*.5,dy=h*.5-y-.5;
            n++;xx+=dx*dx;xy+=dx*dy;yy+=dy*dy;
        }
        Check(n>w*h*.01,"Missing bar or application parameter D");
        double variance=(xx+yy+Math.Sqrt((xx-yy)*(xx-yy)+4*xy*xy))/(2*n);
        return (Math.Atan2(2*xy,xx-yy)*90/Math.PI, Math.Sqrt(12*variance)*Span/w);
    }

    internal static void Run(string fsr,string root,int h,string output,string dlss,string xess,
        bool expect,bool testGuides,bool legacy,bool fixedOnly)
    {
        int w=h*16/9;
        var modules=new ReconstructionModules(dlss,Guid.Parse("2585d5c9-cccb-4c8d-81ab-6e6871ad544a"),xess,fsr);
        using var form=WindowFixture.Open(root,h,out var mesh);
        try
        {
            var r=new FrameRenderer { PresentIntermediates=true, RepeatPairOverlays=true, Dx12SlotWaitMicros=8000 };
            var focus=new Vector3(0,1.3f,0);
            var offset=new Vector3(7,17,24);
            var right=Vector3.Normalize(Vector3.Cross(Vector3.UnitY,offset));
            var camera=FsrCamera.Orthographic(.1f,150,Span*h/w,offset.Length());
            FrameRenderer.Prepare(WarmupPipelines.ForwardMotion|WarmupPipelines.ForwardMotionReversed|WarmupPipelines.Temporal);
            r.SetScene(mesh.Buffer.AsSpan(0,mesh.Count),focus,.3f);
            using var view=new ScaledReconstruction(r,modules) {CrossVendorGeneration=true};
            var source=new byte[w*h*4];
            var middle=new byte[source.Length];
            var prior=new byte[source.Length];
            var hud=new byte[source.Length];
            for(int y=16;y<64;y++)
                for(int x=16;x<64;x++)
                    hud[(w*y+x)*4+1]=hud[(w*y+x)*4+3]=255;
            int marker=(w*32+32)*4;
            void Test(ReconstructionMethod method,int percent,bool dynamic,bool enabled=true,bool guided=false)
            {
                view.CrossVendorGeneration=enabled;
                view.RayReconstruction=guided;
                r.RayIndirect=guided ? new(2.4f) : default;
                r.PairIntervalMicros=1500;
                try { r.SetNextPairBudget(TimeSpan.Zero,1501); throw new Exception("Invalid minimum"); }
                catch (ArgumentOutOfRangeException) { }
                int late=0;
                bool available=expect && enabled && !(guided && (legacy || fixedOnly && dynamic));
                var clock=Stopwatch.StartNew();
                int pairs=0,accepted=0;
                r.ResetMotionHistory();
                for(int i=0;i<13;)
                {
                    if(clock.Elapsed.TotalSeconds>55)throw new TimeoutException(method.ToString());
                    int scale=dynamic && i is 5 or 6 ? 78 : percent;
                    var size=view.Begin(method,w,h,w*scale/100,h*scale/100,dynamic);
                    bool settled=!view.Preparing && !view.GenerationPreparing;
                    if(settled)
                    {
                        Check(size.Settings.Method==method,$"Unexpected {size} {view.Reason}");
                        Check((view.InterpolationProvider!=null)==available,
                            $"Generator {view.InterpolationProvider} {view.GenerationReason}");
                        Check(size.Settings.RayReconstruction==guided && r.Dx12Effect.RayGuides==guided,
                            $"Lost guides {size.Settings} {view.RayFallbackReason}");
                        Check(guided ? view.InputRange?.Contains(size.Width,size.Height)==true &&
                            (size.Settings.Preset==ReconstructionPreset.Native)==(scale==100) :
                            (size.Width,size.Height)==(w*scale/100,h*scale/100),"Wrong input size");
                        if(guided && dynamic)
                        {
                            Check((size.Width,size.Height)==(w*scale/100,h*scale/100) && r.Dx12Effect.DynamicInput,
                                "Dynamic guided size not applied");
                            if(fixedOnly)Check(view.GenerationReason.Contains("v10"),"No variable pair diagnostic");
                        }
                        if(guided && legacy)Check(view.GenerationReason.Contains("v7"),"Missing ABI diagnostic");
                    }
                    if(settled && i==8) r.ResetMotionHistory();
                    bool shot=settled && i==6 && available;
                    if(shot)r.RequestPairCapture();
                    var target=focus+right*(Step*(i-6));
                    var v=Matrix4x4.CreateLookAt(target+offset,target,Vector3.UnitY);
                    var projection=Matrix4x4.CreateOrthographic(Span,Span*h/w,r.ReversedZ ? 150:.1f,r.ReversedZ ? .1f:150);
                    r.RayCamera=(v,projection);
                    r.Submit(size.Width,size.Height,v*projection);
                    bool sync=i!=9;
                    bool armed=view.SetWindowFrame(camera,v,16,form.Handle,sync,layered:true);
                    // Change the raster with the optional mask tail attached.
                    // Keep the plane out of the central pan measurement and
                    // remove it before the cut and unsynchronised presentation.
                    Vector3 spot=focus-right*9;
                    OverlayQuad[] planes=i is >=4 and <=6 or 10 ?
                        [OverlayQuad.World(0,spot,right,-Vector3.UnitY,new(.4f,.12f,0,.4f),depthBias:-1)
                            .TrackTranslation(spot,.3f,1)] : [];
                    // A missed deadline must consume only this presentation's budget,
                    // including a camera cut and an unsynchronized single swap.
                    bool expired=i is 3 or 5 or 8 or 9 or 11;
                    bool scheduled=(expired || i==6) && r.SetNextPairBudget(
                        expired ? TimeSpan.Zero : TimeSpan.FromSeconds(1),450);
                    if (available && expired && !fixedOnly && !legacy) Check(scheduled,"No pair budget support");
                    r.PresentScaled(w,h,form.Handle,sync,hud,planes,pixelShader:"return a;");
                    if(!settled)continue;
                    Check(view.LastFrame==new ReconstructionFrame(method,NativePassStatus.Applied),
                        $"Lost {method} at {i}: {view.LastFrame} {view.GenerationReason}");
                    accepted++;
                    if(guided)Check(FrameRenderer.ActiveRayIndirect,"No ray inputs");
                    if(r.LastIntermediatePresented)
                    {
                        pairs++;
                        uint requested=scheduled && expired ? 450u : r.PairIntervalMicros;
                        if(requested==450) late++;
                        Check(r.LastPairTargetMicros==requested && r.LastPairIntervalMicros>=requested,"Incorrect pair timing");
                    }
                    else Check(r.LastPairIntervalMicros==0 && r.LastPairTargetMicros==0,"Stale pair timing");
                    if(!available || i is 8 or 9)
                        Check(!armed && !r.LastIntermediatePresented,"Unexpected swap");
                    if(i==5 && available)r.Capture(prior);
                    if(shot)
                    {
                        r.Capture(source);
                        Check(r.TryCapturePair(middle),"Missing pair capture");
                        Check(source[marker+1]==255 && middle[marker+1]==255 && middle[marker+2]==0,"Lost HUD");
                        CheckPan(prior,middle,source,w,h);
                        long brightness=0,reference=0;
                        for(int j=w*h;j<source.Length;j+=4)
                        {
                            brightness+=2*middle[j+1];
                            reference+=source[j+1]+prior[j+1];
                        }
                        Check(Math.Abs(brightness-reference)<reference/20,"Unexpected transfer function");
                        string id=Path.Combine(output,$"{method}-{percent}-{h}"+(guided ? "-rr" : ""));
                        InterpolationChecks.Save(id+"-first.png",w,h,prior);
                        InterpolationChecks.Save(id+"-middle.png",w,h,middle);
                        InterpolationChecks.Save(id+"-last.png",w,h,source);
                    }
                    i++;
                }
                Check(available ? pairs>=7 : pairs==0,$"Expected pairs for {method}, got {pairs}");
                if(available && !fixedOnly && !legacy)Check(late>=2,"Missing late frame coverage");
                r.PairIntervalMicros=0;
                Console.WriteLine($"{method} {percent}%, reverse={r.ReversedZ} guided={guided} real={accepted} pairs={pairs} {view.InterpolationProvider} {view.GenerationReason}");
            }
            Test(ReconstructionMethod.Dlss,67,true);
            Test(ReconstructionMethod.Dlss,100,false);
            if(testGuides)Test(ReconstructionMethod.Dlss,67,true,guided:true);
            r.ReversedZ=true;
            if(testGuides)Test(ReconstructionMethod.Dlss,100,false,guided:true);
            Test(ReconstructionMethod.Xess,67,true);
            Test(ReconstructionMethod.Xess,100,false);
            Test(ReconstructionMethod.Xess,100,false,false);
            void Spin(ReconstructionMethod method)
            {
                view.CrossVendorGeneration=true;
                view.RayReconstruction=false;
                r.RayIndirect=default;
                r.ReversedZ=false;
                r.ResetMotionHistory();
                var batch=new WorldPlaneBatch();
                var clock=Stopwatch.StartNew();
                var up=Vector3.Normalize(Vector3.Cross(offset,right));
                var v=Matrix4x4.CreateLookAt(focus+offset,focus,Vector3.UnitY);
                var lens=Matrix4x4.CreateOrthographic(Span,Span*h/w,.1f,150);
                var backdrop=OverlayQuad.World(0,focus+offset*.3f,right*30,-up*20,default,
                    d:new(.06f,.1f,.14f,1),depthBias:-1).BeforeReconstruction();
                int paired=0;
                for(int i=0;i<15;)
                {
                    if(clock.Elapsed.TotalSeconds>55)throw new TimeoutException("Rotating "+method);
                    var size=view.Begin(method,w,h,w*67/100,h*67/100);
                    bool settled=!view.Preparing && !view.GenerationPreparing;
                    bool shot=settled && i==9;
                    if(shot)r.RequestPairCapture();
                    int step=Math.Clamp(i-8,-4,4);
                    var (s,c)=MathF.SinCos(step*4*MathF.PI/180);
                    var bar=OverlayQuad.World(1,focus+offset*.5f,
                        (right*c+up*s)*(7+.4f*step),(right*s-up*c)*1.6f,default,
                        d:new(.88f,.09f,.88f,.88f),depthBias:-1);
                    r.Submit(size.Width,size.Height,v*lens);
                    batch.Begin(r);
                    batch.Add(backdrop);
                    batch.Track(17,bar,.5f,.85f);
                    bool timed=shot && r.TryRequestTiming(155);
                    bool armed=view.SetWindowFrame(camera,v,16,form.Handle,true,layered:true,animated:batch.Animated);
                    r.PresentScaled(w,h,form.Handle,true,hud,batch.Quads,pixelShader:"return d;");
                    if(!settled)continue;
                    bool moved=i is >=5 and <=12;
                    Check(batch.Animated==moved && armed==moved,$"Plane history {method} {i} {batch.Animated}/{armed} {view.GenerationReason}");
                    Check(view.LastFrame==new ReconstructionFrame(method,NativePassStatus.Applied),"Lost reconstruction during rotation");
                    if(!moved)Check(!r.LastIntermediatePresented,"Generated idle frame");
                    if(r.LastIntermediatePresented)paired++;
                    if(i==8)r.Capture(prior);
                    if(shot)
                    {
                        r.Capture(source);
                        Check(r.TryCapturePair(middle),"No intermediate for rotating plane");
                        if(timed)
                        {
                            Check(FrameRenderer.TryReadScreenTiming(out var ticket,out var times,out var phases) &&
                                ticket==155 && times.Screen>0,"Pair timing missing");
                            if(phases.Available)
                                Check(phases.Planes>0 && phases.Reconstruction>0 && phases.Composition>0 &&
                                    phases.Postprocess>=0 &&
                                    Math.Abs(times.Screen-phases.Planes-phases.Reconstruction-phases.Composition)<.00001,
                                    $"Pair timing {phases} disagrees with {times.Screen}");
                            Console.WriteLine($"Paired {method} {h} {phases}");
                        }
                        var a=Bar(prior,w,h);var b=Bar(middle,w,h);var z=Bar(source,w,h);
                        Console.WriteLine($"Spin {method} {h} angle {a.Angle:F2}/{b.Angle:F2}/{z.Angle:F2} width {a.Width:F3}/{b.Width:F3}/{z.Width:F3}");
                        string id=Path.Combine(output,$"Spin-{method}-{h}");
                        InterpolationChecks.Save(id+"-first.png",w,h,prior);
                        InterpolationChecks.Save(id+"-middle.png",w,h,middle);
                        InterpolationChecks.Save(id+"-last.png",w,h,source);
                        Check(Math.Abs(a.Angle)<.4 && Math.Abs(z.Angle-4)<.4 &&
                            Math.Abs(b.Angle-2)<.8 && Math.Abs(a.Width-7)<.08 &&
                            Math.Abs(b.Width-7.2)<.12 && Math.Abs(z.Width-7.4)<.08,
                            "Incorrect rotation or scale in reconstructed pair");
                    }
                    i++;
                }
                Check(paired>=6,"Missing rotating frames");
            }
            if(expect && !legacy)
            {
                Spin(ReconstructionMethod.Dlss);
                Spin(ReconstructionMethod.Xess);
                Spin(ReconstructionMethod.Fsr);
            }
        }
        finally { FrameRenderer.DetachWindow(); FrameRenderer.Shutdown(); }
    }
}
