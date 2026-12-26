using Forge;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

static class ParticleTests
{
    static readonly Vector3 Center=new(144,0,-72);
    static readonly Matrix4x4 View=Matrix4x4.CreateTranslation(-Center-new Vector3(0,0,10));
    static readonly Matrix4x4 Ortho=View*Matrix4x4.CreateOrthographic(16,9,.1f,30);
    static readonly ParticleEmitter Glow=new()
    {
        Origin=Center, Lifetime=2, StartRadius=.4f, EndRadius=.4f,
        StartColor=new(1,0,0,1), EndColor=new(1,0,0,1)
    };

    static void Check(bool success,string detail)
    {
        if(!success)throw new Exception($"Particles on {FrameRenderer.Device}: {detail}");
    }

    public static void Check(int w,int h)
    {
        Check(Marshal.SizeOf<ParticleEmitter>()==128,"emitter ABI size");
        var r=new FrameRenderer { SpatialSmoothing=false, GpuCulling=true };
        Vertex V(float x,float y)=>new(Center+new Vector3(x,y,0),Vector3.UnitZ,new(.1f,.12f,.15f),42);
        r.SetScene([V(-3,-2),V(0,-2),V(0,2),V(-3,-2),V(0,2),V(-3,2)],Center,.6f);
        int At(float x,float y=0) => (int)((.5f-y/9)*h)*w+(int)((.5f+x/16)*w);
        int Red(int at) => r.Pixels[4*at+2];
        void Draw(params ParticleEmitter[] batch)
        {
            r.ParticleEmitters=batch;
            r.Draw(w,h,Ortho);
        }
        foreach(bool reverse in new[]{false,true})
        {
            r.DeferredLighting=r.ReversedZ=reverse;
            var perspective=Matrix4x4.CreatePerspectiveFieldOfView(2*MathF.Atan(.45f),16f/9,.1f,30);
            if(reverse)
            {
                perspective.M33=.1f/(30-.1f);
                perspective.M43=30*perspective.M33;
            }
            var camera=reverse ? View*perspective : Ortho;
            r.CaptureLayers=true;
            r.ParticleEmitters=default;
            r.Draw(w,h,camera);
            var baseline=r.Pixels.ToArray();
            var ids=r.Ids.ToArray();
            var depth=r.Depth.ToArray();
            var normals=r.Normals.ToArray();
            var hdr=r.LightMap.ToArray();
            var behind=Glow with { Origin=Center-Vector3.UnitZ };
            r.ParticleEmitters=new[]{behind};
            r.Draw(w,h,camera);
            Check(r.Ids.SequenceEqual(ids) && r.Depth.SequenceEqual(depth) &&
                  r.Normals.SequenceEqual(normals) && r.LightMap.SequenceEqual(hdr),
                "transparent effect modified opaque diagnostics");
            int left=At(-.08f), right=At(.08f);
            Check(ids[left]==42 && ids[right]==0 && Red(left)==baseline[left*4+2] &&
                Red(right)>220 && Red(At(.32f))<Red(right) && Red(At(.6f))<80,
                $"depth edge, reverse={reverse}: {Red(left)} {Red(right)} {Red(At(.32f))}");
            if(FrameRenderer.GpuMilliseconds>=0)
                Check(FrameRenderer.PassMilliseconds(RenderPass.ParticleDraw)>=0 &&
                    FrameRenderer.PassMilliseconds(RenderPass.ParticleUpdate)>=0,"missing pass time");
            r.ParticleEmitters=new[]{behind with { Origin=Center+Vector3.UnitZ }};
            r.Draw(w,h,camera);
            Check(Red(left)>220 && r.Ids[left]==42,"foreground effect or pick failed");
            r.CaptureLayers=false;
            r.View=FrameView.Normals;
            r.Draw(w,h,camera);
            Check(FrameRenderer.PassMilliseconds(RenderPass.ParticleDraw)==-1 &&
                FrameRenderer.PassMilliseconds(RenderPass.ParticleUpdate)==-1,"diagnostic passes");
            r.View=FrameView.Color;
        }

        r.DeferredLighting=r.ReversedZ=false;
        var falling=Glow with { Origin=Center+new Vector3(2,1.5f,0), Acceleration=new(0,-4,0),
            Flags=ParticleFlags.Floor, FloorY=-.5f, Restitution=.5f, Age=1.25f, StartRadius=.12f, EndRadius=.12f };
        Draw(falling);
        Check(Red(At(2,-.125f))>225,"first ballistic impact");
        var bounce=r.Pixels.ToArray();
        Draw(falling with { Restitution=0 });
        Check(Red(At(2,-.125f))<80 && Red(At(2,-1.625f))<80,"absorbing floor");
        Draw(falling with { Age=.5f });
        Check(Red(At(2,1))>225,"seek before bounce");
        Draw(falling);
        Check(r.Pixels.SequenceEqual(bounce),"time seek changed the effect");
        var stream=Glow with { Count=197, Seed=0x9abc, HalfSize=new(2,1,1), Origin=Center+new Vector3(3,0,0),
            Velocity=new(0,-4,0), Spread=.45f, StreakSeconds=.05f, StartRadius=.03f, EndRadius=.04f,
            ReleaseDuration=2, Age=4.125f, Flags=ParticleFlags.Loop|ParticleFlags.Additive };
        Draw(stream);
        var rain=r.Pixels.ToArray();
        Draw(stream with { Seed=1 });
        Check(!r.Pixels.SequenceEqual(rain),"seed ignored");
        Draw(stream with { Age=6.125f });
        Check(!r.Pixels.SequenceEqual(rain),"loop reused the same random generation");
        Draw(stream);
        Check(r.Pixels.SequenceEqual(rain),"replay mismatch");
        Draw();
        var idle=r.Pixels.ToArray();
        Draw(Glow with { Age=-1 }, Glow with { Age=2 }, stream with { Age=9,Flags=ParticleFlags.None });
        Check(r.Pixels.SequenceEqual(idle),"expired or future particles visible");
        var blue=Glow with { StartColor=new(0,0,1,1), Count=65 };
        var red=Glow with { Count=129 };
        Draw(blue,red);
        Check(Red(At(0))>245 && r.Pixels[4*At(0)]<15,"draw order");
        Draw(red,blue);
        Check(Red(At(0))<15 && r.Pixels[4*At(0)]>245,"reordered draw");
        Draw(red,blue with { Flags=ParticleFlags.Additive });
        Check(Red(At(0))>245 && r.Pixels[4*At(0)]>245,"additive destination");
        foreach(var invalid in new[]{new[]{Glow with { Age=float.NaN }},new[]{Glow with { Lifetime=0 }},
                new[]{Glow with { Flags=(ParticleFlags)8 }},new[]{Glow with { Count=0 }},
                new[]{Glow with { Count=FrameRenderer.MaxParticles },Glow},Enumerable.Repeat(Glow,65).ToArray()})
        {
            try { Draw(invalid); throw new Exception("Invalid particle parameters accepted"); }
            catch(InvalidOperationException failure) when(failure.Message.Contains("particle")) { }
        }
        Draw();
        Check(r.Pixels.SequenceEqual(idle),"stale particles after invalid inputs");

        // All eleven passes and both timing ABIs share one timestamp pool.
        r.DeferredLighting=r.Bloom=true;
        r.Lens=new(-1,4,1,4,3);
        r.ParticleEmitters=new[]{stream};
        r.Submit(w,h,Ortho);
        bool timed=r.TryRequestTiming(679);
        r.Present(0);
        if(timed)
        {
            var clock=Stopwatch.StartNew();
            for(;;)
            {
                if(FrameRenderer.TryReadTiming(out var ticket,out var times,out var cull,out var particles))
                {
                    Check(ticket==679 && particles.Update>=0 && particles.Draw>=0 && times.Focus>=0 &&
                        times.Screen>=0 && times.World>=particles.Draw && times.World>=particles.Update &&
                        (cull>=0)==(FrameRenderer.LastVisibility.State==CullingState.Active),"direct timing");
                    break;
                }
                Check(clock.ElapsedMilliseconds<5000,"timing timeout");
                Thread.Sleep(1);
            }
        }
        r.Submit(w,h,Ortho);
        Check(FrameRenderer.LastSceneReused,"paused particles forced a redraw");
        r.Present(0);
        r.ParticleEmitters=new[]{stream with { Age=stream.Age+.1f }};
        r.Submit(w,h,Ortho);
        Check(!FrameRenderer.LastSceneReused,"advanced particles reused stale image");
        r.Present(0);
        r.ParticleEmitters=default;
        r.Submit(w,h,Ortho);
        Check(!FrameRenderer.LastSceneReused,"removed particles survived");
        r.Present(0);
        Console.WriteLine($"{w}x{h} {FrameRenderer.Device} GPU particles: depth, bounce, seek, layers, order, cache and timings passed");
    }

    public static void Profile(int w,int h)
    {
        var r=new FrameRenderer();
        r.SetScene([],Center);
        foreach(uint count in new uint[]{1024,65536,FrameRenderer.MaxParticles})
        {
            var batch=new[]{Glow with { Count=count, HalfSize=new(8,4.5f,1), Velocity=new(.5f,-.5f,0),
                StartColor=new(.1f,.5f,1,.25f), EndColor=Vector4.Zero, StartRadius=.011f, EndRadius=.008f,
                StreakSeconds=.02f, Spread=.3f, ReleaseDuration=2, Flags=ParticleFlags.Loop }};
            r.ParticleEmitters=batch;
            List<double> compute=[],draw=[],world=[];
            for(int i=-5;i<21;i++)
            {
                batch[0]=batch[0] with { Age=4+i/60f };
                r.Draw(w,h,Ortho,picking:false);
                if(FrameRenderer.GpuMilliseconds<0) { Console.WriteLine("GPU timers unavailable"); return; }
                if(i<0)continue;
                compute.Add(FrameRenderer.PassMilliseconds(RenderPass.ParticleUpdate));
                draw.Add(FrameRenderer.PassMilliseconds(RenderPass.ParticleDraw));
                world.Add(FrameRenderer.GpuMilliseconds);
            }
            static double Median(List<double> values)=>values.Order().ElementAt(values.Count/2);
            Console.WriteLine($"{w}x{h} {count} particles, median GPU ms update={Median(compute):F4} draw={Median(draw):F4} world={Median(world):F4}");
        }
    }
}
