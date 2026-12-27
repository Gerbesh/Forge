using Forge;
using System.Drawing.Imaging;
using System.Numerics;

internal static class InterpolationChecks
{
    static void Check(bool success,string detail)
    {
        if (!success) throw new InvalidOperationException(detail);
    }

    static unsafe void Save(string file,int width,int height,byte[] pixels)
    {
        fixed (byte* ptr=pixels)
        {
            using var bitmap=new Bitmap(width,height,width*4,PixelFormat.Format32bppRgb,(nint)ptr);
            bitmap.Save(file,ImageFormat.Png);
        }
    }

    static byte Encode(Half value)
    {
        float c=(float)value;
        Check(float.IsFinite(c),"Non-finite generated colour");
        float srgb=c<=.0031308f ? 12.92f*c : 1.055f*MathF.Pow(c,1f/2.4f)-.055f;
        return (byte)Math.Clamp((int)(srgb*255+.5f),0,255);
    }

    internal static void Run(FrameRenderer r,string library,string output,int w,int h)
    {
        if (!FsrSession.TryEnable(r,library,w,h,FsrMode.Quality,out var fsr,out string reason))
            throw new Exception(reason);
        using var session=fsr;
        Console.WriteLine($"FSR {fsr.Provider}, interpolation {fsr.InterpolationProvider}");
        Check(!string.IsNullOrEmpty(fsr.InterpolationProvider),"No interpolation provider");
        var focus=new Vector3(0,1.3f,0);
        var offset=new Vector3(7,17,24);
        var proj=Matrix4x4.CreateOrthographic(27,27f*h/w,.1f,150);
        var camera=FsrCamera.Orthographic(.1f,150,27f*h/w,offset.Length());
        var generated=new Half[w*h*4];
        var pixels=new byte[w*h*4];
        var hud=new byte[pixels.Length];
        for (int i=0;i<32*4;i+=4) hud[i]=hud[i+2]=hud[i+3]=255;
        byte[] before=[],after=[],mid=[];
        void Render(float step,bool capture,string? name,bool expectPair=false,bool interpolate=true)
        {
            var eye=focus+Vector3.Transform(offset,Matrix4x4.CreateRotationY(step*.008f));
            var view=Matrix4x4.CreateLookAt(eye,focus,Vector3.UnitY);
            if (interpolate) fsr.SetInterpolationFrame(camera,view,1000f/60,capture);
            else fsr.SetFrame(camera,1000f/60);
            r.Submit(fsr.RenderWidth,fsr.RenderHeight,view*proj);
            r.PresentScaled(w,h,0,hud:hud,hudRevision:1);
            // Synchronize the module's own readback before any screen download.
            bool got=fsr.TryCaptureIntermediate(generated);
            r.Capture(pixels);
            Check(r.LastDx12Status==Dx12Status.Applied,$"{step} {r.LastDx12Status} {fsr.Statistics}");
            Check(pixels[0]==255 && pixels[1]==0 && pixels[2]==255,"Lost final HUD");
            if (name is "before" or "variable-before") before=pixels.ToArray();
            if (name is "after" or "variable-after") after=pixels.ToArray();
            if (name!=null) Save(Path.Combine(output,name+".png"),w,h,pixels);
            Check(got==expectPair,$"Unexpected pair at {step} {fsr.Statistics}");
            Check(!fsr.TryCaptureIntermediate(generated),"Repeated readback");
            if (!got) return;
            for (int i=0;i<pixels.Length;i+=4)
            {
                pixels[i]=Encode(generated[i+2]);
                pixels[i+1]=Encode(generated[i+1]);
                pixels[i+2]=Encode(generated[i]);
                pixels[i+3]=255;
            }
            Check(pixels[0]!=255 || pixels[1]!=0 || pixels[2]!=255,"HUD leaked into interpolation");
            if (name is "after" or "variable-after") mid=pixels.ToArray();
            if (name!=null) Save(Path.Combine(output,name+"-middle.png"),w,h,pixels);
        }
        static void Reject(Action call)
        {
            try { call(); }
            catch (ArgumentException) { return; }
            throw new Exception("Invalid interpolation input");
        }
        Reject(()=>fsr.SetInterpolationFrame(camera,proj,16));
        Reject(()=>fsr.SetInterpolationFrame(camera,Matrix4x4.CreateScale(-1,1,1),16));
        Reject(()=>fsr.SetInterpolationFrame(camera,Matrix4x4.CreateTranslation(float.NaN,0,0),16));
        Reject(()=>fsr.TryCaptureIntermediate(generated.AsSpan(1)));

        Render(-6,true,null);
        for (int i=-5;i<0;i++) Render(i,false,null);
        Render(0,false,"before");
        Render(1,true,"after",true);
        Render(2,true,null,true);
        Render(3,true,null,true);
        r.ResetMotionHistory();
        // Render the actual midpoint from geometry with a matched warm-up.
        Render(-6.5f,true,null);
        for (int i=-5;i<=0;i++) Render(i-.5f,false,null);
        Render(.5f,false,"reference");
        var reference=pixels.ToArray();
        void Compare(string label)
        {
            long old=0,current=0,blend=0,middle=0;
            for (int i=4*w;i<pixels.Length;i++)
            {
                if ((i&3)==3) continue;
                old+=Math.Abs(before[i]-reference[i]);
                current+=Math.Abs(after[i]-reference[i]);
                blend+=Math.Abs((before[i]+after[i]+1)/2-reference[i]);
                middle+=Math.Abs(mid[i]-reference[i]);
            }
            double count=w*(h-1)*3;
            Console.WriteLine(FormattableString.Invariant(
                $"{label} RGB MAE before={old/count:F3} after={current/count:F3} blend={blend/count:F3} middle={middle/count:F3}"));
            Check(middle<Math.Min(Math.Min(old,current),blend),"Expected a reconstructed midpoint");
        }
        Compare("Fixed");

        var range=fsr.InputRange;
        if (range.CanReduce)
        {
            void Size(int percent)
            {
                var size=range.Scale(percent);
                Check(fsr.TrySetRenderSize(size.Width,size.Height),"Rejected FSR input");
                Console.WriteLine($"Input {size.Width}x{size.Height}");
            }

            r.ResetMotionHistory();
            Render(-6,true,null);
            for (int i=-5;i<0;i++) Render(i,false,null);
            Render(0,false,"variable-before");
            uint resets=fsr.Statistics.Resets;
            Size(85);
            Render(1,true,"variable-after",true);
            Compare("Variable");
            Size(67);
            Render(2,true,null,true);
            Size(100);
            Render(3,true,null,true);
            Check(fsr.Statistics.Resets==resets,"Input resize reset FSR history");
            Size(77);
            r.ResetMotionHistory();
            Render(4,true,null);
            Check(fsr.Statistics.Resets==resets+1,"Camera cut did not reset FSR");
            Size(100);
            Render(5,true,null,true);
        }
        // Omitting a pose breaks the pair. Captures must not survive the gap.
        Render(1.5f,false,null,interpolate:false);
        Render(2.5f,true,null);
        Render(3.5f,true,null,true);
        int nextHeight=h==1080 ? 1440 : 1080;
        h=nextHeight;
        w=h*16/9;
        pixels=new byte[w*h*4];
        generated=new Half[w*h*4];
        Array.Resize(ref hud,pixels.Length);
        r.ReversedZ=true;
        Check(fsr.TryConfigure(w,h,FsrMode.NativeAA,out reason),reason);
        proj=Matrix4x4.CreateOrthographic(27,27f*h/w,150,.1f);
        Render(4.5f,true,null);
        Render(5.5f,true,null,true);
        r.ResetMotionHistory();
        float fov=2*MathF.Atan(27f*h/w/2/offset.Length());
        proj=Matrix4x4.CreatePerspectiveFieldOfView(fov,16f/9,.1f,150);
        proj.M33=-proj.M33-1;
        proj.M43=-proj.M43;
        camera=FsrCamera.Perspective(.1f,150,fov);
        Render(6.5f,true,null);
        Render(7.5f,true,null,true);
        Console.WriteLine($"Captured after resize to {w}x{h} and reverse-Z camera cut");
    }
}
