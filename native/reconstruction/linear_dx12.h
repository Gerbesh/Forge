#pragma once
// Shared GPU conversion for linear FP16 upscalers. Scratch textures are
// serialized on the Forge direct queue. Only descriptors need fenced slots.
#include <d3d12.h>
#include <type_traits>
#include <wrl/client.h>
#include "forge_renderer.h"
#include "forge_reconstruction.h"
#include "prepare.h"
#include "resolve.h"

namespace forge {
using Microsoft::WRL::ComPtr;
using Image = ComPtr<ID3D12Resource>;
using List = ID3D12GraphicsCommandList;
constexpr auto read = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
constexpr auto write = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
constexpr auto all = read | D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
constexpr auto rgba = DXGI_FORMAT_R16G16B16A16_FLOAT;
constexpr auto rg = DXGI_FORMAT_R16G16_FLOAT;

struct Pipeline {
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> pipeline;

    HRESULT create(ID3D12Device* device, const void* shader, size_t size) {
        HRESULT hr = device->CreateRootSignature(0,shader,size,IID_PPV_ARGS(&root));
        if (FAILED(hr)) return hr;
        D3D12_COMPUTE_PIPELINE_STATE_DESC desc{};
        desc.pRootSignature = root.Get();
        desc.CS = { shader, size };
        return device->CreateComputePipelineState(&desc,IID_PPV_ARGS(&pipeline));
    }
    void run(List* list, ID3D12DescriptorHeap* heap, D3D12_GPU_DESCRIPTOR_HANDLE table,
             uint32_t width, uint32_t height, float dx=0, float dy=0, float nearZ=0, float farZ=0) const {
        struct { uint32_t x,y; float dx,dy,nearZ,farZ; } grid{width,height,dx,dy,nearZ,farZ};
        list->SetPipelineState(pipeline.Get());
        list->SetComputeRootSignature(root.Get());
        list->SetDescriptorHeaps(1,&heap);
        list->SetComputeRoot32BitConstants(0,6,&grid,0);
        list->SetComputeRootDescriptorTable(1,table);
        list->Dispatch((width+7)/8,(height+7)/8,1);
    }
};


template<bool RemapDepth>
struct Conversion {
    ID3D12Device* device;
    State state{};
    uint32_t width=0, height=0;
    bool reversed=false;
    uint64_t previous=0;
    Image colour, velocity, result, convertedDepth;
    uint32_t minW=0, minH=0, maxW=0, maxH=0;
    uint32_t gridW=0, gridH=0, lastW=0, lastH=0;
    // A scratch grid can be replaced while older command lists are in
    // flight. Keep each slot's images alive until its descriptor fence retires.
    struct Inputs { Image c, v, d; uint32_t w=0, h=0; };
    Inputs retained[FORGE_DX12_SLOTS];

    void range(uint32_t* sizes) const {
        sizes[0]=minW; sizes[1]=minH;
        sizes[2]=state.width; sizes[3]=state.height;
        sizes[4]=maxW; sizes[5]=maxH;
    }
    void fixedSize() {
        minW=maxW=state.width;
        minH=maxH=state.height;
    }
    Pipeline decode, encode;
    ComPtr<ID3D12DescriptorHeap> heap;
    UINT stride=0;


    explicit Conversion(ID3D12Device* d) : device(d) {}
    bool check(HRESULT hr) {
        if (SUCCEEDED(hr)) return true;
        state.stage=5;
        state.result=static_cast<uint32_t>(hr);
        return false;
    }
    bool image(Image& dst, UINT w, UINT h, DXGI_FORMAT format) {
        D3D12_HEAP_PROPERTIES props{};
        props.Type=D3D12_HEAP_TYPE_DEFAULT;
        props.CreationNodeMask=props.VisibleNodeMask=1;
        D3D12_RESOURCE_DESC desc{};
        desc.Dimension=D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width=w;
        desc.Height=h;
        desc.DepthOrArraySize=desc.MipLevels=1;
        desc.Format=format;
        desc.SampleDesc.Count=1;
        desc.Flags=D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        return check(device->CreateCommittedResource(&props,D3D12_HEAP_FLAG_NONE,&desc,write,nullptr,
            IID_PPV_ARGS(&dst)));
    }

    bool resize(uint32_t w, uint32_t h) {
        if (gridW==w && gridH==h) return true;
        // Reuse a recently submitted size. All accesses are ordered on the
        // same direct queue and restore the initial UAV state before returning.
        for (const auto& saved:retained) {
            if (saved.w!=w || saved.h!=h) continue;
            colour=saved.c;
            velocity=saved.v;
            convertedDepth=saved.d;
            gridW=w; gridH=h;
            return true;
        }
        Inputs next;
        if (!image(next.c,w,h,rgba) || !image(next.v,w,h,rg) ||
            (RemapDepth && !image(next.d,w,h,DXGI_FORMAT_R32_FLOAT))) return false;
        colour=std::move(next.c);
        velocity=std::move(next.v);
        convertedDepth=std::move(next.d);
        gridW=w; gridH=h;
        return true;
    }

    static constexpr unsigned descriptors = RemapDepth ? 8 : 6;
    bool allocate() {
        D3D12_DESCRIPTOR_HEAP_DESC desc{};
        desc.Type=D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        desc.NumDescriptors=descriptors*FORGE_DX12_SLOTS;
        desc.Flags=D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        stride=device->GetDescriptorHandleIncrementSize(desc.Type);
        return check(device->CreateDescriptorHeap(&desc,IID_PPV_ARGS(&heap))) &&
            check(decode.create(device,kPrepare,sizeof(kPrepare))) &&
            check(encode.create(device,kResolve,sizeof(kResolve))) &&
            resize(state.width,state.height) && image(result,width,height,rgba);
    }

    // Perspective depth passes through unchanged. Orthographic depth needs
    // near/far distances in the order of device-depth values 0 and 1.
    template<class Dispatch, class Finish=std::nullptr_t>
    bool convert(const ForgeDx12Frame& f, Dispatch dispatch, float nearZ=0, float farZ=0, Finish finish=nullptr) {
        const bool compatible=(f.version==4 || (RemapDepth && f.version==5)) ?
            f.width>=minW && f.width<=maxW && f.height>=minH && f.height<=maxH :
            (f.version==2 || f.version==3) && f.width==state.width && f.height==state.height;
        if (!compatible || f.size<sizeof(ForgeDx12Reconstruction) ||
            f.slot>=FORGE_DX12_SLOTS ||
            !(f.flags&FORGE_DX12_RECONSTRUCT) || !f.motion || device!=f.device ||
            ((f.flags&FORGE_DX12_REVERSED)!=0)!=reversed ||
            f.output_width!=width || f.output_height!=height) {
            state.stage=7;
            state.result=0;
            previous=0;
            return false;
        }
        if (!resize(f.width,f.height)) { previous=0; return false; }
        auto& slot=retained[f.slot];
        if (slot.c.Get()!=colour.Get()) slot={colour,velocity,convertedDepth,gridW,gridH};
        auto* list=static_cast<List*>(f.commands);
        auto* depth=static_cast<ID3D12Resource*>(f.depth);
        auto* dst=static_cast<ID3D12Resource*>(f.output);
        const auto& prior=reinterpret_cast<const ForgeDx12Reconstruction&>(f);
        // Fenced descriptor slots, shared scratch images serialized by the
        // single direct queue. Every pass ends in its initial resource states.
        auto cpu=heap->GetCPUDescriptorHandleForHeapStart();
        auto gpu=heap->GetGPUDescriptorHandleForHeapStart();
        cpu.ptr+=descriptors*f.slot*stride;
        gpu.ptr+=descriptors*f.slot*stride;
        auto sample=[&](void* texture, DXGI_FORMAT format) {
            D3D12_SHADER_RESOURCE_VIEW_DESC view{};
            view.Format=format;
            view.Shader4ComponentMapping=D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
            view.ViewDimension=D3D12_SRV_DIMENSION_TEXTURE2D;
            view.Texture2D.MipLevels=1;
            device->CreateShaderResourceView(static_cast<ID3D12Resource*>(texture),&view,cpu);
            cpu.ptr+=stride;
        };
        auto store=[&](ID3D12Resource* texture, DXGI_FORMAT format) {
            D3D12_UNORDERED_ACCESS_VIEW_DESC view{};
            view.Format=format;
            view.ViewDimension=D3D12_UAV_DIMENSION_TEXTURE2D;
            device->CreateUnorderedAccessView(texture,nullptr,&view,cpu);
            cpu.ptr+=stride;
        };
        sample(f.colour,DXGI_FORMAT_B8G8R8A8_UNORM_SRGB);
        sample(f.motion,rgba);
        if constexpr (RemapDepth) sample(depth,DXGI_FORMAT_R32_FLOAT);
        store(colour.Get(),rgba);
        store(velocity.Get(),rg);
        if constexpr (RemapDepth) store(convertedDepth.Get(),DXGI_FORMAT_R32_FLOAT);
        sample(result.Get(),rgba);
        store(dst,DXGI_FORMAT_R8G8B8A8_UNORM);
        const bool reset=!previous || f.previous!=previous;
        // Velocity is expressed on this frame's grid. The previous jitter
        // was in pixels of the last successful input, which can differ.
        float dx=reset?0:f.offset[0]-prior.prior_offset[0]*(float(f.width)/float(lastW));
        float dy=reset?0:f.offset[1]-prior.prior_offset[1]*(float(f.height)/float(lastH));
        decode.run(list,heap.Get(),gpu,f.width,f.height,dx,dy,nearZ,farZ);
        auto barrier=[](ID3D12Resource* resource, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to) {
            D3D12_RESOURCE_BARRIER b{};
            b.Type=D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            b.Transition={resource,D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,from,to};
            return b;
        };
        auto* mask=static_cast<ID3D12Resource*>(forge_dx12_reactive_mask(&f));
        D3D12_RESOURCE_BARRIER inputs[4] = {barrier(colour.Get(),write,read),
            barrier(velocity.Get(),write,read),barrier(RemapDepth?convertedDepth.Get():depth,RemapDepth?write:all,read)};
        if (mask) inputs[3]=barrier(mask,all,read);
        UINT inputCount=mask?4:3;
        list->ResourceBarrier(inputCount,inputs);
        if (!dispatch(list, RemapDepth?convertedDepth.Get():depth, mask, reset)) {
            previous=0;
            return false; // No commands on the private list will be submitted.
        }
        D3D12_RESOURCE_BARRIER outputs[] = {barrier(result.Get(),write,read),
            barrier(dst,D3D12_RESOURCE_STATE_RENDER_TARGET,write)};
        list->ResourceBarrier(2,outputs);
        gpu.ptr+=(descriptors-2)*stride;
        encode.run(list,heap.Get(),gpu,width,height);
        if constexpr (!std::is_null_pointer_v<Finish>) finish(mask,reset);
        for (auto& b : outputs) std::swap(b.Transition.StateBefore,b.Transition.StateAfter);
        for (UINT i=0;i<inputCount;++i)
            std::swap(inputs[i].Transition.StateBefore,inputs[i].Transition.StateAfter);
        list->ResourceBarrier(2,outputs);
        list->ResourceBarrier(inputCount,inputs);
        previous=f.current;
        lastW=f.width; lastH=f.height;
        ++state.evaluations;
        if (reset) ++state.resets;
        return true;
    }
};

} // namespace forge
