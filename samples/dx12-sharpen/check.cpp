#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <limits>
#include "forge_renderer.h"

extern "C" __declspec(dllimport) void* __cdecl forge_sharpen_create(float);
extern "C" __declspec(dllimport) int32_t __cdecl forge_sharpen_record(void*, const ForgeDx12Frame*);
extern "C" __declspec(dllimport) void __cdecl forge_sharpen_destroy(void*);

using Microsoft::WRL::ComPtr;
#define CHECK(test) do { if (!(test)) { std::fprintf(stderr,"Check failed at %d: %s\n", __LINE__, #test); std::exit(1); } } while (0)
#define GPU(call) CHECK(SUCCEEDED(call))

static constexpr UINT pitch = D3D12_TEXTURE_DATA_PITCH_ALIGNMENT;
static constexpr UINT width = 7, height = 3;
static constexpr BYTE tones[width] = {35,35,46,99,170,182,182};

ComPtr<ID3D12Resource> resource(ID3D12Device* device, D3D12_HEAP_TYPE type, UINT w, UINT h,
                               DXGI_FORMAT format, D3D12_RESOURCE_STATES state,
                               D3D12_RESOURCE_FLAGS flags = D3D12_RESOURCE_FLAG_NONE) {
    const bool buffer = format == DXGI_FORMAT_UNKNOWN;
    D3D12_HEAP_PROPERTIES heap{};
    heap.Type = type;
    heap.CreationNodeMask = heap.VisibleNodeMask = 1;
    D3D12_RESOURCE_DESC desc{};
    desc.Dimension = buffer ? D3D12_RESOURCE_DIMENSION_BUFFER : D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    desc.Width = buffer ? pitch * h : w;
    desc.Height = buffer ? 1 : h;
    desc.DepthOrArraySize = desc.MipLevels = 1;
    desc.Format = format;
    desc.SampleDesc.Count = 1;
    desc.Layout = buffer ? D3D12_TEXTURE_LAYOUT_ROW_MAJOR : D3D12_TEXTURE_LAYOUT_UNKNOWN;
    desc.Flags = flags;
    ComPtr<ID3D12Resource> result;
    GPU(device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, nullptr,
                                        IID_PPV_ARGS(&result)));
    return result;
}

void run(ID3D12Device* device, ID3D12Device* other, UINT w, UINT h, float strength) {
    CHECK(w * 4 <= pitch);
    auto upload = resource(device, D3D12_HEAP_TYPE_UPLOAD, width, height, DXGI_FORMAT_UNKNOWN,
                           D3D12_RESOURCE_STATE_GENERIC_READ);
    auto readback = resource(device, D3D12_HEAP_TYPE_READBACK, w, h, DXGI_FORMAT_UNKNOWN,
                             D3D12_RESOURCE_STATE_COPY_DEST);
    auto src = resource(device, D3D12_HEAP_TYPE_DEFAULT, width, height, DXGI_FORMAT_B8G8R8A8_UNORM,
                        D3D12_RESOURCE_STATE_COPY_DEST);
    auto dst = resource(device, D3D12_HEAP_TYPE_DEFAULT, w, h, DXGI_FORMAT_R8G8B8A8_UNORM,
                        D3D12_RESOURCE_STATE_RENDER_TARGET,
                        D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
    BYTE* bytes = nullptr;
    D3D12_RANGE empty{};
    GPU(upload->Map(0, &empty, reinterpret_cast<void**>(&bytes)));
    for (UINT y = 0; y < height; ++y) {
        for (UINT x = 0; x < width; ++x) {
            auto* p = bytes + y * pitch + 4 * x;
            p[0] = 17;
            p[1] = tones[x];
            p[2] = tones[x] + 30;
            p[3] = static_cast<BYTE>(25 + y * 100);
        }
    }
    upload->Unmap(0, nullptr);

    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> cmd;
    D3D12_COMMAND_QUEUE_DESC q{};
    GPU(device->CreateCommandQueue(&q, IID_PPV_ARGS(&queue)));
    GPU(device->CreateCommandAllocator(q.Type, IID_PPV_ARGS(&allocator)));
    GPU(device->CreateCommandList(0, q.Type, allocator.Get(), nullptr, IID_PPV_ARGS(&cmd)));
    D3D12_TEXTURE_COPY_LOCATION memory{}, surface{};
    memory.pResource = upload.Get();
    memory.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
    memory.PlacedFootprint.Footprint = {src->GetDesc().Format, width, height, 1, pitch};
    surface.pResource = src.Get();
    cmd->CopyTextureRegion(&surface, 0, 0, 0, &memory, nullptr);
    D3D12_RESOURCE_BARRIER barrier{};
    barrier.Transition = {src.Get(), 0, D3D12_RESOURCE_STATE_COPY_DEST,
        D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE};
    cmd->ResourceBarrier(1, &barrier);

    ForgeDx12Frame f{};
    f.size = sizeof(f);
    f.device = device;
    f.commands = cmd.Get();
    f.colour = src.Get();
    f.output = dst.Get();
    f.scene_width = f.width = width;
    f.scene_height = f.height = height;
    f.output_width = w;
    f.output_height = h;
    void* ctx = forge_sharpen_create(strength);
    CHECK(ctx && !forge_sharpen_record(nullptr, &f) && !forge_sharpen_record(ctx, nullptr));
    CHECK(!forge_sharpen_record(ctx, &f)); // Unsupported ABI.
    f.version = 1;
    f.size--;
    CHECK(!forge_sharpen_record(ctx, &f));
    f.size++;
    f.slot = FORGE_DX12_SLOTS;
    CHECK(!forge_sharpen_record(ctx, &f));
    f.slot = 0;
    f.width++;
    CHECK(!forge_sharpen_record(ctx, &f));
    f.width--;
    f.colour = dst.Get();
    CHECK(!forge_sharpen_record(ctx, &f));
    auto incompatible = resource(device, D3D12_HEAP_TYPE_DEFAULT, width, height,
                                 DXGI_FORMAT_R8G8B8A8_UNORM, D3D12_RESOURCE_STATE_COMMON);
    f.colour = incompatible.Get();
    CHECK(!forge_sharpen_record(ctx, &f));
    f.colour = src.Get();
    ComPtr<ID3D12CommandAllocator> copy_allocator;
    ComPtr<ID3D12GraphicsCommandList> copy;
    GPU(device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COPY, IID_PPV_ARGS(&copy_allocator)));
    GPU(device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COPY, copy_allocator.Get(), nullptr,
                                  IID_PPV_ARGS(&copy)));
    f.commands = copy.Get();
    CHECK(!forge_sharpen_record(ctx, &f));
    GPU(copy->Close());
    f.commands = cmd.Get();
    for (; f.slot < FORGE_DX12_SLOTS; ++f.slot) CHECK(forge_sharpen_record(ctx, &f) == 1);
    f.slot = 0;
    f.device = other;
    CHECK(!forge_sharpen_record(ctx, &f));

    barrier.Transition = {dst.Get(), 0, D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_COPY_SOURCE};
    cmd->ResourceBarrier(1, &barrier);
    memory.pResource = readback.Get();
    memory.PlacedFootprint.Footprint = {dst->GetDesc().Format, w, h, 1, pitch};
    surface.pResource = dst.Get();
    cmd->CopyTextureRegion(&memory, 0, 0, 0, &surface, nullptr);
    GPU(cmd->Close());
    ID3D12CommandList* lists[] = { cmd.Get() };
    queue->ExecuteCommandLists(1, lists);
    ComPtr<ID3D12Fence> done;
    GPU(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&done)));
    GPU(queue->Signal(done.Get(), 1));
    GPU(done->SetEventOnCompletion(1, nullptr));
    GPU(device->GetDeviceRemovedReason());
    forge_sharpen_destroy(ctx);

    GPU(readback->Map(0, nullptr, reinterpret_cast<void**>(&bytes)));
    UINT changes = 0;
    for (UINT y = 0; y < h; ++y) {
        for (UINT x = 0; x < w; ++x) {
            const auto* p = bytes + y * pitch + x * 4;
            const double sx = std::clamp((x + .5) * width / w - .5, 0., double(width - 1));
            const double sy = std::clamp((y + .5) * height / h - .5, 0., double(height - 1));
            const UINT i = static_cast<UINT>(sx);
            const double bilinear = tones[i] + (sx - i) * (tones[std::min(i + 1, width - 1)] - tones[i]);
            const double delta = std::abs(p[1] - bilinear);
            CHECK(p[2] == 17 && std::abs(p[0] - p[1] - 30) <= 1);
            CHECK(std::abs(p[3] - (25. + 100. * sy)) <= 1.);
            CHECK(p[1] >= tones[0] && p[1] <= tones[width-1]);
            CHECK(delta <= (strength == 0 ? 1. : 13.));
            if (delta > 1.) ++changes;
        }
    }
    CHECK(strength == 0 || changes > 0);
    readback->Unmap(0, &empty);
    std::printf("WARP %ux%u -> %ux%u, strength %.2f, %u sharpened pixels\n", width,height,w,h,strength,changes);
}

int main() {
    CHECK(!forge_sharpen_create(-.01f) && !forge_sharpen_create(1.01f));
    CHECK(!forge_sharpen_create(std::numeric_limits<float>::quiet_NaN()));
    forge_sharpen_destroy(nullptr);
    ComPtr<IDXGIFactory4> factory;
    ComPtr<IDXGIAdapter> warp;
    ComPtr<ID3D12Device> device, other;
    GPU(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)));
    GPU(factory->EnumWarpAdapter(IID_PPV_ARGS(&warp)));
    GPU(D3D12CreateDevice(warp.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device)));
    if (FAILED(D3D12CreateDevice(nullptr, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&other))) ||
        other.Get() == device.Get()) other.Reset();
    std::puts(other ? "Checking alternate device rejection" : "No second adapter, checking null device");
    run(device.Get(), other.Get(), width, height, 1);
    run(device.Get(), other.Get(), 19, 11, 0);
    run(device.Get(), other.Get(), 19, 11, 1);
}
