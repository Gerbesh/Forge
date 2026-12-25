using System.Numerics;
using Forge;
namespace Orbit;

public sealed partial class DropGame
{
    const int Mint=0x94FFD5,GoldInk=0xFFD767,Coral=0xFF7067,Lilac=0xB393FF,
        Ice=0x92D7FF,White=0xF5FFF8,Deep=0x101632,Blue=0x203966;
    static readonly int[] Ink=[Coral,Ice,Mint,Lilac,Coral];
    static void Star(Canvas2D b,float x,float y,float scale,int color)
    {
        for(int i=-1;i<=1;i+=2)
            for(int j=-1;j<=1;j+=2)
            {
                b.Triangle(new(x,y),new(x+scale*i,y),new(x+scale*.23f*i,y+scale*.24f*j),color);
                b.Triangle(new(x,y),new(x,y+scale*1.35f*j),new(x+scale*.23f*i,y+scale*.24f*j),color);
            }
    }
    static void Glyph(Canvas2D b,char c,float x,float y,float h,int color)
    {
        string[] lines=c switch{
            '0'=>["111","101","101","101","111"],
            '1'=>["010","110","010","010","111"],
            '2'=>["111","001","111","100","111"],
            '3'=>["111","001","111","001","111"],
            '4'=>["101","101","111","001","001"],
            '5'=>["111","100","111","001","111"],
            '6'=>["111","100","111","101","111"],
            '7'=>["111","001","010","010","010"],
            '8'=>["111","101","111","101","111"],
            '9'=>["111","101","111","001","111"],
            'Z'=>["111","001","010","100","111"],
            'X'=>["101","101","010","101","101"],
            'C'=>["111","100","100","100","111"],
            _=>["000","010","111","010","000"]
        };
        for(int i=0;i<5;i++)for(int j=0;j<3;j++)
            if(lines[i][j]=='1')b.Rect(x+(j-1)*h/5,y+(2-i)*h/5,h*.206f,h*.206f,color);
    }

    public Vertex[] Triangles(uint selected)
    {
        Canvas2D b=new(){Id=44};
        b.Rect(0,.35f,20.2f,14,0x141436,0x071832);
        // Orbital tracks, stars and planets remain outside the playable rails.
        var random=new Random(19);
        for(int i=0;i<245;i++)
        {
            float x=random.NextSingle()*20-10,y=random.NextSingle()*10-5;
            if(i%18==0)Star(b,x,y,.08f,Ice);
            else b.Circle(x,y,.012f+random.NextSingle()*.024f,i%3==0?0x7596CB:0x405280,null,6);
        }
        foreach(int sign in new[]{-1,1})
        {
            float x=8.38f*sign;
            b.Arc(x,.5f,2.1f,2.08f,0x38456F);
            for(int j=0;j<9;j++)b.Rect(x+(j-4)*.16f,-3.15f-.03f*Math.Abs(j-4),.072f,.295f-.03f*Math.Abs(j-4),j%2==0?Ice:0x40507A);
            for(int j=0;j<3;j++){
                b.Circle(x+(j-1)*.52f,3.54f,.183f,0x34446D);
                b.Circle(x+(j-1)*.52f,3.54f,.12f,j<Completed?0x202943:Mint);
            }
            b.Line(x-.8f,-4,x+.8f,-4,.022f,0x46618B);
            Star(b,x,-4,.14f,White);
        }
        b.Circle(-8.38f,.54f,1.08f,0xB04778,0xFFB05D,64);
        b.Arc(-8.38f,.54f,1.14f,1.10f,0xFF9170);
        for(int i=-2;i<=2;i++)
            b.Pill(-8.38f,.54f+i*.21f,1.84f-Math.Abs(i)*.08f,.072f,0xF48466);
        b.Line(-9.85f,.06f,-6.91f,1.02f,.156f,0xFFCE8D);
        b.Line(-9.85f,.18f,-6.91f,1.14f,.043f,White);
        b.Circle(8.35f,.48f,1.12f,0x424FAD,0xAAB3FF,64);
        b.Circle(8.68f,.78f,.98f,Deep);
        Star(b,8.65f,.56f,.31f,GoldInk);
        Star(b,9.12f,1.19f,.15f,Mint);
        Star(b,-8.8f,2.2f,.15f,GoldInk);
        for(int i=0;i<4;i++)b.Arc(0,.75f,1.46f+i*.93f,1.44f+i*.93f,0x22345A,0,MathF.Tau,null,100);
        for(int i=-1;i<=1;i+=2)
        {
            b.Pill(i*6.63f,-.21f,.4f,9.89f,Blue);
            b.Pill(i*6.62f,-.21f,.18f,9.75f,0x617DA9);
            b.Pill(i*6.54f,.16f,.064f,8.9f,Ice);
            for(int j=-3;j<=3;j++)b.Pill(i*6.63f,j*1.04f,.074f,.52f,Mint);
        }
        for(int i=0;i<3;i++)
        {
            int col=new[]{Coral,Mint,Lilac}[i];
            float x=Tubes[i];
            b.Id=(uint)(60+i);
            b.Pill(x,4.14f,2.3f,1.04f,Blue);
            b.Pill(x,4.18f,2.21f,.92f,col);
            b.Pill(x,4.19f,2.09f,.78f,Deep);
            Glyph(b,"ZXC"[i],x,4.20f,.49f,col);
            for(int d=-1;d<=1;d+=2){
                b.Circle(x+d*.66f,4.19f,.062f,col);
                b.Line(x+.19f*d,3.58f,x,3.36f,.074f,col);
            }
        }
        b.Id=43;
        foreach(var p in Pins)
        {
            float x=p.X,y=p.Y,r=p.Radius;
            bool hit=Active && Vector2.Distance(new(x,y),new(Ball.X,Ball.Y))<r+.32f;
            int color=hit||selected==43?GoldInk:y>.9f||y<0&&y> -1?Ice:Lilac;
            b.Circle(x,y,r+.16f,0x152045,hit?GoldInk:0x3E4078);
            b.Circle(x,y-.05f,r+.04f,0x070E2B);
            b.Circle(x,y,r,color);
            b.Circle(x,y,r*.79f,0x25356F,0x46619B);
            b.Circle(x,y,r*.36f,color);
            b.Arc(x,y,r*.96f,r*.84f,White,.55f,2.24f,null,13);
        }
        for(int i=0;i<5;i++)
        {
            float x=(i-2)*2.6f;
            bool prize=i==Target;
            int color=prize?GoldInk:Ink[i];
            b.Id=prize?42u:(uint)(50+i);
            b.Pill(x,-4.41f,2.49f,1.13f,0x0B1028);
            b.Pill(x,-4.33f,2.43f,1.04f,color);
            b.Pill(x,-4.32f,2.32f,.92f,prize?0x784520:0x1B2A51);
            Glyph(b,'+',x-.56f,-4.3f,.43f,color);
            Glyph(b,prize?'2':'1',x-.062f,-4.3f,.58f,color);
            Glyph(b,'0',x+.425f,-4.3f,.58f,color);
            if(prize) {
                Star(b,x-.8f,-3.69f,.118f,GoldInk);
                Star(b,x+.8f,-3.69f,.118f,GoldInk);
                b.Triangle(new(x-.17f,-3.41f),new(x+.17f,-3.41f),new(x,-3.68f),GoldInk);
            }
        }
        b.Id=41;
        if(Current is not null)
        {
            for(int i=Math.Max(Index-12,0);i<Index;i++)
            {
                var point=Current.Frames[i];
                float f=1-(Index-i)/13f;
                b.Circle(point.X,point.Y,.026f+.094f*f,f>.72f?0x4DFACD:f>.35f?0x298398:0x2F4774,null,14);
            }
            float x=Ball.X,y=Math.Max(-3.64f,Ball.Y);
            if(!Active)y=-3.48f;
            b.Circle(x,y,.325f,0x169CAB,0xDDFFF5);
            b.Circle(x,y,.205f,Mint,White);
            b.Circle(x-.056f,y+.059f,.111f,White);
            if(selected==41)b.Arc(x,y,.39f,.373f,Mint);
        }
        return b.Finish();
    }
}
