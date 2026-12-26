using Forge;
using System.Numerics;

internal static class TrackedSceneTests
{
    internal static void Check(int w,int h)
    {
        var r=new FrameRenderer { MotionVectors=true };
        var camera=Matrix4x4.CreateOrthographic(16,9,.5f,25);
        var motion=new Vector4[w*h];
        Vertex V(float x,float y,uint id)=>new(new(x,y,-4),Vector3.UnitZ,Vector3.One,id);
        Vertex[] Tri(float x,uint id)=>[V(x-.6f,-.5f,id),V(x+.6f,-.5f,id),V(x,.6f,id)];
        void Expect(float x,float? dx,string name)
        {
            r.ReadMotion(motion);
            var pixel=motion[w*(h/2)+(int)(w*(.5f+x/16))];
            // The plane stores half floats. Near 880 pixels adjacent codes are 0.5 apart.
            float expected=dx.GetValueOrDefault()*w/16;
            Half magnitude=(Half)Math.Abs(expected);
            float tolerance=Math.Max(.05f,(float)Half.BitIncrement(magnitude)-(float)magnitude);
            if (dx==null ? pixel!=Vector4.Zero :
                pixel.W!=1 || Math.Abs(pixel.X-expected)>tolerance || Math.Abs(pixel.Y)>.1f)
                throw new Exception($"Motion {name} {w}x{h} at {x} expected {dx} world units, got {pixel}");
        }

        Vertex[] fixedMesh=Tri(-6,1);
        Vertex[] borrowed=[..fixedMesh,..Tri(-2,7),..Tri(3,18)];
        r.SubmitTracked(w,h,camera,borrowed);
        Expect(-2,null,"initial");
        // Mutate the same borrowed array and change order, keeping the fixed prefix.
        Tri(4,18).CopyTo(borrowed,3);
        Tri(-1,7).CopyTo(borrowed,6);
        r.SubmitTracked(w,h,camera,borrowed,new(1,0,-1),.6f);
        if (r.TrackedMovingVertices!=6 || !r.PreviousPositions.IsEmpty)
            throw new Exception("Incorrect moving vertex count or leaked previous positions");
        Expect(-6,0,"resident background");
        Expect(-1,-1,"moved actor");
        Expect(4,-1,"reordered object");
        r.Present(0);
        r.SubmitTracked(w,h,camera);
        Expect(-1,0,"paused");
        if (r.TrackedMovingVertices!=0) throw new Exception("Velocity persisted in pause");
        var pan=Matrix4x4.CreateTranslation(.5f,0,0)*camera;
        r.SubmitTracked(w,h,pan,borrowed);
        Expect(-.5f,-.5f,"pan");
        r.SubmitTracked(w,h,camera,[..fixedMesh,..Tri(2,7),..Tri(-1,18),..Tri(4,7)]);
        Expect(2,null,"ambiguous new run");
        Expect(4,null,"duplicate new run");
        Expect(-1,5.5f,"independent movement and pan");
        r.SubmitTracked(w,h,camera,[..fixedMesh,..Tri(3,7),..Tri(0,18),..Tri(5,18)]);
        Expect(3,null,"ambiguous old run");
        Expect(0,null,"topology changed");
        r.SubmitTracked(w,h,camera,[..fixedMesh,..Tri(2,0)]);
        r.SubmitTracked(w,h,camera,[..fixedMesh,..Tri(3,0)]);
        Expect(3,null,"unkeyed");
        r.ResetMotionHistory();
        try { r.SubmitTracked(w,h,camera); throw new Exception("Held a stale pose"); }
        catch (InvalidOperationException) {}
        r.SubmitTracked(w,h,camera,borrowed);
        Expect(4,null,"cut");
        Console.WriteLine($"{w}x{h} tracked vertices, reorder, pan, pause, ambiguity, topology and cut passed");
    }
}
