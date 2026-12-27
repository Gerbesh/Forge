using Forge;

namespace Coast;

public sealed partial class Service
{
    const int Mint=0x5de9c6, Ocean=0x177d91, Navy=0x173349, Foam=0xb6f4ec, Signal=0x1ffda62;
    static readonly int[] Paint=[0xea8463,0x68b4b1,0xe3b878,0x7f9ec2,0xf5dbc2,0xc96b59,0x469490,0xa38bb0];
    static readonly int[] Trees=[0x398466,0x62a856,0x7eba63,0x399b80,0x267d68];
    static readonly int[] Jacket=[0xffb538,0xdf5947,0xf4eee2,0x42baa6,0x5780c7,0xf8885a,0x8e699b];
    sealed record Block(Vertex[] Mesh, byte[] Layout);
    static Block Build(byte[] bits, int district, int lod)
    {
        MeshBuilder m=new();
        uint quayside=(uint)(100+district);
        bool detail=lod==0;
        m.At(quayside);
        m.Box(0,-.17f,-8.6f,24,1.92f,19.1f,0x647888);
        m.Box(0,.82f,-7,24,.12f,15.95f,0xdac9ae);
        // Embankment, tracks, wooden sleepers, paving and the accessible platform edge.
        m.Box(0,.87f,.9f,24,.18f,2.1f,0x536275);
        for(int i=0;i<32;i++)
        {
            float x=-11.65f+i*.75f;
            m.Box(x,.978f,.9f,.19f,.065f,1.85f,0x845d4c);
            if(i%2==0)m.Mark(x,.90f,-2,.024f,3.8f,0xb5aa9a);
        }
        foreach(float z in new[]{.33f,1.47f}) m.Box(0,1.04f,z,24,.11f,.115f,0xc1cfcd);
        m.Box(0,.67f,1.92f,24,.62f,.22f,0x8a948f);
        m.Box(0,.982f,1.92f,24,.08f,.24f,0xf2e5cf);
        for(int k=-11;k<12;k+=3)
        {
            m.Box(k,-.25f,1.77f,1.02f,1.93f,.42f,0x435762);
            m.Box(k,.2f,2.02f,.62f,.69f,.12f,0x293f4f);
        }
        m.At(72);
        m.Box(0,1.037f,-1.7f,15.4f,.31f,3.03f,0xc4b197);
        m.Mark(0,1.205f,-.41f,15.4f,.16f,0xffbb39);
        m.Mark(0,1.202f,-2.8f,15.4f,.06f,0xf5e2bb);
        for(int j=0;j<20;j++)m.Mark(j*.75f-7.1f,1.209f,-.65f,.4f,.045f,0xfff1d0);
        // Raised gallery, separate pedestrian deck with a continuous parapet.
        m.At(quayside);
        m.Box(0,2.61f,-5.24f,24,.28f,2.16f,0xbdb6a4);
        m.Box(0,2.53f,-4.16f,24,.33f,.09f,0x507477);
        for(int k=-11;k<12;k+=3)
        {
            m.Box(k,1.72f,-4.53f,.31f,1.7f,.28f,0x778588);
            m.Box(k,3.03f,-4.25f,.065f,.55f,.08f,Navy);
        }
        m.Box(0,3.34f,-4.25f,24,.05f,.06f,Navy);
        // Apartments above arcades. Distant blocks collapse each bank of windows to a single strip.
        for(int j=0;j<8;j++)
        {
            float x=(j%4-1.5f)*6;
            bool far=j>=4;
            int floors=(far?4:2)+bits[j]%3;
            float depth=far?5:3.85f, z=far?-13.9f:-8.32f;
            float baseY=far?.89f:1, top=baseY+floors*1.78f;
            int wall=Paint[bits[8+j]%Paint.Length];
            if(far)wall=new[]{0x7291a5,0x718493,0x829eaa,0x79969d}[bits[8+j]%4];
            m.At(quayside,x,z);
            m.Box(0,(top+baseY)/2,0,5.84f,top-baseY,depth,wall);
            m.Box(0,top,0,5.99f,.21f,depth+.22f,far?0x85969c:0xffe6be);
            m.Box(.28f,top+.15f,0,5.1f,.12f,depth-.5f,0x405c6a);
            m.Box(1.38f,top+.44f,0,1.25f,.67f,1.24f,0xb9c4c0);
            for(int floor=0;floor<floors;floor++)
            {
                float y=baseY+.89f+floor*1.78f;
                if(far||!detail)
                {
                    m.Box(0,y,depth*.5f,5.17f,.8f,.08f,far?0x486778:0x264452);
                    continue;
                }
                for(int w=0;w<4;w++)
                {
                    float wx=(w-1.5f)*1.32f;
                    int window=bits[16+j*12+floor*3+w]%4==0?0x1ffdf95:0x345769;
                    m.Box(wx,y,1.94f,.94f,1.2f,.11f,0xfbe9cd);
                    m.Box(wx,y,2.018f,.8f,1.03f,.06f,window);
                    m.Box(wx,y+.22f,2.065f,.8f,.055f,.05f,0xdccfbf);
                    m.Box(wx,y-.62f,2.027f,1.07f,.1f,.29f,0xfcebd6);
                }
            }
            if(far)continue;
            int accent=bits[72+j]%2==0?0xcc5342:0x247775;
            m.Box(0,2.67f,2.24f,5.43f,.28f,1.06f,accent);
            for(int a=-2;a<=2;a++)m.Box(a,2.67f,2.24f,.36f,.3f,1.11f,0xfff3d9);
        }
        m.At(quayside);
        foreach(int sign in new[]{-1,1})
        {
            float x=sign*7.26f;
            m.Box(x,2.32f,-2.6f,.12f,2.3f,.14f,Navy);
            m.Box(x,3.44f,-2.61f,1.48f,1.03f,.21f,Navy,.06f);
            m.Box(x,3.43f,-2.49f,1.31f,.88f,.05f,0x246976);
            Eight(m,x,3.44f,-2.443f,.152f,Signal);
            m.Box(x,3.95f,-2.58f,1.52f,.09f,.33f,0xffb031);
        }
        for(int i=0;i<6;i++)
        {
            float x=(i<3?-1:1)*(8.35f+(i%3)*1.51f);
            float h=1.6f+bits[83+i]%11*.071f;
            int leaf=Trees[bits[96+i]%Trees.Length];
            float z=-1.52f-(i%2)*1.9f;
            m.Box(x,1.13f,z,1.24f,.51f,1.19f,0xa27d6b);
            m.Box(x,1.22f+h*.42f,z,.18f,h,.17f,0x74513c);
            if(detail)
            {
                m.Oval(x,1.2f+h,z,.96f,1.12f,1,leaf,7,4);
                m.Oval(x-.4f,1.16f+h,z+.22f,.7f,.7f,.72f,leaf,6,3);
                m.Oval(x+.28f,1.73f+h,z-.08f,.73f,.9f,.69f,0x83b85e,6,3);
            }
            else m.Oval(x,1.4f+h,z,1.01f,1.32f,1,leaf,5,3);
        }
        // The canal is built edge-to-edge. Painted ripples are on the same local datum in every sector.
        m.At(74); // Water coating in materials/reflections.json, separate from the quay.
        m.Box(0,-.95f,14,24,.1f,25,Ocean);
        m.Mark(0,-.898f,3,24,2.55f,0x246d7f);
        for(int i=0;i<56;i++)
        {
            float x=bits[110+i]%220*.1f-11;
            float z=2.24f+bits[64+i]%110*.09f;
            m.Mark(x,-.887f,z,.24f+bits[i]%19*.08f,.037f+bits[i]%3*.027f,i%5==0?0x7cd4c9:0x419aa6);
        }
        return new(m.Points.ToArray(),bits);
    }

    static void Eight(MeshBuilder m,float x,float y,float z,float r,int ink)
    {
        foreach(float j in new[]{-2f,0,2})m.Box(x,y+j*r,z,r*1.65f,.47f*r,.023f,ink);
        foreach(float a in new[]{-1f,1})m.Box(x+a*.89f*r,y,z,.48f*r,r*4,.023f,ink);
    }
}
