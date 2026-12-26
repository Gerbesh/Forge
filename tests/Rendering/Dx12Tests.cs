using Forge;
using System.Numerics;
using System.Runtime.InteropServices;

// The optional sample is loaded only with an explicit absolute path. A
// managed recorder can also inspect the borrowed ABI and decline the pass.
internal static class Dx12Tests
{
    [StructLayout(LayoutKind.Sequential)]
    struct Frame
    {
        public uint Size, Version, Slot, Flags;
        public nint Device, Commands, Colour, Depth, Motion, Output;
        public uint Width, Height, OutputWidth, OutputHeight, SceneWidth, SceneHeight;
        public Vector2 Offset;
        public ulong Current, Previous;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate nint Create(float strength);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Record(nint context, in Frame frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Destroy(nint context);

    public static void Check(int w,int h,string library)
    {
        var dx=FrameRenderer.Device.Contains("/ Dx12 /");
        var r=new FrameRenderer {
            Grade="""
                let q=uv.x*900.+uv.y*310.;
                let v=.18+.064*sin(q)+.025*sin(2.4*q);
                return vec3f(v+.26,v,v*.55);
                """,
            TemporalCycles=1
        };
        Vertex V(float x,float y)=>new(new(x,y,-3),Vector3.UnitZ,Vector3.One,23);
        r.SetScene([V(-8,-4),V(8,-4),V(0,5)]);
        var camera=Matrix4x4.CreateOrthographic(16,9,.5f,25);
        var original=new byte[4*w*h];
        var pixels=new byte[original.Length];
        var hud=new byte[original.Length];
        int i=4*((h/2)*w+w/2);
        hud[i]=hud[i+2]=hud[i+3]=255;
        nint module=0,ctx=0;
        Record draw=null;
        int calls=0;
        uint slots=0;
        Frame seen=default;
        bool discard=true;
        int result=0;
        Record recorder=(nint context,in Frame frame)=>
        {
            seen=frame;
            calls++;
            slots|=1u<<(int)frame.Slot;
            result=draw==null ? 0 : draw(context,in frame);
            return discard ? 0 : result;
        };
        T Export<T>(string name) where T:Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,"forge_sharpen_"+name));
        void Require(bool ok,string detail)
        {
            if(!ok)throw new Exception($"Native {FrameRenderer.Device} {w}x{h} {detail}, status={r.LastDx12Status}");
        }
        try
        {
            if(library!=null)
            {
                Require(Path.IsPathFullyQualified(library),"Use an absolute module path");
                module=NativeLibrary.Load(library);
                draw=Export<Record>("record");
                ctx=Export<Create>("create")(1);
                Require(ctx!=0,"sample initialization failed");
            }
            var pass=new Dx12Effect(Marshal.GetFunctionPointerForDelegate(recorder),ctx);
            foreach(bool taa in new[]{false,true})
            foreach(int scale in new[]{67,100})
            {
                int sw=w*scale/100,sh=h*scale/100;
                r.TemporalReconstruction=taa;
                r.Dx12Effect=default;
                void Render(byte[] target=null,bool measure=false)
                {
                    r.Submit(sw,sh,camera);
                    bool timing=measure && r.TryRequestTiming(91);
                    r.PresentScaled(w,h,0,hud:hud);
                    if(target!=null)r.Capture(target);
                    if(timing)
                    {
                        Require(FrameRenderer.TryReadTiming(out var ticket,out var times) && ticket==91 &&
                            times.Screen>0 && times.Screen<1000,"Missing native GPU timestamps");
                    }
                }
                if(taa)for(int n=0;n<11;n++)Render();
                Render(original);
                Require(r.LastDx12Status==Dx12Status.Disabled,"not disabled");
                r.Dx12Effect=pass;
                int prior=calls;
                discard=true;
                Render(pixels);
                Require(original.AsSpan().SequenceEqual(pixels),"declined commands affected colour");
                if(!dx)
                {
                    Require(prior==calls && r.LastDx12Status==Dx12Status.Unsupported,"backend fallback");
                    continue;
                }
                Require(r.LastDx12Status==Dx12Status.Declined && calls==prior+1 &&
                    seen.Size==Marshal.SizeOf<Frame>() && seen.Version==1 && seen.Slot<4 &&
                    seen.Device!=0 && seen.Commands!=0 && seen.Depth!=0 && seen.Colour!=0 &&
                    seen.Output!=0 && seen.Colour!=seen.Output && (seen.Motion!=0)==taa &&
                    seen.Width==(taa?w:sw) && seen.Height==(taa?h:sh) && seen.SceneWidth==sw &&
                    seen.SceneHeight==sh && seen.OutputWidth==w && seen.OutputHeight==h &&
                    seen.Flags==(taa?1:0) && seen.Offset==r.SampleOffset &&
                    (seen.Current!=0)==taa && (seen.Previous!=0)==taa,"metadata or fallback mismatch");
                if(draw==null)continue;
                Require(result==1,"provider declined the frame");
                discard=false;
                for(int n=0;n<7;n++)Render();
                // Wait on a normal capture, not a drain, before asserting a free slot.
                Render(pixels);
                Render(pixels,true);
                Require(r.LastDx12Status==Dx12Status.Applied,"provider not applied");
                Require(original.AsSpan(i,4).SequenceEqual(pixels.AsSpan(i,4)) &&
                    pixels[i]==255 && pixels[i+1]==0 && pixels[i+2]==255,"HUD moved or filtered");
                int changed=0;
                for(int p=0;p<pixels.Length;p+=4)
                {
                    if(p==i)continue;
                    Require(pixels[p+2]>pixels[p]+24 && pixels[p+3]==255,"swapped channels or unwritten pixel");
                    if(Math.Abs(pixels[p]-original[p])>=1)changed++;
                }
                Require(changed>w*h/50,$"effect did not change world pixels ({changed})");
                Console.WriteLine($"DX12 {w}x{h} {scale}% TAA={taa} changed {changed} pixels, clean HUD");
                r.Dx12Effect=default;
                Render(pixels);
                Require(original.AsSpan().SequenceEqual(pixels),"native pass contaminated history");
                r.ReadPicking();
                Require(r.IdAt(sw/2,sh/2)==23,"picking changed");
                if(taa)
                {
                    r.ResetMotionHistory();
                    r.Dx12Effect=pass;
                    Render(pixels,true);
                    Require(seen.Previous==0 && seen.Current!=0 && r.LastDx12Status==Dx12Status.Applied,
                        "fresh TAA composition with native timing");
                    r.DebugTemporal=true;r.Dx12Effect=pass;
                    prior=calls;
                    Render(pixels);
                    Require(calls==prior && r.LastDx12Status==Dx12Status.Disabled,"debug override");
                    r.DebugTemporal=false;
                }
            }
            if(dx && draw!=null)
            {
                Require(slots==15,"not all four slots executed");
                // Last frame deliberately has no Capture. Drain protects unload.
                r.Dx12Effect=pass;
                r.Submit(w,h,camera);
                r.Present(0);
            }
        }
        finally
        {
            r.Dx12Effect=default;
            FrameRenderer.DrainDx12();
            if(ctx!=0)Export<Destroy>("destroy")(ctx);
            if(module!=0)NativeLibrary.Free(module);
            GC.KeepAlive(recorder);
        }
        Console.WriteLine($"{w}x{h} native recording and fallback checks passed, {calls} callbacks");
    }
}
