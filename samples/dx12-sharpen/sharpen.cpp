#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <wrl/client.h>
#include <new>
#include "forge_renderer.h"
#include "sharpen_dxil.h"

namespace {
using Microsoft::WRL::ComPtr;

struct Parameters {
    UINT width, height;
    float inverse_width, inverse_height, strength;
    UINT mode;
    float shift[2], prior_shift[2];
    UINT has_mask;
};
static_assert(sizeof(Parameters) == 11 * sizeof(UINT));

struct Context {
    explicit Context(float gain) noexcept : strength(gain) {}
    float strength;
    UINT stride = 0;
    ComPtr<ID3D12Device> device;
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> pipeline;
    ComPtr<ID3D12DescriptorHeap> heap;

    bool prepare(ID3D12Device* candidate) {
        if (device) return candidate == device.Get();

        D3D12_FEATURE_DATA_SHADER_MODEL model{D3D_SHADER_MODEL_6_0};
        if (FAILED(candidate->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &model, sizeof(model))) ||
            model.HighestShaderModel < D3D_SHADER_MODEL_6_0) return false;
        D3D12_FEATURE_DATA_FORMAT_SUPPORT src{DXGI_FORMAT_B8G8R8A8_UNORM};
        D3D12_FEATURE_DATA_FORMAT_SUPPORT dst{DXGI_FORMAT_R8G8B8A8_UNORM};
        if (FAILED(candidate->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT, &src, sizeof(src))) ||
            !(src.Support1 & D3D12_FORMAT_SUPPORT1_SHADER_SAMPLE) ||
            FAILED(candidate->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT, &dst, sizeof(dst))) ||
            !(dst.Support2 & D3D12_FORMAT_SUPPORT2_UAV_TYPED_STORE)) return false;

        // DXC embeds the root signature in the shader. Only publish a complete
        // pipeline, so a failed initialisation leaves the context reusable.
        ComPtr<ID3D12RootSignature> signature;
        ComPtr<ID3D12PipelineState> state;
        ComPtr<ID3D12DescriptorHeap> descriptors;
        if (FAILED(candidate->CreateRootSignature(0, kSharpen, sizeof(kSharpen),
                                                   IID_PPV_ARGS(&signature)))) return false;
        D3D12_COMPUTE_PIPELINE_STATE_DESC pso{};
        pso.pRootSignature = signature.Get();
        pso.CS = {kSharpen, sizeof(kSharpen)};
        if (FAILED(candidate->CreateComputePipelineState(&pso, IID_PPV_ARGS(&state)))) return false;
        D3D12_DESCRIPTOR_HEAP_DESC desc{};
        desc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        desc.NumDescriptors = 6 * FORGE_DX12_SLOTS;
        desc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        if (FAILED(candidate->CreateDescriptorHeap(&desc, IID_PPV_ARGS(&descriptors)))) return false;
        stride = candidate->GetDescriptorHandleIncrementSize(desc.Type);
        root.Swap(signature);
        pipeline.Swap(state);
        heap.Swap(descriptors);
        device = candidate;
        return true;
    }
};

bool belongs_to(ID3D12DeviceChild* child, ID3D12Device* device) {
    ComPtr<ID3D12Device> owner;
    return SUCCEEDED(child->GetDevice(IID_PPV_ARGS(&owner))) && owner.Get() == device;
}

bool image(const D3D12_RESOURCE_DESC& desc, UINT width, UINT height) {
    return width && height && desc.Dimension == D3D12_RESOURCE_DIMENSION_TEXTURE2D &&
           desc.DepthOrArraySize == 1 && desc.SampleDesc.Count == 1 &&
           desc.Width == width && desc.Height == height;
}

bool can_sample_unorm(ID3D12Device* device, DXGI_FORMAT format) {
    if (format == DXGI_FORMAT_B8G8R8A8_UNORM || format == DXGI_FORMAT_B8G8R8A8_TYPELESS) return true;
    if (format != DXGI_FORMAT_B8G8R8A8_UNORM_SRGB) return false;
    // For a fully typed sRGB allocation the alternate UNORM view is optional.
    D3D12_FEATURE_DATA_D3D12_OPTIONS3 options{};
    return SUCCEEDED(device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS3, &options, sizeof(options))) &&
           options.CastingFullyTypedFormatSupported;
}

bool record(Context& ctx, const ForgeDx12Frame& f) {
    auto* device = static_cast<ID3D12Device*>(f.device);
    auto* cmd = static_cast<ID3D12GraphicsCommandList*>(f.commands);
    auto* src = static_cast<ID3D12Resource*>(f.colour);
    auto* dst = static_cast<ID3D12Resource*>(f.output);
    if (!device || !cmd || !src || !dst || src == dst ||
        (ctx.device && ctx.device.Get() != device) ||
        cmd->GetType() != D3D12_COMMAND_LIST_TYPE_DIRECT ||
        !belongs_to(cmd, device) || !belongs_to(src, device) || !belongs_to(dst, device)) return false;
    const auto input = src->GetDesc();
    const auto output = dst->GetDesc();
    if (!image(input, f.width, f.height) || !image(output, f.output_width, f.output_height) ||
        !can_sample_unorm(device, input.Format) ||
        (input.Flags & D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE) ||
        (output.Format != DXGI_FORMAT_R8G8B8A8_UNORM && output.Format != DXGI_FORMAT_R8G8B8A8_TYPELESS) ||
        !(output.Flags & D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS) ||
        !(output.Flags & D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET) || !ctx.prepare(device)) return false;

    const auto* temporal = f.version == 2 ? reinterpret_cast<const ForgeDx12Reconstruction*>(&f) : nullptr;
    if (temporal && (!(f.flags & FORGE_DX12_RECONSTRUCT) || !f.motion || !temporal->history ||
                     !temporal->prior_depth || f.width != f.scene_width || f.height != f.scene_height))
        return false;
    auto* mask = static_cast<ID3D12Resource*>(forge_dx12_reactive_mask(&f));
    if (f.flags & FORGE_DX12_REACTIVE) {
        if (!mask || !belongs_to(mask, device)) return false;
        const auto desc = mask->GetDesc();
        if (!image(desc, f.width, f.height) || (desc.Flags & D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE) ||
            (desc.Format != DXGI_FORMAT_R8_UNORM && desc.Format != DXGI_FORMAT_R8_TYPELESS)) return false;
    }
    // Each fenced frame slot owns its descriptor table. Legal placeholders
    // keep the shared shader's unused history bindings valid in version 1.
    auto cpu = ctx.heap->GetCPUDescriptorHandleForHeapStart();
    auto gpu = ctx.heap->GetGPUDescriptorHandleForHeapStart();
    const UINT offset = 6 * f.slot * ctx.stride;
    cpu.ptr += offset;
    gpu.ptr += offset;
    D3D12_SHADER_RESOURCE_VIEW_DESC srv{};
    srv.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    srv.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    srv.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    srv.Texture2D.MipLevels = 1;
    device->CreateShaderResourceView(src, &srv, cpu);
    cpu.ptr += ctx.stride;
    auto sampled = [&](void* image, DXGI_FORMAT format) {
        srv.Format = temporal ? format : DXGI_FORMAT_B8G8R8A8_UNORM;
        device->CreateShaderResourceView(temporal ? static_cast<ID3D12Resource*>(image) : src, &srv, cpu);
        cpu.ptr += ctx.stride;
    };
    sampled(f.motion, DXGI_FORMAT_R16G16B16A16_FLOAT);
    sampled(temporal ? temporal->history : nullptr, DXGI_FORMAT_R8G8B8A8_UNORM);
    sampled(temporal ? temporal->prior_depth : nullptr, DXGI_FORMAT_R32_FLOAT);
    sampled(mask, DXGI_FORMAT_R8_UNORM);
    D3D12_UNORDERED_ACCESS_VIEW_DESC uav{};
    uav.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    uav.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
    device->CreateUnorderedAccessView(dst, nullptr, &uav, cpu);

    Parameters params{f.output_width, f.output_height,
                      1.f / f.output_width, 1.f / f.output_height, ctx.strength, 0, {}, {}, mask ? 1u : 0u};
    if (temporal) {
        params.mode = f.previous ? 2 : 1;
        for (int i = 0; i < 2; ++i) {
            params.shift[i] = f.offset[i];
            params.prior_shift[i] = temporal->prior_offset[i];
        }
    }
    D3D12_RESOURCE_BARRIER barrier{};
    barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    barrier.Transition = {dst, 0, D3D12_RESOURCE_STATE_RENDER_TARGET,
                         D3D12_RESOURCE_STATE_UNORDERED_ACCESS};
    cmd->ResourceBarrier(1, &barrier);
    auto* heap = ctx.heap.Get();
    cmd->SetDescriptorHeaps(1, &heap);
    cmd->SetComputeRootSignature(ctx.root.Get());
    cmd->SetPipelineState(ctx.pipeline.Get());
    cmd->SetComputeRootDescriptorTable(0, gpu);
    cmd->SetComputeRoot32BitConstants(1, 11, &params, 0);
    cmd->Dispatch((params.width + 7) / 8, (params.height + 7) / 8, 1);
    barrier.Transition.StateBefore = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
    barrier.Transition.StateAfter = D3D12_RESOURCE_STATE_RENDER_TARGET;
    cmd->ResourceBarrier(1, &barrier);
    return true;
}
} // namespace

extern "C" __declspec(dllexport) void* __cdecl forge_sharpen_create(float strength) noexcept {
    if (!(strength >= 0.f && strength <= 1.f)) return nullptr;
    return new (std::nothrow) Context(strength);
}

extern "C" __declspec(dllexport) int32_t __cdecl forge_sharpen_record(
    void* context, const ForgeDx12Frame* frame) noexcept {
    if (!context || !frame ||
        !((frame->version == 1 && frame->size == sizeof(ForgeDx12Frame)) ||
          (frame->version == 2 && frame->size == sizeof(ForgeDx12Reconstruction) +
              ((frame->flags & FORGE_DX12_REACTIVE) ? sizeof(void*) : 0))) ||
        frame->slot >= FORGE_DX12_SLOTS) return 0;
    try {
        return record(*static_cast<Context*>(context), *frame) ? 1 : 0;
    } catch (...) {
        return 0;
    }
}

extern "C" __declspec(dllexport) void __cdecl forge_sharpen_destroy(void* context) noexcept {
    delete static_cast<Context*>(context);
}
