using Forge;
using System.Numerics;

internal static class AdaptiveResolutionTests
{
    static void Check(bool valid,string detail)
    {
        if(!valid)throw new Exception("Adaptive resolution: "+detail);
    }

    public static void Policy()
    {
        var a=new AdaptiveResolution(6);
        foreach(double bad in new[]{double.NaN,double.NegativeInfinity,double.PositiveInfinity,-1,0})
        {
            try{a.BudgetMilliseconds=bad;throw new Exception("Invalid budget accepted");}
            catch(ArgumentOutOfRangeException){}
        }
        var slow=new DirectTiming { World=7.1, Shadow=.5, Screen=.9 };
        var fast=new DirectTiming { World=2, Shadow=.4, Screen=.35 };
        void Send(int count,DirectTiming sample)
        {
            while(count-->0)a.Observe(a.Percent,sample);
        }
        Send(3,slow);
        Send(2,fast);
        Send(10,slow with { Shadow=7 });
        Send(10,slow with { World=1, Screen=12 });
        Send(5,slow with { World=5.2 });
        Check(a.Percent==100,"reacted to a spike, fixed work or noise");
        Send(4,slow);
        Send(50,fast with { World=-1 });
        Send(20,slow with { Screen=double.NaN });
        Send(10,slow with { Shadow=-.4 });
        Check(a.Percent==100,"retained or invalid votes");
        Check(a.Observe(100,fast) && a.Percent==85,"sustained load");
        for(int i=0;i<100;i++)Check(!a.Observe(100,slow),"stale scale");
        Send(6,slow);
        Check(a.Percent==85,"settling period");
        Send(1,slow with { Shadow=-1 });
        Check(a.Percent==77,"second step");
        Send(22,slow);
        Check(a.Percent==67 && a.SceneSize(1920,1080)==(1286,723) &&
            a.SceneSize(2560,1440)==(1715,964) && a.SceneSize(1,1)==(1,1),"floor or rounding");
        Send(20,fast with {World=4.8});
        Check(a.Percent==67,"insufficient projected headroom");
        Send(14,fast);
        Check(a.Percent==67,"premature upgrade");
        a.BudgetMilliseconds=7;
        Send(1,fast);
        Check(a.Percent==67,"budget did not clear previous votes");
        Send(14,fast);
        Check(a.Percent==77,"recovery");
        Send(34,fast);
        Check(a.Percent==100,"full resolution");
        Send(10,slow);
        a.Reset();
        Check(a.Percent==100 && a.BudgetMilliseconds==7,"viewport reset");
        foreach (int floor in Enumerable.Range(67,34))
        {
            a=new AdaptiveResolution(6,floor);
            Send(30,slow);
            Check(a.Percent==floor,"provider floor");
            Send(55,fast);
            Check(a.Percent==100,"provider recovery");
        }
        foreach(int invalid in new[]{66,101})
        {
            try{_ = new AdaptiveResolution(6,invalid);throw new Exception("Invalid floor accepted");}
            catch(ArgumentOutOfRangeException){}
        }
        foreach (int upper in Enumerable.Range(100,51))
        {
            a=new AdaptiveResolution(6,100,upper);
            Check(a.Percent==100,"start above recommendation");
            Send(90,fast);
            Check(a.Percent==upper,"spare time above recommendation");
            Send(40,slow);
            Check(a.Percent==100,"fell below minimum");
            Send(60,fast);
            a.Reset();
            Check(a.Percent==100,"failed to restore recommendation");
        }
        RenderResolutionRange bounds=new(1130,636,1130,636,1920,1080);
        Check(bounds.Scale(75)==(1130,636) && bounds.Scale(150)==(1695,954) &&
            bounds.Contains(bounds.Scale(200).Width,bounds.Scale(200).Height),"XeSS bounds");
        Console.WriteLine("Adaptive policy: outliers, fixed costs, stale samples, cuts and hysteresis passed");
    }

    public static void Gpu(int width,int height)
    {
        // Deliberately extreme targets: even fast adapters must resize. Use
        // real GPU timestamps, never a CPU sleep or a fabricated time.
        var a=new AdaptiveResolution(.00001);
        var r=new FrameRenderer { TemporalReconstruction=true,DynamicTemporalResolution=true,Bloom=true };
        Vertex V(float x,float y)=>new(new(x,y,-4),Vector3.UnitZ,Vector3.One,73);
        r.SetScene([V(-7,-3),V(7,-3),V(0,4)]);
        var pixels=new byte[4*width*height];
        var hud=new byte[pixels.Length];
        int mark=4*((height-6)*width+width-7);
        hud[mark]=hud[mark+2]=hud[mark+3]=255;
        bool down=false;
        for(ulong frame=1;frame<=60;frame++)
        {
            var (w,h)=a.SceneSize(width,height);
            int scale=a.Percent;
            r.Submit(w,h,Matrix4x4.CreateTranslation(.001f*frame,0,0)*Matrix4x4.CreateOrthographic(16,9,.5f,25));
            bool requested=r.TryRequestTiming(frame);
            r.PresentScaled(width,height,0,hud:hud);
            if(!requested && frame==1)
            {
                Console.WriteLine("Adaptive GPU test unavailable without timestamps");
                return;
            }
            r.Capture(pixels);
            Check(r.Width==w && r.Height==h && r.PresentedWidth==width && r.PresentedHeight==height &&
                pixels.AsSpan(mark,4).SequenceEqual(hud.AsSpan(mark,4)),"shifted HUD or output dimensions");
            Check(requested,"timing unavailable during cycle");
            Check(FrameRenderer.TryReadTiming(out var ticket,out var time) && ticket==frame,"late timing or wrong ticket");
            if(down && scale==100)
            {
                r.ReadPicking();
                Check(r.IdAt(w/2,h/2)==73,"picking after recovery");
                Console.WriteLine($"{width}x{height} GPU budget changed 100 -> 85 -> 100, HUD and picking stable");
                return;
            }
            if(!a.Observe(scale,time))continue;
            if(!down)
            {
                Check(a.Percent==85,"skipped first scale");
                a.BudgetMilliseconds=100000;
                down=true;
            }
        }
        throw new Exception("GPU sample series never reduced and recovered");
    }
}
