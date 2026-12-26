using Forge;
using System.Numerics;

internal static class PrepareTests
{
    const string Grade="return vec3f(.68,.24,.05);";
    const string Pixel="return vec4f(0.,1.,0.,1.);";

    public static void Check()
    {
        try
        {
            FrameRenderer.Prepare(grade:new string('A',16385));
            throw new Exception("Oversized grade accepted");
        }
        catch(ArgumentOutOfRangeException) { }
        try
        {
            FrameRenderer.Prepare(pixelShader:"return missing_name;");
            throw new Exception("Broken shader installed");
        }
        catch(InvalidOperationException failure) when(failure.Message.Contains("missing_name")) { }

        var first=Task.Run(()=>FrameRenderer.Prepare(Grade,Pixel));
        var second=Task.Run(()=>FrameRenderer.Prepare(Grade,Pixel));
        Task.WaitAll(first,second);
        if(first.Result==second.Result)throw new Exception("Concurrent startup installed the wrong number of devices");

        var r=new FrameRenderer{Grade=Grade};
        var camera=Matrix4x4.CreateOrthographic(16,9,.5f,25);
        var quad=OverlayQuad.World(9,new(0,0,-2),new(2,0,0),new(0,2,0),Vector4.Zero,depthBias:-1);
        foreach(var (w,h) in new[]{ (1920,1080),(2560,1440),(1920,1080) })
        {
            r.Submit(w,h,camera);
            // Neither another application's settings nor a second start
            // request may invalidate a frame already submitted by the owner.
            if(FrameRenderer.Prepare("return vec3f(0.);"))throw new Exception("Replaced a live renderer");
            r.Present(0,quads:[quad],pixelShader:Pixel);
            var expected=new byte[w*h*4];
            r.Capture(expected);
            int i=4*(w*(h/2)+w/2);
            if(expected[i]!=0 || expected[i+1]!=255 || expected[i+2]!=0 || expected[2]<160 || expected[0]>110)
                throw new Exception($"Missing prepared shaders at {w}x{h}: {expected[2]} {expected[0]} {expected[i+1]}");
            r.Submit(w,h,camera);
            try
            {
                r.Present(0,pixelShader:"return missing_name;");
                throw new Exception("Invalid compositor accepted");
            }
            catch(InvalidOperationException failure) when(failure.Message.Contains("missing_name")) { }
            r.Present(0,quads:[quad],pixelShader:Pixel);
            var now=new byte[expected.Length];
            r.Capture(now);
            if(!expected.AsSpan().SequenceEqual(now))throw new Exception("Failed reload destroyed prepared state");
        }
        Console.WriteLine("Cold initialization, retry, concurrent preparation, resize and reload passed");
    }
}
