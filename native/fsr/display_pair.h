#pragma once
// Generate from a completed RGBA8 reconstruction on the same command list.
// The upstream recorder still receives exactly the v2/v4/v6/v9 contract it knows.
namespace {
struct DisplayPair : forge::Conversion<true> {
    ComPtr<ID3D12Device> retainedDevice;
    Runtime runtime;
    Interpolation generation;
    ForgeDx12Record upstream=nullptr;
    void* owner=nullptr;
    bool failed=false;

    explicit DisplayPair(ID3D12Device* d) : Conversion(d), retainedDevice(d), generation(runtime.api) {}

    bool prepare(const Config& cfg) {
        width=maxW=cfg.width;
        height=maxH=cfg.height;
        reversed=cfg.reversed!=0;
        state.stage=1;
        if (!runtime.load(cfg.directory,false) || !runtime.generator) {
            state.result=runtime.generator ? GetLastError() : ERROR_MOD_NOT_FOUND;
            return false;
        }
        D3D12_DESCRIPTOR_HEAP_DESC desc{};
        desc.Type=D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        desc.NumDescriptors=4*FORGE_DX12_SLOTS;
        desc.Flags=D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        stride=device->GetDescriptorHandleIncrementSize(desc.Type);
        return check(device->CreateDescriptorHeap(&desc,IID_PPV_ARGS(&heap))) &&
            check(decode.create(device,kFlow,sizeof(kFlow))) && generation.init(*this,true);
    }

    // Only depth and motion require conversion. Retain the actual input
    // extent per fence slot so a scale change never releases a live grid.
    bool grid(const ForgeDx12Frame& f,void* intermediate) {
        auto& current=retained[f.slot];
        if (current.w!=f.width || current.h!=f.height) {
            Inputs next;
            for (const auto& saved:retained)
                if (saved.w==f.width && saved.h==f.height) { next=saved; break; }
            if (!next.v && (!image(next.v,f.width,f.height,forge::rg) ||
                !image(next.d,f.width,f.height,DXGI_FORMAT_R32_FLOAT))) return false;
            next.w=f.width;
            next.h=f.height;
            current=std::move(next);
        }
        auto cpu=heap->GetCPUDescriptorHandleForHeapStart();
        auto gpu=heap->GetGPUDescriptorHandleForHeapStart();
        cpu.ptr+=4*f.slot*stride;
        gpu.ptr+=4*f.slot*stride;
        D3D12_SHADER_RESOURCE_VIEW_DESC srv{};
        srv.Shader4ComponentMapping=D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        srv.ViewDimension=D3D12_SRV_DIMENSION_TEXTURE2D;
        srv.Texture2D.MipLevels=1;
        srv.Format=forge::rgba;
        device->CreateShaderResourceView(static_cast<ID3D12Resource*>(f.motion),&srv,cpu);
        cpu.ptr+=stride;
        srv.Format=DXGI_FORMAT_R32_FLOAT;
        device->CreateShaderResourceView(static_cast<ID3D12Resource*>(f.depth),&srv,cpu);
        cpu.ptr+=stride;
        D3D12_UNORDERED_ACCESS_VIEW_DESC uav{};
        uav.ViewDimension=D3D12_UAV_DIMENSION_TEXTURE2D;
        uav.Format=forge::rg;
        device->CreateUnorderedAccessView(current.v.Get(),nullptr,&uav,cpu);
        cpu.ptr+=stride;
        uav.Format=DXGI_FORMAT_R32_FLOAT;
        device->CreateUnorderedAccessView(current.d.Get(),nullptr,&uav,cpu);

        const auto& camera=runtime.frame;
        const auto& prior=reinterpret_cast<const ForgeDx12Reconstruction&>(f);
        const bool reset=!generation.previous || generation.previous!=f.previous;
        float dx=reset?0:f.offset[0]-prior.prior_offset[0]*(float(f.width)/float(lastW));
        float dy=reset?0:f.offset[1]-prior.prior_offset[1]*(float(f.height)/float(lastH));
        float z0=reversed?camera.farPlane:camera.nearPlane;
        float z1=reversed?camera.nearPlane:camera.farPlane;
        auto* list=static_cast<List*>(f.commands);
        decode.run(list,heap.Get(),gpu,f.width,f.height,dx,dy,
            camera.orthographic?z0:1.f,camera.orthographic?z1:1.f);
        D3D12_RESOURCE_BARRIER barriers[2]{};
        barriers[0].Type=barriers[1].Type=D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        barriers[0].Transition={current.v.Get(),D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,forge::write,forge::read};
        barriers[1].Transition={current.d.Get(),D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,forge::write,forge::read};
        list->ResourceBarrier(2,barriers);

        ffxDispatchDescUpscale p{};
        p.depth=ffxApiGetResourceDX12(current.d.Get());
        p.motionVectors=ffxApiGetResourceDX12(current.v.Get());
        p.jitterOffset={f.offset[0],f.offset[1]};
        p.motionVectorScale={1.f,1.f};
        p.renderSize={f.width,f.height};
        p.cameraNear=z0;
        p.cameraFar=z1;
        p.cameraFovAngleVertical=camera.verticalFov;
        p.viewSpaceToMetersFactor=camera.meters;
        p.frameTimeDelta=camera.deltaMs;
        p.reset=reset;
        if (!generation.record(*this,f,p,static_cast<ID3D12Resource*>(intermediate))) return false;
        for (auto& b:barriers) std::swap(b.Transition.StateBefore,b.Transition.StateAfter);
        list->ResourceBarrier(2,barriers);
        lastW=f.width;
        lastH=f.height;
        return true;
    }

    // A paired input loses its intermediate pointer before going upstream.
    // Move the optional mask tail to the end of the shortened payload.
    template<class T> int32_t forward(const ForgeDx12Frame& f, uint32_t version) {
        struct { T payload; void* mask; } data{
            reinterpret_cast<const T&>(f), forge_dx12_reactive_mask(&f)};
        auto& frame=*reinterpret_cast<ForgeDx12Frame*>(&data.payload);
        frame.version=version;
        frame.size=data.mask ? sizeof(data) : sizeof(T);
        if (!data.mask) frame.flags&=~FORGE_DX12_REACTIVE;
        return upstream(owner,&frame);
    }

    int32_t record(const ForgeDx12Frame& f) {
        if (!upstream || f.version<2 || f.version==8 || f.version>10 || f.size<sizeof(ForgeDx12Reconstruction) ||
            f.slot>=FORGE_DX12_SLOTS || f.device!=device || !f.motion || !f.depth ||
            !(f.flags&FORGE_DX12_RECONSTRUCT) || ((f.flags&FORGE_DX12_REVERSED)!=0)!=reversed ||
            !f.width || !f.height || f.width>width || f.height>height ||
            f.output_width!=width || f.output_height!=height) return 0;
        void* middle=nullptr;
        int32_t upstreamStatus;
        if (f.version>=6) {
            if (f.size<sizeof(ForgeDx12Guided)) return 0;
            if (f.version==7 || f.version==10) {
                if (f.size<sizeof(ForgeDx12GuidedPair)) return 0;
                middle=reinterpret_cast<const ForgeDx12GuidedPair&>(f).intermediate;
                if (!middle) return 0;
            }
            // Keep the four guide planes and both matrices in the upstream ABI.
            upstreamStatus=forward<ForgeDx12Guided>(f,f.version>=9 ? 9 : 6);
        } else {
            if (f.version==3 || f.version==5) {
                if (f.size<sizeof(ForgeDx12Pair)) return 0;
                middle=reinterpret_cast<const ForgeDx12Pair&>(f).intermediate;
                if (!middle) return 0;
            }
            upstreamStatus=forward<ForgeDx12Reconstruction>(f,middle ? f.version-1 : f.version);
        }
        if (upstreamStatus!=1) {
            generation.previous=0;
            generation.armed=false;
            return 0;
        }
        if (!middle || !generation.armed || failed) {
            generation.previous=0;
            generation.armed=false;
            return 1;
        }
        // A failed post-dispatch invalidates the entire private list. The
        // next frame can still run the original upscaler with fresh history.
        if (!grid(f,middle)) { failed=true; return 0; }
        return generation.paired?2:1;
    }
};
}

EXPORT int32_t forge_fsr_display_guided_v7() noexcept { return 1; }
EXPORT int32_t forge_fsr_display_guided_v10() noexcept { return 1; }

EXPORT void forge_fsr_display_prepare(Config* cfg,ID3D12Device* device) noexcept {
    if (!device || !cfg || cfg->size!=sizeof(Config) || !cfg->directory ||
        !cfg->width || !cfg->height || cfg->width>8192 || cfg->height>8192) return;
    try {
        auto gen=std::make_unique<DisplayPair>(device);
        bool ok=gen->prepare(*cfg);
        cfg->state=gen->state;
        if (ok) cfg->session=gen.release();
    } catch (...) { cfg->state.stage=10; }
}
EXPORT void forge_fsr_display_close(DisplayPair* gen) noexcept { delete gen; }

EXPORT int32_t forge_fsr_display_record(void* context,const ForgeDx12Frame* frame) noexcept {
    auto* gen=static_cast<DisplayPair*>(context);
    if (!gen || !frame) return 0;
    try { return gen->record(*frame); }
    catch (...) { gen->failed=true; return 0; }
}
EXPORT const char* forge_fsr_display_bind(DisplayPair* gen, ForgeDx12Record record,
    void* owner, State* state) noexcept {
    if (gen->upstream!=record || gen->owner!=owner) gen->generation.previous=0;
    gen->upstream=record;
    gen->owner=owner;
    gen->generation.armed=false;
    *state=gen->state;
    return gen->failed ? nullptr : gen->generation.provider.c_str();
}
EXPORT void forge_fsr_display_frame(DisplayPair* gen,const FrameInfo* frame,
    const InterpolationPose* pose) noexcept {
    gen->runtime.frame=*frame;
    gen->generation.pose=*pose;
    gen->generation.pose.capture=0;
    gen->generation.armed=true;
}
