namespace Depot;

public static partial class Scene
{
    static void Guidance(Mesh m,World w,uint selected)
    {
        foreach (var (x,z) in w.Route)
        {
            m.At(Tile(x,z));
            if(z==0 && Math.Abs(x) is 1 or 3 or 5)
            {
                if(!w.Carrying)
                {
                    m.Mark(x,.016f,0,.4f,.397f,0x718992);
                    m.At(Tile(x,z),2*x,0,MathF.PI);
                }
                Chevron(m,x,.017f,0,.175f,Ice);
            }
            else
                m.Ring(x,.017f,z,.081f,.077f,Ice,12);
        }
        if(selected==7 || w.State=="Blocked")
        {
            m.At(7);
            m.Ring(w.CourierX,.021f,w.CourierZ,.486f,.05f,w.State=="Blocked"?Lamp:Ice);
        }
        if(selected is 1 or 2)
        {
            m.At(selected);
            Corners(m,selected==1?-7:7,0,.54f,.018f,Ice);
        }
        if(selected is >=1000 and <1153)
        {
            m.At(selected);
            int cell=(int)selected-1000;
            Corners(m,cell%17-8,cell/17-4,.45f,.019f,Ice);
        }
        if(selected==18 && (w.BoxX!=-3 || w.BoxZ!=-3) && w.CanPlace(-3,-3))
        {
            m.At(Tile(-3,-3));
            Corners(m,-3,-3,.445f,.017f,Signal);
            m.Ring(-3,.017f,-3,.254f,.041f,Signal,24,true);
        }
        if(!w.Carrying)
        {
            bool received=w.State=="Delivered";
            // The belt stops at the near edge of the counter, in reach of the courier.
            m.At(received?2u:1u,received?6.72f:-6.72f,0,received?MathF.PI*.5f:-MathF.PI*.5f);
            Parcel(m,.864f,0);
        }
    }

    static void Freight(Mesh m,int x,int z,bool selected)
    {
        m.At(18,x,z);
        if(selected)
            m.Ring(0,.021f,0,.707f,.056f,Lamp,42,true);
        m.Box(0,.085f,0,.891f,.164f,.895f,Ink,.038f);
        m.Box(0,.499f,0,.931f,.832f,.931f,0xF0591D,.051f);
        m.Box(0,.951f,0,.978f,.115f,.978f,Orange,.035f);
        m.Box(0,1.012f,0,.789f,.04f,.789f,0xFF9C37,.015f);
        for(int i=-1;i<=1;i+=2)
        {
            m.Box(i*.307f,.562f,0,.09f,.957f,.946f,0xFFBF43,.018f);
            m.Box(i*.307f,.454f,.485f,.105f,.173f,.065f,Edge,.017f);
            m.Box(i*.307f,.447f,.52f,.062f,.091f,.016f,Trim);
            m.Box(i*.382f,.146f,0,.154f,.163f,.954f,Steel,.019f);
            m.Box(i*.477f,.547f,0,.034f,.133f,.355f,Ink,.015f);
        }
        m.Box(0,.588f,.473f,.392f,.331f,.02f,Snow,.009f);
        Word(m,"1",-.081f,.593f,.493f,.044f,Ink);
        // Two open counters make the 8 on the shipping label.
        m.Box(.071f,.594f,.493f,.126f,.224f,.016f,Ink);
        m.Box(.071f,.638f,.51f,.056f,.048f,.012f,Snow);
        m.Box(.071f,.547f,.51f,.056f,.048f,.012f,Snow);
        m.Mark(0,1.036f,0,.395f,.435f,Edge);
        for(int i=-1;i<=1;i+=2)
        {
            float cx=i*.084f;
            m.Mark(cx,1.04f,.029f,.048f,.215f,Snow);
            m.Paint(new(cx-.072f,1.041f,-.044f),new(cx+.072f,1.041f,-.044f),
                new(cx+.004f,1.041f,-.154f),new(cx-.004f,1.041f,-.154f),Snow);
        }
    }

    static void Parcel(Mesh m,float y,float z)
    {
        var size=CourierPose.ParcelSize;
        Carton(m,0,y,z,size.X,size.Y,size.Z,0xECAF65);
        m.Mark(.12f,y+.318f,z+.015f,.102f,.147f,Snow);
        m.Mark(.12f,y+.32f,z+.044f,.078f,.033f,Edge);
    }

    static void Courier(Mesh m,World w,CourierStyle style)
    {
        var pose=CourierPose.Sample(w,style.Motion);
        if(style.Skin is { } model)
        {
            model.Draw(m,w,pose);
            if(pose.Holding)
            {
                m.At(7,pose.Root.Position.X,pose.Root.Position.Z,pose.Yaw);
                Parcel(m,pose.ParcelBottom.Y,pose.ParcelBottom.Z);
            }
            return;
        }
        Body(m,style.Paint,pose);
    }

    // The Blender authoring tool uses the same geometry and collects the joint ranges at rest.
    static void Body(Mesh m,CourierPaint paint,CourierPose pose,List<(string Joint,int Start)>? groups=null)
    {
        var (jacket,trim,pants,sole,skin,hair,glove)=paint;
        float hip=pose.Pelvis.Position.Y;
        m.At(7,pose.Root.Position.X,pose.Root.Position.Z,pose.Yaw);
        for(int side=-1;side<=1;side+=2)
        {
            var limb=side<0?pose.Left:pose.Right;
            var leg=limb.Leg;
            var foot=limb.Sole;
            groups?.Add((side<0?"Thigh.L":"Thigh.R",m.Points.Count));
            m.Rod(leg.Root,leg.Joint,.104f,pants,9,.095f);
            groups?.Add((side<0?"Shin.L":"Shin.R",m.Points.Count));
            m.Rod(leg.Joint,leg.Tip,.094f,pants,9,.081f);
            groups?.Add((side<0?"Knee.L":"Knee.R",m.Points.Count));
            m.Box(leg.Joint.X,leg.Joint.Y,leg.Joint.Z+.061f,.147f,.129f,.105f,Steel,.031f);
            groups?.Add((side<0?"Boot.L":"Boot.R",m.Points.Count));
            m.Box(foot.X,foot.Y+.049f,foot.Z+.033f,.205f,.098f,.324f,sole,.026f);
            m.Box(foot.X,foot.Y+.12f,foot.Z+.033f,.196f,.132f,.299f,0x995032,.046f);
            m.Box(foot.X,foot.Y+.146f,foot.Z+.089f,.164f,.064f,.092f,Brass,.019f);
        }

        groups?.Add(("Hips",m.Points.Count));
        m.Box(0,hip,.002f,.438f,.191f,.303f,pants,.061f);
        groups?.Add(("Chest",m.Points.Count));
        m.Box(0,pose.Chest.Position.Y,0,.493f,.438f,.338f,jacket,.075f);
        m.Box(0,hip+.082f,-.01f,.472f,.076f,.356f,glove,.026f);
        m.Box(0,hip+.154f,0,.498f,.066f,.349f,Gold,.022f);
        m.Box(0,hip+.264f,.167f,.034f,.337f,.021f,trim);
        m.Box(-.128f,hip+.334f,.177f,.112f,.079f,.018f,Snow);
        // Compact utility pack with a reflective band.
        m.Box(0,hip+.241f,-.225f,.363f,.393f,.172f,Ink,.045f);
        m.Box(0,hip+.272f,-.284f,.309f,.284f,.124f,trim,.038f);
        m.Box(0,hip+.264f,-.35f,.254f,.049f,.026f,Gold);

        if(pose.Holding) Parcel(m,pose.ParcelBottom.Y,pose.ParcelBottom.Z);
        for(int s=-1;s<=1;s+=2)
        {
            var arm=(s<0?pose.Left:pose.Right).Arm;
            var hand=arm.Tip;
            groups?.Add((s<0?"Arm.L":"Arm.R",m.Points.Count));
            m.Rod(arm.Root,arm.Joint,.114f,jacket,10,.09f);
            groups?.Add((s<0?"Shoulder.L":"Shoulder.R",m.Points.Count));
            m.Oval(s*.24f,hip+.35f,arm.Root.Z,.097f,.104f,.105f,jacket,8,5);
            groups?.Add((s<0?"Sleeve.L":"Sleeve.R",m.Points.Count));
            m.Rod(arm.Joint,hand,.086f,trim,10,.073f);
            m.Oval(arm.Joint.X,arm.Joint.Y,arm.Joint.Z,.089f,.089f,.089f,trim,8,5);
            // Cardinal vertices on the glove meet the flat sides of the actual carton.
            groups?.Add((s<0?"Hand.L":"Hand.R",m.Points.Count));
            m.Oval(hand.X,hand.Y,hand.Z,CourierPose.GloveRadius,.085f,.097f,glove,12,6);
            m.Oval(hand.X,hand.Y+.054f,hand.Z+.012f,.056f,.047f,.052f,Gold,8,4);
        }

        // Oversized helmet, visor and earmuffs keep the courier legible at warehouse scale.
        groups?.Add(("Head",m.Points.Count));
        float head=pose.Head.Position.Y;
        m.At(7,pose.Root.Position.X,pose.Root.Position.Z,pose.Yaw+pose.HeadTurn);
        m.Rod(new(0,hip+.375f,0),new(0,hip+.65f,0),.142f,hair);
        m.Rod(new(0,hip+.426f,0),new(0,hip+.499f,0),.212f,trim,12);
        m.Oval(0,head,-.048f,.299f,.281f,.286f,hair,14,8);
        m.Oval(0,head,.052f,.276f,.259f,.251f,skin,16,10);
        m.Oval(0,head-.054f,.296f,.042f,.037f,.041f,0xD57651,9,6);
        for(int s=-1;s<=1;s+=2)
        {
            m.Oval(s*.105f,head-.006f,.28f,.026f,.049f,.016f,sole,12,10);
            m.Oval(s*.103f,head+.015f,.295f,.01f,.011f,.006f,Snow,10,8);
            m.Rod(new(s*.278f,head,-.014f),new(s*.328f,head,-.014f),.115f,Ink,12);
            m.Rod(new(s*.33f,head,-.014f),new(s*.351f,head,-.014f),.08f,Gold,10);
        }
        m.Oval(0,head+.163f,-.017f,.339f,.214f,.329f,jacket,16,8);
        m.Rod(new(0,head+.076f,-.019f),new(0,head+.151f,-.019f),.339f,trim,18);
        m.Oval(0,head+.099f,.228f,.324f,.04f,.214f,jacket,16,20);
        m.Box(0,head+.224f,-.026f,.106f,.331f,.565f,trim,.049f);
        m.Box(0,head+.398f,-.029f,.072f,.014f,.404f,Ice);
        m.Box(0,head+.207f,.297f,.153f,.119f,.059f,Ink,.023f);
        m.Box(0,head+.207f,.329f,.099f,.062f,.015f,Ice);
    }
}
