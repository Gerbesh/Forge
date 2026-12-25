using System.Numerics;
namespace Forge;

// XY in camera units. A draw call occupies one layer; later layers cover earlier
// ones including the integer picking target. The buffer is one flat GPU batch.
public sealed class Canvas2D
{
    readonly List<Vertex> mesh=new(32000);
    float z;
    public uint Id {get;set;}
    public Vertex[] Finish()=>mesh.ToArray();
    void Layer()
    {
        if(z>=18) throw new InvalidOperationException("2D layer budget exceeded");
        z+=.001f;
    }
    static Vector3 Rgb(int c)=>new(((c>>16)&255)/255f,((c>>8)&255)/255f,(c&255)/255f);
    Vertex V(Vector2 p,int color)=>new(new(p,z),Vector3.UnitZ,Rgb(color),Id);
    void Tri(Vertex a,Vertex b,Vertex c){mesh.Add(a);mesh.Add(b);mesh.Add(c);}
    public void Triangle(Vector2 a,Vector2 b,Vector2 c,int color){
        Layer();Tri(V(a,color),V(b,color),V(c,color));
    }
    public void Rect(float x,float y,float width,float height,int color,int? top=null)
    {
        Layer();
        float l=x-width/2,r=x+width/2,b=y-height/2,t=y+height/2;
        var a=V(new(l,b),color);var c=V(new(r,t),top??color);
        Tri(a,V(new(r,b),color),c);Tri(a,c,V(new(l,t),top??color));
    }
    public void Line(float x,float y,float u,float v,float width,int color)
    {
        Vector2 a=new(x,y),b=new(u,v);
        if(a==b)return;
        Layer();
        var n=Vector2.Normalize(new Vector2(y-v,u-x))*(width*.5f);
        Tri(V(a+n,color),V(a-n,color),V(b+n,color));
        Tri(V(b+n,color),V(a-n,color),V(b-n,color));
    }
    public void Circle(float x,float y,float radius,int color,int? center=null,int count=40)
        =>Arc(x,y,radius,0,color,0,MathF.Tau,center,count);
    public void Arc(float x,float y,float r,float inner,int color,float start=0,float end=MathF.Tau,int? inside=null,int count=48)
    {
        if(count is <3 or >1024 || r<inner||inner<0)throw new ArgumentOutOfRangeException(nameof(count));
        Layer();
        var o=new Vector2(x,y);
        Vector2 Dir(int i){float a=start+(end-start)*i/count;return new(MathF.Cos(a),MathF.Sin(a));}
        var last=Dir(0);
        for(int i=1;i<=count;i++)
        {
            var next=Dir(i);
            var a=V(o+last*inner,inside??color);var b=V(o+next*r,color);
            Tri(a,V(o+last*r,color),b);
            if(inner>0) Tri(a,b,V(o+next*inner,inside??color));
            last=next;
        }
    }
    public void Pill(float x,float y,float width,float height,int color)
    {
        float rad=Math.Min(width,height)*.5f;
        float dx=(width-2*rad)*.5f,dy=(height-2*rad)*.5f;
        if(dx>0)Rect(x,y,2*dx,height,color);
        if(dy>0)Rect(x,y,width,2*dy,color);
        Circle(x-dx,y-dy,rad,color);
        Circle(x+dx,y+dy,rad,color);
    }
}
