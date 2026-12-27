using Forge;
using System.Numerics;

static class RayTests
{
    static Vertex[] Quad(Vector3 center, float size, uint id)
    {
        Vertex At(int x,int z) => new(center+new Vector3(x,0,z)*size/2,
            Vector3.UnitY,new(.75f,.63f,.41f),id);
        return [At(-1,-1), At(-1,1), At(1,1), At(1,1), At(1,-1), At(-1,-1)];
    }

    static void CheckPointLights(int w, int h, Vector3 center, Vertex[] floor, Vertex[] high)
    {
        var r=new FrameRenderer { SunDirection=new(1,1,0), UseShadowFlags=true, CaptureLayers=true,
            DirectionalShadows=false, RayPointShadows=true };
        var camera=Matrix4x4.CreateLookAt(center+Vector3.UnitY*12,center,-Vector3.UnitZ) *
            Matrix4x4.CreateOrthographic(10,5.625f,.1f,60);
        // Red lamp over the probe. Green lamp offset so its segment bypasses the blocker.
        r.Lights=[new(center+new Vector3(0,2,0),10,Vector3.UnitX,2),
                  new(center+new Vector3(3,2,0),10,Vector3.UnitY,2)];
        r.Lighting[3]=0;
        r.Lighting[4]=r.Lighting[5]=r.Lighting[6]=0;
        r.SetScene([..floor,..high],center,.65f);
        int probe=h/2*w+w/2;
        Vector3 Sample(float height, uint flags=FrameRenderer.ShadowOnly)
        {
            var blocker=Quad(center+Vector3.UnitY*height,1,flags|71);
            r.Draw(w,h,camera,blocker);
            if(r.Ids[probe]!=5 || FrameRenderer.ActiveRayPointShadows!=r.RayPointShadows ||
               FrameRenderer.ActiveRayShadows!=r.RayShadows)
                throw new Exception("Local ray state or picking mismatch");
            return r.LightMap[probe].Diffuse;
        }
        var lit=Sample(3);
        var blocked=Sample(1);
        if(lit.X<1 || lit.Y<.5f || blocked.X>.001f || Math.Abs(lit.Y-blocked.Y)>.001f)
            throw new Exception($"Local visibility failed, behind lamp {lit}, between lamp and surface {blocked}");
        var omitted=Sample(1,FrameRenderer.ShadowOnly|FrameRenderer.NoShadow);
        if(Vector3.Distance(omitted,lit)>.001f) throw new Exception("NoShadow occluded a point light");
        r.DirectionalShadows=true;
        r.Lighting[3]=1;
        foreach(var mode in Enum.GetValues<RayShadowMode>())
        {
            r.RayShadows=mode;
            Sample(1);
            if(r.Normals[h/2*w+w*7/10].SunVisibility is not <.05f ||
                (FrameRenderer.GpuMilliseconds>=0 &&
                    (FrameRenderer.PassMilliseconds(RenderPass.Shadow)>=0)!=(mode==RayShadowMode.Off)))
                throw new Exception($"Directional and point shadow passes conflict in {mode}");
        }
        r.Lights=[];
        r.Draw(w,h,camera);
        if(FrameRenderer.ActiveRayPointShadows || FrameRenderer.ActiveRayShadows!=RayShadowMode.Soft)
            throw new Exception("Removed lamps left a stale trace request");
    }

    public static void Check(int w, int h, bool require, bool profile)
    {
        FrameRenderer.Prepare(WarmupPipelines.RayReflections);
        if(FrameRenderer.CachedPipelines.HasFlag(WarmupPipelines.RayReflections) != FrameRenderer.SupportsRayShadows)
            throw new Exception("Reflection pipeline warmup disagrees with device capabilities");
        if(FrameRenderer.CachedPipelines.HasFlag(WarmupPipelines.RayShadows) != FrameRenderer.SupportsRayShadows)
            throw new Exception("Ray warmup and device capabilities disagree");
        Vector3 center=new(144,0,-72);
        var r=new FrameRenderer { SunDirection=new(1,1,0), UseShadowFlags=true, CaptureLayers=true };
        var floor=Quad(center,12,5);
        var high=Quad(center+new Vector3(6,4,0),1.6f,11);
        var palette=Quad(Vector3.Zero,1,FrameRenderer.TransformBase);
        var moving=Quad(center+new Vector3(-1,1,0),.8f,FrameRenderer.ShadowOnly|9);
        var view=Matrix4x4.CreateLookAt(center+Vector3.UnitY*12,center,-Vector3.UnitZ);
        var camera=view*Matrix4x4.CreateOrthographic(10,5.625f,.1f,60);
        r.SetImmutableSceneParts([floor,high],center,.65f);
        void Draw(Vertex[] streamed=null)
        {
            r.Draw(w,h,camera,streamed);
            if(r.Width!=w || r.Height!=h || r.Pixels.Length!=w*h*4)
                throw new Exception("Invalid ray output extent");
        }
        float Visibility(float x) => r.Normals[h/2*w+(int)((.5f+x/10)*w)].SunVisibility ?? -1;
        void Require(bool ok,string label)
        {
            if(!ok) throw new Exception($"{label} {FrameRenderer.Device} {FrameRenderer.ActiveRayShadows}");
        }

        Draw();
        var reference=r.Pixels.ToArray();
        r.RayShadows=RayShadowMode.Hard;
        Draw();
        bool available=FrameRenderer.SupportsRayShadows;
        Console.WriteLine($"{FrameRenderer.Device} {w}x{h} rays={available}");
        if(!available)
        {
            Require(!require && FrameRenderer.ActiveRayShadows==RayShadowMode.Off &&
                reference.AsSpan().SequenceEqual(r.Pixels),"Missing ray support or wrong raster fallback");
            r.Reflectors=new Reflector[]{new(5,.9f)};
            Draw();
            Require(!FrameRenderer.ActiveRayReflections && reference.AsSpan().SequenceEqual(r.Pixels),"Reflection fallback");
            r.RayPointShadows=true;
            r.Lights=[new(center+Vector3.UnitY*2,5,Vector3.One,1)];
            Draw();
            Require(!FrameRenderer.ActiveRayPointShadows,"Unexpected point rays on fallback");
            return;
        }
        Require(FrameRenderer.ActiveRayShadows==RayShadowMode.Hard &&
            FrameRenderer.PassMilliseconds(RenderPass.Shadow)<0 &&
            !r.Ids.Contains(11u) && Visibility(2)<.01f && Visibility(0)>.99f,"Off-camera caster");
        var hard=r.Pixels.ToArray();
        Require(!hard.AsSpan().SequenceEqual(reference),"Expected distinct hard edge");
        r.CaptureLayers=false;
        Draw();
        Require(hard.AsSpan().SequenceEqual(r.Pixels),"Diagnostic lighting changed the colour pass");
        r.CaptureLayers=true;
        r.RayShadows=RayShadowMode.Soft;
        Draw();
        Require(FrameRenderer.ActiveRayShadows==RayShadowMode.Soft &&
            Visibility(2)<.01f && Visibility(1.2f) is >.1f and <.9f,"Missing penumbra");
        Draw(moving);
        Require(Visibility(-2)<.01f && r.IdAt(w*4/10,h/2)==5,"Shadow-only stream");
        Draw();
        Require(Visibility(-2)>.99f,"Stale stream shadow");
        r.SetImmutableSceneParts([floor,palette],center,.65f);
        void Move(float x,uint id)
        {
            r.Transforms=new RigidTransform[]{new(Matrix4x4.CreateTranslation(center+new Vector3(x,1,0)),new(-1),id)};
            Draw();
        }
        Move(1,FrameRenderer.ShadowOnly|90);
        Require(Visibility(2)>.99f && Visibility(0)<.01f,"Changed static range");
        Move(-1,90);
        Require(Visibility(-2)<.01f && Visibility(0)>.99f,"Moving palette");
        Move(-1,FrameRenderer.NoShadow|90);
        Require(Visibility(-2)>.99f && r.Ids.Contains(90u),"Resolved NoShadow ID");
        r.SetRenderSpace(center-Vector3.UnitX,.9f);
        r.GpuCulling=true;
        r.ReversedZ=true;
        camera=view*Matrix4x4.CreateOrthographic(10,5.625f,60,.1f);
        Move(1,90);
        Require(Visibility(0)<.01f && Visibility(2)>.99f,"Reverse Z rebase");
        r.DirectionalShadows=false;
        Draw();
        Require(FrameRenderer.ActiveRayShadows==RayShadowMode.Off && Visibility(0)>.99f,"Disabled sun shadows");
        CheckPointLights(w,h,center,floor,high);
        ReflectionTests.Check(w,h,center);
        if(!profile) return;
        r.DirectionalShadows=true;
        r.CaptureLayers=false;
        r.GpuCulling=false;
        r.DeferredLighting=true;
        r.SetScene([..floor,..high],center,.65f);
        r.Transforms=default;
        foreach(var mode in Enum.GetValues<RayShadowMode>())
        {
            r.RayShadows=mode;
            List<double> frames=[], light=[];
            for(int i=0;i<18;i++)
            {
                camera=Matrix4x4.CreateTranslation(i*.001f,0,0)*view*
                    Matrix4x4.CreateOrthographic(10,5.625f,60,.1f);
                r.Draw(w,h,camera,picking:false);
                if(i<3) continue;
                frames.Add(FrameRenderer.GpuMilliseconds);
                light.Add(FrameRenderer.PassMilliseconds(RenderPass.Lighting));
            }
            Console.WriteLine($"{mode} GPU median {frames.Order().ElementAt(7):F3} ms, lighting {light.Order().ElementAt(7):F3} ms");
        }
    }
}
