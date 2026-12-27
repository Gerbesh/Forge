using Forge;
using System.Numerics;

internal static class TemporalPlaneTests
{
    internal static void Check(int w, int h)
    {
        var pixels = new byte[4*w*h];
        var hud = new byte[pixels.Length];
        int At(int x) => 4*(w*(h/2)+w/2+x*w/16);
        int Rgb(int x) => pixels[At(x)] | pixels[At(x)+1]<<8 | pixels[At(x)+2]<<16;
        void Require(bool ok, string detail)
        {
            if (!ok) throw new Exception($"TAA planes {w}x{h}: {detail}");
        }
        Vertex V(float x, float y) => new(new(x,y,-6), Vector3.Zero, Vector3.One, 41);
        var r = new FrameRenderer
        {
            TemporalReconstruction=true, TemporalCycles=1,
            DynamicTemporalResolution=true, TemporalWorldPlanes=true, DebugTemporal=true,
            Grade="return vec3f(.2);"
        };
        r.SetScene([V(-16,-9), V(16,-9), V(0,18)]);
        var camera = Matrix4x4.CreateOrthographic(16, 9, .5f, 20);
        OverlayQuad Plane(int x, float z=-2) => OverlayQuad.World(0, new(x,0,z),
            new(1,0,0), new(0,-2,0), new(.5f,0,.5f,.5f));
        void Draw(int scale, params OverlayQuad[] quads)
        {
            r.Submit(w*scale/100,h*scale/100,camera);
            bool timed = r.TryRequestTiming(154);
            r.PresentScaled(w,h,0,quads:quads);
            r.Capture(pixels);
            if(timed)
            {
                Require(FrameRenderer.TryReadScreenTiming(out var ticket,out var times,out var detail) &&
                    ticket==154 && times.Screen>0 && times.Screen<1000,"missing layered screen interval");
                if(detail.Available)
                    Require(Math.Abs(detail.Planes+detail.Reconstruction+detail.Composition-times.Screen)<.00001
                        && detail.Postprocess>=0 && (quads.Length!=0 || detail.Planes==0),
                        $"invalid screen phases {detail} total {times.Screen}");
                else Require(detail==new ScreenTiming(-1,-1,-1,-1),"partial timing data");
            }
        }
        void Accepted(int x, bool expected, string stage)
        {
            Require(Rgb(x)==(expected?0x00ff00:0xff0000), $"{stage} at {x} got #{Rgb(x):x6}");
        }

        foreach (bool reversed in new[] { false, true })
        {
            r.ResetMotionHistory();
            r.ReversedZ = reversed;
            if (reversed)
            {
                camera.M33=1/19.5f;
                camera.M43=20/19.5f;
            }
            // The plane moves over a static wall. The two swaps of raster
            // size exercise independent motion, previous depth and mask grids.
            Draw(100,Plane(-2).TrackTranslation(new(-2,0,-2)));
            Accepted(-2,false,"cold");
            Draw(67,Plane(2).TrackTranslation(new(-2,0,-2)));
            Accepted(2,true,"tracked destination");
            Accepted(-2,false,"newly exposed wall");
            Accepted(0,true,"unaffected wall");
            var marked=Plane(0) with { A=Vector4.One };
            Draw(100,marked.BeforeReconstruction(1), Plane(-2,-9).BeforeReconstruction(1));
            Accepted(0,false,"reactive");
            Accepted(-2,true,"behind wall");
            Accepted(2,false,"removed tracked plane");
            Draw(67);
            Accepted(0,false,"uncovered from prior mask");
            Accepted(-2,true,"mask outside the sample");
            Draw(67);
            Accepted(0,true,"prior mask expired");
            Draw(67,Plane(0).BeforeReconstruction(1));
            Accepted(0,true,"partial response");
        }

        r.DebugTemporal=false;
        r.ResetMotionHistory();
        var pane=Plane(0).BeforeReconstruction(1);
        for (int i=0;i<11;i++)
        {
            r.Submit(w*67/100,h*67/100,camera);
            r.PresentScaled(w,h,0,quads:[pane]);
        }
        Require(FrameRenderer.LastSceneReused,"opaque graph did not settle");
        r.Capture(pixels);
        var colour=Rgb(0);
        int wall=Rgb(-2);
        // Grade is linear, while the actual blend is display-referred.
        double halfWall=(wall&255)*.5;
        Require(Math.Abs((colour&255)-127.5-halfWall)<=1 && Math.Abs((colour>>8&255)-halfWall)<=1,
            $"double blend in retained scene #{colour:x6}");
        hud[At(0)+1]=hud[At(0)+3]=255;
        try
        {
            r.PresentScaled(w,h,0,quads:[Plane(2).BeforeReconstruction(1)]);
            throw new Exception("replaced resolved geometry without submission");
        }
        catch(InvalidOperationException) {}
        r.PresentScaled(w,h,0,hud:hud,quads:[pane]);
        r.Capture(pixels);
        Require(Rgb(0)==0x00ff00 && pixels[At(0)-4]==(colour&255),"recomposed HUD");
        r.PresentScaled(w,h,0);
        r.Capture(pixels);
        Require(Rgb(0)==colour,"HUD-only recomposition changed resolved glass");
        Draw(67,Plane(2).BeforeReconstruction(1));
        Require(FrameRenderer.LastSceneReused && Rgb(0)==wall && Rgb(2)==colour,"stale retained layer");
        Draw(67);
        Require(Rgb(2)==wall,"removed layer was retained");

        // Changing only atlas bytes must invalidate a settled overlay. With
        // revision zero the caller promises nothing about texture identity.
        const string texel="return textureLoad(atlas, vec2i(0), 0);";
        void Atlas(byte red, ulong revision)
        {
            r.Submit(w*67/100,h*67/100,camera);
            r.PresentScaled(w,h,0,quads:[pane],pixelShader:texel,
                atlas:[red, 0, 0, 255],atlasWidth:1,atlasHeight:1,atlasRevision:revision);
            r.Capture(pixels);
            Require(Rgb(0)==red<<16,$"stale atlas revision {revision} expected {red} got #{Rgb(0):x6}");
        }
        Atlas(255,1);
        Atlas(32,2);
        Atlas(160,0);
        Atlas(64,0);

        // A two-pixel black/white pattern should have mean 127.5. Retaining
        // white history within the local colour envelope biases it upward.
        double Trial(float weight)
        {
            r.ResetMotionHistory();
            for(int i=0;i<2;i++)
            {
                var panel=OverlayQuad.World(1,new(0,0,-2),new(16,0,0),new(0,-9,0),
                    new(w,i,0,0)).BeforeReconstruction(weight*i);
                r.Submit(w,h,camera);
                r.Present(0,quads:[panel],pixelShader:"let l=select(1.,floor(fract(uv.x*a.x*.5)*2.),a.y>.5); return vec4f(vec3f(l),1.);");
            }
            r.Capture(pixels);
            long sum=0;
            for(int i=-64;i<64;i++)sum+=pixels[At(0)+4*i+1];
            return sum/128.0;
        }
        double zero=Trial(0), half=Trial(.5f), full=Trial(1);
        Console.WriteLine($"TAA planes {w}x{h} zero={zero:F2} half={half:F2} full={full:F2}");
        Require(zero-half>12 && half-full>12 && Math.Abs((zero+full)/2-half)<2 && Math.Abs(full-127.5)<2,
            "non-linear mask response");
    }
}
