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

    [StructLayout(LayoutKind.Sequential)]
    struct Prior
    {
        public ulong History, Depth;
        public Vector2 Offset;
    }

    public static void Check(int w,int h,string dxLibrary,string vkLibrary)
    {
        TrackedSceneTests.Check(w,h);
        WorldPlaneTests.Check(w,h);
        CanvasTests.Check(w,h);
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
        Prior history=default;
        long maskView=0,maskImage=0;
        int baseSize=Marshal.SizeOf<Frame>()+(vk?Marshal.SizeOf<VulkanFields>():0);
        int temporalSize=baseSize+Marshal.SizeOf<Prior>()+(vk?16:0);
        Record recorder=(context,address)=>
        {
            seen=Marshal.PtrToStructure<Frame>(address);
            if(vk && seen.Size>=baseSize)
                fields=Marshal.PtrToStructure<VulkanFields>(address+Marshal.SizeOf<Frame>());
            history=seen.Version==2 && seen.Size==temporalSize
                ? Marshal.PtrToStructure<Prior>(address+baseSize) : default;
            bool extended=vk && seen.Version==8 && seen.Size==temporalSize+16;
            maskView=extended?Marshal.ReadInt64(address,temporalSize):0;
            maskImage=extended?Marshal.ReadInt64(address,temporalSize+8):0;
            if(!vk && seen.Version==2 && seen.Size==temporalSize+IntPtr.Size)
                maskImage=Marshal.ReadIntPtr(address,temporalSize);
            calls++;
            slots|=1u<<(int)seen.Slot;
            result=draw==null ? 0 : draw(context,address);
            return discard ? 0 : result;
        };
        Record alternate=(context,address)=>recorder(context,address);
        T Export<T>(string name) where T:Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,(vk?"forge_vulkan_sharpen_":"forge_sharpen_")+name));
        NativePassStatus Status()
        {
            if(!vk && (NativePassStatus)r.LastDx12Status!=r.LastNativeStatus ||
               vk && r.LastDx12Status!=Dx12Status.Disabled)
                throw new Exception("Stale status on the other backend");
            return r.LastNativeStatus;
        }
        void SetPass(FrameRenderer target,bool enabled,bool reconstruct)
        {
            var fn=enabled?Marshal.GetFunctionPointerForDelegate(recorder):0;
            if(vk)target.VulkanEffect=new VulkanEffect(fn,ctx){Reconstruct=reconstruct};
            else target.Dx12Effect=new Dx12Effect(fn,ctx){Reconstruct=reconstruct};
        }
        void Attach(bool enabled)=>SetPass(r,enabled,false);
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
                if(!taa && scale==67)
                {
                    if(vk)r.VulkanSlotWaitMicros=8001;else r.Dx12SlotWaitMicros=8001;
                    try{Render();throw new Exception("Unbounded slot wait accepted");}
                    catch(InvalidOperationException ex) when(ex.Message.Contains("8000")){}
                    Require(calls==prior,"invalid wait reached the recorder");
                }
                r.VulkanSlotWaitMicros=r.Dx12SlotWaitMicros=scale==67?4000u:0u;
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
            // Same jitter phase, with and without declining a v2 recording.
            // This also exercises fallback after the timestamp handoff.
            r.TemporalReconstruction=false;
            SetPass(r,true,true);
            r.Submit(w,h,camera);
            try { r.Present(0);throw new Exception("Reconstruction without motion accepted"); }
            catch(InvalidOperationException ex) when(ex.Message.Contains("TemporalReconstruction")){}
            r.TemporalReconstruction=true;
            foreach(int scale in new[]{67,100})
            {
                int sw=w*scale/100,sh=h*scale/100;
                void Frame2(byte[] target,bool sample=false)
                {
                    r.Submit(sw,sh,camera);
                    bool measure=sample && r.TryRequestTiming(107);
                    r.PresentScaled(w,h,0,hud:hud);
                    r.Capture(target);
                    if(measure)Require(FrameRenderer.TryReadTiming(out var ticket,out var times) &&
                        ticket==107 && times.Screen>0 && times.Screen<1000,"missing v2 timing");
                }
                Attach(false);
                r.ResetMotionHistory();
                Frame2(original);
                r.ResetMotionHistory();
                SetPass(r,true,true);
                discard=true;
                int start=calls;
                Frame2(pixels,true);
                Require(original.AsSpan().SequenceEqual(pixels),"v2 fallback differs from cold built-in TAA");
                if(!supported)
                {
                    Require(start==calls && Status()==NativePassStatus.Unsupported,"v2 unsupported API");
                    continue;
                }
                Require(Status()==NativePassStatus.Declined && calls==start+1 && seen.Version==2 &&
                    seen.Size==temporalSize && seen.Flags==4 && seen.Width==sw && seen.Height==sh &&
                    seen.OutputWidth==w && seen.OutputHeight==h && seen.Motion!=0 && seen.Previous==0 &&
                    seen.Current!=0 && seen.Offset==r.SampleOffset && history.History!=0 && history.Depth!=0 &&
                    history.Offset==Vector2.Zero,"raw temporal inputs");
                if(draw==null) continue;
                Require(result==1,"v2 recorder did not record before decline");
                discard=false;
                Frame2(pixels,true);
                Require(Status()==NativePassStatus.Applied && seen.Previous==0,"declined history escaped");
                ulong token=seen.Current;
                var shift=seen.Offset;
                var output=seen.Output;
                FrameRenderer.WaitForNativeEffect();
                Frame2(pixels);
                Require(Status()==NativePassStatus.Applied && seen.Previous==token && seen.Current!=token &&
                    seen.Offset!=shift && history.Offset==shift && history.History==(ulong)output &&
                    seen.Output!=output && original.AsSpan(i,4).SequenceEqual(pixels.AsSpan(i,4)),
                    "v2 previous colour, token, displacement or HUD");
                r.ReadPicking();
                Require(r.IdAt(sw/2,sh/2)==23,"native reconstruction changed picking");
                discard=true;
                Frame2(pixels);
                Require(Status()==NativePassStatus.Declined && seen.Previous!=0,"decline after acceptance");
                discard=false;
                Frame2(pixels);
                Require(seen.Previous==0 && Status()==NativePassStatus.Applied,"history leaked across refusal");
                r.DebugTemporal=true;
                start=calls;
                Frame2(pixels);
                Require(calls==start && Status()==NativePassStatus.Disabled,"v2 debug");
                r.DebugTemporal=false;
                Frame2(pixels);
                Require(seen.Previous==0,"history leaked across debug");
                r.ResetMotionHistory();
                Frame2(pixels);
                Require(seen.Previous==0 && history.Offset==Vector2.Zero,"v2 cut");
                // Changing the recorder without changing the address of the
                // context must also cut history. Use the same second jitter
                // phase as the two depth trials below.
                var relay=Marshal.GetFunctionPointerForDelegate(alternate);
                if(vk)r.VulkanEffect=new VulkanEffect(relay,ctx){Reconstruct=true};
                else r.Dx12Effect=new Dx12Effect(relay,ctx){Reconstruct=true};
                Frame2(original);
                Require(seen.Previous==0 && Status()==NativePassStatus.Applied,"v2 recorder replacement");
                Vector2 phase=seen.Offset;
                SetPass(r,true,true);
                var scene=new[]{V(-8,-4),V(8,-4),V(0,5)};
                foreach(bool occluded in new[]{true,false})
                {
                    // Same ID and screen coverage, but the prior surface is
                    // closer in the first trial. The grade is depth independent.
                    r.SetScene(occluded
                        ? scene.Select(v=>v with { Position=v.Position with { Z=-2 } }).ToArray()
                        : scene);
                    r.ResetMotionHistory();
                    Frame2(pixels);
                    r.SetScene(scene);
                    Frame2(pixels);
                    Require(Status()==NativePassStatus.Applied && seen.Previous!=0 && seen.Offset==phase,
                        "missing paired depth input");
                    int changed=0;
                    for(int y=h/2;y<h*5/8;y++)for(int x=3*w/8;x<5*w/8;x++)
                    {
                        int j=4*(y*w+x);
                        if(pixels[j]!=original[j])changed++;
                    }
                    Require(occluded ? changed==0 : changed>w*h/512,
                        $"previous depth not respected, occluded={occluded}, changed={changed}");
                }
                Console.WriteLine($"{api} {w}x{h} {scale}% raw temporal, history, HUD, debug, decline passed");
            }
            if(supported)
            {
                // Seed history with a white panel. The moving texture is
                // black/white at the next sample. Neighbourhood clipping
                // alone cannot reject the old white pixels between stripes.
                double Trial(bool responsive,float weight)
                {
                    r.ResetMotionHistory();
                    SetPass(r,true,true);
                    if(vk)r.VulkanEffect=r.VulkanEffect with { ReactiveMask=responsive };
                    discard=false;
                    for(int step=0;step<2;step++)
                    {
                        var panel=OverlayQuad.World(0,new(0,0,-2),new(16,0,0),new(0,-9,0),
                            new(w,step,0,0),depthBias:-1).BeforeReconstruction(vk || responsive?step*weight:0);
                        r.Submit(w,h,camera);
                        r.Present(0,quads:[panel],pixelShader:"let l=select(1.,floor(fract(uv.x*a.x*.5)*2.),a.y>.5); return vec4f(vec3f(l),1.);");
                        r.Capture(pixels);
                        bool marked=responsive && step==1 && weight>0;
                        int extra=vk ? (responsive?16:0) : (marked?IntPtr.Size:0);
                        Require(seen.Version==(vk && responsive?8:2) && seen.Size==temporalSize+extra &&
                            ((seen.Flags&8)!=0)==marked && (maskView!=0)==(vk && marked) && (maskImage!=0)==marked,
                            "Incorrect coverage descriptor");
                        Require(draw==null ? Status()==NativePassStatus.Declined :
                            Status()==NativePassStatus.Applied && (seen.Previous!=0)==(step==1),"Reactive reconstruction history");
                    }
                    long sum=0;
                    for(int y=h/2-32;y<h/2+32;y++)
                    for(int x=w/2-64;x<w/2+64;x++)sum+=pixels[4*(y*w+x)+1];
                    return sum/(64.0*128);
                }
                double legacy=Trial(false,1), zero=Trial(true,0), half=Trial(true,.5f), full=Trial(true,1);
                if(draw!=null)
                {
                    Console.WriteLine($"{api} mask {w}x{h} legacy={legacy:F2}, zero={zero:F2}, half={half:F2}, full={full:F2}");
                    Require(Math.Abs(legacy-zero)<.1 && zero-half>15 && half-full>15 &&
                        Math.Abs((zero+full)/2-half)<2 && Math.Abs(127.5-full)<4,"Mask weight was not applied");
                    Require(Math.Abs(Trial(true,0)-zero)<.1,"Stale mask");
                }
            }
            // A recorder can decline even after recording commands. Resolve
            // the same pair through built-in TAA with and without that attempt.
            void Fallback(byte[] target, bool attached)
            {
                SetPass(r,attached,attached);
                r.TemporalWorldPlanes=true;
                discard=true;
                r.ResetMotionHistory();
                for(int step=0;step<2;step++)
                {
                    var q=OverlayQuad.World(0,new(step*.125f,0,-2),new(4,0,0),new(0,-2,0),new(.5f,.2f,0,.6f));
                    r.Submit(w*67/100,h*67/100,camera);
                    r.PresentScaled(w,h,0,hud:hud,quads:[q.TrackTranslation(new(0,0,-2),.5f,.8f)]);
                    r.Capture(target);
                    if(!attached) continue;
                    Require(Status()==(supported?NativePassStatus.Declined:NativePassStatus.Unsupported),
                        "world planes fallback");
                    if(supported)
                        Require(seen.Version==2 && ((seen.Flags&8)!=0)==!vk,
                            "built-in mask leaked into legacy Vulkan ABI");
                }
            }
            Fallback(original,false);
            Fallback(pixels,true);
            Require(original.AsSpan().SequenceEqual(pixels),"world planes changed after native decline");
            r.TemporalWorldPlanes=false;
            discard=false;
            if(supported && draw!=null)
            {
                TemporalTests.Edge(w,h,(view,on)=>SetPass(view,on,on));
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
            GC.KeepAlive(alternate);
        }
        Console.WriteLine($"{api} {w}x{h} native recording and fallback checks passed, {calls} callbacks");
    }
}
