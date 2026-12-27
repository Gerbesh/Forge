using Forge;
using System.Diagnostics;
using System.Numerics;

internal static class CrossGeneration
{
    static void Check(bool ok,string reason)
    {
        if(!ok) throw new InvalidOperationException(reason);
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
            var camera=FsrCamera.Orthographic(.1f,150,27f*h/w,offset.Length());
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
                    var target=focus+right*(.26f*(i-6));
                    var v=Matrix4x4.CreateLookAt(target+offset,target,Vector3.UnitY);
                    var projection=Matrix4x4.CreateOrthographic(27,27f*h/w,r.ReversedZ ? 150:.1f,r.ReversedZ ? .1f:150);
                    r.RayCamera=(v,projection);
                    r.Submit(size.Width,size.Height,v*projection);
                    bool sync=i!=9;
                    bool armed=view.SetWindowFrame(camera,v,16,form.Handle,sync,layered:true);
                    r.PresentScaled(w,h,form.Handle,sync,hud);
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
                        int a=0,b=0;
                        long brightness=0,reference=0;
                        for(int j=w*h;j<source.Length;j+=4)
                        {
                            brightness+=2*middle[j+1];
                            reference+=source[j+1]+prior[j+1];
                            if(Math.Abs(middle[j]-source[j])>5)a++;
                            if(Math.Abs(middle[j]-prior[j])>5)b++;
                        }
                        Check(a>w*h/150 && b>w*h/150,$"Repeated endpoints {a} {b}");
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
