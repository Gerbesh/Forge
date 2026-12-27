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
#ifdef FORGE_RAY_RECONSTRUCTION
#include <nvsdk_ngx_helpers_dlssd_d3d.h>
#endif
#include "forge_renderer.h"
#include "forge_reconstruction.h"
#include "../reconstruction/uncover.h"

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
    forge::UncoveredPixels uncovered;
    State state{};
    ID3D12Device* device = nullptr;
    NVSDK_NGX_Parameter* params = nullptr;
    NVSDK_NGX_Handle* handle = nullptr;
    bool reversed = false;
    bool guided = false;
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
        uncovered.prepare(device);
        if (!ok(2, NVSDK_NGX_D3D12_GetCapabilityParameters(&params))) return false;
        auto capability = NVSDK_NGX_Parameter_SuperSampling_Available;
        auto failure = NVSDK_NGX_Parameter_SuperSampling_FeatureInitResult;
        auto optimal = NGX_DLSS_GET_OPTIMAL_SETTINGS;
#ifdef FORGE_RAY_RECONSTRUCTION
        if (guided) {
            capability = NVSDK_NGX_Parameter_SuperSamplingDenoising_Available;
            failure = NVSDK_NGX_Parameter_SuperSamplingDenoising_FeatureInitResult;
            optimal = NGX_DLSSD_GET_OPTIMAL_SETTINGS;
        }
#endif
        int available = 0;
        if (!ok(3, NVSDK_NGX_Parameter_GetI(params, capability, &available)))
            return false;
        if (!available) {
            int reason = 0;
            NVSDK_NGX_Parameter_GetI(params, failure, &reason);
            state.result = static_cast<uint32_t>(reason);
            return false;
        }
        width = cfg.width;
        height = cfg.height;
        reversed = cfg.reversed != 0;
        float sharpness = 0;
        const auto mode = modes[cfg.mode];
        if (!ok(4, optimal(params, width, height, mode,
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
#ifdef FORGE_RAY_RECONSTRUCTION
        if (guided) {
            NVSDK_NGX_DLSSD_Create_Params ray{};
            ray.InWidth = state.width;
            ray.InHeight = state.height;
            ray.InTargetWidth = width;
            ray.InTargetHeight = height;
            ray.InPerfQualityValue = mode;
            ray.InFeatureCreateFlags = creation.InFeatureCreateFlags & ~NVSDK_NGX_DLSS_Feature_Flags_AutoExposure;
            ray.InDenoiseMode = NVSDK_NGX_DLSS_Denoise_Mode_DLUnified;
            ray.InRoughnessMode = NVSDK_NGX_DLSS_Roughness_Mode_Packed;
            ray.InUseHWDepth = NVSDK_NGX_DLSS_Depth_Type_HW;
            if (!ok(6, NGX_D3D12_CREATE_DLSSD_EXT(list.Get(), 1, 1, &handle, params, &ray))) return false;
        } else
#endif
        if (!ok(6, NGX_D3D12_CREATE_DLSS_EXT(list.Get(), 1, 1, &handle, params, &creation))) return false;
        if (!check(list->Close())) return false;
        ID3D12CommandList* commands[] = { list.Get() };
        queue->ExecuteCommandLists(1, commands);
        return check(queue->Signal(fence.Get(), 1)) && check(fence->SetEventOnCompletion(1, nullptr))
            && check(d->GetDeviceRemovedReason());
    }

    bool record(const ForgeDx12Frame& f) {
        // v6/v2 recorders keep their original, fixed raster contract.
        const bool inRange = f.width >= minW && f.width <= maxW && f.height >= minH && f.height <= maxH;
        const bool optimal = f.width == state.width && f.height == state.height;
        const bool compatible = guided ?
            f.size >= sizeof(ForgeDx12Guided) && (f.version == 9 ? inRange : f.version == 6 && optimal) :
            f.version == 4 ? inRange : f.version == 2 && optimal;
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
        eval.pInBiasCurrentColorMask = static_cast<ID3D12Resource*>(forge_dx12_reactive_mask(&f));
        eval.pInMotionVectors = static_cast<ID3D12Resource*>(f.motion);
        eval.InRenderSubrectDimensions = { f.width, f.height };
        eval.InJitterOffsetX = f.offset[0];
        eval.InJitterOffsetY = f.offset[1];
        eval.InMVScaleX = eval.InMVScaleY = 1.f;
        eval.InReset = !previous || previous != f.previous;

        constexpr auto read = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        constexpr auto all = read | D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
        D3D12_RESOURCE_BARRIER barriers[9]{};
        UINT count = 4;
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
        if (eval.pInBiasCurrentColorMask) transition(count++, eval.pInBiasCurrentColorMask, all, read);
        NVSDK_NGX_Result result;
#ifdef FORGE_RAY_RECONSTRUCTION
        if (guided) {
            auto& g = reinterpret_cast<const ForgeDx12Guided&>(f);
            NVSDK_NGX_D3D12_DLSSD_Eval_Params ray{};
            ray.pInColor = eval.Feature.pInColor;
            ray.pInOutput = eval.Feature.pInOutput;
            ray.pInDepth = eval.pInDepth;
            ray.pInMotionVectors = eval.pInMotionVectors;
            ray.pInBiasCurrentColorMask = eval.pInBiasCurrentColorMask;
            ray.InRenderSubrectDimensions = eval.InRenderSubrectDimensions;
            ray.InJitterOffsetX = eval.InJitterOffsetX;
            ray.InJitterOffsetY = eval.InJitterOffsetY;
            ray.InMVScaleX = ray.InMVScaleY = 1.f;
            ray.InReset = eval.InReset;
            ray.pInDiffuseAlbedo = static_cast<ID3D12Resource*>(g.diffuse);
            ray.pInSpecularAlbedo = static_cast<ID3D12Resource*>(g.specular);
            ray.pInNormals = static_cast<ID3D12Resource*>(g.normal_roughness);
            ray.pInSpecularHitDistance = static_cast<ID3D12Resource*>(g.hit_distance);
            ray.pInWorldToViewMatrix = const_cast<float*>(g.world_to_view);
            ray.pInViewToClipMatrix = const_cast<float*>(g.view_to_clip);
            transition(count++, ray.pInDiffuseAlbedo, all, read);
            transition(count++, ray.pInSpecularAlbedo, all, read);
            transition(count++, ray.pInNormals, all, read);
            transition(count++, ray.pInSpecularHitDistance, all, read);
            list->ResourceBarrier(count, barriers);
            result = NGX_D3D12_EVALUATE_DLSSD_EXT(list, handle, params, &ray);
        } else
#endif
        {
            list->ResourceBarrier(count, barriers);
            result = NGX_D3D12_EVALUATE_DLSS_EXT(list, handle, params, &eval);
        }
        if (!ok(8, result)) {
            previous = 0;
            return false; // Forge discards the entire list.
        }
        uncovered.record(f,eval.pInBiasCurrentColorMask,eval.InReset != 0);
        for (UINT i = 0; i < count; ++i)
            std::swap(barriers[i].Transition.StateBefore, barriers[i].Transition.StateAfter);
        list->ResourceBarrier(count, barriers);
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

    bool configure(Config& cfg, bool guided) {
        auto next = std::make_unique<Feature>();
        next->guided = guided;
        bool active = next->prepare(cfg, device.Get());
        cfg.state = next->state;
        if (active) feature = std::move(next);
        return active;
    }

    bool prepare(Config& cfg, ID3D12Device* d, bool guided) {
        device = d;
        directory = cfg.directory;
        path = directory.c_str();
        common.PathListInfo = { &path, 1 };
        auto result = NVSDK_NGX_D3D12_Init_with_ProjectID(cfg.project,
            NVSDK_NGX_ENGINE_TYPE_CUSTOM, "Forge 0.4", cfg.cache, d, &common);
        cfg.state.stage = 1;
        cfg.state.result = static_cast<uint32_t>(result);
        initialized = NVSDK_NGX_SUCCEED(result);
        return initialized && configure(cfg, guided);
    }

    ~Session() {
        feature.reset();
        if (initialized) NVSDK_NGX_D3D12_Shutdown1(device.Get());
    }
};
}

static void prepare(void* context, void* device, bool guided) noexcept {
    auto* cfg = static_cast<Config*>(context);
    if (!cfg || cfg->size != sizeof(Config) || cfg->mode >= std::size(modes) ||
        !device || !cfg->directory || !cfg->cache || !cfg->project) return;
    if (occupied.test_and_set()) { cfg->state.stage = 9; return; }
    try {
        auto session = std::make_unique<Session>();
        bool active = session->prepare(*cfg, static_cast<ID3D12Device*>(device), guided);
        if (active) {
            cfg->session = session.release();
            return;
        }
    } catch (...) { cfg->state.stage = 10; }
    occupied.clear();
}

EXPORT void forge_dlss_prepare(void* context, void* device) noexcept {
    prepare(context, device, false);
}
#ifdef FORGE_RAY_RECONSTRUCTION
EXPORT void forge_dlss_prepare_ray(void* context, void* device) noexcept {
    prepare(context, device, true);
}
#endif

// Only between frames, after draining the native pass queue.
EXPORT int32_t forge_dlss_configure(Config* cfg) noexcept {
    if (!cfg || cfg->size != sizeof(Config) || cfg->mode >= std::size(modes) || !cfg->session) return 0;
    auto* session = static_cast<Session*>(cfg->session);
    try { return session->configure(*cfg, session->feature->guided); }
    catch (...) { cfg->state.stage = 10; return 0; }
}
#ifdef FORGE_RAY_RECONSTRUCTION
// Keep the device, project and NGX initialization across SR <-> RR changes.
// configure commits the new feature (including its guide mode) only on success.
EXPORT int32_t forge_dlss_switch(Config* cfg, int32_t guided) noexcept {
    if (!cfg || cfg->size != sizeof(Config) || cfg->mode >= std::size(modes) ||
        !cfg->session || (guided != 0 && guided != 1)) return 0;
    try { return static_cast<Session*>(cfg->session)->configure(*cfg, guided != 0); }
    catch (...) { cfg->state.stage = 10; return 0; }
}
#endif
EXPORT int32_t forge_dlss_record(void* context, const ForgeDx12Frame* frame) noexcept {
    try { return context && frame && static_cast<Session*>(context)->feature->record(*frame); }
    catch (...) { return 0; }
}
// Optional ABI extension. Query only between frames on the controller thread.
static void range(void* context, uint32_t dimensions[6], bool allowDynamicGuides) noexcept {
    const auto& f = *static_cast<Session*>(context)->feature;
    const bool fixedRaster = f.guided && !allowDynamicGuides;
    dimensions[0] = fixedRaster ? f.state.width : f.minW;
    dimensions[1] = fixedRaster ? f.state.height : f.minH;
    dimensions[2] = f.state.width;
    dimensions[3] = f.state.height;
    dimensions[4] = fixedRaster ? f.state.width : f.maxW;
    dimensions[5] = fixedRaster ? f.state.height : f.maxH;
}
EXPORT void forge_dlss_range(void* context, uint32_t dimensions[6]) noexcept {
    range(context, dimensions, false);
}
#ifdef FORGE_RAY_RECONSTRUCTION
EXPORT void forge_dlss_guided_range(void* context, uint32_t dimensions[6]) noexcept {
    range(context, dimensions, true);
}
#endif
EXPORT void forge_dlss_state(void* context, State* state) noexcept {
    *state = static_cast<Session*>(context)->feature->state;
}
EXPORT void forge_dlss_close(void* context) noexcept {
    delete static_cast<Session*>(context);
    occupied.clear();
}
