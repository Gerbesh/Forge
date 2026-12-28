using Forge;
using System.Numerics;

internal static class TextureFilterTests
{
    internal static void Check(int w, int h, bool requireAnisotropy)
    {
        void Require(bool ok, string detail)
        {
            if (!ok) throw new Exception($"Texture filtering {w}x{h}: {detail}");
        }
        Vertex V(float x, float y) => new(new(x,y,-4),Vector3.Zero,Vector3.One,43);
        var r = new FrameRenderer { SpatialSmoothing=false };
        r.SetScene([V(-32,-32),V(32,-32),V(0,32)],new(2,1,-1),.5f);
        var ortho=Matrix4x4.CreateOrthographic(16,9,.1f,20);
        int mid=4*(w*(h/2)+w/2);
        // Keep the last column of a 7x3 image. A truncated 2x2 filter loses
        // all of it. The other channels test the odd row and the centre texel.
        byte[] odd=new byte[7*3*4];
        for(int i=0;i<21;i++)
        {
            odd[i*4]=(byte)(i%7==6 ? 255 : 0);
            odd[i*4+1]=(byte)(i>=14 ? 255 : 0);
            odd[i*4+2]=(byte)(i==10 ? 255 : 0);
            odd[i*4+3]=(byte)(i==20 ? 137 : 0);
        }
        try
        {
            r.SetGradeTexture(7,3,odd,(GradeTextureFilter)3);
            throw new Exception("Invalid anisotropy accepted");
        }
        catch(ArgumentOutOfRangeException) { }
        r.Grade="""
            let last=i32(textureNumLevels(grade_texture))-1;
            let c=textureLoad(grade_texture,vec2i(0),last);
            grade_alpha=textureLoad(grade_texture,vec2i(6,2),0).a;
            return c.rgb;
            """;
        r.SetGradeTexture(7,3,odd,GradeTextureFilter.Trilinear);
        r.Draw(w,h,ortho,picking:false);
        // The grade reads linear texels and emits display sRGB, except alpha.
        static int Srgb(double linear) =>
            (int)Math.Round((1.055*Math.Pow(linear,1/2.4)-.055)*255);
        void CheckOdd(FrameRenderer target)
        {
            var c=target.Pixels.Slice(mid,4);
            Require(Math.Abs(c[0]-Srgb(1d/21))<=2 && Math.Abs(c[1]-Srgb(1d/3))<=2 && Math.Abs(c[2]-Srgb(1d/7))<=2 &&
                c[3]==137,$"odd level or exact packed data {string.Join(',',c.ToArray())}");
        }
        CheckOdd(r);
        var other=new FrameRenderer { Grade=r.Grade,Bloom=true };
        other.ShareGradeTexture(r);
        Array.Fill(odd,(byte)202);
        r.SetGradeTexture(7,3,odd,GradeTextureFilter.Trilinear);
        r.Draw(w,h,ortho,picking:false);
        Require(Math.Abs(r.Pixels[mid]-Srgb(202d/255))<=1,"stale revision");
        r.SetGradeTexture(0,0,[]);
        r.Draw(w,h,ortho,picking:false);
        Require(r.Pixels.Slice(mid,4).ToArray().All(v=>v==0),"stale mip after clear");
        other.Draw(w,h,ortho,picking:false);
        CheckOdd(other);

        // A camera translation of 1/9 pixel reverses the phase of a 9 texel
        // per pixel checkerboard. A second channel uses an 8:1 footprint:
        // it must retain the stripes across the narrow axis on capable GPUs.
        var tile=new byte[32*32*4];
        for(int y=0;y<32;y++)
        for(int x=0;x<32;x++)
        {
            int p=4*(y*32+x);
            tile[p]=(byte)(((y+x)&1)*255);
            tile[p+1]=(byte)((x&4)==0 ? 255 : 0);
        }
        r.Grade="""
            let z=textureLoad(depths,vec2i(uv*vec2f(textureDimensions(depths))),0);
            let world=to_world(uv,z).xy/scene.origin_scale.w+scene.origin_scale.xy;
            let d=surface_footprint(uv,z,vec3f(0.,0.,1.));
            let a=vec2f(scene.grade_parameters.x*9.);
            let b=scene.grade_parameters.x*vec2f(1.,8.);
            let checker=textureSampleGrad(grade_texture,grade_sampler,world*a,d[0].xy*a,d[1].xy*a);
            let lines=textureSampleGrad(grade_texture,grade_sampler,world*b,d[0].xy*b,d[1].xy*b);
            return vec3f(checker.r,lines.g,abs(d[0].x)*scene.grade_parameters.x*16.);
            """;
        r.GradeParameters=new(w/16f/32,0,0,0);
        (float movement,int contrast) Measure(GradeTextureFilter filter)
        {
            r.SetGradeTexture(32,32,tile,filter);
            r.Draw(w,h,ortho,picking:false);
            var prior=r.Pixels.Slice(mid,4*64).ToArray();
            r.Draw(w,h,Matrix4x4.CreateTranslation(16f/w/9,0,0)*ortho,picking:false);
            int delta=0,lo=255,hi=0;
            for(int i=0;i<prior.Length;i+=4)
            {
                delta+=Math.Abs(prior[i+2]-r.Pixels[mid+i+2]);
                lo=Math.Min(lo,(int)prior[i+1]);
                hi=Math.Max(hi,(int)prior[i+1]);
            }
            Require(Math.Abs(prior[0]-Srgb(.5))<=1,"wrong rebased orthographic footprint");
            return (delta/64f,hi-lo);
        }
        var raw=Measure(GradeTextureFilter.Linear);
        var tri=Measure(GradeTextureFilter.Trilinear);
        var aniso=Measure(GradeTextureFilter.Anisotropic16);
        Console.WriteLine($"Material {w}x{h} checker change {raw.movement:F1}/{tri.movement:F1}/{aniso.movement:F1}, stripe contrast {raw.contrast}/{tri.contrast}/{aniso.contrast}");
        Require(raw.movement>180 && tri.movement<3 && aniso.movement<5,"unstable checkerboard");
        Require(tri.contrast<5 && (!requireAnisotropy || aniso.contrast>150),"anisotropic stripe response");
        r.ReversedZ=true;
        var perspective=Matrix4x4.CreatePerspectiveFieldOfView(2*MathF.Atan(4.5f/4),16f/9,.1f,20);
        perspective.M33=.1f/19.9f;
        perspective.M43=2/19.9f;
        r.Draw(w,h,perspective,picking:false);
        Require(Math.Abs(r.Pixels[mid]-Srgb(.5))<=1,"wrong reverse perspective footprint");
        var again=MeasureLegacy();
        Require(again>180,"single-level sampler not restored");

        // A shared pair of independent pyramids. Replacing just layer zero
        // must not contaminate the other layer or the ordinary lookup map.
        var a = new byte[16];
        a[0]=255;
        var b = new byte[16];
        b[1]=b[5]=255;
        FrameRenderer.SetMaterialLayer(2,2,0,a);
        FrameRenderer.SetMaterialLayer(2,2,1,b);
        r.Grade="""
            let a=textureSampleLevel(grade_layers,grade_sampler,uv,0,1.);
            let b=textureSampleLevel(grade_layers,grade_sampler,uv,1,1.);
            return vec3f(a.r,b.g,textureLoad(grade_texture,vec2i(1,0),0).r);
            """;
        r.Draw(w,h,ortho,picking:false);
        Require(Math.Abs(r.Pixels[mid+2]-Srgb(.25))<=2 && Math.Abs(r.Pixels[mid+1]-Srgb(.5))<=2 &&
            r.Pixels[mid]==255, "independent layer mips");
        FrameRenderer.SetMaterialLayer(2,2,0,b);
        r.Bloom=true;
        r.Draw(w,h,ortho,picking:false);
        Require(r.Pixels[mid+2]==0 && Math.Abs(r.Pixels[mid+1]-Srgb(.5))<=2, "stale layer after update");
        try { FrameRenderer.SetMaterialLayer(2,2,2,b); throw new Exception("Invalid index accepted"); }
        catch (ArgumentException) { }
        try { FrameRenderer.SetMaterialLayer(2,2,0,b.AsSpan(1)); throw new Exception("Short layer accepted"); }
        catch (ArgumentException) { }

        int MeasureLegacy()
        {
            r.ReversedZ=false;
            r.SetGradeTexture(32,32,tile);
            r.Draw(w,h,ortho,picking:false);
            return Math.Abs(2*r.Pixels[mid+2]-255);
        }
    }
}
