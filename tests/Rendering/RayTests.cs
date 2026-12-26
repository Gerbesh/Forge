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

    public static void Check(int w, int h, bool require, bool profile)
    {
        FrameRenderer.Prepare(WarmupPipelines.RayShadows);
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
