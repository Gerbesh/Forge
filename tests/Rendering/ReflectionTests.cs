using Forge;
using System.Numerics;

static class ReflectionTests
{
    static Vertex[] Panel(Vector3 center,Vector3 u,Vector3 v,Vector3 color,uint id)
    {
        var normal=Vector3.Normalize(Vector3.Cross(u,v));
        Vertex At(int x,int y)=>new(center+x*u+y*v,normal,color,id);
        return [At(-1,-1), At(1,-1), At(1,1), At(1,1), At(-1,1), At(-1,-1)];
    }

    public static void Check(int w,int h,Vector3 center)
    {
        const uint mirrorId=0x12345678;
        var r=new FrameRenderer { DirectionalShadows=false, UseShadowFlags=true,
            GpuCulling=true, CaptureLayers=true };
        var camera=Matrix4x4.CreateLookAt(center+Vector3.UnitY*12,center,-Vector3.UnitZ);
        var vp=camera*Matrix4x4.CreateOrthographic(10,5.625f,.1f,60);
        // The camera looks straight down. A 45 degree mirror redirects this ray
        // along X to an edge-on red panel lying entirely outside the viewport.
        var mirror=Panel(center,new(-2,2,0),Vector3.UnitZ*2,new(.2f),mirrorId);
        Vertex[] Target(float x, Vector3 color,uint id)=>
            Panel(center+x*Vector3.UnitX,Vector3.UnitZ,Vector3.UnitY,color,id);
        var far=Target(6,Vector3.UnitX,33);
        var hidden=Target(1,Vector3.UnitZ,FrameRenderer.ShadowOnly|44);
        var near=Target(3,Vector3.UnitY,FrameRenderer.NoShadow|55);
        r.SetImmutableSceneParts([mirror,far,hidden],center,.65f);
        int probe=(h/2)*w+w/2;
        Vector3 Sample(Vertex[] stream=null)
        {
            r.Draw(w,h,vp,stream);
            if(r.Ids[probe]!=mirrorId || r.Ids.Contains(33u) || r.Ids.Contains(44u))
                throw new Exception("Reflection leaked into object IDs");
            var rgb=r.Pixels.Slice(4*probe,3);
            return new(rgb[2],rgb[1],rgb[0]);
        }
        void Expect(Vector3 rgb,Vector3 channel,string label)
        {
            if(Vector3.Dot(rgb,channel)<100 || Vector3.Dot(rgb,Vector3.One-channel)>80)
                throw new Exception($"Reflection {label}: {rgb}, expected {channel}");
        }
        Console.WriteLine($"Testing visible and occluded reflection hits at {w}x{h}");
        var original=Sample();
        var depth=r.Depth[probe];
        r.Reflectors=new Reflector[]{new(0xffffffff,.2f),new(mirrorId,1),new(0,.3f)};
        var coated=Sample();
        Expect(coated,Vector3.UnitX,"offscreen nearest visible hit");
        // A world-space split in one object. Keep geometry, ID and view fixed.
        r.ReflectionCoverage="""
            let u = (world.x - scene.grade_parameters.x)*.5 + .25;
            return textureSampleLevel(grade_texture,grade_sampler,vec2f(u,.5),0.).r * scene.grade_parameters.y;
            """;
        r.SetGradeTexture(2,1,new byte[]{0,0,0,255,255,0,0,255});
        r.GradeParameters=new(center.X,1,0,0);
        var dry=Sample();
        if(Math.Abs(dry.X-original.X)>3 || r.Depth[probe]!=depth)
            throw new Exception($"Dry patch changed lighting or depth {dry} {original}");
        r.GradeParameters=new(center.X-.5f,1,0,0);
        var partial=Sample();
        if(partial.X<=dry.X+5 || partial.X>=coated.X-5)
            throw new Exception($"Reflection mask lost interpolation {dry} {partial} {coated}");
        r.SetGradeTexture(1,1,new byte[]{255,0,0,255});
        if(Sample()!=coated) throw new Exception("Stale coverage texture");
        r.GradeParameters=default;
        if(Sample()!=original) throw new Exception("Stale dynamic coverage");
        r.ReflectionCoverage="";
        r.SetGradeTexture(0,0,[]);
        if(Sample()!=coated)throw new Exception("Stale coverage program");
        if(!FrameRenderer.ActiveRayReflections || r.Depth[probe]!=depth ||
            FrameRenderer.ActiveRayShadows!=RayShadowMode.Off) throw new Exception("Reflection state or depth");
        Expect(Sample(near),Vector3.UnitY,"non-caster in another BLAS");
        Expect(Sample(),Vector3.UnitX,"stream removal");
        // The lamp lies outside the mirror's screen tile. Its own visibility
        // segment must see a shadow-only blocker that the mirror ray ignores.
        r.Lighting[3]=r.Lighting[4]=r.Lighting[5]=r.Lighting[6]=0;
        r.Lights=[new(center+Vector3.UnitX*5,1.5f,Vector3.One,3)];
        r.RayPointShadows=true;
        Expect(Sample(),Vector3.UnitX,"offscreen lamp");
        if(Sample(Target(5.5f,Vector3.UnitZ,FrameRenderer.ShadowOnly|87)).X>25)
            throw new Exception("Reflection ignored light occlusion at the hit point");
        r.Lighting[3]=r.Lighting[4]=r.Lighting[5]=r.Lighting[6]=1;
        r.Lights=[];
        r.RayPointShadows=false;
        r.CaptureLayers=false;
        Console.WriteLine($"Testing mixed reflection hits and misses at {w}x{h}");
        r.Reflectors=new Reflector[]{new(mirrorId,1,.12f,2)};
        if(Sample().Z<70) throw new Exception("Reflection distance limit ignored");
        r.Reflectors=new Reflector[]{new(mirrorId,1,.12f,10)};
        Expect(Sample(),Vector3.UnitX,"roughness");
        // Inside the same mirror, the centre hits red while cone rays well
        // beyond the panel's edge see sky. Both paths must work in one draw.
        int sky=probe+(int)(h*1.6f/5.625f)*w;
        if(r.Ids[sky]!=mirrorId || r.Pixels[sky*4]<70)
            throw new Exception("Reflection miss sampled geometry instead of sky");
        r.Reflectors=default;
        if(Sample()!=original || FrameRenderer.ActiveRayReflections)
            throw new Exception("Disabling reflections changed raster rendering");

        r.ReversedZ=true;
        vp=camera*Matrix4x4.CreateOrthographic(10,5.625f,60,.1f);
        var local=Panel(Vector3.Zero,Vector3.UnitZ,Vector3.UnitY,Vector3.UnitX,FrameRenderer.TransformBase);
        r.SetImmutableSceneParts([mirror,far,hidden,local],center+Vector3.UnitX,.45f);
        r.Transforms=new RigidTransform[]{new(Matrix4x4.CreateTranslation(center+Vector3.UnitX*4),Vector3.UnitZ,17)};
        r.Reflectors=new Reflector[]{new(mirrorId,1)};
        Expect(Sample(),Vector3.UnitZ,"reverse Z and transformed tint");
        Expect(Sample(near),Vector3.UnitY,"primitive base in dynamic bank");
        r.Transforms=new RigidTransform[]{new(Matrix4x4.CreateTranslation(center+Vector3.UnitX*7),Vector3.UnitY,17)};
        Expect(Sample(),Vector3.UnitX,"transform resubmission");
        r.Submit(w,h,vp);
        r.Present(0);
        r.Submit(w,h,vp);
        if(!FrameRenderer.LastSceneReused) throw new Exception("Static reflection did not retain");
        r.Present(0);
        r.Reflectors=new Reflector[]{new(mirrorId,.2f)};
        r.Submit(w,h,vp);
        if(FrameRenderer.LastSceneReused) throw new Exception("Retained a stale mirror material");
        r.Present(0);
        // At this off-axis pixel the reflected ray slopes down by 1/4.
        // Using the camera's centre ray instead would miss the red target.
        var off=center-Vector3.UnitX*3;
        var perspective=Matrix4x4.CreateLookAt(off+Vector3.UnitY*12,off,-Vector3.UnitZ);
        r.Transforms=default;
        r.Reflectors=new Reflector[]{new(mirrorId,1)};
        var small=Panel(center+new Vector3(6,-1.5f,0),Vector3.UnitZ*.3f,Vector3.UnitY*.3f,Vector3.UnitX,33);
        r.SetImmutableSceneParts([mirror,small],center,.7f);
        foreach(bool reverse in new[]{false,true})
        {
            r.ReversedZ=reverse;
            var projection=Matrix4x4.CreatePerspectiveFieldOfView(.65f,(float)w/h,.1f,60);
            if(reverse) { projection.M33=projection.M34-projection.M33; projection.M43=-projection.M43; }
            vp=perspective*projection;
            var clip=Vector4.Transform(new Vector4(center,1),vp);
            probe=(h/2)*w+(int)((clip.X/clip.W+1)*w*.5f);
            Expect(Sample(),Vector3.UnitX,"off-axis perspective");
        }
        foreach(var invalid in new Reflector[][] {
            [new(0,1),new(0,.2f)], [new(0,0)], [new(0,float.NaN)], [new(0,1,-1)],
            [new(0,1,1,-1)], [new(0,1,1,float.PositiveInfinity)], new Reflector[65] })
        {
            r.Reflectors=invalid;
            try { Sample(); }
            catch(InvalidOperationException ex) when(ex.Message.Contains("reflect")) { continue; }
            throw new Exception("Invalid mirror table accepted");
        }
        Console.WriteLine($"One-bounce reflections passed at {w}x{h}");
    }
}
