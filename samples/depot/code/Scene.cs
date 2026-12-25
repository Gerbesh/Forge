using Forge;
using System.Numerics;

namespace Depot;

/// <summary>Visual projection of the warehouse. Coordinates are in cells, with +Y up.</summary>
public static partial class Scene
{
    const int Ink = 0x193246, Steel = 0x345368, Trim = 0x54758A, Snow = 0xF5F6ED;
    const int Orange = 0xFF7325, Gold = 0xFFD05D, Cyan = 0x12CFDE, Green = 0x5EE2AB;
    // Bit 24 marks unlit paint. The renderer expects sRGB, with a value above 1 for emission.
    const int Ice = 0x197EDFF, Signal = 0x162FFCC, Lamp = 0x1FFDD84;

    [ThreadStatic] static Cache? threadCache;

    sealed class Cache
    {
        public StaticMesh? Rack;
        public int Lod;
        public readonly Mesh Fixed = new(), Live = new();
        public readonly List<(int X, int Z)> Cells = [];
        public Vertex[] Buffer = [];
        public int Used;
    }

    /// <summary>The returned triangle buffer is borrowed until the next Build on this thread.</summary>
    public static Vertex[] Build(World w, uint selected, StaticMesh? rack = null, int lod = 0)
    {
        var c = threadCache;
        if (c == null || !ReferenceEquals(c.Rack,rack) || c.Lod != lod ||
            !c.Cells.SequenceEqual(w.Walls))
        {
            // Build separately so a rejected asset cannot corrupt the last valid scene.
            Cache next = new() { Rack = rack, Lod = lod };
            next.Cells.AddRange(w.Walls);
            Warehouse(next.Fixed, next.Cells, rack, lod);
            c = threadCache = next;
        }

        Mesh m = c.Live;
        m.Points.Clear();
        Guidance(m, w, selected);
        Freight(m, w.BoxX, w.BoxZ, selected == 18);
        Courier(m, w);

        int fixedCount = c.Fixed.Points.Count;
        int count = fixedCount + m.Points.Count;
        if (c.Buffer.Length < count)
        {
            c.Buffer = new Vertex[count + 768];
            c.Fixed.Points.CopyTo(c.Buffer);
        }
        if (count < c.Used) Array.Clear(c.Buffer, count, c.Used - count);
        m.Points.CopyTo(c.Buffer, fixedCount);
        c.Used = count;
        return c.Buffer;
    }

    static uint Tile(int x, int z) => (uint)(1000 + (z + 4) * 17 + x + 8);

    sealed class Mesh
    {
        public readonly List<Vertex> Points = [];
        public uint Id;
        Vector3 origin, right = Vector3.UnitX, forward = Vector3.UnitZ;

        public void At(uint id, float x = 0, float z = 0, float yaw = 0, float y = 0)
        {
            Id = id;
            origin = new(x, y, z);
            var (sin, cos) = MathF.SinCos(yaw);
            right = new(cos, 0, -sin);
            forward = new(sin, 0, cos);
        }

        static Vector3 Color(int rgb)
        {
            Vector3 c = new Vector3((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255) / 255f;
            return rgb > 0xFFFFFF ? c * 1.01f : c;
        }

        Vector3 Direction(Vector3 a) => right * a.X + Vector3.UnitY * a.Y + forward * a.Z;
        Vertex V(Vector3 p, Vector3 n, Vector3 c) => new(origin + Direction(p), Direction(n), c, Id);
        void Tri(Vertex a, Vertex b, Vertex c) { Points.Add(a); Points.Add(b); Points.Add(c); }
        void Quad(Vertex a, Vertex b, Vertex c, Vertex d) { Tri(a,b,c); Tri(a,c,d); }

        void Panel(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n, Vector3 color) =>
            Quad(V(a,n,color), V(b,n,color), V(c,n,color), V(d,n,color));

        public void Paint(Vector3 a, Vector3 b, Vector3 c, Vector3 d, int rgb) =>
            Panel(a,b,c,d,Vector3.UnitY,Color(rgb));

        public void Mark(float x, float y, float z, float w, float d, int rgb)
        {
            float l=x-w*.5f, r=x+w*.5f, f=z+d*.5f, b=z-d*.5f;
            Paint(new(l,y,b), new(l,y,f), new(r,y,f), new(r,y,b), rgb);
        }

        public void Box(float x,float y,float z,float w,float h,float d,int rgb,float bevel=0)
        {
            Vector3 c=Color(rgb);
            Vector3 p=new(x,y,z), u=Vector3.UnitX*w*.5f, v=Vector3.UnitY*h*.5f, t=Vector3.UnitZ*d*.5f;
            if (bevel <= 0)
            {
                Panel(p-u-v+t,p+u-v+t,p+u+v+t,p-u+v+t,Vector3.UnitZ,c);
                Panel(p+u-v-t,p-u-v-t,p-u+v-t,p+u+v-t,-Vector3.UnitZ,c);
                Panel(p+u-v+t,p+u-v-t,p+u+v-t,p+u+v+t,Vector3.UnitX,c);
                Panel(p-u-v-t,p-u-v+t,p-u+v+t,p-u+v-t,-Vector3.UnitX,c);
                Panel(p-u+v+t,p+u+v+t,p+u+v-t,p-u+v-t,Vector3.UnitY,c);
                Panel(p-u-v-t,p+u-v-t,p+u-v+t,p-u-v+t,-Vector3.UnitY,c);
                return;
            }

            // Three bevel strips meet at a triangular corner. No overlapping shells.
            float e=MathF.Min(bevel,.48f*MathF.Min(w,MathF.Min(h,d)));
            Vector3 a=u-Vector3.UnitX*e, b=v-Vector3.UnitY*e, s=t-Vector3.UnitZ*e;
            for(int i=-1;i<=1;i+=2)
            {
                Vector3 side=p+i*u, top=p+i*v, front=p+i*t;
                Panel(side-b-s,side+b-s,side+b+s,side-b+s,i*Vector3.UnitX,c);
                Panel(top-a-s,top-a+s,top+a+s,top+a-s,i*Vector3.UnitY,c);
                Panel(front-a-b,front+a-b,front+a+b,front-a+b,i*Vector3.UnitZ,c);
                for(int j=-1;j<=1;j+=2)
                {
                    Vector3 left=side+b*j, up=p+i*a+j*v;
                    Panel(left-s,left+s,up+s,up-s,Vector3.Normalize(new Vector3(i,j,0)),c);
                    Vector3 l=side+s*j, r=p+i*a+j*t;
                    Panel(l-b,l+b,r+b,r-b,Vector3.Normalize(new Vector3(i,0,j)),c);
                    Vector3 hi=top+s*j, lo=p+i*b+j*t;
                    Panel(hi-a,hi+a,lo+a,lo-a,Vector3.Normalize(new Vector3(0,i,j)),c);
                    for(int k=-1;k<=1;k+=2)
                    {
                        Vector3 n=Vector3.Normalize(new Vector3(i,j,k));
                        Tri(V(left+s*k,n,c),V(up+s*k,n,c),V(p+i*a+j*b+k*t,n,c));
                    }
                }
            }
        }

        public void Rod(Vector3 start, Vector3 end, float radius, int rgb, int sides=10, float? tip=null)
        {
            Vector3 axis=end-start;
            float length=axis.Length();
            if(length<.0001f) return;
            axis/=length;
            Vector3 u=Vector3.Normalize(Vector3.Cross(axis,MathF.Abs(axis.Y)>.9f ? Vector3.UnitX : Vector3.UnitY));
            Vector3 v=Vector3.Cross(axis,u), c=Color(rgb);
            float last=tip??radius;
            Vector3 slope=axis*((radius-last)/length);
            Vector3 a=u;
            for(int i=1;i<=sides;i++)
            {
                var (sn,cs)=MathF.SinCos(i*MathF.Tau/sides);
                Vector3 b=cs*u+sn*v;
                Vector3 n=Vector3.Normalize(a+slope), m=Vector3.Normalize(b+slope);
                var a0=start+radius*a; var a1=end+last*a;
                var b0=start+radius*b; var b1=end+last*b;
                Quad(V(a0,n,c),V(b0,m,c),V(b1,m,c),V(a1,n,c));
                Tri(V(start,-axis,c),V(b0,-axis,c),V(a0,-axis,c));
                Tri(V(end,axis,c),V(a1,axis,c),V(b1,axis,c));
                a=b;
            }
        }

        public void Oval(float x,float y,float z,float rx,float ry,float rz,int rgb,int sides=12,int bands=7)
        {
            Vector3 p=new(x,y,z), scale=new(rx,ry,rz), c=Color(rgb);
            Vertex Point(int i,int j)
            {
                var (sin,cos)=MathF.SinCos(MathF.Tau*i/sides);
                var (sy,cy)=MathF.SinCos(MathF.PI*(j/(float)bands-.5f));
                Vector3 q=new(sin*cy,sy,cos*cy);
                return V(p+q*scale,Vector3.Normalize(q/scale),c);
            }
            for(int j=0;j<bands;j++)
            {
                Vertex a=Point(0,j), b=Point(0,j+1);
                for(int i=1;i<=sides;i++)
                {
                    Vertex c0=Point(i,j), c1=Point(i,j+1);
                    if(j!=0) Tri(a,c0,c1);
                    if(j!=bands-1) Tri(a,c1,b);
                    a=c0; b=c1;
                }
            }
        }

        public void Ring(float x,float y,float z,float radius,float width,int rgb,int count=36,bool dashed=false)
        {
            Vector3 center=new(x,y,z), a=Vector3.UnitX;
            for(int i=1;i<=count;i++)
            {
                var (sn,cs)=MathF.SinCos(MathF.Tau*i/count);
                Vector3 b=new(cs,0,sn);
                if(!dashed || i%3!=0)
                    Paint(center+a*radius,center+a*(radius-width),center+b*(radius-width),center+b*radius,rgb);
                a=b;
            }
        }
    }
}
