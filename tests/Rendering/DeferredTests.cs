using Forge;
using System.Numerics;

static class DeferredTests
{
    static readonly Vector3 Center = new(144, 0, -72);
    static readonly Matrix4x4 View = Matrix4x4.CreateLookAt(Center + new Vector3(3,10,8), Center, Vector3.UnitY);
    static readonly PointLight[] Lights = Enumerable.Range(0,128).Select(i =>
        new PointLight(Center + new Vector3(i%16-8,3,i/16-4), 6, new(1,.75f,.5f), .22f)).ToArray();

    static Vertex[] Layers(int count)
    {
        List<Vertex> mesh = [];
        for (int i=0;i<count;i++)
        {
            Vertex At(float x,float z) => new(Center + new Vector3(x,.08f*i,z),
                Vector3.UnitY,new(.4f,.55f,.43f),(uint)i);
            mesh.AddRange([At(-8,-8),At(-8,8),At(8,8),At(8,8),At(8,-8),At(-8,-8)]);
        }
        return mesh.ToArray();
    }

    // Measure the GPU passes, excluding CPU readback and startup. Reverse draw
    // order makes the cost of shading hidden triangles observable on desktop GPUs.
    public static void Profile(int w,int h)
    {
        static double Median(List<double> values) => values.Order().ElementAt(values.Count/2);
        foreach (int layers in new[]{1,8})
        foreach (int lights in new[]{0,128})
        {
            var renderer = new FrameRenderer
            {
                InverseSquareLights = true, LightSourceRadius = 1.125f,
                Lights = lights==0 ? [] : Lights
            };
            renderer.SetScene(Layers(layers),Center,.4f);
            var camera = View * Matrix4x4.CreateOrthographic(22,22f*h/w,.1f,70);
            for(int trial=0;trial<3;trial++)
            for(int side=0;side<2;side++)
            {
                renderer.DeferredLighting = (trial+side)%2==1;
                List<double> frames=[], geometry=[], light=[];
                for(int sample=-5;sample<15;sample++)
                {
                    renderer.Draw(w,h,camera,picking:false);
                    if(FrameRenderer.GpuMilliseconds<0)
                    {
                        Console.WriteLine("GPU timestamps unavailable");
                        return;
                    }
                    if(sample<0)continue;
                    frames.Add(FrameRenderer.GpuMilliseconds);
                    geometry.Add(FrameRenderer.PassMilliseconds(RenderPass.Geometry));
                    light.Add(FrameRenderer.PassMilliseconds(RenderPass.Lighting));
                }
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
                {
                    device=FrameRenderer.Device,width=w,height=h,layers,lights,trial,
                    deferred=renderer.DeferredLighting,ms=Median(frames),
                    geometry=Median(geometry),lighting=Median(light)
                }));
            }
        }
    }

    public static void Compare(int w,int h)
    {
        var renderer = new FrameRenderer
        {
            UseShadowFlags = true, InverseSquareLights = true, LightSourceRadius = 1.125f,
            Bloom = true, Lens = new(-1,4,1,4,4), Lights = Lights,
            Transforms = new RigidTransform[]{new(Matrix4x4.CreateTranslation(Center),
                new(-1), FrameRenderer.NoShadow|0x10000005u)}
        };
        Vertex[] foreground = [
            new(new(-3,2,-3),new(-.4f,1,-1),new(.6f,.2f,.15f),FrameRenderer.TransformBase),
            new(new(0,2,3),new(.4f,1,-1),new(.6f,.2f,.15f),FrameRenderer.TransformBase),
            new(new(3,2,-3),new(0,1,.5f),new(.6f,.2f,.15f),FrameRenderer.TransformBase),
            new(new Vector3(2,3,1)+Center,Vector3.Zero,new(2,.1f,0),85),
            new(new Vector3(3,3,3)+Center,Vector3.Zero,new(2,.1f,0),85),
            new(new Vector3(4,3,1)+Center,Vector3.Zero,new(2,.1f,0),85)
        ];
        renderer.SetScene(Layers(1),Center,.4f);
        var reverse = Matrix4x4.CreatePerspectiveFieldOfView(1,(float)w/h,.05f,250);
        reverse.M33=.05f/(250-.05f);
        reverse.M43=250*reverse.M33;
        var cameras = new[]{Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,70),
            Matrix4x4.CreatePerspectiveFieldOfView(1,(float)w/h,.5f,70),reverse};
        foreach(var projection in cameras)
        foreach(var view in Enum.GetValues<FrameView>())
        {
            var camera = View * projection;
            renderer.ReversedZ = projection == reverse;
            renderer.View = view;
            renderer.DeferredLighting = false;
            renderer.Draw(w,h,camera,foreground);
            if(FrameRenderer.PassMilliseconds(RenderPass.Lighting)!=-1)
                throw new Exception("Stale deferred timestamp");
            var before = renderer.Pixels.ToArray();
            var ids = renderer.Ids.ToArray();
            var depths = renderer.Depth.ToArray();
            renderer.DeferredLighting = true;
            renderer.Draw(w,h,camera,foreground);
            if(!renderer.Ids.SequenceEqual(ids) || !renderer.Depth.SequenceEqual(depths) ||
                !renderer.Ids.Contains(0x10000005u) || !renderer.Ids.Contains(85u))
                throw new Exception("Deferred coverage, transforms or depth changed");
            if(FrameRenderer.GpuMilliseconds>=0)
                foreach(var pass in Enum.GetValues<RenderPass>())
                {
                    bool effect = pass is >=RenderPass.BloomExtract and <=RenderPass.Focus;
                    if ((FrameRenderer.PassMilliseconds(pass)>=0) != (pass is not (RenderPass.Cull or RenderPass.ParticleUpdate or RenderPass.ParticleDraw) && (!effect || view==FrameView.Color)))
                        throw new Exception($"Missing or unexpected timer {pass} in {view}");
                }
            // Half-float material storage permits rounding, but never changes depth or IDs.
            long total=0, large=0;
            for(int i=0;i<before.Length;i++)
            {
                int delta=Math.Abs(renderer.Pixels[i]-before[i]);
                total+=delta;
                if(delta>4)large++;
            }
            double mean=total/(3.0*w*h);
            if(mean>.25 || large>w*h*.002 || view==FrameView.Depth && total!=0)
                throw new Exception($"Deferred {view}, MAE {mean}, channels off by >4: {large}");
            if(view==FrameView.Color && renderer.ReversedZ)
            {
                var result = renderer.Pixels.ToArray();
                renderer.CaptureLayers = true;
                renderer.Draw(w,h,camera,foreground,picking:false);
                int emissive = renderer.Ids.IndexOf(85u);
                int lit = renderer.Ids.IndexOf(0x10000005u);
                if (!renderer.Pixels.SequenceEqual(result) || !renderer.Ids.SequenceEqual(ids) ||
                    !renderer.Depth.SequenceEqual(depths) || renderer.Normals.Length != w*h ||
                    renderer.LightMap.Length != w*h || !renderer.Normals[emissive].Unlit ||
                    renderer.Normals[emissive].SunVisibility != null ||
                    renderer.LightMap[emissive].Diffuse != Vector3.Zero || (float)renderer.LightMap[emissive].Peak <= 1 ||
                    renderer.Normals[lit].SunVisibility == null || renderer.LightMap[lit].Diffuse.Length() <= 0)
                    throw new Exception("HDR layer readback or visibility changed");
                renderer.Submit(w,h,camera,foreground);
                if (!renderer.Normals.IsEmpty || !renderer.LightMap.IsEmpty)
                    throw new Exception("Stale HDR readback");
                renderer.CaptureLayers = false;
                renderer.Present(0);
                renderer.Capture(before);
                if(!before.AsSpan().SequenceEqual(result))throw new Exception("Deferred presentation mismatch");
                FrameRenderer.DetachWindow();
            }
        }
        Console.WriteLine($"{w}x{h} deferred comparison passed, 3 cameras and 5 output modes");
    }
}
