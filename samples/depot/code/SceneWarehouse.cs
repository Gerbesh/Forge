using Forge;
using System.Numerics;

namespace Depot;

public static partial class Scene
{
    const int Concrete = 0x9FB2B9, Zinc = 0x78949F, Edge = 0x203D51, Brass = 0xE69948;

    static void Warehouse(Mesh m, List<(int X,int Z)> cells, StaticMesh? rack, int lod)
    {
        Foundation(m);
        Facade(m);
        foreach (var (x,z) in cells)
            Rack(m,x,z,rack,lod);
        for (int i=-1;i<=1;i+=2)
        {
            Station(m,i);
            Corner(m,i);
        }
    }

    static void Foundation(Mesh m)
    {
        m.At(2000);
        m.Box(0,-.55f,0,16.98f,.54f,8.94f,0x0B1E2C,.12f);
        m.Box(0,-.35f,0,17.22f,.45f,9.24f,Steel,.09f);
        m.Box(0,-.16f,0,17.14f,.18f,9.18f,Ink,.045f);
        m.Box(0,-.082f,0,17.02f,.11f,9.03f,0x526D79);
        for(int x=-8;x<=8;x++)
        {
            // Front edge of the cutaway platform.
            m.Box(x,-.335f,4.632f,.96f,.29f,.07f,x%4==0?0xED8A30:0x42657B,.02f);
            for(int j=-1;j<=1;j++)
                m.Box(x+.16f*j,-.33f,4.672f,.073f,.135f,.025f,Ink);
            if(x%2==0)
                m.Box(x,-.594f,4.47f,.52f,.095f,.04f,0x183744);
            for(int z=-4;z<=4;z++)
            {
                m.Id=Tile(x,z);
                int variation=(x*31+z*13+733)%5;
                int color=z==0 ? 0x718992 : (z is -4 or 4) ? 0x89A1AB : Concrete;
                // A flush painted joint avoids flickering black subpixel gaps. The two
                // passes share the tile ID, including the seam and the painted lane.
                color+=variation*0x010101;
                m.Mark(x,0,z,1,1,color-0x181511);
                m.Mark(x,.001f,z,.975f,.968f,color);
                if(z==0)
                {
                    for(int i=-1;i<=1;i+=2)
                        m.Mark(x,.004f,i*.444f,.997f,.046f,Gold);
                    if(x is -5 or -3 or -1 or 1 or 3 or 5)
                        Chevron(m,x,.007f,0,.175f,0xC6D9D9);
                }
                else if(z is -4 or 4)
                {
                    m.Mark(x,.003f,z+Math.Sign(z)*.368f,.982f,.11f,0x65818A);
                    m.Mark(x,.006f,z+Math.Sign(z)*.368f,.70f,.024f,0x9CB1B7);
                }
                else if((x==2||x==-2) && Math.Abs(z)>1)
                    m.Mark(x,.004f,z,.04f,.48f,0xDFE8DD);
                if(x==-3 && z==-3)
                {
                    m.Mark(x,.004f,z,.92f,.92f,0x728F97);
                    Corners(m,x,z,.445f,.01f,Gold);
                }
            }
            m.Id=2000;
        }
        for(int i=-1;i<=1;i+=2)
        {
            m.Box(i*8.533f,.01f,0,.114f,.21f,9.05f,Steel,.035f);
            for(int z=-3;z<=3;z++)
            {
                m.Box(i*8.627f,-.35f,z,.08f,.30f,.94f,z%3==0?Brass:Trim,.024f);
                m.Box(i*8.53f,.12f,z,.11f,.05f,.64f,z%2==0?Zinc:Gold);
            }
        }
    }

    // Keep floor markings in the ID of the actual cell underneath the paint.
    static void Chevron(Mesh m,float x,float y,float z,float r,int c)
    {
        for(int i=-1;i<=1;i+=2)
            m.Paint(new(x-r*.70f,y,z+i*r), new(x-r*.06f,y,z+i*r),
                new(x+r*.75f,y,z),new(x+r*.11f,y,z),c);
    }

    static void Corners(Mesh m,float x,float z,float r,float y,int c)
    {
        for(int i=-1;i<=1;i+=2)
        for(int j=-1;j<=1;j+=2)
        {
            m.Mark(x+i*(r-.1f),y,z+j*r,.25f,.054f,c);
            m.Mark(x+i*r,y+.001f,z+j*(r-.1f),.055f,.25f,c);
        }
    }

    static void Facade(Mesh m)
    {
        m.At(2010);
        m.Box(0,1.30f,-4.59f,17.14f,2.7f,.18f,0x4C6F83);
        // Corrugated zinc wall, mechanical services and fan housings.
        for(int x=-8;x<=8;x++)
        {
            if(Math.Abs(x) is 5 or 6 or 7) continue;
            m.Box(x,1.38f,-4.476f,.965f,2.48f,.075f,x%2==0?0x7894A4:0x809BAA);
            for(int i=-2;i<=2;i++)
                m.Box(x+.178f*i,1.24f,-4.427f,.039f,2.27f,.045f,0x627F93);
        }
        m.Box(0,.15f,-4.405f,17.04f,.32f,.21f,Steel);
        m.Box(0,.39f,-4.385f,16.9f,.082f,.16f,Brass);
        m.Box(0,2.62f,-4.55f,17.32f,.19f,.43f,Ink,.04f);
        m.Box(0,2.715f,-4.59f,17.24f,.067f,.32f,Trim,.026f);
        for(int i=-1;i<=1;i+=2)
        {
            for(int j=0;j<3;j++)
            {
                float x=(j==0?8.405f:j==1?4.44f:1.55f)*i;
                m.Box(x,1.31f,-4.383f,.19f,2.63f,.255f,Steel,.025f);
                m.Box(x,.31f,-4.33f,.219f,.67f,.33f,Brass,.03f);
                m.Box(x,.44f,-4.157f,.217f,.09f,.018f,Edge);
            }
            m.Rod(new(i*1.63f,2.29f,-4.27f),new(i*4.4f,2.29f,-4.27f),.056f,Orange);
            m.Rod(new(i*1.63f,2.10f,-4.27f),new(i*4.4f,2.10f,-4.27f),.033f,Ink);
            m.Box(i*3.47f,1.50f,-4.29f,1.23f,.72f,.28f,0xABC1C9,.043f);
            for(int k=0;k<2;k++)
            {
                float x=i*(3.19f+.55f*k);
                m.Rod(new(x,1.52f,-4.165f),new(x,1.52f,-4.10f),.235f,Ink,12);
                for(int l=-2;l<=2;l++)
                    m.Box(x,1.52f+l*.074f,-4.086f,Math.Abs(l)==2?.29f:.396f,.023f,.024f,Trim);
            }
            m.Box(i*2.15f,1.22f,-4.32f,.62f,.90f,.25f,Steel,.035f);
            m.Box(i*2.15f,1.25f,-4.17f,.51f,.69f,.07f,Zinc);
            m.Box(i*2.15f,1.421f,-4.128f,.34f,.095f,.025f,Ice);
            Shutter(m,i);
        }
        m.Box(0,2.365f,-4.276f,3.54f,.85f,.28f,Ink,.064f);
        m.Box(0,2.77f,-4.22f,3.26f,.084f,.29f,Orange,.03f);
        Word(m,"FORGE",0,2.37f,-4.126f,.098f,Ice);
    }

    static void Shutter(Mesh m,int i)
    {
        int accent=i<0?Cyan:Green;
        float x=6*i;
        m.Box(x,1.22f,-4.44f,2.73f,2.43f,.16f,Ink,.046f);
        for(int j=0;j<10;j++)
            m.Box(x,.13f+.187f*j,-4.334f,2.39f,.171f,.11f,j%2==0?0x557180:0x577687,.014f);
        for(int j=-1;j<=1;j+=2)
        {
            float edge=x+j*1.27f;
            m.Box(edge,1.06f,-4.268f,.146f,2.08f,.29f,Edge,.027f);
            m.Box(edge,.49f,-4.115f,.135f,.82f,.047f,Gold);
            for(int k=0;k<3;k++)
                m.Box(edge,.202f+.235f*k,-4.082f,.138f,.095f,.039f,Ink);
            m.Box(x+j*.963f,2.244f,-4.14f,.32f,.10f,.063f,i<0?Ice:Signal);
        }
        m.Box(x,2.242f,-4.27f,2.76f,.58f,.24f,Edge,.035f);
        m.Box(x,2.569f,-4.298f,2.95f,.095f,.44f,accent,.024f);
        Word(m,i<0?"01":"02",x,2.24f,-4.139f,.08f,i<0?Ice:Signal);
        m.Box(x,1.914f,-4.13f,2.55f,.08f,.20f,Trim);
        m.Box(x,1.896f,-4.013f,1.72f,.053f,.04f,Ice);
        m.Box(x,.126f,-4.26f,2.17f,.048f,.15f,Ink);
    }

    static void Word(Mesh m,string text,float x,float y,float z,float pitch,int color)
    {
        x-=(text.Length*6-2)*pitch*.5f;
        foreach (char letter in text)
        {
            ReadOnlySpan<int> glyph=letter switch
            {
                'F'=>[31,16,30,16,16],
                'O' or '0'=>[14,17,17,17,14],
                'R'=>[30,17,30,18,17],
                'G'=>[15,16,23,17,15],
                'E'=>[31,16,30,16,31],
                '1'=>[4,12,4,4,14],
                '2'=>[30,1,14,16,31],
                _=>[0,0,0,0,0]
            };
            for(int row=0;row<5;row++)
            {
                int bits=glyph[row];
                for(int col=0;col<5;col++)
                {
                    if((bits&(16>>col))==0) continue;
                    int start=col;
                    while(col<4 && (bits&(8>>col))!=0) col++;
                    m.Box(x+(start+col)*pitch*.5f,y+(2-row)*pitch,z,(col-start+1)*pitch,pitch,.014f,color);
                }
            }
            x+=6*pitch;
        }
    }

    static void Station(Mesh m,int side)
    {
        uint id=side<0?1u:2u;
        int color=side<0?Cyan:Green, signal=side<0?Ice:Signal;
        m.At(id,7*side);
        m.Box(0,.065f,0,.952f,.13f,.914f,Ink,.025f);
        m.Box(0,.397f,0,.88f,.58f,.83f,Steel,.039f);
        m.Box(0,.43f,.41f,.75f,.36f,.044f,Edge);
        m.Box(0,.43f,.448f,.48f,.101f,.045f,signal);
        m.Box(0,.69f,0,.928f,.104f,.89f,color,.024f);
        m.Box(0,.762f,0,.985f,.082f,.955f,Ink,.023f);
        for(int k=-3;k<=3;k++)
            m.Rod(new(.12f*k,.806f,-.32f),new(.12f*k,.806f,.33f),.047f,0x9FBBC7,8);
        m.Box(side*.389f,1.01f,-.365f,.092f,.57f,.109f,Edge);
        m.Box(side*.33f,1.315f,-.362f,.431f,.31f,.126f,Edge,.035f);
        m.Box(side*.33f,1.315f,-.29f,.354f,.225f,.029f,color);
        m.Box(side*.33f,1.336f,-.27f,.224f,.04f,.018f,Ink);
        m.Box(side*.33f,1.265f,-.27f,.135f,.03f,.018f,Ink);
        m.At(Tile(6*side,0),6*side);
        m.Mark(0,.008f,0,.966f,.859f,Edge);
        m.Ring(0,.012f,0,.399f,.052f,color);
        Corners(m,0,0,.433f,.013f,signal);
    }

    static void Rack(Mesh m,int x,int z,StaticMesh? rack,int lod)
    {
        m.At(World.WallId(x,z),x,z);
        int seed=(x+7)*19+(z+5)*53+x/4;
        // Low bins at the front keep the central route visible at the standard camera angle.
        int levels=z>0?1:z<=-2?3:2;
        if (rack != null)
        {
            // Stacked bays share one footprint. Vary their order without removing the rack's ID.
            for (int slot = 0; slot < levels; slot++)
            {
                int tier = (seed + slot) % 3;
                var origin = new Vector3(x, (slot - tier) * rack.Size.Y / 3f, z);
                rack.AppendTo(m.Points, World.WallId(x,z), origin, lod, $"tier.{tier}");
            }
            return;
        }
        float height=.085f+.546f*levels;
        m.Box(0,.052f,0,.922f,.104f,.965f,Ink,.018f);
        for(int i=-1;i<=1;i+=2)
        for(int j=-1;j<=1;j+=2)
        {
            m.Box(i*.423f,height*.5f,j*.421f,.072f,height,.073f,Steel);
            m.Box(i*.423f,.148f,j*.421f,.107f,.176f,.111f,Brass);
        }
        for (int level=0;level<levels;level++)
        {
            float y=.11f+level*.546f;
            m.Box(0,y,0,.933f,.058f,.918f,0xE98135);
            m.Box(.117f,y,.467f,.22f,.043f,.014f,Snow);
            int kind=(seed+level*5)%4;
            if (kind==0)
            {
                Carton(m,0,y+.031f,0,.736f,.383f,.694f,0xCE934F);
            }
            else if(kind==1)
            {
                Carton(m,-.19f,y+.031f,.07f,.342f,.403f,.56f,0xDBAD72);
                Carton(m,.19f,y+.031f,.07f,.322f,.322f,.54f,0xB67D4C);
            }
            else
            {
                int color=kind==2 ? 0x3D8493 : 0x687D96;
                m.Box(0,y+.18f,0,.744f,.30f,.66f,color,.028f);
                m.Box(0,y+.343f,0,.788f,.062f,.697f,Edge);
                m.Box(0,y+.384f,0,.726f,.032f,.627f,Trim);
                m.Box(0,y+.212f,.335f,.271f,.073f,.015f,Ink);
                m.Box(.292f,y+.184f,.338f,.091f,.091f,.018f,Gold);
            }
        }
        if(levels>1)
        {
            m.Box(0,height,0,.919f,.06f,.91f,Trim);
            m.Box(0,height+.027f,0,.857f,.034f,.83f,0x507288);
            m.Mark(.257f,height+.046f,.332f,.183f,.069f,Gold);
        }
    }

    static void Carton(Mesh m,float x,float bottom,float z,float w,float h,float d,int color)
    {
        float y=bottom+h*.5f;
        m.Box(x,y,z,w,h,d,color,.013f);
        m.Box(x,y,z,w*.189f,h+.01f,d+.01f,0xF5CE8B);
        m.Box(x+w*.245f,y-.04f,z+d*.50f,w*.20f,h*.24f,.009f,Snow);
    }

    static void Corner(Mesh m,int side)
    {
        m.At((uint)(2040+side),7.47f*side,-4);
        // Rear utility tanks and handrail.
        m.Box(0,.089f,0,1.806f,.18f,.895f,Ink,.03f);
        for(int j=-1;j<=1;j+=2)
        {
            float x=.41f*j;
            int col=j==side?0x3E95A3:0xDF8150;
            m.Rod(new(x,.18f,0),new(x,1.062f,0),.34f,col,14);
            foreach(float y in new[]{.21f,.57f,1.04f})
                m.Rod(new(x,y,0),new(x,y+.059f,0),.355f,Steel,14);
            m.Rod(new(x,1.10f,0),new(x,1.116f,0),.314f,Zinc,14);
            m.Rod(new(x+.1f,1.116f,.091f),new(x+.1f,1.17f,.091f),.068f,Ink,8);
        }
        m.At((uint)(2050+side),7.47f*side,4);
        m.Box(0,.095f,0,1.76f,.13f,.89f,0x885735,.021f);
        for(int j=-3;j<=3;j++)
            m.Box(.25f*j,.18f,0,.205f,.067f,.88f,0xDAA16A);
        Carton(m,.376f,.22f,0,.813f,.46f,.739f,0xC88E59);
        Carton(m,-.461f,.22f,0,.731f,.36f,.664f,0xD5A76D);
        if(side<0) Carton(m,-.45f,.58f,.084f,.415f,.24f,.36f,0xB0794B);
    }
}
