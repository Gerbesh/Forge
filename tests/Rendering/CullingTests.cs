using Forge;
using System.Numerics;

static class CullingTests
{
    static readonly Vector3 Center = new(144,0,-72);
    const int Block = 16*8*6;

    // One spatially coherent 256-triangle block per tile.
    static Vertex[] Tile(Vector3 center, float size, uint id)
    {
        Vertex At(int x,int z) => new(center + new Vector3(x/16f-.5f,0,z/8f-.5f)*size,
            Vector3.UnitY,new(.4f,.7f,.5f),id);
        var tile = new Vertex[Block];
        int i=0;
        for(int z=0;z<8;z++)
        for(int x=0;x<16;x++)
        {
            tile[i++]=At(x,z); tile[i++]=At(x,z+1); tile[i++]=At(x+1,z+1);
            tile[i++]=At(x+1,z+1); tile[i++]=At(x+1,z); tile[i++]=At(x,z);
        }
        return tile;
    }

    static Matrix4x4 Camera(Vector3 focus,float width) =>
        Matrix4x4.CreateLookAt(focus+Vector3.UnitY*12,focus,-Vector3.UnitZ) *
        Matrix4x4.CreateOrthographic(width,width*9/16,.1f,60);

    // Same geometry, angle and pixel coverage for each paired measurement.
    // Oscillating pan avoids retained hits. Timings exclude CPU transfers and presentation.
    public static void Profile(int w,int h)
    {
        const int side=40;
        var tiles=new ReadOnlyMemory<Vertex>[side*side];
        for(int i=0;i<tiles.Length;i++)
            tiles[i]=Tile(Center+new Vector3(i%side-side/2+.5f,0,i/side-side/2+.5f)*2,2,(uint)i+1);
        var r=new FrameRenderer();
        r.SetSceneParts(tiles,Center);
        foreach(bool overview in new[]{false,true})
        {
            r.SetRenderSpace(Center,overview ? .2f : 1);
            List<double>[] total=[[],[]], shadow=[[],[]], geometry=[[],[]];
            List<double> cull=[];
            VisibilityStats stats=default;
            for(int i=-5;i<21;i++)
            for(int k=0;k<2;k++)
            {
                int mode=(i+k)&1;
                r.GpuCulling=mode==1;
                r.Draw(w,h,Camera(Center+Vector3.UnitX*MathF.Sin(i*.4f),overview?156:14),picking:false);
                if(FrameRenderer.GpuMilliseconds<0 ||
                    (r.GpuCulling && FrameRenderer.LastVisibility.State!=CullingState.Active))
                {
                    Console.WriteLine($"Culling profile unavailable on {FrameRenderer.Device}");
                    return;
                }
                if(i<0)continue;
                total[mode].Add(FrameRenderer.GpuMilliseconds);
                shadow[mode].Add(FrameRenderer.PassMilliseconds(RenderPass.Shadow));
                geometry[mode].Add(FrameRenderer.PassMilliseconds(RenderPass.Geometry));
                if(r.GpuCulling)
                {
                    stats=FrameRenderer.LastVisibility;
                    cull.Add(FrameRenderer.PassMilliseconds(RenderPass.Cull));
                }
            }
            static double Median(List<double> v)=>v.Order().ElementAt(v.Count/2);
            static string Pair(List<double>[] v)=>$"{Median(v[0]):F4}->{Median(v[1]):F4}";
            Console.WriteLine($"{w}x{h} overview={overview} {FrameRenderer.Device} {Block*tiles.Length} vertices " +
                $"median GPU ms world {Pair(total)}, shadow {Pair(shadow)}, geometry {Pair(geometry)}, " +
                $"cull {Median(cull):F4}, last {stats}");
        }
    }

    static void Temporal(int w,int h,Vertex[] floor,Vertex[] moving,Vertex[] distant,Vertex[] actor)
    {
        byte[] Capture(bool enabled)
        {
            var r=new FrameRenderer { GpuCulling=enabled, TemporalReconstruction=true };
            r.SetSceneParts([distant,floor,moving],Center,.65f);
            r.PreviousPositions=actor.Select(v=>new Vector4(v.Position,1)).ToArray();
            for(int i=0;i<3;i++)
            {
                r.Transforms=new RigidTransform[]{new(Matrix4x4.CreateTranslation(Center+new Vector3(i*.15f,1,0)),new(-1),90)};
                r.Submit(w,h,Camera(Center+Vector3.UnitZ*(i*.03f),10),actor);
                if(enabled && FrameRenderer.LastVisibility.State!=CullingState.Active)
                    throw new Exception("Temporal draw bypassed culling");
                r.Present(0);
            }
            var frame=new byte[4*w*h];
            r.Capture(frame);
            return frame;
        }
        var reference=Capture(false);
        if(!Capture(true).AsSpan().SequenceEqual(reference))
            throw new Exception("Temporal reconstruction changed with indirect draws");
    }

    public static void Check(int w,int h,bool requireActive=false)
    {
        var r = new FrameRenderer { SunDirection=new(1,1,0), UseShadowFlags=true, CaptureLayers=true };
        var floor=Tile(Center,11,5);
        var caster=Tile(Center+new Vector3(6,4,0),1.6f,11);
        var distant=Tile(Center+Vector3.UnitX*90,2,12);
        var moving=Tile(Vector3.Zero,1,FrameRenderer.TransformBase);
        var actor=Tile(Center+new Vector3(-2,1,1),.6f,77);
        var camera=Camera(Center,10);
        r.GpuCulling=true;
        r.Draw(w,h,camera,actor);
        if(FrameRenderer.LastVisibility.State!=CullingState.NoImmutableGeometry || !r.Ids.Contains(77u))
            throw new Exception("Dynamic-only draw used stale visibility");

        VisibilityStats Compare()
        {
            r.GpuCulling=false;
            r.Draw(w,h,camera,actor);
            if(FrameRenderer.LastVisibility.State!=CullingState.Disabled ||
               FrameRenderer.PassMilliseconds(RenderPass.Cull)!=-1)
                throw new Exception("Disabled culling left stale diagnostics");
            var pixels=r.Pixels.ToArray();
            var ids=r.Ids.ToArray();
            var depth=r.Depth.ToArray();
            var normals=r.Normals.ToArray();
            var lighting=r.LightMap.ToArray();
            r.GpuCulling=true;
            r.Draw(w,h,camera,actor);
            var stats=FrameRenderer.LastVisibility;
            if(r.Width!=w || r.Height!=h || pixels.Length!=4*w*h || !r.Pixels.SequenceEqual(pixels)
                || !r.Ids.SequenceEqual(ids) || !r.Depth.SequenceEqual(depth)
                || !r.Normals.SequenceEqual(normals) || !r.LightMap.SequenceEqual(lighting))
                throw new Exception($"Culling changed a frame layer {stats} on {FrameRenderer.Device}");
            if(stats.State!=CullingState.Active && (requireActive || stats.State!=CullingState.Unsupported))
                throw new Exception($"Unexpected visibility path {stats} on {FrameRenderer.Device}");
            if((FrameRenderer.PassMilliseconds(RenderPass.Cull)>=0) !=
                (stats.State==CullingState.Active && FrameRenderer.GpuMilliseconds>=0))
                throw new Exception("Incorrect culling timer");
            return stats;
        }

        r.SetImmutableSceneParts([floor,caster,distant],Center,.65f);
        var first=Compare();
        bool active=first.State==CullingState.Active;
        if((active && first!=new VisibilityStats(CullingState.Active,3,Block,Block*2)) ||
            r.Ids.Contains(11u) || !r.Ids.Contains(77u) ||
            r.Normals[h/2*w+7*w/10].SunVisibility is not <.05f)
            throw new Exception($"An off-camera caster must shadow the visible ground {first}");

        // Switch the light without replacing any vertex array. The shadow map
        // from the previous pass must not leak into forward or deferred shading.
        foreach (bool deferredLight in new[] { false, true })
        {
            r.DeferredLighting=deferredLight;
            r.DirectionalShadows=false;
            var fill=Compare();
            if ((active && (fill.ShadowVertices!=0 || fill.CameraVertices!=first.CameraVertices)) ||
                FrameRenderer.PassMilliseconds(RenderPass.Shadow)!=-1 ||
                r.Normals[h/2*w+7*w/10].SunVisibility is not >.99f ||
                !r.Ids.Contains(5u) || !r.Ids.Contains(77u))
                throw new Exception($"Disabled shadow still affects lighting or culling {fill}");
            r.DirectionalShadows=true;
            if (Compare()!=first || r.Normals[h/2*w+7*w/10].SunVisibility is not <.05f)
                throw new Exception("Directional shadow missing after fill light");
        }
        r.DeferredLighting=false;

        // Append within the same revision, then move via the live palette alone.
        r.SetImmutableSceneParts([floor,caster,distant,moving],Center,.65f);
        r.Transforms=new RigidTransform[]{new(Matrix4x4.CreateTranslation(Center+new Vector3(0,1,0)),new(-1),90)};
        var added=Compare();
        if((active && added.CameraVertices!=Block*2) || r.IdAt(w/2,h/2)!=90)
            throw new Exception($"Appended palette geometry invisible {added}");
        r.Transforms=new RigidTransform[]{new(Matrix4x4.CreateTranslation(Center+Vector3.UnitZ*200),new(-1),90)};
        var moved=Compare();
        if((active && moved.CameraVertices!=Block) || r.Ids.Contains(90u))
            throw new Exception($"Stale palette bounds {moved}");

        // Exercise range order, a zero-visible camera, both depth conventions and G-buffer lighting.
        r.SetImmutableSceneParts([distant,moving,caster],Center,.65f);
        var hidden=Compare();
        if((active && hidden.CameraVertices!=0) || !r.Ids.Contains(77u) || r.Ids.Contains(5u))
            throw new Exception($"Incorrect static selection {hidden}");
        r.SetImmutableSceneParts([distant,caster,floor],Center,.65f);
        r.DeferredLighting=r.ReversedZ=r.Bloom=true;
        r.Lens=new(-1,4,1,4,3);
        var reverse=Matrix4x4.CreatePerspectiveFieldOfView(1,16f/9,.05f,250);
        reverse.M33=.05f/(250-.05f);
        reverse.M43=250*reverse.M33;
        camera=Matrix4x4.CreateLookAt(Center+new Vector3(3,10,8),Center,Vector3.UnitY)*reverse;
        var deferred=Compare();
        if((active && deferred.CameraVertices!=Block*2) || !r.Ids.Contains(5u))
            throw new Exception($"Reverse perspective selection failed {deferred}");
        r.SetScene([..floor, ..moving[..6], ..distant[..6]],Center,.65f);
        var mixed=Compare();
        if(active && mixed.CameraVertices!=Block+12)
            throw new Exception($"Mixed palette space incorrectly culled {mixed}");
        if(active) Temporal(w,h,floor,moving,distant,actor);
        Console.WriteLine($"{w}x{h} {FrameRenderer.Device} identical color, IDs, depth, normals and HDR, off-camera shadow {first}");
    }
}
