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

    static void CheckIndirect(int w,int h,Vector3 center,Vertex[] floor)
    {
        var r=new FrameRenderer { DirectionalShadows=false, UseShadowFlags=true, CaptureLayers=true,
            RayIndirect=new(1) };
        var view=Matrix4x4.CreateLookAt(center+Vector3.UnitY*12,center,-Vector3.UnitZ);
        var camera=view*Matrix4x4.CreateOrthographic(10,5.625f,.1f,60);
        r.Lighting[3]=0;
        r.SetScene(floor,center,.65f);
        // Change just the colour of the streamed wall beyond the right edge.
        Vertex[] Wall(Vector3 tint,uint flags=0,float x=5.04f)
        {
            Vertex At(float z,float y)=>new(center+new Vector3(x,y,z),-Vector3.UnitX,tint,flags|23);
            return [At(-2,-.25f),At(2,-.25f),At(2,2),At(2,2),At(-2,2),At(-2,-.25f)];
        }
        int probe=h/2*w+w-9;
        Vector3 Sample(Vertex[] wall)
        {
            r.Draw(w,h,camera,wall);
            if(FrameRenderer.ActiveRayIndirect!=(r.RayIndirect.Radius*r.RayIndirect.Strength>0) ||
               FrameRenderer.ActiveRayReflections || r.Ids.Contains(23u) || r.Ids[probe]!=5)
                throw new Exception("Diffuse bounce status or primary visibility");
            return r.LightMap[probe].Diffuse;
        }
        var open=Sample([]);
        var red=Wall(Vector3.UnitX);
        var lit=Sample(red);
        float gain=lit.X-open.X;
        if(gain<.025f || lit.Y!=open.Y || lit.Z!=open.Z || r.LightMap[w*h/2+w/2].Diffuse!=open)
            throw new Exception($"Local colour transfer {open} {lit}");
        var pixels=r.Pixels.ToArray();
        if(Sample(red)!=lit || !pixels.AsSpan().SequenceEqual(r.Pixels)) throw new Exception("Static GI noise");
        if(Sample(Wall(Vector3.UnitX,FrameRenderer.NoShadow))!=lit ||
            Sample(Wall(Vector3.UnitX,FrameRenderer.ShadowOnly))!=open || Sample([])!=open)
            throw new Exception("Indirect caster mask or stale geometry");
        var blue=Sample(Wall(Vector3.UnitZ));
        if(blue.Z<open.Z+.025f || blue.X!=open.X) throw new Exception("Stale diffuse material");
        // The visible wall comes from an immutable mesh with a pose. In the
        // same moving bank, stream a separate caster before the NoShadow bin.
        // Vary just the palette so no stale position, normal or tint survives.
        var local=red.Select(v=>new Vertex(v.Position-center,-v.Normal,Vector3.UnitZ,FrameRenderer.TransformBase)).ToArray();
        var extra=Quad(center+new Vector3(-7,1,0),1,24);
        r.SetImmutableSceneParts([floor,local],center,.65f);
        Vector3 Pose(float x, Vector3 tint, bool flip)
        {
            var matrix=Matrix4x4.CreateScale(flip ? -1 : 1,1,1)*Matrix4x4.CreateTranslation(center+Vector3.UnitX*x);
            r.Transforms=new RigidTransform[]{new(matrix,tint,FrameRenderer.NoShadow|23)};
            return Sample(extra);
        }
        if(Pose(0,Vector3.UnitX,false)!=open || Pose(10.08f,Vector3.UnitX,true)!=lit ||
           Pose(10.08f,new(-1),true)!=blue || Pose(12,Vector3.UnitX,true)!=open)
            throw new Exception("Stale ray hit position, normal or tint across palette edits");
        r.Transforms=default;
        r.SetScene(floor,center,.65f);
        r.RayIndirect=new(1,.5f);
        if(Math.Abs(Sample(red).X-open.X-gain*.5f)>.002f) throw new Exception("Bounce strength not linear");
        r.RayIndirect=new(.02f);
        if(Sample(red)!=open) throw new Exception("Diffuse ray outside radius");
        r.RayIndirect=new(1);
        r.SetRenderSpace(center,.23f);
        r.ReversedZ=true;
        camera=view*Matrix4x4.CreateOrthographic(10,5.625f,60,.1f);
        if(Math.Abs(Sample(red).X-lit.X)>.005f) throw new Exception("Scene scale or depth changed GI");
        r.RayAmbient=new(.85f);
        var both=Sample(red);
        r.RayIndirect=default;
        var shaded=Sample(red);
        if(!FrameRenderer.ActiveRayAmbient || both.X<shaded.X+.025f || both.Y!=shaded.Y || shaded.Y>=open.Y)
            throw new Exception("Indirect and ambient terms are not independent");
        // A proxy can occlude the sky without tinting a surface. A visible
        // non-caster can tint it without hiding an actual occluder behind it.
        var proxy=Wall(Vector3.UnitZ,FrameRenderer.ShadowOnly);
        var thin=Wall(Vector3.UnitZ,FrameRenderer.NoShadow);
        var far=Wall(Vector3.UnitX,0,5.25f);
        r.RayIndirect=new(1);
        var distant=Sample(far);
        var covered=Sample([..proxy,..far]);
        var glass=Sample([..thin,..far]);
        if(covered.Y!=shaded.Y || covered.X<shaded.X+.01f || covered.Z!=shaded.Z ||
            glass.Y!=distant.Y || glass.Z<distant.Z+.01f || glass.X>=distant.X)
            throw new Exception($"Overlapping masks changed AO or GI {covered} {glass} {distant} {shaded}");
        r.RayAmbient=new(.85f){ExcludeShadowOnly=true};
        if(Sample([..proxy,..far])!=distant || Sample([..thin,..far])!=glass)
            throw new Exception("Cutaway occluded visible materials");
        r.RayIndirect=new(.02f);
        if(Sample(red)!=shaded)throw new Exception("GI exceeded the shorter bounce radius");
        r.RayIndirect=new(1);
        r.RayAmbient=new(.02f);
        if(Sample(red)!=lit)throw new Exception("AO exceeded the shorter occlusion radius");
        r.RayAmbient=default;
        r.RayIndirect=new(1);
        r.Lighting[4]=r.Lighting[5]=r.Lighting[6]=0;
        if(Sample(red).X!=0 || Sample(Wall(new(1.5f,0,0))).X<.1f)
            throw new Exception("Dark room or emissive hit");
        r.Lights=[new(center+new Vector3(4,1,0),3,Vector3.One,1)];
        if(Sample(red).X<Sample([]).X+.015f) throw new Exception("Missing secondary lamp light");
        Console.WriteLine($"Off-screen diffuse bounce {gain:F3}, open {open.X:F3}");
    }

    static void CheckAmbient(int w,int h,Vector3 center,Vertex[] floor)
    {
        // The entire wall is outside the camera, even at the edge probes.
        // Screen-space algorithms cannot observe it. No lamp or sun rays.
        var r=new FrameRenderer { DirectionalShadows=false, UseShadowFlags=true,
            CaptureLayers=true, RayAmbient=new(1) };
        var view=Matrix4x4.CreateLookAt(center+Vector3.UnitY*12,center,-Vector3.UnitZ);
        var camera=view*Matrix4x4.CreateOrthographic(10,5.625f,.1f,60);
        r.Lighting[3]=0;
        r.SetScene(floor,center,.65f);
        Vertex At(int z,float y,uint flags)=>new(center+new Vector3(5.04f,y,z),-Vector3.UnitX,
            new(.4f),flags|23);
        Vertex[] Wall(uint flags=0)=>[At(-2,-.25f,flags),At(2,-.25f,flags),At(2,2,flags),
            At(2,2,flags),At(-2,2,flags),At(-2,-.25f,flags)];
        int probe=h/2*w+w-9;
        float Sample(Vertex[] wall)
        {
            r.Draw(w,h,camera,wall);
            if(!FrameRenderer.ActiveRayAmbient || r.Ids.Contains(23u) || r.Ids[probe]!=5)
                throw new Exception("Ray AO or off-camera geometry mismatch");
            return r.LightMap[probe].Diffuse.Y;
        }
        float open=Sample([]);
        var wall=Wall();
        float blocked=Sample(wall);
        if(open<.4f || blocked>open*.84f || blocked<open*.3f ||
            Math.Abs(r.LightMap[w*h/2+w/2].Diffuse.Y-open)>.002f)
            throw new Exception($"Ambient occlusion missed the off-camera wall {open} {blocked}");
        var reference=r.Pixels.ToArray();
        if (Sample(wall)!=blocked || !reference.AsSpan().SequenceEqual(r.Pixels))
            throw new Exception("Static ambient noise");
        if (Sample(Wall(FrameRenderer.NoShadow))!=open || Sample(Wall(FrameRenderer.ShadowOnly))!=blocked)
            throw new Exception("AO caster mask mismatch");
        r.RayAmbient=new(1) { ExcludeShadowOnly=true };
        if (Sample(Wall(FrameRenderer.ShadowOnly))!=open || Sample(Wall(FrameRenderer.NoShadow))!=open ||
            Sample(wall)!=blocked)
            throw new Exception("Cutaway AO must still trace off-camera visible casters");
        r.RayAmbient=new(1,.5f) { ExcludeShadowOnly=true };
        if(Math.Abs(Sample(wall)-(open+blocked)*.5f)>.002f) throw new Exception("AO strength not linear");
        r.RayAmbient=new(.02f);
        if(Sample(wall)!=open) throw new Exception("Blocker outside AO radius");
        r.RayAmbient=new(1);
        r.SetRenderSpace(center,.23f);
        if(Math.Abs(Sample(wall)-blocked)>.005f) throw new Exception("Ambient radius changed with scene scale");
        r.ReversedZ=true;
        camera=view*Matrix4x4.CreateOrthographic(10,5.625f,60,.1f);
        if(Math.Abs(Sample(wall)-blocked)>.005f) throw new Exception("Reverse depth changed ambient visibility");
        r.Lights=[new(center+new Vector3(4,2,0),6,Vector3.One,1)];
        r.Lighting[3]=1;
        r.Lighting[4]=r.Lighting[5]=r.Lighting[6]=0;
        float direct=Sample([]);
        if(direct<.4f || direct!=Sample(wall)) throw new Exception("Ambient rays attenuated direct light");
        r.CaptureLayers=false;
        r.View=FrameView.AmbientOcclusion;
        r.Draw(w,h,camera,wall);
        if(!FrameRenderer.ActiveRayAmbient || r.Pixels[probe*4]>=243 || r.Pixels[(w*h/2+w/2)*4]!=255)
            throw new Exception("AO debug view did not expose traced visibility");
        r.RayAmbient=default;
        r.Draw(w,h,camera,wall);
        if(FrameRenderer.ActiveRayAmbient || r.Pixels[probe*4]<250)
            throw new Exception("Screen-space mode retained the off-camera wall");
        Console.WriteLine($"Ambient sky visibility {blocked/open:F3}, direct irradiance {direct:F3}");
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
        r.RayPointShadowMask=new bool[] { false, true };
        if(Vector3.Distance(Sample(1),lit)>.001f || r.Lights[0].Range!=10)
            throw new Exception("Fill light lost irradiance or modified its source");
        r.RayPointShadowMask=new bool[] { true, false };
        if(Vector3.Distance(Sample(1),blocked)>.001f)
            throw new Exception("Shadow selection was not refreshed");
        r.RayPointShadowMask=new bool[] { false, false };
        r.Draw(w,h,camera,Quad(center+Vector3.UnitY,1,FrameRenderer.ShadowOnly|71));
        if(FrameRenderer.ActiveRayPointShadows || Vector3.Distance(r.LightMap[probe].Diffuse,lit)>.001f)
            throw new Exception("Unshadowed lamps should skip all point rays");
        r.RayPointShadowMask=new bool[] { true };
        try { Sample(1); throw new Exception("Accepted mismatched shadow selection"); }
        catch(ArgumentException) { }
        r.RayPointShadowMask=default;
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
            r.RayAmbient=new(1);
            Draw();
            Require(!FrameRenderer.ActiveRayAmbient && reference.AsSpan().SequenceEqual(r.Pixels),"AO fallback");
            r.RayIndirect=new(1);
            Draw();
            Require(!FrameRenderer.ActiveRayIndirect && reference.AsSpan().SequenceEqual(r.Pixels),"Indirect fallback");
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
        // A cutaway actor is visible to the ray pass but absent in color. Only
        // change its selected range and pose. The floor must stay resident.
        r.RayAmbient=new(.85f);
        Move(1,FrameRenderer.ShadowOnly|90);
        var withActor=r.Pixels.ToArray();
        r.SetImmutableSceneParts([floor],center,.65f);
        Draw();
        Require(Visibility(0)>.99f && !withActor.AsSpan().SequenceEqual(r.Pixels),"Unselected actor still casts");
        r.SetImmutableSceneParts([floor,palette],center,.65f);
        Move(1,FrameRenderer.ShadowOnly|90);
        Require(withActor.AsSpan().SequenceEqual(r.Pixels),"Reactivated caster changed the image");
        r.SetSceneParts([floor,palette],center,.65f);
        Draw();
        Require(withActor.AsSpan().SequenceEqual(r.Pixels),"Cached casters differ from a fresh build");
        r.RayAmbient=default;
        r.SetRenderSpace(center-Vector3.UnitX,.9f);
        r.GpuCulling=true;
        r.ReversedZ=true;
        camera=view*Matrix4x4.CreateOrthographic(10,5.625f,60,.1f);
        Move(1,90);
        Require(Visibility(0)<.01f && Visibility(2)>.99f,"Reverse Z rebase");
        r.DirectionalShadows=false;
        Draw();
        Require(FrameRenderer.ActiveRayShadows==RayShadowMode.Off && Visibility(0)>.99f,"Disabled sun shadows");
        CheckAmbient(w,h,center,floor);
        CheckIndirect(w,h,center,floor);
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
