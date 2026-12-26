using Forge;
using System.Numerics;

internal static class CanvasTests
{
    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    delegate void Notify(nint context,ulong id,uint boundary);

    internal static void Check(int w,int h)
    {
        void Require(bool good,string detail)
        {
            if (!good) throw new Exception($"Canvas {w}x{h}: {detail}");
        }
        ulong calls=0,last=0;
        uint boundary=0;
        nint context=0;
        Notify notify=(c,id,b)=>{calls++;context=c;last=id;boundary=b;};
        nint observer=System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(notify);
        void Expect(ulong n,ulong id)
        {
            Require(context==789 && calls==n && last==id && boundary==(uint)PresentationBoundary.Submitted,
                "unexpected callback or fake presentation");
        }
        var r=new FrameRenderer { TemporalReconstruction=true };
        Vertex V(float x,float y)=>new(new(x,y,-3),Vector3.UnitZ,Vector3.One,23);
        r.SetScene([V(-8,-4),V(8,-4),V(0,5)]);
        var camera=Matrix4x4.CreateOrthographic(16,9,.5f,25);
        int vw=w/2,vh=h/2,x=11,y=19;
        var background=new byte[4*w*h];
        var actual=new byte[background.Length];
        var world=new byte[vw*vh*4];
        var hud=new byte[world.Length];
        Array.Fill(background,(byte)47);
        for (int i=3;i<background.Length;i+=4) background[i]=255;
        int marker=4*((vh/2)*vw+vw/2);
        hud[marker]=hud[marker+2]=hud[marker+3]=255;
        for (int i=0;i<8;i++)
        {
            if (i==3) { x=w-vw; y=h-vh; }
            if (i==5) background[8*w+3*4]=251;
            r.Submit(vw*2/3,vh*2/3,camera);
            Require(!r.TryPickPresented(0,0,out _),"picked an unpresented frame");
            if (i==0)
            {
                try { r.PresentCanvas(w,h,background,w-vw+1,y,vw,vh,0); throw new Exception("Invalid viewport accepted"); }
                catch (ArgumentException) {}
            }
            if (i==0) r.NextPresentationObserver=new(observer,789,0x100000001);
            r.PresentCanvas(w,h,background,x,y,vw,vh,0,revision:i<5?851u:852u,hud:hud);
            Expect(1,0x100000001);
            r.CaptureCanvas(actual);
            r.Capture(world);
            Require(world[marker]==255 && world[marker+1]==0 && world[marker+2]==255,"HUD was resampled");
            Require(r.TryPickPresented(vw/2,vh/2,out var id) && id==23,"centre pick failed");
            Require(r.TryPickPresented(1,1,out id) && id==0,"background pick failed");
            Require(!r.TryPickPresented(vw,0,out id) && !r.TryPickPresented(0,-1,out id),"picked outside view");
            for (int line=0;line<h;line++)
            {
                var row=actual.AsSpan(line*w*4,w*4);
                var bg=background.AsSpan(line*w*4,w*4);
                if (line<y || line>=y+vh) Require(row.SequenceEqual(bg),"UI row was damaged");
                else Require(row[..(4*x)].SequenceEqual(bg[..(4*x)]) &&
                    row[(4*(x+vw))..].SequenceEqual(bg[(4*(x+vw))..]) &&
                    row.Slice(4*x,4*vw).SequenceEqual(world.AsSpan(4*vw*(line-y),4*vw)), "viewport copy");
            }
        }
        var other=new FrameRenderer { MotionVectors=true };
        other.SetScene([V(-8,-4),V(8,-4),V(0,5)]);
        other.Submit(vw,vh,camera);
        other.NextPresentationObserver=new(observer,789,10);
        other.Present(0);
        Expect(2,10);
        GC.KeepAlive(notify);
        Require(other.NextPresentationObserver==default,"observer survived presentation");
        Require(!r.TryPickPresented(vw/2,vh/2,out _),"stale object ID");
        Require(other.TryPickPresented(vw/2,vh/2,out var latest) && latest==23,"ordinary direct pick failed");
        Console.WriteLine($"{w}x{h} canvas, moved viewport, background changes, HUD and direct picks passed");
    }
}
