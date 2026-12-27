using Forge;
using System.Numerics;

HudPixelTests.Check();
if(args.Contains("--profile")) HudPixelTests.Profile();
TimelineTests.Run();
if(args.Contains("--timeline-only"))return;
AdaptiveResolutionTests.Policy();

var moduleIndex=Array.IndexOf(args,"--dx12-module");
string module=moduleIndex<0 ? null : args[moduleIndex+1];
var vkIndex=Array.IndexOf(args,"--vulkan-module");
string vkModule=vkIndex<0 ? null : args[vkIndex+1];
if(args.Contains("--texture-only"))
{
    try
    {
        foreach(var (w,h) in new[] { (1920,1080), (2560,1440) })
            TextureFilterTests.Check(w,h,args.Contains("--require-anisotropy"));
    }
    finally { FrameRenderer.Shutdown(); }
    return;
}
if(args.Contains("--temporal-only"))
{
    try
    {
        foreach(var (w,h) in new[] { (1920,1080), (2560,1440) })
        {
            TemporalTests.Check(w,h);
            AdaptiveResolutionTests.Gpu(w,h);
        }
    }
    finally { FrameRenderer.Shutdown(); }
    return;
}
if(args.Contains("--rays-only"))
{
    try
    {
        foreach(var (w,h) in new[] { (1920,1080), (2560,1440) })
            RayTests.Check(w,h,args.Contains("--require-rays"),args.Contains("--profile"));
    }
    finally { FrameRenderer.Shutdown(); }
    return;
}
if(args.Contains("--particles-only"))
{
    try
    {
        foreach(var (w,h) in new[] { (1920,1080), (2560,1440) })
        {
            ParticleTests.Check(w,h);
            if(args.Contains("--profile")) ParticleTests.Profile(w,h);
        }
    }
    finally { FrameRenderer.Shutdown(); }
    return;
}
if(args.Contains("--culling-only"))
{
    try
    {
        foreach(var (w,h) in new[] { (1920,1080), (2560,1440) })
        {
            CullingTests.Check(w,h,args.Contains("--require-culling"));
            if(args.Contains("--profile")) CullingTests.Profile(w,h);
        }
    }
    finally { FrameRenderer.Shutdown(); }
    return;
}
if(args.Contains("--native-only"))
{
    try
    {
        PrepareTests.Check();
        AdaptiveResolutionTests.Gpu(1920,1080);
        AdaptiveResolutionTests.Gpu(2560,1440);
        NativePassTests.Check(1920,1080,module,vkModule);
        NativePassTests.Check(2560,1440,module,vkModule);
    }
    finally { FrameRenderer.Shutdown(); }
    return;
}

Vector3 center = new(144, 0, -72);
Vertex V(float x, float y, float z, uint id) =>
    new(center + new Vector3(x,y,z), Vector3.UnitY, new(.7f,.4f,.3f), id);
Vertex[] ground = [V(-10,0,-10,5), V(-10,0,10,5), V(10,0,10,5),
    V(10,0,10,5), V(10,0,-10,5), V(-10,0,-10,5)];
Vertex[] actor = [V(-3,2,-3,77), V(0,2,3,77), V(3,2,-3,77)];
var renderer = new FrameRenderer();
renderer.SetScene(ground, center, .4f);
var shot = new Shot(center, new(3,8,7), 36);
try
{
    PrepareTests.Check();
    TextureFilterTests.Check(1920,1080,false);
    FrameArchiveTests.Check(renderer,shot,actor);
    foreach (var (w,h) in new[] { (1920,1080), (2560,1440) })
    {
        renderer.Draw(w,h,shot,actor);
        var point = center + new Vector3(0,2,0);
        var p = renderer.Project(point);
        int x = (int)p.X, y = (int)p.Y;
        if (renderer.Triangles != 3 || renderer.IdAt(x,y) != 77 || renderer.IdAt(-1,0) != 0 ||
            renderer.SurfaceAt(x,y) is not Vector3 surface || Vector3.Distance(surface,point) > .06f ||
            renderer.GroundAt(w/2,h/2) is not Vector3 groundPoint || Vector3.Distance(groundPoint,center) > .01f ||
            renderer.Pixels.Length != 4*w*h) throw new Exception($"Invalid frame at {p} {renderer.IdAt(x,y)} {renderer.SurfaceAt(x,y)}");
        renderer.Draw(w,h,shot);
        if (renderer.IdAt(x,y) != 5) throw new Exception("Stale actor");
        renderer.Draw(w,h,shot,picking:false);
        if (renderer.IdAt(x,y) != 0 || renderer.Depth.Length > 0) throw new Exception("Stale readback");
        renderer.ReadPicking();
        if (renderer.IdAt(x,y) != 5) throw new Exception("Deferred ground pick");
        renderer.Draw(w,h,shot,actor,picking:false);
        renderer.ReadPicking();
        if (renderer.IdAt(x,y) != 77 || renderer.SurfaceAt(x,y) is null) throw new Exception("Deferred actor pick");
        renderer.SetScene(ground, center, .4f);
        try { renderer.ReadPicking(); throw new Exception("Stale scene replay"); }
        catch (InvalidOperationException) { }
        var camera = Matrix4x4.CreateLookAt(center + new Vector3(3,10,8), center, Vector3.UnitY)
            * Matrix4x4.CreatePerspectiveFieldOfView(1.05f, (float)w/h, .5f, 60);
        renderer.Draw(w,h,camera,actor,picking:false);
        var projected = renderer.Project(point);
        renderer.ReadPicking();
        if (renderer.IdAt((int)projected.X,(int)projected.Y) != 77 ||
            renderer.SurfaceAt((int)projected.X,(int)projected.Y) is not Vector3 hit ||
            Vector3.Distance(hit,point) > .06f ||
            renderer.GroundAt(w/2,h/2) is not Vector3 floor || Vector3.Distance(floor,center) > .01f)
            throw new Exception($"Perspective projection failed at {projected}");
        try { renderer.Draw(w,h,default(Matrix4x4)); throw new Exception("Accepted a singular matrix"); }
        catch (ArgumentException) { }
        renderer.Grade = "return select(rgb, vec3f(0.), all(scene.origin_scale == vec4f(144.,0.,-72.,0.4)) && scene.options.y == 255u);";
        renderer.GradeMode = 255;
        renderer.Draw(w,h,camera,actor);
        int pixel = 4*((int)projected.X + (int)projected.Y*w);
        if (renderer.Pixels.Slice(pixel,3).ContainsAnyExcept((byte)0))
            throw new Exception("Grade not applied");
        renderer.GradeMode = 0;
        renderer.Draw(w,h,camera,actor);
        if (!renderer.Pixels.Slice(pixel,3).ContainsAnyExcept((byte)0))
            throw new Exception("Stale grade mode");
        renderer.Grade = "";
        renderer.Draw(w,h,camera,actor);
        if (!renderer.Pixels.Slice(pixel,3).ContainsAnyExcept((byte)0))
            throw new Exception("Grade not reset");
        renderer.Draw(256,144,camera);
        renderer.Draw(w,h,camera,actor);
        if (renderer.IdAt((int)projected.X,(int)projected.Y) != 77)
            throw new Exception("Stale auxiliary surface after alternating sizes");
        var originalSun = renderer.SunDirection;
        renderer.SunDirection = Vector3.UnitY;
        renderer.Draw(w,h,camera,actor);
        var before = renderer.Pixels[pixel+2];
        renderer.Lights = [new(point + Vector3.UnitY, 2, Vector3.UnitX, 2)];
        renderer.Draw(w,h,camera,actor);
        if (renderer.Pixels[pixel+2] <= before || renderer.IdAt((int)projected.X,(int)projected.Y) != 77)
            throw new Exception("World-space light failed");
        var singleLight = renderer.Pixels.ToArray();
        var far = new PointLight(center+new Vector3(1000,1,1),2,Vector3.One,5);
        var dense = Enumerable.Repeat(far,FrameRenderer.MaxLights).ToArray();
        dense[^1] = renderer.Lights[0];
        renderer.Lights = dense;
        renderer.Draw(w,h,camera,actor);
        if (!renderer.Pixels.SequenceEqual(singleLight))
            throw new Exception("Light tile inclusion or high-index light failed");
        renderer.Lights = Enumerable.Repeat(new PointLight(point + Vector3.UnitY, 2, Vector3.UnitX, 2f/128),128).ToArray();
        renderer.Draw(w,h,camera,actor);
        if (Math.Abs(renderer.Pixels[pixel+2]-singleLight[pixel+2])>1)
            throw new Exception("Overlapping lights lost at tile boundary");
        renderer.InverseSquareLights=true;
        renderer.Lights=[new(point+Vector3.UnitY*.5f,6,Vector3.UnitX,.5f)];
        renderer.Draw(w,h,camera,actor);
        var closeLight=renderer.Pixels[pixel+2];
        renderer.SetRenderSpace(center,.8f);
        renderer.Draw(w,h,camera,actor);
        if(Math.Abs(renderer.Pixels[pixel+2]-closeLight)>2)throw new Exception("Light falloff changed with render scale");
        renderer.LightSourceRadius=1;
        renderer.Draw(w,h,camera,actor);
        if(renderer.Pixels[pixel+2]+5>=closeLight)throw new Exception("Emitter did not soften near field");
        renderer.Lights=[new(point+Vector3.UnitY*2,6,Vector3.UnitX,.5f)];
        renderer.Draw(w,h,camera,actor);
        var farLight=renderer.Pixels[pixel+2];
        renderer.LightSourceRadius=0;
        renderer.Draw(w,h,camera,actor);
        if(renderer.Pixels[pixel+2]!=farLight)throw new Exception("Emitter changed distant lighting");
        if(renderer.Pixels[pixel+2]+10>=closeLight)throw new Exception("Inverse square falloff too weak");
        renderer.InverseSquareLights=false;
        renderer.SetRenderSpace(center,.4f);
        renderer.Lights = new PointLight[129];
        try { renderer.Draw(w,h,camera); throw new Exception("Unbounded light list"); }
        catch (ArgumentOutOfRangeException) { }
        renderer.Lights = [new(point, 0, Vector3.One, 1)];
        try { renderer.Draw(w,h,camera); throw new Exception("Accepted a zero radius"); }
        catch (InvalidOperationException) { }
        renderer.Lights = [];
        var caster = actor.Select(v => v with { Id = v.Id | FrameRenderer.ShadowOnly }).ToArray();
        renderer.Draw(w,h,camera,caster);
        if (renderer.IdAt((int)projected.X,(int)projected.Y) != (77u | FrameRenderer.ShadowOnly))
            throw new Exception("Full ID bits were not preserved by default");
        renderer.DirectionalShadows = false;
        renderer.Draw(w,h,camera,caster);
        if (renderer.IdAt((int)projected.X,(int)projected.Y) != (77u | FrameRenderer.ShadowOnly))
            throw new Exception("Disabling directional shadows changed full ID picking");
        renderer.UseShadowFlags = true;
        renderer.Draw(w,h,camera,caster);
        if (renderer.IdAt((int)projected.X,(int)projected.Y) != 5)
            throw new Exception("Shadow-only geometry became visible with a fill light");
        renderer.DirectionalShadows = true;
        renderer.SetSceneParts([ground.AsMemory(0,3),ground.AsMemory(3)]);
        renderer.SetRenderSpace(center,.4f);
        renderer.Draw(w,h,camera);
        int floorPixel = 4*(w/2 + h/2*w);
        byte lit = renderer.Pixels[floorPixel+2];
        renderer.Draw(w,h,camera,caster);
        if (renderer.IdAt((int)projected.X,(int)projected.Y) != 5 ||
            renderer.Pixels[floorPixel+2] >= lit ||
            renderer.SurfaceAt(w/2,h/2) is not Vector3 below || Math.Abs(below.Y) > .01f)
            throw new Exception("Shadow caster changed visibility or did not shade the ground");
        var savedGrade = renderer.Grade;
        renderer.Grade = "return vec3f(clamp(2.*textureLoad(normals,vec2i(uv*vec2f(textureDimensions(color))),0).w-1.,0.,1.));";
        renderer.Draw(w,h,camera,caster);
        if (renderer.Pixels[floorPixel+2] > 45) throw new Exception("Missing direct shadow visibility");
        // Panning the render origin a fraction of a light texel must not
        // change which parts of a stationary caster cover the receiver.
        var originalShadow=renderer.Pixels.ToArray();
        renderer.SetRenderSpace(center+new Vector3(.012f,0,-.013f),.4f);
        renderer.Draw(w,h,camera,caster);
        int shimmer=0;
        for(int row=h/3;row<2*h/3;row++)
        for(int col=w/3;col<2*w/3;col++)
        {
            int offset=4*(row*w+col);
            if(Math.Abs(originalShadow[offset]-renderer.Pixels[offset])>8)shimmer++;
        }
        Console.WriteLine($"{w}x{h} shadow changes after render-space pan: {shimmer}");
        if(shimmer>32)throw new Exception("Shadow swims under render-space pan");
        renderer.SetRenderSpace(center,.4f);
        renderer.Draw(w,h,camera);
        if (renderer.Pixels[floorPixel+2] < 250) throw new Exception("False shadow after removing caster");
        renderer.Grade = savedGrade;
        renderer.Draw(w,h,camera,actor.Select(v => v with { Id = v.Id | FrameRenderer.NoShadow }).ToArray());
        if (renderer.IdAt((int)projected.X,(int)projected.Y) != 77)
            throw new Exception("The shadow bit leaked into picking");
        renderer.UseShadowFlags = false;
        renderer.SunDirection = originalSun;
        renderer.Grade = "if (scene.grade_parameters.w > 0.) { return vec3f(0.); } return rgb;";
        renderer.GradeParameters = Vector4.One;
        renderer.Draw(w,h,camera,actor);
        if (renderer.Pixels.Slice(pixel,3).ContainsAnyExcept((byte)0))
            throw new Exception("Grade parameter ignored");
        renderer.GradeParameters = Vector4.Zero;
        renderer.Grade = "grade_alpha=select(.25,.75,uv.x>.5); return rgb;";
        foreach (bool bloom in new[]{false,true})
        {
            renderer.Bloom = bloom;
            renderer.Draw(w,h,camera,picking:false);
            if (renderer.Pixels[3]!=64 || renderer.Pixels[^1]!=191)
                throw new Exception("Per-pixel grade mask missing");
        }
        renderer.Bloom = false;
        renderer.Grade = "let i = u32(uv.x*f32(textureDimensions(color).x))%2u; grade_alpha=f32(i); return vec3f(f32(i));";
        foreach (bool bloom in new[]{false,true})
        {
            renderer.Bloom = bloom;
            int middle = 4*((h/2)*w+w/2);
            foreach (var lens in new DepthOfField[]{new(-5,0,-2,1,6),new(2,1,5,0,6),new(-2,1,2,1,6),default})
            {
                renderer.Lens = lens;
                renderer.Draw(w,h,camera);
                bool blurred = lens.FarLimit < 0 || lens.NearLimit > 0;
                int channel = renderer.Pixels[middle];
                if ((blurred ? channel is < 75 or > 240 : channel != 0) ||
                    renderer.Pixels[middle+3]!=0 || renderer.Pixels[middle+7]!=255 ||
                    renderer.IdAt(w/2,h/2)!=5 || renderer.SurfaceAt(w/2,h/2) is not Vector3 focusHit ||
                    Vector3.Distance(focusHit,center)>.05f)
                    throw new Exception($"Lens mismatch {lens}, {channel}");
            }
        }
        renderer.Bloom = false;
        renderer.Grade = "return textureSampleLevel(grade_texture,grade_sampler,vec2f(1.25,0.5),0.).rgb;";
        renderer.SetGradeTexture(2,1,[255,0,0,255,0,255,0,255]);
        renderer.Draw(w,h,camera);
        if(renderer.Pixels[pixel+2]!=255 || renderer.Pixels[pixel+1]!=0 || renderer.Pixels[pixel+3]!=255)
            throw new Exception("Lookup texture failed");
        var secondary = new FrameRenderer { Grade = renderer.Grade, Bloom = true };
        secondary.ShareGradeTexture(renderer);
        secondary.Draw(w,h,camera);
        if (secondary.Pixels[pixel+2]!=255) throw new Exception("Shared texture missing");
        renderer.SetGradeTexture(0,0,[]);
        renderer.Draw(w,h,camera);
        if(renderer.Pixels[pixel+2]!=0) throw new Exception("Stale lookup");
        renderer.Grade = "";
        var other = new FrameRenderer();
        other.SetScene(ground.Select(v => v with { Id = 34 }).ToArray(),center,.4f);
        other.Draw(w,h,camera);
        if (other.IdAt(w/2,h/2)!=34) throw new Exception("Wrong static scene");
        renderer.Draw(w,h,camera);
        if (renderer.IdAt(w/2,h/2)!=5) throw new Exception("Stale static scene after switch");
        var model = actor.Select(v => v with { Position = v.Position - point, Id = FrameRenderer.TransformBase }).ToArray();
        renderer.SetScene(ground.Concat(model).ToArray(),center,.4f);
        renderer.Transforms = new RigidTransform[]{new(Matrix4x4.CreateTranslation(point),new(-1),91)};
        renderer.Draw(w,h,camera,picking:false);
        renderer.ReadPicking();
        if(renderer.IdAt((int)projected.X,(int)projected.Y)!=91 ||
           renderer.SurfaceAt((int)projected.X,(int)projected.Y) is not Vector3 pos || Vector3.Distance(pos,point)>.06f)
            throw new Exception("Palette projection or deferred picking failed");
        renderer.Transforms = new RigidTransform[]{new(Matrix4x4.CreateTranslation(point+Vector3.UnitX*12),new(-1),91)};
        renderer.Draw(w,h,camera);
        if(renderer.IdAt((int)projected.X,(int)projected.Y)!=5)throw new Exception("Stale transform");
        renderer.Transforms=default;
        renderer.SetScene(ground,center,.4f);
        try { renderer.Grade = new string('é',8193); throw new Exception("Accepted oversized grade"); }
        catch (ArgumentOutOfRangeException) { }
        renderer.SetImmutableSceneParts([ground],center,.4f);
        renderer.Draw(w,h,camera);
        renderer.SetImmutableSceneParts([actor,ground],center,.4f);
        renderer.Draw(w,h,camera);
        if(renderer.IdAt((int)projected.X,(int)projected.Y)!=77 || renderer.Triangles!=3)
            throw new Exception("Appended immutable batch was not visible");
        renderer.SetImmutableSceneParts([ground],center,.4f);
        renderer.Draw(w,h,camera,picking:false);
        renderer.ReadPicking();
        if(renderer.IdAt((int)projected.X,(int)projected.Y)!=5 || renderer.Triangles!=2)
            throw new Exception("Hidden immutable batch leaked into deferred picking");
        renderer.Grade="grade_alpha=.5; return vec3f(0.);";
        renderer.Submit(w,h,camera);
        var hud=new byte[w*h*4];
        hud[1]=hud[3]=255;
        renderer.Present(0,false,hud,[
            new OverlayQuad(new(0,0,.7f,0),new(.75f,0,0,0),new(0,.75f,0,0),new(1,0,0,1)),
            new OverlayQuad(new(0,0,.3f,0),new(.75f,0,0,0),new(0,.75f,0,0),new(0,0,1,1))]);
        var captured=new byte[hud.Length];
        renderer.Capture(captured);
        var mid=(h/2*w+w/2)*4;
        if(!renderer.Pixels.IsEmpty || captured[1]!=255 || captured[mid+2]!=255 || captured[mid]!=0 || captured[mid+3]!=255)
            throw new Exception("Direct composition, BGRA or overlay depth mask failed");
        hud[1]=hud[3]=0;
        hud[^2]=hud[^1]=255;
        hud[mid]=hud[mid+3]=255;
        renderer.Submit(w,h,camera);
        renderer.Present(0,hud:hud);
        renderer.Capture(captured);
        if(captured[1]!=0 || captured[mid]!=255 || captured[^2]!=255 || captured[mid+2]!=0)
            throw new Exception("Stale HUD pixels after sparse updates");
        foreach (ulong revision in new ulong[]{7,7,8})
        {
            if(revision==8)hud[mid]=0;
            renderer.Submit(w,h,camera);
            renderer.Present(0,hud:hud,hudRevision:revision);
            renderer.Capture(captured);
            if(captured[mid]!=(revision==7?255:0) || captured[^2]!=255)
                throw new Exception("Stale retained HUD");
        }
        renderer.Submit(w,h,camera);
        var foreground=new byte[hud.Length];
        foreground[2]=foreground[3]=255;
        Array.Clear(hud);
        renderer.Present(0,hud:hud,filterShader:"return a.rgb;",foreground:foreground,
            parameters:[new(0,1,0,1),default,default,default]);
        renderer.Capture(captured);
        if(captured[2]!=255 || captured[1]!=0 || captured[mid+1]!=255 || captured[mid+2]!=0)
            throw new Exception("Sharp foreground or screen filter missing");
        FrameRenderer.QueuePreview(319,179);
        var preview=new byte[319*179*4];
        renderer.Submit(w,h,camera);
        renderer.Present(0);
        renderer.Capture(captured);
        if(captured[mid+1]!=0 || captured[2]!=0)throw new Exception("Stale filter on subsequent frame");
        var wait=System.Diagnostics.Stopwatch.StartNew();
        while(!FrameRenderer.TryReadPreview(319,179,preview))
        {
            if(wait.ElapsedMilliseconds>3000)throw new Exception("Preview timed out");
            Thread.Sleep(1);
        }
        if(preview[^3]!=255 || preview[^1]!=255 || preview[4*319+1]!=255)
            throw new Exception("Preview lost filter state, row stride or opacity");
        renderer.Grade="return scene.grade_parameters.rgb;";
        foreach (var (color,expectedReuse) in new[]{(Vector4.UnitX,false),(Vector4.UnitX,true),(Vector4.UnitY,false)})
        {
            renderer.GradeParameters=color;
            renderer.Submit(w,h,camera);
            if (FrameRenderer.LastSceneReused!=expectedReuse)
                throw new Exception($"Scene reuse disagrees with grade change, expected reuse={expectedReuse}");
            renderer.Present(0);
            renderer.Capture(captured);
            if(captured[mid+2]!=(byte)(color.X*255) || captured[mid+1]!=(byte)(color.Y*255))
                throw new Exception("Retained scene ignored grade or uniform change");
        }
        renderer.GradeParameters=default;
        renderer.Grade="";
        renderer.Draw(w,h,camera);
        if (FrameRenderer.LastSceneReused) throw new Exception("Stale reuse flag on readback");
        // Five millimetres of separation at 150 units with a 5 cm near clip.
        // A forward float depth buffer cannot reliably resolve both layers.
        var layers=new FrameRenderer { ReversedZ=true, Grade="""
            let q=vec2i(uv*vec2f(textureDimensions(object_ids)));
            return select(vec3f(0.), vec3f(0.,1.,0.), textureLoad(object_ids,q,0).x==0x10000005u && scene.disk.z==1.);
            """ };
        var upper=ground.Select(v=>v with { Position=v.Position+Vector3.UnitY*.005f, Id=0x10000005 }).ToArray();
        const float nearClip=.05f, farClip=480;
        var reverse=Matrix4x4.CreatePerspectiveFieldOfView(.8f,(float)w/h,nearClip,farClip);
        reverse.M33=nearClip/(farClip-nearClip);
        reverse.M43=farClip*reverse.M33;
        foreach(float distance in new[]{70f,150f})
        foreach(bool topFirst in new[]{true,false})
        {
            layers.SetScene(topFirst ? [..upper,..ground] : [..ground,..upper],center,.4f);
            var eye=center+new Vector3(0,.8f,.6f)*distance;
            layers.Draw(w,h,Matrix4x4.CreateLookAt(eye,center,Vector3.UnitY)*reverse);
            if(layers.IdAt(w/2,h/2)!=0x10000005 || layers.Pixels[mid+1]!=255 ||
                layers.Depth[mid/4] is <=0 or >=1 || layers.SurfaceAt(w/2,h/2) is not Vector3 layer ||
                Math.Abs(layer.Y-.005f)>.0005f || layers.GroundAt(w/2,h/2) is not Vector3 plane ||
                Vector3.Distance(plane,center)>.002f)throw new Exception("Reverse depth order, picking or grade mask failed");
        }
        // A tilted decal must stay registered to the floor at both ends.
        // Constant grade alpha cannot serve as a substitute for opaque depth.
        renderer.Grade="grade_alpha=1.; return vec3f(0.);";
        const string pattern="if(kind==7u){return vec4f(uv,0.,1.);} return vec4f(0.,0.,1.,1.);";
        var planeView=Matrix4x4.CreateLookAt(center+new Vector3(3,10,8),center,Vector3.UnitY);
        foreach (bool temporal in new[] { false, true })
        foreach (var (matrix, reversed) in new[] {
            (camera,false), (planeView*reverse,true),
            (planeView*Matrix4x4.CreateOrthographic(24,16,.5f,60),false) })
        foreach (int percent in temporal ? new[]{67,67,100,100} : new[]{100,50,67,77,85,100})
        {
            renderer.TemporalReconstruction=temporal;
            renderer.ReversedZ=reversed;
            int rw=w*percent/100,rh=h*percent/100;
            renderer.Submit(rw,rh,matrix);
            Vector3 front=center+new Vector3(1,.003f,-1);
            renderer.PresentScaled(w,h,0,quads:[
                OverlayQuad.World(7,front,new(6,0,0),new(0,0,6),default,depthBias:.001f),
                OverlayQuad.World(0,front-Vector3.UnitY*.009f,new(6,0,0),new(0,0,6),default,depthBias:.001f)
            ],pixelShader:pattern);
            renderer.Capture(captured);
            for(int j=1;j<100;j++)
            for(int i=1;i<100;i+=3)
            {
                var sample=renderer.Project(front+new Vector3(6*(i*.01f-.5f),0,6*(j*.01f-.5f)));
                int at=((int)(sample.Y*h/rh)*w+(int)(sample.X*w/rw))*4;
                if(captured[at]!=0 || Math.Abs(captured[at+2]-2.55f*i)>2 || Math.Abs(captured[at+1]-2.55f*j)>2)
                    throw new Exception($"World overlay registration or occlusion at {sample}, reversed={reversed}, {percent}% temporal={temporal}");
            }
        }
        renderer.ReversedZ=false;
        renderer.TemporalReconstruction=false;
        // An odd-sized source exercises both fractional phase and the borders.
        int sw=w*67/100,sh=h*67/100;
        renderer.Grade="grade_alpha=select(.3,.8,uv.x>.5); return vec3f(uv,0.);";
        renderer.Submit(sw,sh,camera);
        try { renderer.PresentScaled(sw-1,h,0); throw new Exception("Accepted smaller output"); }
        catch(ArgumentOutOfRangeException) { }
        try { renderer.PresentScaled(w,h,0,hud:new byte[sw*sh*4]); throw new Exception("Accepted small HUD"); }
        catch(ArgumentException) { }
        Array.Clear(hud);
        hud[4]=hud[7]=255;
        hud[^4]=hud[^1]=255;
        renderer.PresentScaled(w,h,0,hud:hud,hudRevision:99);
        try { renderer.Capture(new byte[sw*sh*4]); throw new Exception("Accepted small capture buffer"); }
        catch(ArgumentException) { }
        renderer.Capture(captured);
        if(renderer.PresentedWidth!=w || renderer.PresentedHeight!=h || renderer.Width!=sw || renderer.Height!=sh
            || !renderer.Pixels.IsEmpty || captured[4]!=255 || captured[0]!=0 || captured[8]!=0 ||
            captured[^4]!=255 || captured[^8]!=0 || captured[^7]<253 || captured[^6]<253 ||
            captured[mid+1] is <185 or >190 || captured[mid+2] is <185 or >190)
            throw new Exception("Upscaled colour, output dimensions or native HUD wrong");
        renderer.ReadPicking();
        if(renderer.IdAt(sw/2,sh/2)!=5)throw new Exception("Scaled frame lost world-space picking");
        renderer.Submit(sw,sh,camera);
        renderer.PresentScaled(w,h,0,filterShader:"return a.rgb;",foreground:foreground,
            parameters:[new(0,1,0,1),default,default,default]);
        renderer.Capture(captured);
        if(captured[2]!=255 || captured[5]!=255 || captured[6]!=0 || captured[mid+1]!=255)
            throw new Exception("Upscaled foreground or filter wrong");
        renderer.Submit(sw,sh,camera);
        renderer.PresentScaled(w,h,0,quads:[new(new(0,0,.5f,0),new(2,0,0,0),new(0,2,0,0),new(0,0,1,1))]);
        renderer.Capture(captured);
        if(captured[mid-w]!=255 || captured[mid+w]!=0)
            throw new Exception("Scaled grade mask misaligned");
        Console.WriteLine($"{w}x{h} native UI, scaled colour, plane alignment and depth passed");
        // Read a sample after the next Submit has reused the device. Never
        // return that frame's timings or stale scene queries on a retained hit.
        renderer.Submit(w,h,camera);
        if (renderer.TryRequestTiming(42))
        {
            if (renderer.TryRequestTiming(43) || FrameRenderer.TryReadTiming(out _,out _))
                throw new Exception("Unpresented timing was overwritten or read early");
            renderer.Submit(sw,sh,camera);
            if (!renderer.TryRequestTiming(44)) throw new Exception("Abandoned timing blocked new submission");
            renderer.PresentScaled(w,h,0);
            renderer.Submit(sw,sh,camera);
            if (renderer.TryRequestTiming(45)) throw new Exception("Overwrote an outstanding GPU sample");
            DirectTiming ReadTiming(ulong expected, bool culled=false)
            {
                var timer=System.Diagnostics.Stopwatch.StartNew();
                while (timer.ElapsedMilliseconds<3000)
                {
                    if (FrameRenderer.TryReadTiming(out ulong tag,out var timing,out double cullMs))
                    {
                        if(culled ? !(cullMs>=0 && cullMs<=timing.World) : cullMs!=-1)
                            throw new Exception($"Unexpected direct culling time {cullMs} for {tag}");
                        if(tag!=expected || FrameRenderer.TryReadTiming(out _,out _) || !(timing.Screen>=0))
                            throw new Exception($"Invalid or duplicate timing for {tag}: {timing}");
                        return timing;
                    }
                    Thread.Sleep(1);
                }
                throw new Exception("Direct GPU sample timed out");
            }
            var live=ReadTiming(44);
            if (!(live.World>=live.Geometry && live.Geometry>=0 && live.Composite>=0))
                throw new Exception($"Missing direct world time {live}");
            if (!renderer.TryRequestTiming(46)) throw new Exception("Timing slot did not become available");
            renderer.Present(0);
            var cached=ReadTiming(46);
            if (cached.World!=-1 || cached.Geometry!=-1 || cached.Composite!=-1)
                throw new Exception($"Stale retained timings {cached}");
            var oldLens=renderer.Lens;
            renderer.Lens=new(2,1,6,2,3);
            renderer.DeferredLighting=renderer.Bloom=renderer.GpuCulling=true;
            renderer.Submit(sw,sh,camera);
            var visibility=FrameRenderer.LastVisibility;
            if(visibility.State==CullingState.Active && !FrameRenderer.CachedPipelines.HasFlag(WarmupPipelines.Culling))
                throw new Exception("Missing culling pipeline");
            if(visibility.State is not (CullingState.Active or CullingState.Unsupported) ||
                visibility.CameraVertices!=-1 || visibility.ShadowVertices!=-1)
                throw new Exception($"Unexpected direct visibility {visibility}");
            if (!renderer.TryRequestTiming(47)) throw new Exception("Full graph timing unavailable");
            renderer.PresentScaled(w,h,0);
            var full=ReadTiming(47,visibility.State==CullingState.Active);
            renderer.Submit(sw,sh,camera);
            if(!FrameRenderer.LastSceneReused || FrameRenderer.LastVisibility.State!=CullingState.Retained)
                throw new Exception("Retained scene repeated culling");
            renderer.PresentScaled(w,h,0);
            renderer.GpuCulling=false;
            if (new[]{full.Shadow,full.Geometry,full.Lighting,full.BloomExtract,full.BloomHorizontal,
                    full.BloomVertical,full.Composite,full.Focus}.Any(ms=>!(ms>=0 && ms<=full.World)))
                throw new Exception($"Incomplete direct timing graph {full}");
            renderer.Lens=oldLens;
            renderer.DeferredLighting=renderer.Bloom=false;
            Console.WriteLine($"{w}x{h} direct GPU ms world {live.World:F3} scaled screen {live.Screen:F3}, retained screen {cached.Screen:F3}");
        }
        else
        {
            renderer.Present(0);
            Console.WriteLine("Direct GPU timestamps unavailable");
        }
        FrameRenderer.DetachWindow();
        CullingTests.Check(w,h);
        ParticleTests.Check(w,h);
        DeferredTests.Compare(w,h);
        MotionTests.Check(w,h);
        Console.WriteLine($"{w}x{h} camera, skinned, streamed and invalid motion passed");
        TemporalTests.Check(w,h);
        AdaptiveResolutionTests.Gpu(w,h);
        NativePassTests.Check(w,h,module,vkModule);
        Console.WriteLine($"{w}x{h} temporal visibility and presentation passed");
        if(args.Contains("--profile")) DeferredTests.Profile(w,h);
        Console.WriteLine($"{w}x{h} projection, picking, direct composition and resize passed on {FrameRenderer.Device}");
    }
}
finally { FrameRenderer.Shutdown(); }
