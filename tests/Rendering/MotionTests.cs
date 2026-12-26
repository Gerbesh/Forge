using Forge;
using System.Numerics;

internal static class MotionTests
{
    public static void Check(int w, int h)
    {
        var renderer = new FrameRenderer();
        var motion = new Vector4[w*h];
        var center = new Vector3(0,0,-6);
        var ortho = Matrix4x4.CreateOrthographic(16,9,1,25);
        var perspective = Matrix4x4.CreatePerspectiveFieldOfView(1,(float)w/h,.5f,25);
        var reverse = perspective;
        reverse.M33 = .5f/(25-.5f);
        reverse.M43 = 25*reverse.M33;
        static Vertex V(Vector3 p,uint id) => new(p,Vector3.UnitZ,new(.8f,.35f,.2f),id);
        Vertex[] board = [V(new(-3,-2,-6),7),V(new(3,-2,-6),7),V(new(0,2,-6),7)];
        renderer.SetScene(board,center,.5f);

        void Unavailable(string reason)
        {
            try { renderer.ReadMotion(motion); }
            catch (InvalidOperationException) { return; }
            throw new Exception($"Motion read succeeded: {reason}");
        }
        void Read()
        {
            renderer.ReadMotion(motion);
            if(motion[0]!=Vector4.Zero)throw new Exception("Motion on clear background");
        }
        void Invalid(string reason,int pixel)
        {
            if(motion[pixel]!=Vector4.Zero)throw new Exception($"{reason}: expected no history, got {motion[pixel]}");
        }
        Vector3 Screen(Vector4 clip) => new((1+clip.X/clip.W)*w*.5f,(1-clip.Y/clip.W)*h*.5f,clip.Z/clip.W);
        int At(Vector3 p,Matrix4x4 camera)
        {
            var s=Screen(Vector4.Transform(new Vector4(p,1),camera));
            return (int)s.Y*w+(int)s.X;
        }
        // Every probe lies on a front-facing plane. Reproject the pixel center
        // on that plane, including local model rotation.
        void Expect(string what,Vector3 p,Matrix4x4 now,Matrix4x4 previous)
        {
            var s=Screen(Vector4.Transform(new Vector4(p,1),now));
            int x=(int)s.X,y=(int)s.Y;
            if(!Matrix4x4.Invert(now,out var inverse))throw new Exception("Invalid test projection");
            var ndc=new Vector4((x+.5f)*2/w-1,1-(y+.5f)*2/h,s.Z,1);
            var prior=Screen(Vector4.Transform(Vector4.Transform(ndc,inverse),previous));
            var expected=new Vector4(prior.X-x-.5f,prior.Y-y-.5f,prior.Z,1);
            var got=motion[y*w+x];
            // Half-float rounding error grows with displacement.
            static bool Close(float a,float b) => MathF.Abs(a-b)<=.08f+.001f*MathF.Abs(b);
            if(!(got.W==1 && Close(got.X,expected.X) && Close(got.Y,expected.Y) && MathF.Abs(got.Z-expected.Z)<.001f))
                throw new Exception($"{what} {w}x{h} at ({x},{y}): {got}, expected {expected}");
        }

        renderer.Draw(w,h,ortho,picking:false);
        Unavailable("disabled");
        var color=renderer.Pixels.ToArray();
        renderer.MotionVectors=true;
        renderer.Draw(w,h,ortho,picking:false);
        Read();
        Invalid("first frame",At(center,ortho));
        if(!renderer.Pixels.SequenceEqual(color))throw new Exception("Motion changed color output");
        try { renderer.ReadMotion(motion.AsSpan(1)); throw new Exception("Short motion destination accepted"); }
        catch(ArgumentException) { }

        var pan=Matrix4x4.CreateTranslation(.75f,-.5f,0)*ortho;
        renderer.SetRenderSpace(new(3,1,-7),.8f);
        renderer.Submit(w,h,pan);
        Read();
        Expect("camera and render origin",center,pan,ortho);
        renderer.Present(0);
        Read();
        Expect("after presentation",center,pan,ortho);
        foreach (bool reused in new[]{ false, true })
        {
            renderer.Submit(w,h,pan);
            if(FrameRenderer.LastSceneReused!=reused)
                throw new Exception($"Stopped camera reuse should be {reused}");
            Read();
            Expect("stopped camera",center,pan,pan);
        }
        renderer.DebugMotion=true;
        renderer.Submit(w,h,pan);
        if(FrameRenderer.LastSceneReused)throw new Exception("Stale colour instead of motion debug");
        renderer.DebugMotion=false;
        renderer.ReadPicking();
        Unavailable("picking replay");
        renderer.Submit(w,h,ortho);
        Read();
        Expect("history after picking",center,ortho,pan);

        renderer.ResetMotionHistory();
        var dolly=Matrix4x4.CreateTranslation(-.5f,.25f,1.5f);
        foreach(bool reversed in new[]{false,true})
        {
            var lens=reversed?reverse:perspective;
            renderer.ReversedZ=reversed;
            renderer.Draw(w,h,lens,picking:false);
            Read();
            Invalid(reversed?"depth convention changed":"explicit reset",At(center,lens));
            renderer.Draw(w,h,dolly*lens,picking:false);
            Read();
            Expect(reversed?"reverse Z":"perspective",center,dolly*lens,lens);
        }
        var (otherW,otherH)=w==1920?(2560,1440):(1920,1080);
        renderer.Submit(otherW,otherH,reverse);
        renderer.Draw(w,h,reverse,picking:false);
        Read();
        Invalid("size changed",At(center,reverse));

        // Two bones belonging to the same object. Their keys differ only above bit 32.
        renderer.ReversedZ=false;
        static RigidTransform Bone(float x,float y,float angle=0,uint id=99) =>
            new(Matrix4x4.CreateRotationZ(angle)*Matrix4x4.CreateTranslation(x,y,-4),new(-1),id);
        static Vertex[] Triangle(uint id,Vector3 offset) =>
            [V(offset+new Vector3(-.6f,-.6f,0),id),V(offset+new Vector3(.6f,-.6f,0),id),V(offset+new Vector3(0,.6f,0),id)];
        const uint joint=FrameRenderer.TransformBase;
        var cpu=new Vector3(0,0,-4);
        Vertex[] stream=[..Triangle(joint,default),..Triangle(joint+1,default),..Triangle(12,cpu)];
        var left=Bone(-2,0);
        var right=Bone(2,0);
        RigidTransform[] bones=[left,right];
        ulong[] keys=[1,0x100000001];
        renderer.Transforms=bones;
        void Reject(ulong[] badKeys,Vector4[] badStream)
        {
            renderer.TransformKeys=badKeys;
            renderer.PreviousPositions=badStream;
            try { renderer.Submit(w,h,ortho,stream); throw new Exception("Invalid motion data accepted"); }
            catch(ArgumentException) { }
        }
        Reject([1],[]);
        Reject([4,4],[]);
        Reject(keys,[Vector4.One]);
        renderer.PreviousPositions=default;
        renderer.TransformKeys=keys;
        renderer.Submit(w,h,ortho,stream);

        // Reuse the host buffers so history cannot alias the current pose.
        (keys[0],keys[1])=(keys[1],keys[0]);
        bones[0]=Bone(2.35f,.25f,.6f);
        bones[1]=Bone(-1.75f,-.2f);
        var move=new Vector3(.15f,.4f,.5f);
        var old=new Vector4[stream.Length];
        for(int i=6;i<stream.Length;i++)
        {
            old[i]=new(stream[i].Position,1);
            stream[i]=stream[i] with {Position=stream[i].Position+move};
        }
        renderer.PreviousPositions=old;
        renderer.Draw(w,h,ortho,stream);
        Read();
        Expect("rotating bone",new(.2f,-.1f,0),bones[0].Model*ortho,right.Model*ortho);
        Expect("reordered bone",default,bones[1].Model*ortho,left.Model*ortho);
        Expect("CPU vertices",cpu+move,ortho,Matrix4x4.CreateTranslation(-move)*ortho);

        keys[0]=0;
        bones[1]=Bone(-2,0,id:101);
        Array.Clear(old);
        renderer.Draw(w,h,ortho,stream);
        Read();
        Invalid("zero key",At(default,bones[0].Model*ortho));
        Invalid("changed object",At(default,bones[1].Model*ortho));
        Invalid("unknown CPU positions",At(cpu+move,ortho));

        renderer.TransformKeys=default;
        renderer.PreviousPositions=default;
        renderer.DeferredLighting=true;
        renderer.DebugMotion=true;
        bones[0]=right;
        bones[1]=Bone(-12,0);
        renderer.Submit(w,h,ortho,stream);
        bones[0]=Bone(2.4f,.3f);
        bones[1]=left;
        renderer.Draw(w,h,ortho,stream);
        Read();
        Expect("stable slot",default,bones[0].Model*ortho,right.Model*ortho);
        Invalid("outside previous frustum",At(default,left.Model*ortho));
        Invalid("missing CPU stream",At(cpu+move,ortho));
        var idle=renderer.Pixels.Slice(4*At(new(-1,-1,-6),ortho),3);
        var moving=renderer.Pixels.Slice(4*At(default,bones[0].Model*ortho),3);
        if(renderer.Pixels[..3].ContainsAnyExcept((byte)0) ||
           !idle.ContainsAnyExcept((byte)0) || moving.SequenceEqual(idle) || !moving.ContainsAnyExcept((byte)0))
            throw new Exception("Motion debug colors did not distinguish background, idle and moving surfaces");

        var another=new FrameRenderer();
        another.SetScene(board);
        another.Draw(w,h,ortho,picking:false);
        Unavailable("another renderer owns the surface");
    }
}
