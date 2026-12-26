using Forge;
using System.Numerics;
using System.Runtime.InteropServices;

// The optional sample is loaded only with an explicit absolute path. A
// managed recorder can also inspect the borrowed ABI and decline the pass.
internal static class NativePassTests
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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Record(nint context, nint frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Destroy(nint context);

    [StructLayout(LayoutKind.Sequential)]
    struct VulkanFields
    {
        public nint Instance, Physical, GetProc;
        public ulong Colour, Depth, Motion, Output;
    }

    public static void Check(int w,int h,string dxLibrary,string vkLibrary)
    {
        Exercise(w,h,dxLibrary,false);
        Exercise(w,h,vkLibrary,true);
    }

    static void Exercise(int w,int h,string library,bool vk)
    {
        var api=vk?"Vulkan":"Dx12";
        bool supported=FrameRenderer.Device.Contains("/ "+api+" /") &&
            (OperatingSystem.IsWindows() || vk && OperatingSystem.IsLinux());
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
        VulkanFields fields=default;
        Record recorder=(context,address)=>
        {
            seen=Marshal.PtrToStructure<Frame>(address);
            if(vk && seen.Size==Marshal.SizeOf<Frame>()+Marshal.SizeOf<VulkanFields>())
                fields=Marshal.PtrToStructure<VulkanFields>(address+Marshal.SizeOf<Frame>());
            calls++;
            slots|=1u<<(int)seen.Slot;
            result=draw==null ? 0 : draw(context,address);
            return discard ? 0 : result;
        };
        T Export<T>(string name) where T:Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,(vk?"forge_vulkan_sharpen_":"forge_sharpen_")+name));
        NativePassStatus Status()
        {
            if(!vk && (NativePassStatus)r.LastDx12Status!=r.LastNativeStatus ||
               vk && r.LastDx12Status!=Dx12Status.Disabled)
                throw new Exception("Stale status on the other backend");
            return r.LastNativeStatus;
        }
        void Attach(bool enabled)
        {
            var fn=enabled?Marshal.GetFunctionPointerForDelegate(recorder):0;
            if(vk)r.VulkanEffect=new VulkanEffect(fn,ctx);
            else r.Dx12Effect=new Dx12Effect(fn,ctx);
        }
        void Require(bool ok,string detail)
        {
            if(!ok)throw new Exception($"Native {FrameRenderer.Device} {w}x{h} {detail}, status={Status()}");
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

            foreach(bool taa in new[]{false,true})
            foreach(int scale in new[]{67,100})
            {
                int sw=w*scale/100,sh=h*scale/100;
                r.TemporalReconstruction=taa;
                Attach(false);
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
                Require(Status()==NativePassStatus.Disabled,"not disabled");
                Attach(true);
                int prior=calls;
                if(vk && !taa && scale==67)
                {
                    r.VulkanSlotWaitMicros=8001;
                    try{Render();throw new Exception("Unbounded slot wait accepted");}
                    catch(InvalidOperationException ex) when(ex.Message.Contains("8000")){}
                    Require(calls==prior,"invalid wait reached the recorder");
                }
                r.VulkanSlotWaitMicros=vk && scale==67?4000u:0u;
                discard=true;
                Render(pixels);
                Require(original.AsSpan().SequenceEqual(pixels),"declined commands affected colour");
                if(!supported)
                {
                    Require(prior==calls && Status()==NativePassStatus.Unsupported,"backend fallback");
                    continue;
                }
                Require(Status()==NativePassStatus.Declined && calls==prior+1 &&
                    seen.Size==Marshal.SizeOf<Frame>()+(vk?Marshal.SizeOf<VulkanFields>():0) && seen.Version==1 && seen.Slot<4 &&
                    seen.Device!=0 && seen.Commands!=0 && seen.Depth!=0 && seen.Colour!=0 &&
                    seen.Output!=0 && seen.Colour!=seen.Output && (seen.Motion!=0)==taa &&
                    seen.Width==(taa?w:sw) && seen.Height==(taa?h:sh) && seen.SceneWidth==sw &&
                    seen.SceneHeight==sh && seen.OutputWidth==w && seen.OutputHeight==h &&
                    seen.Flags==(taa?1:0) && seen.Offset==r.SampleOffset &&
                    (seen.Current!=0)==taa && (seen.Previous!=0)==taa,"metadata or fallback mismatch");
                if(vk)Require(fields.Instance!=0 && fields.Physical!=0 && fields.GetProc!=0 &&
                    fields.Colour!=0 && fields.Depth!=0 && (fields.Motion!=0)==taa &&
                    fields.Output!=0 && fields.Colour!=fields.Output,"missing Vulkan handles");
                if(draw==null)continue;
                Require(result==1,"provider declined the frame");
                discard=false;
                for(int n=0;n<7;n++)Render();
                // Wait on a normal capture, not a drain, before asserting a free slot.
                Render(pixels);
                Render(pixels,true);
                Require(Status()==NativePassStatus.Applied,"provider not applied");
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
                string checksum=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels));
                Console.WriteLine($"{api} {w}x{h} {scale}% TAA={taa} changed {changed} pixels, clean HUD, SHA256={checksum}");
                Attach(false);
                Render(pixels);
                Require(original.AsSpan().SequenceEqual(pixels),"native pass contaminated history");
                r.ReadPicking();
                Require(r.IdAt(sw/2,sh/2)==23,"picking changed");
                if(taa)
                {
                    r.ResetMotionHistory();
                    Attach(true);
                    Render(pixels,true);
                    Require(seen.Previous==0 && seen.Current!=0 && Status()==NativePassStatus.Applied,
                        "fresh TAA composition with native timing");
                    r.DebugTemporal=true;Attach(true);
                    prior=calls;
                    Render(pixels);
                    Require(calls==prior && Status()==NativePassStatus.Disabled,"debug override");
                    r.DebugTemporal=false;
                }
            }
            if(supported && draw!=null)
            {
                Require(slots==15,"not all four slots executed");
                // Last frame deliberately has no Capture. Drain protects unload.
                Attach(true);
                r.Submit(w,h,camera);
                r.Present(0);
            }
        }
        finally
        {
            Attach(false);
            if(vk)FrameRenderer.DrainVulkan();else FrameRenderer.DrainDx12();
            if(ctx!=0)Export<Destroy>("destroy")(ctx);
            if(module!=0)NativeLibrary.Free(module);
            GC.KeepAlive(recorder);
        }
        Console.WriteLine($"{api} {w}x{h} native recording and fallback checks passed, {calls} callbacks");
    }
}
