// Optional, independently built backend. Only this library links against NGX.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <wrl/client.h>
#include <atomic>
#include <memory>
#include <string>
#include <nvsdk_ngx_helpers.h>
#include "forge_renderer.h"
#include "forge_reconstruction.h"

using Microsoft::WRL::ComPtr;
#define EXPORT extern "C" __declspec(dllexport)

namespace {
using forge::Config;
using forge::State;

constexpr NVSDK_NGX_PerfQuality_Value modes[] = {
    NVSDK_NGX_PerfQuality_Value_DLAA, NVSDK_NGX_PerfQuality_Value_MaxQuality,
    NVSDK_NGX_PerfQuality_Value_Balanced, NVSDK_NGX_PerfQuality_Value_MaxPerf,
    NVSDK_NGX_PerfQuality_Value_UltraPerformance
};
// NGX shutdown is device-wide. There is one live owner across all views.
std::atomic_flag occupied = ATOMIC_FLAG_INIT;

struct Feature {
    State state{};
    ID3D12Device* device = nullptr;
    NVSDK_NGX_Parameter* params = nullptr;
    NVSDK_NGX_Handle* handle = nullptr;
    bool reversed = false;
    uint32_t width = 0, height = 0;
    unsigned maxW = 0, maxH = 0, minW = 0, minH = 0;
    uint64_t previous = 0;

    ~Feature() {
        if (handle) NVSDK_NGX_D3D12_ReleaseFeature(handle);
        if (params) NVSDK_NGX_D3D12_DestroyParameters(params);
    }

    bool ok(uint32_t stage, NVSDK_NGX_Result result) {
        state.stage = stage;
        state.result = static_cast<uint32_t>(result);
        return NVSDK_NGX_SUCCEED(result);
    }
    bool check(HRESULT hr) {
        if (SUCCEEDED(hr)) return true;
        state.stage = 5;
        state.result = static_cast<uint32_t>(hr);
        return false;
    }

    bool prepare(const Config& cfg, ID3D12Device* d) {
        device = d;
        if (!ok(2, NVSDK_NGX_D3D12_GetCapabilityParameters(&params))) return false;
        int available = 0;
        if (!ok(3, NVSDK_NGX_Parameter_GetI(params, NVSDK_NGX_Parameter_SuperSampling_Available, &available)))
            return false;
        if (!available) {
            int reason = 0;
            NVSDK_NGX_Parameter_GetI(params, NVSDK_NGX_Parameter_SuperSampling_FeatureInitResult, &reason);
            state.result = static_cast<uint32_t>(reason);
            return false;
        }
        width = cfg.width;
        height = cfg.height;
        reversed = cfg.reversed != 0;
        float sharpness = 0;
        const auto mode = modes[cfg.mode];
        if (!ok(4, NGX_DLSS_GET_OPTIMAL_SETTINGS(params, width, height, mode,
                &state.width, &state.height, &maxW, &maxH, &minW, &minH, &sharpness))) return false;
        if (!state.width || !state.height || state.width > width || state.height > height ||
            (cfg.mode == 0 && (state.width != width || state.height != height))) return false;

        // Keep DLAA native. Older runtimes and unsupported combinations
        // supply no range or one fixed pair. Always create at NGX's optimum.
        if (cfg.mode == 0 || !minW || !minH || minW > state.width || minH > state.height ||
            maxW < state.width || maxH < state.height || maxW > width || maxH > height) {
            minW = maxW = state.width;
            minH = maxH = state.height;
        }

        // Finish creation on an independent queue before the first scene.
        // No waiting, allocation of command lists or submission in the recorder.
        D3D12_COMMAND_QUEUE_DESC desc{};
        desc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        ComPtr<ID3D12CommandQueue> queue;
        ComPtr<ID3D12CommandAllocator> allocator;
        ComPtr<ID3D12GraphicsCommandList> list;
        ComPtr<ID3D12Fence> fence;
        if (!check(d->CreateCommandQueue(&desc, IID_PPV_ARGS(&queue))) ||
            !check(d->CreateCommandAllocator(desc.Type, IID_PPV_ARGS(&allocator))) ||
            !check(d->CreateCommandList(0, desc.Type, allocator.Get(), nullptr, IID_PPV_ARGS(&list))) ||
            !check(d->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)))) return false;
        NVSDK_NGX_DLSS_Create_Params creation{};
        creation.Feature.InWidth = state.width;
        creation.Feature.InHeight = state.height;
        creation.Feature.InTargetWidth = width;
        creation.Feature.InTargetHeight = height;
        creation.Feature.InPerfQualityValue = mode;
        creation.InFeatureCreateFlags = NVSDK_NGX_DLSS_Feature_Flags_MVLowRes |
            NVSDK_NGX_DLSS_Feature_Flags_MVJittered | NVSDK_NGX_DLSS_Feature_Flags_AutoExposure;
        if (reversed) creation.InFeatureCreateFlags |= NVSDK_NGX_DLSS_Feature_Flags_DepthInverted;
        if (!ok(6, NGX_D3D12_CREATE_DLSS_EXT(list.Get(), 1, 1, &handle, params, &creation)) ||
            !check(list->Close())) return false;
        ID3D12CommandList* commands[] = { list.Get() };
        queue->ExecuteCommandLists(1, commands);
        return check(queue->Signal(fence.Get(), 1)) && check(fence->SetEventOnCompletion(1, nullptr))
            && check(d->GetDeviceRemovedReason());
    }

    bool record(const ForgeDx12Frame& f) {
        const bool compatible = f.version == 4 ?
            f.width >= minW && f.width <= maxW && f.height >= minH && f.height <= maxH :
            f.version == 2 && f.width == state.width && f.height == state.height;
        if (!compatible || f.size < sizeof(ForgeDx12Reconstruction) ||
            !(f.flags & FORGE_DX12_RECONSTRUCT) || !f.motion || device != f.device ||
            ((f.flags & FORGE_DX12_REVERSED) != 0) != reversed ||
            f.output_width != width || f.output_height != height) {
            state.stage = 7;
            state.result = 0;
            previous = 0;
            return false;
        }
        auto* list = static_cast<ID3D12GraphicsCommandList*>(f.commands);
        NVSDK_NGX_D3D12_DLSS_Eval_Params eval{};
        eval.Feature.pInColor = static_cast<ID3D12Resource*>(f.colour);
        eval.Feature.pInOutput = static_cast<ID3D12Resource*>(f.output);
        eval.pInDepth = static_cast<ID3D12Resource*>(f.depth);
        eval.pInMotionVectors = static_cast<ID3D12Resource*>(f.motion);
        eval.InRenderSubrectDimensions = { f.width, f.height };
        eval.InJitterOffsetX = f.offset[0];
        eval.InJitterOffsetY = f.offset[1];
        eval.InMVScaleX = eval.InMVScaleY = 1.f;
        eval.InReset = !previous || previous != f.previous;

        constexpr auto read = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        constexpr auto all = read | D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
        D3D12_RESOURCE_BARRIER barriers[4]{};
        auto transition = [&](int i, ID3D12Resource* resource, D3D12_RESOURCE_STATES before,
                              D3D12_RESOURCE_STATES after) {
            barriers[i].Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            barriers[i].Transition = { resource, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, before, after };
        };
        transition(0, eval.Feature.pInColor, all, read);
        transition(1, eval.pInDepth, all, read);
        transition(2, eval.pInMotionVectors, all, read);
        transition(3, eval.Feature.pInOutput, D3D12_RESOURCE_STATE_RENDER_TARGET,
                   D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        list->ResourceBarrier(4, barriers);
        if (!ok(8, NGX_D3D12_EVALUATE_DLSS_EXT(list, handle, params, &eval))) {
            previous = 0;
            return false; // Forge discards the entire list.
        }
        for (auto& b : barriers) std::swap(b.Transition.StateBefore, b.Transition.StateAfter);
        list->ResourceBarrier(4, barriers);
        previous = f.current;
        ++state.evaluations;
        if (eval.InReset) ++state.resets;
        return true;
    }
};

// The device and runtime live across quality or size changes. Build a new
// feature before releasing the old one so the host can recover on failure.
struct Session {
    ComPtr<ID3D12Device> device;
    std::wstring directory;
    const wchar_t* path = nullptr;
    NVSDK_NGX_FeatureCommonInfo common{};
    bool initialized = false;
    std::unique_ptr<Feature> feature;

    bool configure(Config& cfg) {
        auto next = std::make_unique<Feature>();
        bool active = next->prepare(cfg, device.Get());
        cfg.state = next->state;
        if (active) feature = std::move(next);
        return active;
    }

    bool prepare(Config& cfg, ID3D12Device* d) {
        device = d;
        directory = cfg.directory;
        path = directory.c_str();
        common.PathListInfo = { &path, 1 };
        auto result = NVSDK_NGX_D3D12_Init_with_ProjectID(cfg.project,
            NVSDK_NGX_ENGINE_TYPE_CUSTOM, "Forge 0.4", cfg.cache, d, &common);
        cfg.state.stage = 1;
        cfg.state.result = static_cast<uint32_t>(result);
        initialized = NVSDK_NGX_SUCCEED(result);
        return initialized && configure(cfg);
    }

    ~Session() {
        feature.reset();
        if (initialized) NVSDK_NGX_D3D12_Shutdown1(device.Get());
    }
};
}

EXPORT void forge_dlss_prepare(void* context, void* device) noexcept {
    auto* cfg = static_cast<Config*>(context);
    if (!cfg || cfg->size != sizeof(Config) || cfg->mode >= std::size(modes) ||
        !device || !cfg->directory || !cfg->cache || !cfg->project) return;
    if (occupied.test_and_set()) { cfg->state.stage = 9; return; }
    try {
        auto session = std::make_unique<Session>();
        bool active = session->prepare(*cfg, static_cast<ID3D12Device*>(device));
        if (active) {
            cfg->session = session.release();
            return;
        }
    } catch (...) { cfg->state.stage = 10; }
    occupied.clear();
}

// Only between frames, after draining the native pass queue.
EXPORT int32_t forge_dlss_configure(Config* cfg) noexcept {
    if (!cfg || cfg->size != sizeof(Config) || cfg->mode >= std::size(modes) || !cfg->session) return 0;
    try { return static_cast<Session*>(cfg->session)->configure(*cfg); }
    catch (...) { cfg->state.stage = 10; return 0; }
}
EXPORT int32_t forge_dlss_record(void* context, const ForgeDx12Frame* frame) noexcept {
    try { return context && frame && static_cast<Session*>(context)->feature->record(*frame); }
    catch (...) { return 0; }
}
// Optional ABI extension. Query only between frames on the controller thread.
EXPORT void forge_dlss_range(void* context, uint32_t dimensions[6]) noexcept {
    const auto& f = *static_cast<Session*>(context)->feature;
    dimensions[0] = f.minW;
    dimensions[1] = f.minH;
    dimensions[2] = f.state.width;
    dimensions[3] = f.state.height;
    dimensions[4] = f.maxW;
    dimensions[5] = f.maxH;
}
EXPORT void forge_dlss_state(void* context, State* state) noexcept {
    *state = static_cast<Session*>(context)->feature->state;
}
EXPORT void forge_dlss_close(void* context) noexcept {
    delete static_cast<Session*>(context);
    occupied.clear();
}
