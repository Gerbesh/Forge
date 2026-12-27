#pragma once
#include "uncover_cs.h"

namespace forge {
using Microsoft::WRL::ComPtr;

// Only the single-channel coverage history survives between submissions.
// Descriptors are private to each fenced slot. The history texture stays
// on the same ordered direct queue and accommodates changes of raster size.
struct UncoveredPixels {
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> shader;
    ComPtr<ID3D12DescriptorHeap> heap;
    ComPtr<ID3D12Resource> history;
    UINT stride=0, lastW=0, lastH=0;

    void prepare(ID3D12Device* device) {
        D3D12_FEATURE_DATA_FORMAT_SUPPORT format{DXGI_FORMAT_R8G8B8A8_UNORM};
        if (FAILED(device->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT,&format,sizeof(format))) ||
            !(format.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_LOAD)) return;
        if (FAILED(device->CreateRootSignature(0,kUncover,sizeof(kUncover),IID_PPV_ARGS(&root)))) return;
        D3D12_COMPUTE_PIPELINE_STATE_DESC pipeline{};
        pipeline.pRootSignature=root.Get();
        pipeline.CS={kUncover,sizeof(kUncover)};
        if (FAILED(device->CreateComputePipelineState(&pipeline,IID_PPV_ARGS(&shader)))) return;
        D3D12_DESCRIPTOR_HEAP_DESC desc{};
        desc.Type=D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        desc.NumDescriptors=5*FORGE_DX12_SLOTS;
        desc.Flags=D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        stride=device->GetDescriptorHandleIncrementSize(desc.Type);
        device->CreateDescriptorHeap(&desc,IID_PPV_ARGS(&heap));
    }

    void record(const ForgeDx12Frame& f, ID3D12Resource* mask, bool reset) {
        if (!heap || (!mask && !lastW)) return;
        auto* device=static_cast<ID3D12Device*>(f.device);
        auto* list=static_cast<ID3D12GraphicsCommandList*>(f.commands);
        constexpr auto computeRead=D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        if (!history) {
            D3D12_HEAP_PROPERTIES props{};
            props.Type=D3D12_HEAP_TYPE_DEFAULT;
            props.CreationNodeMask=props.VisibleNodeMask=1;
            D3D12_RESOURCE_DESC desc{};
            desc.Dimension=D3D12_RESOURCE_DIMENSION_TEXTURE2D;
            desc.Width=f.output_width;
            desc.Height=f.output_height;
            desc.DepthOrArraySize=desc.MipLevels=1;
            desc.Format=DXGI_FORMAT_R8_UNORM;
            desc.SampleDesc.Count=1;
            if (FAILED(device->CreateCommittedResource(&props,D3D12_HEAP_FLAG_NONE,&desc,
                computeRead,nullptr,IID_PPV_ARGS(&history)))) return;
        }
        if (!reset && lastW) {
            auto cpu=heap->GetCPUDescriptorHandleForHeapStart();
            auto gpu=heap->GetGPUDescriptorHandleForHeapStart();
            cpu.ptr+=5*f.slot*stride;
            gpu.ptr+=5*f.slot*stride;
            auto sample=[&](void* texture, DXGI_FORMAT format) {
                D3D12_SHADER_RESOURCE_VIEW_DESC view{};
                view.Format=format;
                view.Shader4ComponentMapping=D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
                view.ViewDimension=D3D12_SRV_DIMENSION_TEXTURE2D;
                view.Texture2D.MipLevels=1;
                device->CreateShaderResourceView(static_cast<ID3D12Resource*>(texture),&view,cpu);
                cpu.ptr+=stride;
            };
            sample(f.colour,DXGI_FORMAT_B8G8R8A8_UNORM);
            sample(f.motion,DXGI_FORMAT_R16G16B16A16_FLOAT);
            sample(mask,DXGI_FORMAT_R8_UNORM);
            sample(history.Get(),DXGI_FORMAT_R8_UNORM);
            auto* output=static_cast<ID3D12Resource*>(f.output);
            D3D12_UNORDERED_ACCESS_VIEW_DESC view{};
            view.Format=DXGI_FORMAT_R8G8B8A8_UNORM;
            view.ViewDimension=D3D12_UAV_DIMENSION_TEXTURE2D;
            device->CreateUnorderedAccessView(output,nullptr,&view,cpu);
            D3D12_RESOURCE_BARRIER ready{};
            ready.Type=D3D12_RESOURCE_BARRIER_TYPE_UAV;
            ready.UAV.pResource=output;
            list->ResourceBarrier(1,&ready);
            struct { UINT w,h,x,y; float dx,dy; UINT oldW,oldH; }
                grid{f.width,f.height,f.output_width,f.output_height,f.offset[0],f.offset[1],lastW,lastH};
            list->SetPipelineState(shader.Get());
            list->SetComputeRootSignature(root.Get());
            ID3D12DescriptorHeap* heaps[]={heap.Get()};
            list->SetDescriptorHeaps(1,heaps);
            list->SetComputeRoot32BitConstants(0,8,&grid,0);
            list->SetComputeRootDescriptorTable(1,gpu);
            list->Dispatch((f.output_width+7)/8,(f.output_height+7)/8,1);
        }
        lastW=lastH=0;
        if (!mask) return;
        D3D12_RESOURCE_BARRIER copy[2]{};
        copy[0].Type=copy[1].Type=D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        copy[0].Transition={mask,D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,computeRead,D3D12_RESOURCE_STATE_COPY_SOURCE};
        copy[1].Transition={history.Get(),D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,computeRead,D3D12_RESOURCE_STATE_COPY_DEST};
        list->ResourceBarrier(2,copy);
        D3D12_TEXTURE_COPY_LOCATION src{}, dst{};
        src.Type=dst.Type=D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        src.pResource=mask;
        dst.pResource=history.Get();
        list->CopyTextureRegion(&dst,0,0,0,&src,nullptr);
        for (auto& b : copy) std::swap(b.Transition.StateBefore,b.Transition.StateAfter);
        list->ResourceBarrier(2,copy);
        lastW=f.width;
        lastH=f.height;
    }
};
} // namespace forge
