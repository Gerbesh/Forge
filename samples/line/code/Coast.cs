using Forge;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Coast;

public sealed partial class Service
{
    PageCache<(int Index,int Lod),Block> scenery=null!;
    readonly SceneBuffer output=new();
    readonly MeshBuilder moving=new();
    public Vertex[] Triangles(uint selected)
    {
        var scene=BuildFrame(selected,0,Info.Camera.Span);
        return scene.Buffer.AsSpan(0,scene.Count).ToArray();
    }
    public GeometrySlice BuildFrame(uint selected,int lod,float span)=>SampleFrame(selected,lod,span,0);
    public GeometrySlice SampleFrame(uint selected,int lod,float span,float fraction)
    {
        if (!(fraction>=0 && fraction<1)) throw new ArgumentOutOfRangeException(nameof(fraction));
        if (!Active) fraction=0;
        output.Reset();
        moving.Points.Clear();
        float progress=s.Progress+fraction;
        float camera=(s.Origin+s.Station+Travel(fraction))*Width;
        int cell=(int)MathF.Floor(camera/Width+.5f);
        int near=0,proxies=0,people=0;
        int extent=Math.Clamp((int)MathF.Ceiling(span*.65f/Width),1,3);
        for(int i=cell-extent;i<=cell+extent;i++)
        {
            float x=i*Width-camera;
            int district=Index(i);
            int level=lod==0 && MathF.Abs(x)<Width*1.16f ? 0 : 1;
            var block=scenery.Get((district,level));
            if(level==0) near++; else proxies++;
            output.Append(block.Mesh,new(x,0,0));
            int station=Index(district-s.Origin);
            int queue=station switch {0=>12,1=>7,2=>14,3=>0,_=>6+block.Layout[91]%9};
            people+=Crowd(moving,block.Layout,x,district,queue,level,selected,fraction);
            if(station==3) Ferry(moving,x+2.25f,Math.Clamp((s.Elapsed-Deadline+fraction)*.28f,0,8));
            else Boat(moving,x+5.4f,5+block.Layout[80]%4);
        }
        // Prefetch the detailed geometry just beyond the next HLOD threshold.
        scenery.Prefetch((Index(cell+extent+1),1));
        Tram(moving,s.Stage==Phase.Boarding ? Math.Min(1,Math.Min(progress,Duration-progress)/4f) : 0);
        output.Append(CollectionsMarshal.AsSpan(moving.Points));
        return output.Finish(new {
            center=Index(cell),sectors=Districts,worldMetres=Width*Districts,near,proxies,people,decks=2,
            resident=scenery.Count,capacity=7,scenery.Loads,scenery.Hits,scenery.Evictions,scenery.PrefetchUses
        });
    }

    int Crowd(MeshBuilder m,byte[] plan,float x,int district,int queue,int lod,uint selected,float fraction)
    {
        int count=0,taken=Boarded(district);
        float time=(Tick%2400+fraction)/20f;
        for(int i=0;i<24;i++)
        {
            uint id=(uint)(10000+district*100+i);
            bool upper=i>=18;
            float px,z,y,speed=0;
            if(i<14)
            {
                if(i>=queue || i<taken) continue;
                int lane=i%3;
                px=(lane-1)*3.58f+(i/3%2==0?-.44f:.44f);
                y=1.2f;
                z=-1.42f-i/6*.69f;
                if(district==Index(s.Origin+s.Station)&&s.Stage==Phase.Boarding)
                {
                    float t=Math.Clamp((s.Progress+fraction)/Duration*queue-i+1,0,1);
                    px+=(lane*3.58f-3.58f-px)*t;
                    z+=(-.045f-z)*t;
                }
            }
            else
            {
                int n=i-(upper?18:14);
                float rate=n%2==0?1:-1;
                float stride=upper?4:6;
                px=(n*stride+time*rate+48)%24-12;
                y=upper?2.75f:1.2f;
                z=upper?-5.25f+rate*.4f:-2.95f;
                if(!upper&&MathF.Abs(px)>6.5f)continue;
                speed=MathF.Sin(time*8+i)*.15f;
            }
            count++;
            m.At(id,x+px,z,0,y);
            int coat=Jacket[plan[122+i]%Jacket.Length];
            if(selected==id)m.Ring(0,.026f,0,.32f,.048f,Signal,16);
            int skin=plan[135+i]%3==0?0xaf7154:0xf3bd90;
            if(lod!=0)
            {
                m.Box(0,.43f,0,.28f,.8f,.25f,coat);
                m.Box(0,.98f,0,.27f,.3f,.27f,skin);
                continue;
            }
            m.Box(0,.59f,0,.35f,.48f,.25f,coat,.04f);
            m.Box(0,.968f,0,.3f,.31f,.29f,skin,.038f);
            m.Box(0,1.103f,-.015f,.33f,.138f,.32f,plan[95+i]%3==0?0x874737:Navy,.025f);
            if(i%4==0)m.Box(0,1.083f,.155f,.34f,.06f,.14f,coat);
            for(int j=-1;j<2;j+=2)
            {
                m.Rod(new(j*.086f,.386f,0),new(j*.09f+speed*j,.094f,0),.074f,0x32405b,5);
                m.Box(j*.09f+speed*j,.057f,.029f,.148f,.115f,.21f,0x233145);
                m.Box(j*.21f,.584f,.012f,.114f,.358f,.16f,coat);
            }
            if(i%3==0)m.Box(.257f,.31f,.044f,.19f,.24f,.21f,0xed9955);
        }
        return count;
    }

    static void Boat(MeshBuilder m,float x,float z)
    {
        m.At(0,x,z);
        m.Box(0,-.7f,0,2.52f,.56f,1.16f,0xe9a353,.21f);
        m.Box(0,-.46f,0,2.4f,.12f,1.04f,0xffe6ad);
        m.Box(.19f,-.24f,0,1.15f,.5f,.91f,Navy,.08f);
        m.Box(.19f,.044f,0,1.45f,.13f,.98f,0xfff0d7);
    }

    static void Ferry(MeshBuilder m,float x,float departure)
    {
        m.At(73,x);
        m.Box(0,-.21f,3.54f,8.32f,.44f,2.44f,0xa06d4d);
        for(int a=-3;a<=3;a++)m.Box(a,.022f,3.52f,.95f,.065f,2.42f,0xcd996a);
        m.At(73,x+departure,6.42f);
        m.Box(0,-.51f,0,8.88f,1.16f,2.9f,Navy,.39f);
        m.Box(0,.11f,0,8.74f,.26f,2.8f,0xfa6b41,.09f);
        m.Box(.36f,.61f,0,6.72f,1.2f,2.54f,0xfff1cc,.24f);
        m.Box(.36f,1.49f,0,5.23f,.59f,2.34f,0x3e6172,.12f);
        m.Box(.36f,1.89f,0,5.6f,.2f,2.52f,0xffefce,.07f);
        m.Box(-.82f,2.41f,0,.83f,.91f,.83f,0xdf503c,.08f);
        m.Box(-.82f,2.87f,0,.9f,.24f,.9f,Navy);
        for(int w=-3;w<=3;w++)m.Box(w*.81f+.38f,.76f,1.27f,.59f,.51f,.11f,0x30546b,.04f);
    }

    static void Tram(MeshBuilder m,float doors)
    {
        m.At(71,0,.9f,0,1.08f);
        for(int i=-1;i<=1;i++)
        {
            float x=i*3.58f;
            foreach(int side in new[]{-1,1})
                foreach(float wheel in new[]{-.98f,.98f})
                    m.Rod(new(x+wheel,.26f,side*.6f),new(x+wheel,.26f,side*.84f),.267f,Navy,10);
            m.Box(x,.422f,0,3.29f,.42f,1.58f,0x22273c,.09f);
            m.Box(x,.87f,0,3.46f,.81f,1.82f,0xe44126,.13f);
            m.Box(x,1.139f,0,3.49f,.146f,1.84f,0xffb93c,.043f);
            m.Box(x,1.79f,0,3.42f,1.21f,1.8f,0xffefd0,.11f);
            m.Box(x,2.445f,0,3.55f,.216f,1.88f,0xf5c997,.08f);
            m.Box(x,2.58f,0,2.14f,.22f,1.16f,0x82919a,.078f);
            for(int slat=0;slat<6;slat++)m.Box(x-.76f+slat*.3f,2.703f,0,.12f,.035f,.93f,Navy);
            for(int j=-1;j<=1;j+=2)
            {
                float z=.912f*j;
                m.Box(x,1.462f,z,1.04f,1.7f,.053f,Navy);
                for(int k=-1;k<=1;k+=2)
                {
                    float dx=x+(.25f+doors*.47f)*k;
                    m.Box(dx,1.45f,z*1.052f,.46f,1.68f,.072f,0xf77735,.024f);
                    m.Box(dx,1.784f,z*1.1f,.32f,.82f,.058f,0x1d394f);
                    m.Box(x+k*1.05f,1.754f,z,1f,.905f,.09f,0x254655,.04f);
                    m.Box(x+k*1.05f,1.96f,z*1.053f,.86f,.29f,.026f,0x5e919e);
                    m.Box(x+k*1.05f,1.724f,z*1.07f,.049f,.86f,.023f,0x192f3e);
                }
            }
        }
        for(int a=-1;a<=1;a+=2)
        {
            m.Box(a*1.79f,1.38f,0,.25f,1.79f,1.59f,0x374855);
            m.Box(a*5.31f,1.783f,0,.066f,.88f,1.45f,0x243b51);
            foreach(float z in new[]{-.61f,.61f})m.Box(a*5.33f,.9f,z,.095f,.226f,.26f,Signal);
            m.Box(a*5.35f,.5f,0,.15f,.166f,1.48f,Navy);
        }
        m.Box(4.68f,2.34f,.948f,.78f,.52f,.124f,Navy,.042f);
        Eight(m,4.68f,2.34f,1.018f,.086f,Signal);
        for(int k=-1;k<=1;k+=2)
        {
            m.Rod(new(-.64f,2.7f,k*.34f),new(.42f,3.37f,k*.34f),.05f,Navy,6);
            m.Rod(new(.42f,3.37f,k*.34f),new(-.28f,4,k*.34f),.05f,Navy,6);
        }
        m.Box(-.28f,4,0,.15f,.114f,1.44f,0x513a32);
    }
}
