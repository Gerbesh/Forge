using Forge;
using System.Diagnostics;
using System.Numerics;

internal static class ReactiveChecks
{
    internal static void Run(FrameRenderer renderer,Guid project,string root,int w,int h,string output)
    {
        string Module(string name)=>Path.GetFullPath(Path.Combine(root,name.ToLowerInvariant(),"Forge"+name+".dll"));
        FrameRenderer.Prepare(WarmupPipelines.ForwardMotion|WarmupPipelines.Temporal);
        var modules=new ReconstructionModules(Module("Dlss"),project,Module("Xess"),Module("Fsr"));
        var focus=new Vector3(0,1.3f,0);
        var offset=new Vector3(7,17,24);
        var right=Vector3.Normalize(Vector3.Cross(Vector3.UnitY,offset));
        var up=Vector3.Normalize(Vector3.Cross(offset,right));
        var camera=FsrCamera.Orthographic(.1f,150,27f*h/w,offset.Length());
        var v=Matrix4x4.CreateLookAt(focus+offset,focus,Vector3.UnitY);
        var lens=Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
        var plane=OverlayQuad.World(0,focus+offset*.45f,right*8,-up*6,new(.20f,.20f,.20f,1)).BeforeReconstruction();
        var pixels=new byte[w*h*4];
        renderer.Dx12SlotWaitMicros=8000;
        using var view=new ScaledReconstruction(renderer,modules);
        // A 5px white stripe at 18% opacity moves 3px per submitted frame.
        // On this 20% grey panel, premultiplied BGRA8 should read 88 in the
        // stripe and 51 in the uncovered pixels directly behind it.
        void Test(ReconstructionMethod method,int scale,bool rr,int mode)
        {
            view.RayReconstruction=rr;
            renderer.RayIndirect=rr ? new(2.4f) : default;
            string label=$"{method}-{scale}"+(rr?"-rr":"")+(mode switch {1=>"-mask",2=>"-motion",_=>"-plain"});
            var clock=Stopwatch.StartNew();
            int applied=0;
            double current=0,wake=0,peak=0;
            for(int i=-1;i<20;)
            {
                if(clock.Elapsed.TotalSeconds>55)throw new TimeoutException(label);
                var input=view.Begin(method,w,h,w*scale/100,h*scale/100);
                bool settled=!view.Preparing;
                if(i==0)renderer.ResetMotionHistory();
                int dx=(Math.Max(9,i)-14)*3;
                float px=27f/w;
                var stripe=OverlayQuad.World(0,focus+offset*.65f+right*(dx*px),right*(5*px),-up*4,
                    new(.18f,.18f,.18f,.18f));
                int lastDx=(Math.Max(9,i-1)-14)*3;
                stripe=mode==2 ? stripe.TrackTranslation(focus+offset*.65f+right*(lastDx*px),.1f,1) :
                    stripe.BeforeReconstruction(mode);
                renderer.RayCamera=(v,lens);
                renderer.Submit(input.Width,input.Height,v*lens);
                view.SetFrame(camera,16);
                renderer.PresentScaled(w,h,0,false,quads:[plane,stripe],pixelShader:"return a;");
                renderer.Capture(pixels);
                if(!settled)continue;
                if(view.LastFrame!=new ReconstructionFrame(method,NativePassStatus.Applied) ||
                    renderer.Dx12Effect.RayGuides!=rr || input.Settings.RayReconstruction!=rr)
                    throw new Exception($"{label} {i} {view.LastFrame} {view.Reason} {view.RayFallbackReason}");
                if(i>=10)
                {
                    for(int y=h/2-64;y<h/2+64;y++)
                    for(int x=-1;x<=0;x++)
                    {
                        int j=4*(w*y+w/2+x+dx)+1;
                        current+=Math.Abs(pixels[j]-88);
                    }
                    // A clean trailing edge can hide copies from older frames.
                    // Measure the full swept area, including afterimages at a
                    // distance of several frame intervals from the edge.
                    for(int behind=4;behind<36;behind++)
                    {
                        double column=0;
                        for(int y=h/2-64;y<h/2+64;y++)
                            column+=Math.Abs(pixels[4*(w*y+w/2+dx-behind)+1]-51);
                        peak=Math.Max(peak,column/128);
                        wake+=column;
                    }
                    applied++;
                }
                if(i==15)InterpolationChecks.Save(Path.Combine(output,label+".png"),w,h,pixels);
                i++;
            }
            double count=128*2*applied;
            current/=count;
            wake/=128*32*applied;
            Console.WriteLine($"{label} stripe={current:F2} trail={wake:F2} peak={peak:F2}");
            if(mode==2 && (current>3 || wake>3 || peak>8))
                throw new Exception($"Moving stripe lost contrast or left a trail: {label}");
        }
        foreach(int mode in new[]{0,1,2})
        {
            Test(ReconstructionMethod.Dlss,67,false,mode);
            Test(ReconstructionMethod.Dlss,100,false,mode);
            Test(ReconstructionMethod.Dlss,67,true,mode);
            Test(ReconstructionMethod.Fsr,67,false,mode);
            Test(ReconstructionMethod.Xess,67,false,mode);
        }
    }
}
