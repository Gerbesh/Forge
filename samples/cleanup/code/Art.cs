using Forge;
using System.Numerics;

namespace Cleanup;

public sealed partial class Arcade
{
    const int Ink=0x203149,Blue=0x335076,Edge=0x496589,Paper=0xFFF3D7,Brass=0xF5A342,Coral=0xE96040;
    const int Jade=0x117F7B,Aqua=0x32B7A1,Glow=0x169FFDE,Wood=0xBD7047,Oak=0xE09D5D;
    static readonly Lazy<Vertex[]> Architecture = new(BuildHall);
    public Vertex[] Triangles(uint selected)
    {
        var m=new MeshBuilder();
        m.At(1);
        // Garage shutter rises before the robot crosses the threshold.
        var opening=Math.Clamp(SinceCall/8f,0,1);
        for(int i=0;i<6;i++)m.Box(-5,.14f+.26f*i+(1.84f-.26f*i)*opening, -3.64f-.017f*i,1.9f,.246f-.2f*opening,.08f,Edge,.017f);
        foreach(string area in new[]{"exit","cafe"})
        {
            var p=Spill(area);
            float wet=1-Cleaned(area);
            if(wet<=0)continue;
            uint id=SpillId(area);
            m.At(id,p.X,p.Z);
            int stain=area=="exit"?0x2D9CB4:0x9C4B22;
            float size=.62f*MathF.Sqrt(wet);
            m.Oval(.04f,.018f,.16f,size,.020f,size*.8f,stain,19,4);
            m.Oval(-.37f*wet,.018f,.44f*wet,.33f*wet,.016f,.31f*wet,stain);
            m.Oval(.45f*wet,.018f,.2f,.34f*wet,.019f,.23f*wet,stain);
            if(wet>.5f)
            {
                m.Oval(.22f,.039f,.29f,.19f,.008f,.041f,Paper,9,4);
                m.Oval(.65f,.015f,.62f,.095f,.012f,.114f,stain,9,4);
                m.Oval(-.63f,.015f,-.21f,.12f,.011f,.082f,stain,9,4);
                m.Oval(.38f,.016f,-.5f,.14f,.014f,.1f,stain,9,4);
            }
            if(selected==id||Current?.Key==area)m.Ring(0,.044f,.15f,.88f,.032f,0x1FFC459,42,true);
            if(Washing&&Current?.Key==area)
                for(int n=0;n<11;n++)
                {
                    float t=(Tick%32+n*5)%21/21f;
                    m.Oval(.51f*MathF.Cos(n*2.7f),.1f+.24f*t,.32f+.4f*MathF.Sin(n*2.7f),.055f,.05f,.055f,n%2==0?Paper:Glow,7,4);
                }
        }
        Robot(m,selected);
        return [..Architecture.Value,..m.Points];
    }

    private void Robot(MeshBuilder m,uint selected)
    {
        var pos=Position;
        if(selected==31){ m.At(31,pos.X,pos.Z);m.Ring(0,.043f,0,.65f,.036f,Glow); }
        var job=Current;
        float heading=0;
        if(job!=null&&!Washing)
        {
            var step=(int)((Tick-job.Start)/Speed);
            var delta=P(job.Path[step+1])-P(job.Path[step]);
            heading=MathF.Atan2(delta.X,delta.Z);
        }
        else if(SinceCall>=32&&SinceCall<40)heading=MathF.PI*.5f;
        else if(SinceCall>=40&&SinceCall<56)heading=MathF.PI-(MathF.PI-.4f)*Math.Clamp((SinceCall-48)/8f,0,1);
        else if(Waiting)heading=.4f;
        else if(Washing)heading=MathF.Sin(Tick*.57f)*.65f;
        float bob=Active?.025f*MathF.Sin(Tick*.6f):0;
        m.At(31,pos.X,pos.Z,heading);
        m.Box(0,.285f,0,.88f,.31f,.8f,Ink,.10f);
        foreach(int sign in new[]{-1,1})
        {
            m.Rod(new(.40f*sign,.20f,0),new(.52f*sign,.20f,0),.19f,Ink,15);
            m.Rod(new(.52f*sign,.20f,0),new(.54f*sign,.20f,0),.119f,Aqua,15);
            m.Rod(new(.54f*sign,.20f,0),new(.55f*sign,.20f,0),.046f,Paper);
        }
        m.Box(0,.51f+bob,-.01f,.86f,.57f,.73f,Paper,.14f);
        m.Box(0,.52f+bob,.36f,.51f,.21f,.06f,Jade,.027f);
        for(int i=-1;i<=1;i++)m.Mark(.13f*i,.82f+bob,-.20f,.052f,.085f,Brass);
        m.Box(0,.92f+bob,0,1.02f,.54f,.80f,Brass,.16f);
        m.Box(0,.92f+bob,.33f,.92f,.38f,.25f,Ink,.10f);
        foreach(int sign in new[]{-1,1})
            m.Oval(sign*.184f,.94f+bob,.458f,.051f,.097f,.022f,Glow,10,6);
        m.Box(0,1.20f+bob,0,.45f,.069f,.33f,Paper,.032f);
        m.Rod(new(.31f,1.12f+bob,-.19f),new(.355f,1.39f+bob,-.23f),.022f,Ink);
        m.Oval(.355f,1.405f+bob,-.23f,.077f,.077f,.077f,Complete?Glow:Coral);
        // The dock hands the brush to the articulated front arm over sixteen ticks.
        float t=Math.Clamp((SinceCall-40)/8f,0,1);
        t=t*t*(3-2*t);
        m.At(32,pos.X,pos.Z,heading);
        Vector3 tip=HasBrush?new(0,.125f,.58f):
            Vector3.Lerp(SinceCall<40?new(-4-pos.X,.48f,-.95f-pos.Z):new(0,.48f,.95f),new(0,.125f,.58f),t);
        if(SinceCall<40)m.At(32,pos.X,pos.Z);
        if(SinceCall>=40)m.Rod(new(0,.41f,.30f),tip,.065f,Edge);
        m.Rod(tip-new Vector3(0,.05f,0),tip+new Vector3(0,.05f,0),.37f,Coral,19);
        for(int i=0;i<12;i++)
        {
            float a=i*MathF.PI/6+(Washing?Tick*.65f:0);
            m.Oval(tip.X+.31f*MathF.Cos(a),tip.Y-.076f,tip.Z+.31f*MathF.Sin(a),.09f,.046f,.09f,i%2==0?Paper:Aqua,8,4);
        }
        if(selected==32)m.Ring(tip.X,.052f,tip.Z,.46f,.028f,Glow);
    }

    static Vertex[] BuildHall()
    {
        var m=new MeshBuilder();m.At(1);
        m.Box(0,-.28f,0,15.3f,.50f,9.3f,Ink,.12f);
        m.Box(0,-.14f,0,15.37f,.14f,9.36f,Brass,.043f);
        for(int z=-4;z<=4;z++)for(int x=-7;x<=7;x++)
        {
            bool border=Math.Abs(x)==7||Math.Abs(z)==4;
            int color=border?Jade:(x+z)%2==0?0xF2DFC0:0xD6CDC1;
            m.Box(x,-.045f,z,.988f,.09f,.988f,color,.016f);
            if(border)m.Mark(x,.002f,z,.10f,.10f,Paper);
        }
        m.Box(0,1.49f,-4.24f,15.26f,3.04f,.42f,Blue,.045f);
        m.Box(0,3.04f,-4.24f,15.38f,.15f,.53f,Ink,.045f);
        m.Box(0,.18f,-4,15,.36f,.15f,Ink,.03f);
        foreach(var x in new[]{-7.35f,-2.62f,2.50f,7.35f})
        {
            m.Box(x,1.55f,-3.95f,.30f,3.12f,.48f,Edge,.038f);
            m.Box(x,1.58f,-3.694f,.11f,2.69f,.04f,Brass);
        }
        // Charging garage and tool dock.
        m.Box(-5,1.1f,-3.91f,2.31f,2.32f,.22f,Ink,.055f);
        foreach(int side in new[]{-1,1})m.Box(-5+side*1.04f,1.01f,-3.74f,.17f,2.12f,.31f,Brass,.024f);
        m.Box(-5,2.17f,-3.74f,2.25f,.31f,.31f,Brass,.026f);
        for(int i=0;i<5;i++)m.Box(-5.83f+i*.41f,2.16f,-3.56f,.2f,.11f,.058f,Ink);
        m.Box(-4,.32f,-1.34f,1.03f,.64f,.43f,Jade,.08f);
        m.Box(-4,.72f,-1.34f,1.15f,.22f,.49f,Ink,.049f);
        m.Box(-4,.74f,-1.075f,.66f,.07f,.05f,Glow);
        // Café. Individual canopy stripes, window, menu and counter.
        m.Box(0,1.42f,-3.92f,4.76f,2.55f,.13f,0x733E38,.035f);
        m.Box(0,1.37f,-3.83f,4.47f,2.29f,.12f,Ink);
        for(int i=-2;i<=2;i++)
        {
            m.Box(i*.85f,1.45f,-3.69f,.8f,1.61f,.10f,0x296073);
            m.Box(i*.85f,1.99f,-3.61f,.75f,.07f,.045f,0x589099);
        }
        m.Box(-.05f,.52f,-3.24f,4.5f,1.04f,.80f,Wood,.048f);
        for(int i=0;i<19;i++)m.Box(-2.10f+i*.23f,.50f,-2.824f,.163f,.91f,.076f,Oak,.014f);
        m.Box(-.05f,1.08f,-3.2f,4.73f,.16f,1.04f,Paper,.048f);
        for(int i=0;i<11;i++)
        {
            float x=-2.13f+i*.42f;
            int c=i%2==0?Coral:Paper;
            m.Box(x,2.53f,-3.43f,.419f,.155f,1.17f,c,.019f);
            m.Box(x,2.38f,-2.86f,.419f,.30f,.13f,c,.027f);
        }
        m.Box(-1.26f,1.43f,-3.24f,.96f,.55f,.51f,Ink,.067f);
        m.Box(-1.26f,1.45f,-2.967f,.80f,.17f,.07f,Edge,.029f);
        for(int i=0;i<3;i++)
        {
            float x=.75f+i*.32f;
            m.Rod(new(x,1.16f,-3),new(x,1.41f,-3),.096f,Paper,12,.132f);
            m.Rod(new(x,1.41f,-3),new(x,1.44f,-3),.138f,Coral,12);
        }
        // Glass exit and illuminated wayfinding.
        m.Box(4.86f,1.32f,-3.90f,3.28f,2.68f,.24f,Ink,.04f);
        foreach(int side in new[]{-1,1})
        {
            float x=4.86f+.76f*side;
            m.Box(x,1.10f,-3.72f,1.44f,2.17f,.11f,Jade,.036f);
            m.Box(x,1.44f,-3.64f,1.25f,1.19f,.058f,0x76CBCC,.023f);
            m.Box(x,.80f,-3.56f,1.36f,.11f,.16f,Paper,.022f);
        }
        m.Box(4.86f,2.45f,-3.71f,3.13f,.46f,.23f,Jade,.039f);
        m.Box(4.86f,2.44f,-3.56f,1.03f,.08f,.067f,Glow);
        foreach(int side in new[]{-1,1})m.Rod(new(5.08f,2.44f+.13f*side,-3.56f),new(5.39f,2.44f,-3.56f),.047f,Glow);
        for(int i=0;i<3;i++)m.Mark(4,.011f,-1-i*.52f,.45f,.115f,Paper);
        // Raised planter splits the two routes.
        m.Box(.5f,.34f,0,1.91f,.67f,2.91f,Blue,.086f);
        m.Box(.5f,.66f,0,2,.19f,3,Paper,.045f);
        m.Box(.5f,.76f,0,1.76f,.06f,2.74f,0x6E4537);
        void Plant(float x,float z,float y,float height)
        {
            m.Rod(new(x,y,z),new(x,y+height,z),.083f,Wood);
            m.Oval(x,y+height,z,.5f,.57f,.49f,0x278667);
            m.Oval(x-.21f,y+height+.19f,z+.14f,.34f,.45f,.35f,0x65AF69);
            m.Oval(x+.22f,y+height+.12f,z-.14f,.35f,.48f,.33f,0x4FA06B);
        }
        Plant(.33f,-.66f,.77f,.61f);Plant(.83f,.52f,.77f,.36f);
        for(int i=0;i<7;i++)m.Oval(.01f+(i%3)*.51f,.86f,-1.05f+i*.33f,.29f,.27f,.34f,0x82BB70,8,5);
        // Outdoor tables with upholstered chairs.
        foreach(float x in new[]{-5.3f,-2.8f})
        {
            m.Rod(new(x,.02f,2.62f),new(x,.68f,2.62f),.085f,Ink);
            m.Rod(new(x,.67f,2.62f),new(x,.79f,2.62f),.59f,Oak,20);
            m.Rod(new(x,.79f,2.62f),new(x,.99f,2.62f),.09f,Paper,10,.126f);
            foreach(int side in new[]{-1,1})
            {
                float z=2.62f+side*.85f;
                m.Box(x,.44f,z,.81f,.19f,.62f,Coral,.075f);
                m.Box(x,.68f,z+side*.24f,.79f,.55f,.15f,Coral,.059f);
                foreach(int leg in new[]{-1,1})m.Box(x+.28f*leg,.19f,z,.08f,.38f,.45f,Wood,.018f);
            }
        }
        foreach(float x in new[]{-6.64f,6.65f})
            foreach(float z in new[]{2.91f,-2.53f})
            {
                m.Box(x,.33f,z,.93f,.66f,.94f,Coral,.08f);Plant(x,z,.65f,.86f);
            }
        m.Box(4,.22f,3.39f,3.1f,.44f,.67f,Ink,.044f);
        for(int i=0;i<4;i++)m.Box(4,.5f,3.08f+i*.19f,3.22f,.14f,.15f,Oak,.02f);
        return m.Points.ToArray();
    }
}
