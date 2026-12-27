#pragma once
#include "uncover_cs.h"

namespace forge {
using Microsoft::WRL::ComPtr;

// Use two R8 images at output resolution to reproject a bounded coverage
// history without jitter. The direct queue orders all accesses. Descriptors
// are private to each fenced slot, even when the input raster changes.
struct UncoveredPixels {
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> shader;
    ComPtr<ID3D12DescriptorHeap> heap;
    static constexpr UINT descriptors=6, lifetime=12;
    ComPtr<ID3D12Resource> history[2];
    UINT stride=0, index=0, remaining=0;
    float priorX=0, priorY=0;

    void prepare(ID3D12Device* device) {
        D3D12_FEATURE_DATA_FORMAT_SUPPORT format{DXGI_FORMAT_R8G8B8A8_UNORM};
        if (FAILED(device->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT,&format,sizeof(format))) ||
            !(format.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_LOAD)) return;
        format.Format=DXGI_FORMAT_R8_UNORM;
        if (FAILED(device->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT,&format,sizeof(format))) ||
            !(format.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_STORE)) return;
        if (FAILED(device->CreateRootSignature(0,kUncover,sizeof(kUncover),IID_PPV_ARGS(&root)))) return;
        D3D12_COMPUTE_PIPELINE_STATE_DESC pipeline{};
        pipeline.pRootSignature=root.Get();
        pipeline.CS={kUncover,sizeof(kUncover)};
        if (FAILED(device->CreateComputePipelineState(&pipeline,IID_PPV_ARGS(&shader)))) return;
        D3D12_DESCRIPTOR_HEAP_DESC desc{};
        desc.Type=D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        desc.NumDescriptors=descriptors*FORGE_DX12_SLOTS;
        desc.Flags=D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        stride=device->GetDescriptorHandleIncrementSize(desc.Type);
        device->CreateDescriptorHeap(&desc,IID_PPV_ARGS(&heap));
    }

    void record(const ForgeDx12Frame& f, ID3D12Resource* mask, bool reset) {
        if (reset) remaining=0;
        if (!heap || (!mask && !remaining)) return;
        auto* device=static_cast<ID3D12Device*>(f.device);
        auto* list=static_cast<ID3D12GraphicsCommandList*>(f.commands);
        constexpr auto computeRead=D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        if (!history[1]) {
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
            desc.Flags=D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
            for (auto& plane : history)
                if (!plane && FAILED(device->CreateCommittedResource(&props,D3D12_HEAP_FLAG_NONE,&desc,
                    computeRead,nullptr,IID_PPV_ARGS(&plane)))) return;
        }
        {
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
            sample(f.colour,DXGI_FORMAT_B8G8R8A8_UNORM);
            sample(f.motion,DXGI_FORMAT_R16G16B16A16_FLOAT);
            sample(mask,DXGI_FORMAT_R8_UNORM);
            sample(remaining ? history[index].Get() : nullptr,DXGI_FORMAT_R8_UNORM);
            auto* output=static_cast<ID3D12Resource*>(f.output);
            D3D12_UNORDERED_ACCESS_VIEW_DESC view{};
            view.Format=DXGI_FORMAT_R8G8B8A8_UNORM;
            view.ViewDimension=D3D12_UAV_DIMENSION_TEXTURE2D;
            device->CreateUnorderedAccessView(output,nullptr,&view,cpu);
            auto* next=history[index^1].Get();
            cpu.ptr+=stride;
            view.Format=DXGI_FORMAT_R8_UNORM;
            device->CreateUnorderedAccessView(next,nullptr,&view,cpu);
            D3D12_RESOURCE_BARRIER transition{};
            transition.Type=D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            transition.Transition={next,D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,computeRead,
                D3D12_RESOURCE_STATE_UNORDERED_ACCESS};
            list->ResourceBarrier(1,&transition);
            D3D12_RESOURCE_BARRIER ready{};
            ready.Type=D3D12_RESOURCE_BARRIER_TYPE_UAV;
            ready.UAV.pResource=output;
            list->ResourceBarrier(1,&ready);
            struct { UINT w,h,x,y; float dx,dy,oldX,oldY; UINT frames; }
                grid{f.width,f.height,f.output_width,f.output_height,f.offset[0],f.offset[1],priorX,priorY,lifetime};
            list->SetPipelineState(shader.Get());
            list->SetComputeRootSignature(root.Get());
            ID3D12DescriptorHeap* heaps[]={heap.Get()};
            list->SetDescriptorHeaps(1,heaps);
            list->SetComputeRoot32BitConstants(0,9,&grid,0);
            list->SetComputeRootDescriptorTable(1,gpu);
            list->Dispatch((f.output_width+7)/8,(f.output_height+7)/8,1);
            std::swap(transition.Transition.StateBefore,transition.Transition.StateAfter);
            list->ResourceBarrier(1,&transition);
        }
        remaining=mask ? lifetime : remaining-1;
        index^=1;
        priorX=f.offset[0]*float(f.output_width)/float(f.width);
        priorY=f.offset[1]*float(f.output_height)/float(f.height);
    }
};
} // namespace forge
