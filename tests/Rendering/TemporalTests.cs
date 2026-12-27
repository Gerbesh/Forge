using Forge;
using System.Numerics;

internal static class TemporalTests
{
    // At z = -6 both projections show exactly 16 by 9 world units.
    static Vertex[] Scene(bool covered, bool reversed)
    {
        List<Vertex> mesh=[];
        void Panel(float x, uint id, float z=-6)
        {
            float k=reversed ? -z/6 : 1;
            Vertex V(float dx,float y) => new(new((x+dx)*k,y*k,z),Vector3.Zero,new(.3f,.6f,.2f),id);
            mesh.AddRange([V(-.8f,-1),V(.8f,-1),V(.8f,1),V(.8f,1),V(-.8f,1),V(-.8f,-1)]);
        }
        Panel(-2,7);
        if(covered)Panel(-2,7,-3);   // Same ID, closer depth.
        Panel(0,8);                 // Unchanged reference.
        Panel(2,covered ? 9u : 10u); // Same depth, different ID.
        return mesh.ToArray();
    }

    public static void Check(int w,int h)
    {
        TemporalPlaneTests.Check(w,h);
        Edge(w,h);
        var (otherW,otherH)=w==1920 ? (2560,1440) : (1920,1080);
        var pixels=new byte[4*Math.Max(w*h,otherW*otherH)];
        var hud=new byte[4*w*h];
        int mark=(h/2*w+w/2)*4;
        hud[mark]=hud[mark+2]=hud[mark+3]=255;
        int Rgb(int i) => pixels[i] | pixels[i+1]<<8 | pixels[i+2]<<16;

        foreach(bool reversed in new[]{false,true})
        foreach(int percent in new[]{67,100})
        {
            var r=new FrameRenderer { TemporalReconstruction=true, DebugTemporal=true, ReversedZ=reversed };
            int sw=w*percent/100,sh=h*percent/100;
            var camera=Matrix4x4.CreateOrthographic(16,9,.5f,25);
            if(reversed)
            {
                camera=Matrix4x4.CreatePerspectiveFieldOfView(2*MathF.Atan(.75f),16f/9,.5f,25);
                camera.M33=.5f/(25-.5f);
                camera.M43=25*camera.M33;
            }
            void Require(bool ok,string detail)
            {
                if(!ok)throw new Exception($"Temporal {w}x{h} {percent}% reversed={reversed}: {detail}");
            }
            void Frame(FrameRenderer owner,bool marked=false,bool resize=false)
            {
                var (dw,dh)=resize ? (otherW,otherH) : (w,h);
                owner.Submit(sw,sh,camera);
                var offset=owner.SampleOffset;
                Require(owner.MotionVectors && MathF.Abs(offset.X)<1 && MathF.Abs(offset.Y)<1,
                    $"invalid sample offset {offset} or missing motion");
                var point=owner.Project(new(.375f,-.3125f,-6));
                var expected=new Vector2(sw*(.5f+.375f/16),sh*(.5f+.3125f/9));
                Require(Vector2.Distance(point,expected)<.002f,$"jittered Project {point}, expected {expected}");
                ReadOnlySpan<byte> overlay=marked ? hud : default;
                if(dw==sw && dh==sh)owner.Present(0,hud:overlay);
                else owner.PresentScaled(dw,dh,0,hud:overlay);
                owner.Capture(pixels.AsSpan(0,dw*dh*4));
            }
            void History(string stage,bool center,bool? sides=null,bool resized=false)
            {
                var (dw,dh)=resized ? (otherW,otherH) : (w,h);
                for(int i=-1;i<=1;i++)
                {
                    bool accepted=i==0 ? center : sides??center;
                    int rgb=Rgb(4*((dh/2+dh/32)*dw+dw/2+i*dw/8));
                    Require(rgb==(accepted ? 0x00ff00 : 0xff0000),
                        $"{stage} panel {i} expected {(accepted?"accept":"reject")}, got #{rgb:x6}");
                }
            }

            r.SetScene(Scene(true,reversed));
            Frame(r);
            History("cold",false);
            var first=r.SampleOffset;
            Frame(r);
            History("stationary",true);
            Require(first!=r.SampleOffset,"sample sequence did not advance");
            var exposed=Scene(false,reversed);
            r.SetScene(exposed);
            Frame(r);
            History("visibility change",true,false);
            Frame(r);
            History("recovered",true);

            int x=5*sw/8,y=sh/2;
            var z=r.CaptureDepth(new float[sw*sh]);
            var shiftedHit=new Vector3(16*(x+.5f-r.SampleOffset.X)/sw-8,4.5f-9*(y+.5f-r.SampleOffset.Y)/sh,-6);
            Require(z.Offset==r.SampleOffset && z.SurfaceAt(x,y) is Vector3 surface &&
                Vector3.Distance(surface,shiftedHit)<.00025f && z.SurfaceAt(-1,0)==null,
                "depth readback missed the raster sample");
            Require(r.Ids.IsEmpty && r.Depth.IsEmpty,"depth readback populated centered picks");
            try { r.CaptureDepth(new float[1]); throw new Exception("accepted short depth output"); }
            catch (ArgumentException) {}
            r.ReadPicking();
            var hit=new Vector3(16*(x+.5f)/sw-8,4.5f-9*(y+.5f)/sh,-6);
            Require(r.IdAt(x,y)==10 && r.SurfaceAt(x,y) is Vector3 p && Vector3.Distance(p,hit)<.00025f,
                "picking replay missed the unjittered pixel center");
            r.ResetMotionHistory();
            Frame(r);
            History("reset",false);
            Require(r.SampleOffset==first,"reset did not restart the sampling sequence");
            Frame(r);
            History("after reset",true);

            if(!reversed && percent==67)
            {
                // Keep the submitted extent unchanged across display-size changes.
                Frame(r,resize:true);
                History("new output",false,resized:true);
                Frame(r);
                History("return to prior output",false);
                Frame(r);
                History("warm before ownership transfer",true);
                var other=new FrameRenderer { TemporalReconstruction=true, DebugTemporal=true };
                other.SetScene(exposed);
                Frame(other);
                History("other owner",false);
                try { r.PresentScaled(w,h,0); throw new Exception("composited another owner's frame"); }
                catch (InvalidOperationException) {}
                Frame(r);
                History("interrupted history",false);
                Frame(r);
                History("recovered ownership",true);
            }

            if(percent==100)
            {
                sw=w*67/100; sh=h*67/100;
                Frame(r);
                History("ordinary input resize",false);
                r.DynamicTemporalResolution=true;
                sw=w; sh=h;
                Frame(r);
                History("upshift",true);
                sw=w*77/100; sh=h*77/100;
                r.SetScene(Scene(true,reversed));
                Frame(r);
                History("downshift with occlusion and ID change",true,false);
                sw=w; sh=h;
                r.SetScene(exposed);
                Frame(r);
                History("upshift with disocclusion",true,false);
                Frame(r);
                History("recovered at full resolution",true);
                r.ResetMotionHistory();
                sw=w*85/100; sh=h*85/100;
                Frame(r);
                History("cut while changing scale",false);
                sw=w; sh=h;
                r.DynamicTemporalResolution=false;
                Frame(r);
                History("disabled on return",false);
            }

            r.DebugTemporal=false;
            // Compare against the same sampling phases without a HUD. Individual
            // neighbouring scene colours can differ by one display code.
            r.ResetMotionHistory();
            Frame(r);
            Frame(r);
            int left=Rgb(mark-4),right=Rgb(mark+4);
            Frame(r);
            int clean=Rgb(mark);
            r.ResetMotionHistory();
            Frame(r);
            int background=Rgb(mark);
            Require(background is not (0xff0000 or 0x00ff00 or 0xff00ff),"unexpected debug color in world history");
            Frame(r,marked:true);
            Require(Rgb(mark)==0xff00ff && Rgb(mark-4)==left && Rgb(mark+4)==right,
                "single output-pixel HUD marker blurred or moved");
            // Recompose the same submission without the HUD. A second resolve
            // would replace accumulated edges with the latest jitter sample.
            var marked=pixels.AsSpan(0,w*h*4).ToArray();
            try { r.PresentScaled(w+16,h+9,0); throw new Exception("resized a consumed frame"); }
            catch (InvalidOperationException) {}
            try { r.PresentScaled(w,h,0,pixelShader:"return vec4f(0.);"); throw new Exception("replaced a consumed compositor"); }
            catch (InvalidOperationException) {}
            r.PresentScaled(w,h,0);
            r.Capture(pixels.AsSpan(0,marked.Length));
            Require(Rgb(mark)!=0xff00ff && pixels.AsSpan(0,mark).SequenceEqual(marked.AsSpan(0,mark))
                && pixels.AsSpan(mark+4,marked.Length-mark-4).SequenceEqual(marked.AsSpan(mark+4)),
                "recomposing the HUD changed the resolved world");
            Frame(r);
            Require(Rgb(mark)==clean,"HUD retained in world history");
        }
    }

    // The projected white half-plane has a known subpixel area. Compare one
    // complete sampling cycle with centred rendering at the same input size.
    internal static void Edge(int w,int h,Action<FrameRenderer,bool> attach=null)
    {
        const float slope=.427f, intercept=.17f;
        var r=new FrameRenderer{Grade="""
            let q=vec2i(uv*vec2f(textureDimensions(object_ids)));
            return vec3f(select(0.,1.,textureLoad(object_ids,q,0).x==2u));
            """};
        var camera=Matrix4x4.CreateOrthographic(16,9,.5f,25);
        List<Vertex> mesh=[];
        void Panel(float z,uint id,bool slanted)
        {
            Vertex Point(float x,float y) => new(new(x,y,z),Vector3.UnitZ,Vector3.One,id);
            Vertex Right(float y) => Point(slanted ? intercept-slope*y : 9,y);
            mesh.AddRange([Point(-9,-5), Right(-5), Right(5), Right(5), Point(-9,5), Point(-9,-5)]);
        }
        Panel(-6,1,false);
        Panel(-4,2,true);
        r.SetScene(mesh.ToArray());
        var frame=new byte[w*h*4];
        var prior=new byte[w*h*4];
        foreach(int percent in new[]{67,100})
        {
            void Draw(bool read)
            {
                r.Submit(w*percent/100,h*percent/100,camera);
                r.PresentScaled(w,h,0);
                if(attach!=null && r.TemporalReconstruction &&
                    r.LastNativeStatus!=NativePassStatus.Applied)
                    throw new Exception($"Native edge reconstruction fell back: {r.LastNativeStatus}");
                if(read)r.Capture(frame);
            }
            (double error,double change) Measure()
            {
                double error=0,change=0;
                int n=0;
                for(int y=h/4;y<3*h/4;y++)
                {
                    var edge=w*.5+intercept*h/9+slope*(y-h*.5);
                    for(int x=(int)edge-2;x<=(int)edge+2;x++)
                    {
                        double area=0;
                        for(int i=0;i<32;i++)area+=Math.Clamp(edge+slope*(i+.5)/32-x,0,1)/32;
                        int j=4*(y*w+x);
                        error+=Math.Pow(frame[j]/255d-area,2);
                        change+=Math.Abs(frame[j]-prior[j])/255d;
                        n++;
                    }
                }
                (frame,prior)=(prior,frame);
                return (Math.Sqrt(error/n), change/n);
            }
            r.TemporalReconstruction=false;
            attach?.Invoke(r,false);
            Draw(true);
            var baseline=Measure().error;
            r.TemporalReconstruction=true;
            attach?.Invoke(r,true);
            for(int i=0;i<16;i++)Draw(attach!=null || i==15);
            Measure();
            double temporal=0,variation=0;
            for(int i=0;i<8;i++){
                Draw(true);
                var sample=Measure();
                temporal+=sample.error/8;
                variation+=sample.change/8;
            }
            Console.WriteLine($"{w}x{h} {percent}% {(attach==null?"builtin":"native")} edge RMSE {baseline:F4} -> {temporal:F4}, phase change {variation:F4}");
            if(!(baseline>.05 && temporal<baseline && variation<.05))
                throw new Exception("Temporal reconstruction did not improve the diagonal edge");
            Draw(false);
            Draw(true);
            if(!FrameRenderer.LastSceneReused)throw new Exception("Static temporal scene did not settle");
            var held=r.SampleOffset;
            Measure();
            Draw(true);
            if(held!=r.SampleOffset || !frame.AsSpan().SequenceEqual(prior))
                throw new Exception("Settled temporal colour kept changing");
            r.Submit(w*percent/100,h*percent/100,Matrix4x4.CreateTranslation(.01f,0,0)*camera);
            if(FrameRenderer.LastSceneReused || r.SampleOffset==held)
                throw new Exception("Temporal sampling did not resume on camera movement");
            r.PresentScaled(w,h,0);
        }
    }
}
