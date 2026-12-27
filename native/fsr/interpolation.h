#pragma once
// Optional companion output for FSR. All resources are owned by the session.
// No swap chain replacement, no changes to the renderer or its temporal history.
struct InterpolationPose {
    float position[3], up[3], right[3], forward[3];
    uint32_t capture;
};
static_assert(sizeof(InterpolationPose)==52);

struct Interpolation {
    ffxFunctions& api;
    ffxContext context=nullptr;
    ffxCreateBackendDX12Desc backend{};
    ffxCreateContextDescFrameGenerationVersion version{};
    ffxCreateContextDescFrameGeneration desc{};
    forge::Image middle, staging;
    D3D12_PLACED_SUBRESOURCE_FOOTPRINT layout{};
    UINT64 bytes=0;
    std::string provider;
    uint64_t frameId=0, previous=0;
    InterpolationPose pose{};
    bool armed=false, ready=false, paired=false;
    ComPtr<ID3D12DescriptorHeap> display;

    explicit Interpolation(ffxFunctions& f) : api(f) {}
    ~Interpolation() { if (context) api.DestroyContext(&context,nullptr); }

    bool init(forge::Conversion<true>& source, bool displaySpace=false) {
        backend.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
        backend.device=source.device;
        version.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATION_VERSION;
        version.version=FFX_FRAMEGENERATION_VERSION;
        backend.header.pNext=&version.header;
        desc.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATION;
        desc.header.pNext=&backend.header;
        desc.displaySize={source.width,source.height};
        desc.maxRenderSize={source.maxW,source.maxH};
        desc.backBufferFormat=displaySpace ? FFX_API_SURFACE_FORMAT_R8G8B8A8_UNORM :
            FFX_API_SURFACE_FORMAT_R16G16B16A16_FLOAT;
        if (source.reversed) desc.flags|=FFX_FRAMEGENERATION_ENABLE_DEPTH_INVERTED;
        auto& state=source.state;
        state.stage=12;
        state.result=api.CreateContext(&context,&desc.header,nullptr);
        if (state.result!=FFX_API_RETURN_OK) return false;
        ffxQueryGetProviderVersion active{};
        active.header.type=FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
        state.result=api.Query(&context,&active.header);
        if (state.result!=FFX_API_RETURN_OK || !active.versionName) return false;
        provider=active.versionName;
        if (displaySpace) return true; // Output goes straight to the paired UAV.
        D3D12_DESCRIPTOR_HEAP_DESC heap{};
        heap.Type=D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        heap.Flags=D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        heap.NumDescriptors=FORGE_DX12_SLOTS*2;
        if (!source.check(source.device->CreateDescriptorHeap(&heap,IID_PPV_ARGS(&display)))) return false;
        state.stage=6;
        return source.image(middle,source.width,source.height,forge::rgba);
    }

    bool reserveCapture(ID3D12Device* device) {
        if (staging) return true;
        auto texture=middle->GetDesc();
        device->GetCopyableFootprints(&texture,0,1,0,&layout,nullptr,nullptr,&bytes);
        D3D12_HEAP_PROPERTIES heap{};
        heap.Type=D3D12_HEAP_TYPE_READBACK;
        heap.CreationNodeMask=heap.VisibleNodeMask=1;
        D3D12_RESOURCE_DESC buffer{};
        buffer.Dimension=D3D12_RESOURCE_DIMENSION_BUFFER;
        buffer.Width=bytes;
        buffer.Height=buffer.DepthOrArraySize=buffer.MipLevels=1;
        buffer.SampleDesc.Count=1;
        buffer.Layout=D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        return SUCCEEDED(device->CreateCommittedResource(&heap,D3D12_HEAP_FLAG_NONE,&buffer,
            D3D12_RESOURCE_STATE_COPY_DEST,nullptr,IID_PPV_ARGS(&staging)));
    }

    // Each slot has a distinct descriptor pair protected by the renderer's
    // fence. Use the same linear-to-sRGB encoder as the real frame.
    void encode(forge::Conversion<true>& source,const ForgeDx12Frame& frame,ID3D12Resource* target) {
        auto cpu=display->GetCPUDescriptorHandleForHeapStart();
        auto gpu=display->GetGPUDescriptorHandleForHeapStart();
        cpu.ptr+=2*frame.slot*source.stride;
        gpu.ptr+=2*frame.slot*source.stride;
        D3D12_SHADER_RESOURCE_VIEW_DESC view{};
        view.Format=forge::rgba;
        view.Shader4ComponentMapping=D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        view.ViewDimension=D3D12_SRV_DIMENSION_TEXTURE2D;
        view.Texture2D.MipLevels=1;
        source.device->CreateShaderResourceView(middle.Get(),&view,cpu);
        cpu.ptr+=source.stride;
        D3D12_UNORDERED_ACCESS_VIEW_DESC out{};
        out.Format=DXGI_FORMAT_R8G8B8A8_UNORM;
        out.ViewDimension=D3D12_UAV_DIMENSION_TEXTURE2D;
        source.device->CreateUnorderedAccessView(target,nullptr,&out,cpu);
        source.encode.run(static_cast<List*>(frame.commands),display.Get(),gpu,source.width,source.height);
    }

    // Consume a pose only for one source frame. A camera cut, skipped frame,
    // resize or incompatible submission starts a new pair.
    bool record(forge::Conversion<true>& source, const ForgeDx12Frame& frame,
                const ffxDispatchDescUpscale& input, ID3D12Resource* displayTarget=nullptr) {
        ready=paired=false;
        if (!armed) { previous=0; return true; }
        armed=false;
        auto* list=static_cast<List*>(frame.commands);
        auto& state=source.state;
        const bool reset=input.reset || previous==0 || frame.previous!=previous;
        previous=0;
        ffxConfigureDescFrameGeneration cfg{};
        cfg.header.type=FFX_API_CONFIGURE_DESC_TYPE_FRAMEGENERATION;
        cfg.frameID=++frameId;
        cfg.frameGenerationEnabled=true;
        cfg.flags=FFX_FRAMEGENERATION_FLAG_NO_SWAPCHAIN_CONTEXT_NOTIFY;
        cfg.generationRect={0,0,static_cast<int>(source.width),static_cast<int>(source.height)};
        state.stage=13;
        state.result=api.Configure(&context,&cfg.header);
        if (state.result!=FFX_API_RETURN_OK) return false;

        ffxDispatchDescFrameGenerationPrepareV2 p{};
        p.header.type=FFX_API_DISPATCH_DESC_TYPE_FRAMEGENERATION_PREPARE_V2;
        p.commandList=list;
        p.frameID=frameId;
        p.renderSize=input.renderSize;
        p.jitterOffset=input.jitterOffset;
        p.motionVectorScale=input.motionVectorScale;
        p.frameTimeDelta=input.frameTimeDelta;
        p.reset=reset;
        p.cameraNear=input.cameraNear;
        p.cameraFar=input.cameraFar;
        p.cameraFovAngleVertical=input.cameraFovAngleVertical;
        p.viewSpaceToMetersFactor=input.viewSpaceToMetersFactor;
        p.depth=input.depth;
        p.motionVectors=input.motionVectors;
        for (int i=0;i<3;i++) {
            p.cameraPosition[i]=pose.position[i];
            p.cameraUp[i]=pose.up[i];
            p.cameraRight[i]=pose.right[i];
            p.cameraForward[i]=pose.forward[i];
        }
        state.stage=14;
        state.result=api.Dispatch(&context,&p.header);
        if (state.result!=FFX_API_RETURN_OK) return false;

        auto transition=[&](ID3D12Resource* resource,D3D12_RESOURCE_STATES before,D3D12_RESOURCE_STATES after) {
            D3D12_RESOURCE_BARRIER b{};
            b.Type=D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            b.Transition={resource,D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,before,after};
            list->ResourceBarrier(1,&b);
        };
        // A separate recorder has already written a display-space RGBA8
        // source. In the integrated upscaler the two targets are linear FP16.
        auto* real=displayTarget ? static_cast<ID3D12Resource*>(frame.output) : source.result.Get();
        auto* generated=displayTarget ? displayTarget : middle.Get();
        const auto initial=displayTarget ? D3D12_RESOURCE_STATE_RENDER_TARGET : forge::write;
        transition(real,initial,forge::read);
        if (displayTarget) transition(generated,initial,forge::write);
        ffxDispatchDescFrameGeneration gen{};
        gen.header.type=FFX_API_DISPATCH_DESC_TYPE_FRAMEGENERATION;
        gen.commandList=list;
        gen.frameID=frameId;
        gen.reset=reset;
        gen.presentColor=ffxApiGetResourceDX12(real);
        gen.numGeneratedFrames=1;
        gen.outputs[0]=ffxApiGetResourceDX12(generated,FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
        gen.generationRect=cfg.generationRect;
        gen.backbufferTransferFunction=displayTarget ? FFX_API_BACKBUFFER_TRANSFER_FUNCTION_SRGB :
            FFX_API_BACKBUFFER_TRANSFER_FUNCTION_SCRGB;
        gen.minMaxLuminance[1]=80.f;
        state.stage=15;
        state.result=api.Dispatch(&context,&gen.header);
        if (state.result!=FFX_API_RETURN_OK || gen.numGeneratedFrames>1) return false;
        transition(real,forge::read,initial);
        if (displayTarget) {
            transition(generated,forge::write,initial);
            paired=!reset && gen.numGeneratedFrames==1;
            previous=frame.current;
            state.stage=8;
            return true;
        }
        if (pose.capture && !reset && gen.numGeneratedFrames==1) {
            transition(middle.Get(),forge::write,D3D12_RESOURCE_STATE_COPY_SOURCE);
            D3D12_TEXTURE_COPY_LOCATION src{},dst{};
            src.pResource=middle.Get();
            src.Type=D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
            dst.pResource=staging.Get();
            dst.Type=D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
            dst.PlacedFootprint=layout;
            list->CopyTextureRegion(&dst,0,0,0,&src,nullptr);
            transition(middle.Get(),D3D12_RESOURCE_STATE_COPY_SOURCE,forge::write);
            ready=true;
        }
        if ((frame.version==3 || frame.version==5) && !reset && gen.numGeneratedFrames==1) {
            auto* target=static_cast<ID3D12Resource*>(reinterpret_cast<const ForgeDx12Pair&>(frame).intermediate);
            if (!target) return false;
            transition(middle.Get(),forge::write,forge::read);
            transition(target,D3D12_RESOURCE_STATE_RENDER_TARGET,forge::write);
            encode(source,frame,target);
            transition(target,forge::write,D3D12_RESOURCE_STATE_RENDER_TARGET);
            transition(middle.Get(),forge::read,forge::write);
            paired=true;
        }
        previous=frame.current;
        state.stage=8;
        return true;
    }

    // Called after Forge drains the direct queue. No upload or CPU filtering.
    bool capture(void* dst,uint64_t size) {
        const auto row=static_cast<size_t>(desc.displaySize.width)*8;
        if (!ready || !dst || size!=row*desc.displaySize.height) return false;
        ready=false;
        void* data=nullptr;
        D3D12_RANGE range{0,bytes};
        if (FAILED(staging->Map(0,&range,&data))) return false;
        for (size_t y=0;y<desc.displaySize.height;y++)
            memcpy(static_cast<char*>(dst)+y*row,
                static_cast<char*>(data)+layout.Offset+y*layout.Footprint.RowPitch,row);
        D3D12_RANGE unchanged{0,0};
        staging->Unmap(0,&unchanged);
        return true;
    }
};
