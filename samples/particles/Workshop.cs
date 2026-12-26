using Forge;
using System.Numerics;

// A night shift in bay 07. All geometry is in metres, Y up.
static class Workshop
{
    static Vector3 Paint(int rgb)=>new Vector3(rgb>>16,(rgb>>8)&255,rgb&255)/255;
    public static readonly Vector3 Torch=new(.65f,1.08f,.52f);

    public static Vertex[] Build()
    {
        const int Iron=0x304355, Steel=0x8197a3, Dark=0x132331, Orange=0xff852b, Gold=0xffbc47;
        Vector3 x=Vector3.UnitX,y=Vector3.UnitY,z=Vector3.UnitZ;
        List<Vertex> mesh=[];
        uint id=0;
        void Face(Vector3 a,Vector3 b,Vector3 c,Vector3 d,Vector3 color)
        {
            var n=Vector3.Normalize(Vector3.Cross(b-a,c-a));
            Vertex V(Vector3 p)=>new(p,n,color,id);
            mesh.AddRange([V(a),V(b),V(c),V(a),V(c),V(d)]);
        }
        void Block(Vector3 p,Vector3 u,Vector3 v,Vector3 w,Vector3 color)
        {
            id++;
            void Side(Vector3 a,Vector3 b,Vector3 c)
            {
                var o=p+(c-a-b)*.5f;
                Face(o,o+a,o+a+b,o+b,color);
            }
            Side(u,v,w);Side(-u,v,-w);
            Side(v,w,u);Side(-v,w,-u);
            Side(w,u,v);Side(-w,u,-v);
        }
        void Box(Vector3 p,float width,float height,float depth,int rgb)=>
            Block(p,x*width,y*height,z*depth,Paint(rgb));
        void Line(Vector3 p,float width,float height,Vector3 light)=>
            Block(p,x*width,y*height,z*.048f,light);
        void Rod(Vector3 a,Vector3 b,float radius,int rgb,int sides=20)
        {
            id++;
            var color=Paint(rgb);
            var axis=Vector3.Normalize(b-a);
            var u=Vector3.Normalize(Vector3.Cross(axis,MathF.Abs(axis.Y)>.9f ? z : y))*radius;
            var v=Vector3.Cross(axis,u);
            Vector3 Rim(int i)
            {
                var angle=MathF.Tau*i/sides;
                return MathF.Cos(angle)*u+MathF.Sin(angle)*v;
            }
            for(int i=0;i<sides;i++)
            {
                var q=Rim(i);var r=Rim(i+1);
                Face(a+q,a+r,b+r,b+q,color);
                mesh.AddRange([new(a,-axis,color,id),new(a+r,-axis,color,id),new(a+q,-axis,color,id),
                    new(b,axis,color,id),new(b+q,axis,color,id),new(b+r,axis,color,id)]);
            }
        }
        void Joint(Vector3 p,float radius)
        {
            void Disk(float half,float r,int rgb)=>Rod(p-z*half,p+z*half,r*radius,rgb,32);
            Disk(.37f,1,Orange);Disk(.4f,.79f,Dark);Disk(.423f,.59f,Iron);Disk(.43f,.34f,Steel);
            for(int i=0;i<8;i++)
            {
                var a=MathF.Tau*i/8;
                var bolt=p+radius*.69f*(MathF.Cos(a)*x+MathF.Sin(a)*y);
                Rod(bolt+z*.399f,bolt+z*.417f,.024f,Steel,6);
            }
        }
        void Arm(Vector3 a,Vector3 b,float thickness)
        {
            var d=b-a;
            var n=Vector3.Normalize(Vector3.Cross(z,d));
            Block((a+b)*.5f,d,thickness*n,z*.52f,Paint(Orange));
            Block((a+b)*.5f+z*.268f,d*.68f,n*thickness*.42f,z*.02f,Paint(0xba4919));
            Block((a+b)*.5f+z*.284f,d*.55f,n*thickness*.18f,z*.02f,Paint(Gold));
            Rod(a+.38f*n,a+d*.52f+.38f*n,.096f,Iron);
            Rod(a+.38f*n+d*.52f,b+.38f*n,.055f,Steel);
            for(int i=0;i<2;i++)
            {
                var offset=-n*(thickness*.53f)+z*(i*.13f);
                Rod(a+offset,b+offset,.053f,Dark);
            }
        }

        // Loading apron with inset drainage grates and painted safety stripes.
        Box(new(0,-.18f,0),42,.2f,32,Dark);
        for(int i=-7;i<=7;i++)
        for(int j=-5;j<=5;j++)
            Box(new(2*i,-.058f,2*j),1.985f,.116f,1.985f,(i+j)%3==0 ? 0x455b68 : 0x415766);
        foreach(float side in new[]{-1f,1f})
        {
            Box(new(3.43f*side,.006f,0),.09f,.012f,11,Gold);
            Box(new(3.66f*side,.008f,0),.34f,.016f,11,Dark);
            for(int j=-22;j<22;j++)
                Box(new(3.66f*side,.021f,j*.25f),.31f,.012f,.056f,Iron);
        }
        for(int i=-6;i<=6;i++)
            Block(new(i*.47f,.014f,2.4f),x*.255f,y*.018f,z*.25f-x*.17f,Paint(Gold));
        Box(new(0,3,-5.7f),31,7,.7f,0x243849);
        for(int i=-18;i<19;i++)
            Box(new(i*.59f,3,-5.25f),.105f,6,.16f,Iron);
        for(int i=-1;i<2;i++)
        {
            float a=i*7.6f;
            Box(new(a,2,-5.02f),5.5f,4,.28f,Dark);
            for(int j=0;j<16;j++)
                Box(new(a,.12f+j*.225f,-4.855f),5.16f,.2f,.11f,0x476173);
            foreach(float side in new[]{-1f,1f})
            {
                Box(new(a+side*2.83f,2,-4.87f),.18f,4.1f,.32f,Steel);
                Box(new(a+side*2.83f,.7f,-4.68f),.27f,1.4f,.27f,Gold);
                Line(new(a+side*2.83f,3.55f,-4.65f),.12f,.33f,new(2.4f,1.15f,.36f));
            }
            Box(new(a,4.15f,-4.96f),6,.22f,1,Iron);
            Line(new(a,4.01f,-4.52f),3.7f,.081f,new(1.48f,2.65f,2.9f));
        }

        // Enamel number plate, with a hooded strip light.
        var plate=new Vector3(1.13f,1.9f,-4.72f);
        Box(plate,1.52f,1.18f,.12f,0x12313e);
        var ink=new Vector3(1.3f,.91f,.38f);
        var face=plate+z*.089f;
        foreach(float a in new[]{-.54f,-.15f})
            Line(face+x*a,.089f,.6f,ink);
        foreach(float b in new[]{-.342f,.342f})
            Line(face-.345f*x+b*y,.479f,.089f,ink);
        Line(face+.335f*x+.342f*y,.51f,.089f,ink);
        Block(face+.39f*x-.044f*y,x*.101f,y*.68f+x*.29f,z*.048f,ink);
        Box(plate+.62f*y+.052f*z,1.63f,.09f,.31f,Iron);
        Line(plate+.555f*y+.168f*z,1.43f,.04f,new(2,1.28f,.22f));
        for(int j=0;j<3;j++)
        for(int i=0;i<3-j;i++)
        {
            var p=new Vector3(3.87f+i*1.35f,.48f+.96f*j,-2.58f);
            Box(p,1.32f,.92f,1.3f,j==1 ? 0x437a80 : 0x9a5634);
            foreach(float s in new[]{-.5f,.5f})
                Box(p+x*s,.095f,.956f,1.32f,Iron);
            Box(p+new Vector3(.21f,.14f,.656f),.28f,.14f,.02f,0xd1c19b);
        }
        foreach(float q in new[]{-5.3f,-4.47f,4.66f,5.55f})
        {
            var p=new Vector3(q,0,1.6f);
            Rod(p,p+1.18f*y,.122f,Gold);
            for(int i=0;i<3;i++)Rod(p+y*(.44f+.26f*i),p+y*(.57f+.26f*i),.125f,Dark);
            Box(p+.075f*y,.43f,.15f,.43f,Iron);
        }

        // Pedestal, shoulder, two articulated links and the welding head.
        var foot=new Vector3(-2,0,0);
        Rod(foot,foot+y*.22f,.95f,Dark,40);
        Rod(foot+y*.22f,foot+y*.48f,.81f,Orange,40);
        Rod(foot+y*.48f,foot+y*.64f,.67f,Iron,40);
        Rod(foot+y*.64f,foot+y*1.01f,.56f,Orange,40);
        var shoulder=foot+y*1.17f;
        var elbow=shoulder+new Vector3(-.57f,1.73f,0);
        var wrist=new Vector3(-.13f,2.46f,0);
        Arm(shoulder,elbow,.64f);Arm(elbow,wrist,.48f);
        Joint(shoulder,.56f);Joint(elbow,.48f);Joint(wrist,.36f);
        var neck=wrist+new Vector3(.43f,-.79f,.24f);
        Rod(wrist,neck,.206f,Iron);
        Rod(neck,Vector3.Lerp(neck,Torch,.6f),.126f,Orange);
        Rod(Vector3.Lerp(neck,Torch,.6f),Torch,.067f,Dark);
        for(int i=0;i<3;i++)
        {
            Vector3 Cable(float t)=>Vector3.Lerp(elbow,wrist,t)+
                new Vector3(0,.27f+MathF.Sin(t*MathF.PI)*(.36f+i*.052f),-.19f+i*.09f);
            for(int j=0;j<20;j++)Rod(Cable(j/20f),Cable((j+1)/20f),.033f,Dark,8);
        }
        foreach(float a in new[]{.02f,2.28f})
        foreach(float b in new[]{-.49f,.65f})
        {
            Box(new(a,.43f,b),.21f,.86f,.21f,Iron);
            Box(new(a,.09f,b),.32f,.18f,.32f,Gold);
        }
        Box(new(1.15f,.88f,.08f),2.88f,.18f,1.65f,Steel);
        Box(new(1.15f,1.016f,.12f),2,.09f,.82f,Iron);
        Box(new(1.15f,.88f,.914f),2.87f,.052f,.025f,Dark);
        for(int i=0;i<9;i++)
            Box(new(1.92f,1.112f,-.22f+.081f*i),.33f,.1f,.046f,Steel);
        return mesh.ToArray();
    }
}
