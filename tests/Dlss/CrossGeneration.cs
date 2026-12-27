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

    internal static void Run(string fsr,string root,int h,string output,string dlss,string xess,
        bool expect,bool testGuides,bool legacy)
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
                r.PairIntervalMicros=guided ? 1500u : 0;
                bool available=expect && enabled && !(guided && legacy);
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
                    r.PresentScaled(w,h,form.Handle,sync,hud,planes,pixelShader:"return a;");
                    if(!settled)continue;
                    Check(view.LastFrame==new ReconstructionFrame(method,NativePassStatus.Applied),
                        $"Lost {method} at {i}: {view.LastFrame} {view.GenerationReason}");
                    accepted++;
                    if(guided)Check(FrameRenderer.ActiveRayIndirect,"No ray inputs");
                    if(r.LastIntermediatePresented)
                    {
                        pairs++;
                        Check(r.LastPairIntervalMicros>=r.PairIntervalMicros,"Missing pair timing");
                    }
                    else Check(r.LastPairIntervalMicros==0,"Stale pair timing");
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
                Console.WriteLine($"{method} {percent}%, reverse={r.ReversedZ} guided={guided} real={accepted} pairs={pairs} {view.InterpolationProvider} {view.GenerationReason}");
            }
            Test(ReconstructionMethod.Dlss,67,true);
            Test(ReconstructionMethod.Dlss,100,false);
            if(testGuides)Test(ReconstructionMethod.Dlss,67,false,guided:true);
            r.ReversedZ=true;
            if(testGuides)Test(ReconstructionMethod.Dlss,100,false,guided:true);
            Test(ReconstructionMethod.Xess,67,true);
            Test(ReconstructionMethod.Xess,100,false);
            Test(ReconstructionMethod.Xess,100,false,false);
        }
        finally { FrameRenderer.DetachWindow(); FrameRenderer.Shutdown(); }
    }
}
