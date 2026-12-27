// Optional AMD FSR SDK upscaler for the Forge DX12 v2 world pass.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#define PLATFORM_WINDOWS
#include <windows.h>
#include <wrl/client.h>
#include <iterator>
#include <memory>
#include <string>
#include <api/include/ffx_api_loader.h>
#include <api/include/dx12/ffx_api_dx12.h>
#include <upscalers/include/ffx_upscale.h>
#ifdef FORGE_INTERPOLATION
#include <framegeneration/include/ffx_framegeneration.h>
#include "flow.h"
#endif
#include "../reconstruction/linear_dx12.h"

#define EXPORT extern "C" __declspec(dllexport)
namespace {
using Microsoft::WRL::ComPtr;
using forge::Config;
using forge::State;
using forge::List;
constexpr FfxApiUpscaleQualityMode modes[] = {
    FFX_UPSCALE_QUALITY_MODE_NATIVEAA, FFX_UPSCALE_QUALITY_MODE_QUALITY,
    FFX_UPSCALE_QUALITY_MODE_BALANCED, FFX_UPSCALE_QUALITY_MODE_PERFORMANCE,
    FFX_UPSCALE_QUALITY_MODE_ULTRA_PERFORMANCE
};

struct FrameInfo {
    float nearPlane, farPlane, verticalFov, meters, deltaMs, sharpening;
    uint32_t orthographic;
};
static_assert(sizeof(FrameInfo) == 28);

#ifdef FORGE_INTERPOLATION
#include "interpolation.h"
#endif

struct Runtime {
    HMODULE loader = nullptr;
    HMODULE generator = nullptr;
    HMODULE upscaler = nullptr;
    ffxFunctions api{};
    FrameInfo frame{};

    bool load(const wchar_t* directory, bool upscale=true) {
        const auto open = [&](const wchar_t* name) {
            std::wstring path = std::wstring(directory) + L"\\" + name;
            return LoadLibraryExW(path.c_str(),nullptr,
                LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        };
        // Load AMD DLLs from beside this adapter. The AMD loader reuses
        // an already loaded provider before searching the executable directory.
        if (upscale) {
            upscaler = open(L"amd_fidelityfx_upscaler_dx12.dll");
            if (!upscaler) return false;
        }
#ifdef FORGE_INTERPOLATION
        generator = open(L"amd_fidelityfx_framegeneration_dx12.dll");
        // Output interpolation is optional even in a combined distribution.
#endif
        loader = open(L"amd_fidelityfx_loader_dx12.dll");
        if (!loader) return false;
        ffxLoadFunctions(&api,loader);
        return api.CreateContext && api.DestroyContext && api.Query && api.Dispatch && api.Configure;
    }
    ~Runtime() {
        if (loader) FreeLibrary(loader);
        if (generator) FreeLibrary(generator);
        if (upscaler) FreeLibrary(upscaler);
    }
};

struct Feature : forge::Conversion<true> {
    Runtime& runtime;
    ffxContext context = nullptr;
    ffxCreateBackendDX12Desc backend{};
    ffxCreateContextDescUpscaleVersion version{};
    ffxCreateContextDescUpscale desc{};
    std::string provider;
#ifdef FORGE_INTERPOLATION
    std::unique_ptr<Interpolation> interpolation;
#endif

    Feature(Runtime& api, ID3D12Device* d) : Conversion(d), runtime(api) {}
    ~Feature() { if (context) runtime.api.DestroyContext(&context,nullptr); }

    bool ok(uint32_t stage, ffxReturnCode_t code) {
        state.stage=stage;
        state.result=code;
        return code==FFX_API_RETURN_OK;
    }

    bool prepare(const Config& cfg) {
        auto& api=runtime.api;
        width=cfg.width;
        height=cfg.height;
        reversed=cfg.reversed!=0;
        backend.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
        backend.device=device;
        ffxQueryDescUpscaleGetRenderResolutionFromQualityMode resolution{};
        resolution.header.type=FFX_API_QUERY_DESC_TYPE_UPSCALE_GETRENDERRESOLUTIONFROMQUALITYMODE;
        resolution.header.pNext=&backend.header;
        resolution.displayWidth=width;
        resolution.displayHeight=height;
        resolution.qualityMode=modes[cfg.mode];
        resolution.pOutRenderWidth=&state.width;
        resolution.pOutRenderHeight=&state.height;
        if (!ok(4,api.Query(nullptr,&resolution.header))) return false;
        if (!state.width || !state.height || state.width>width || state.height>height ||
            (cfg.mode==0 && (state.width!=width || state.height!=height))) return false;

        fixedSize();
        // Both contexts reserve the preset's maximum. A variable grid
        // affects only the inputs, never the display or intermediate size.
        if (cfg.mode!=0 && modes[cfg.mode]!=FFX_UPSCALE_QUALITY_MODE_ULTRA_PERFORMANCE) {
            resolution.qualityMode=FFX_UPSCALE_QUALITY_MODE_ULTRA_PERFORMANCE;
            resolution.pOutRenderWidth=&minW;
            resolution.pOutRenderHeight=&minH;
            if (api.Query(nullptr,&resolution.header)==FFX_API_RETURN_OK &&
                minW && minH && minW<maxW && minH<maxH)
            {
                desc.flags|=FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION;
#ifdef FORGE_FSR_FULL_RANGE
                // Keep the SDK recommendation as the initial size. Only the
                // Quality context needs additional headroom for host scaling.
                if (modes[cfg.mode]==FFX_UPSCALE_QUALITY_MODE_QUALITY) {
                    maxW=width;
                    maxH=height;
                }
#endif
            }
            else fixedSize();
        }
        version.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE_VERSION;
        version.version=FFX_UPSCALER_VERSION;
        backend.header.pNext=&version.header;
        desc.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
        desc.header.pNext=&backend.header;
        desc.maxRenderSize={maxW,maxH};
        desc.maxUpscaleSize={width,height};
        if (reversed) desc.flags|=FFX_UPSCALE_ENABLE_DEPTH_INVERTED;
        auto code=api.CreateContext(&context,&desc.header,nullptr);
        if (code!=FFX_API_RETURN_OK && !context && (desc.flags&FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION)) {
            // A provider with fixed input can still service the original preset.
            fixedSize();
            desc.maxRenderSize={maxW,maxH};
            desc.flags&=~uint32_t(FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION);
            code=api.CreateContext(&context,&desc.header,nullptr);
        }
        if (!ok(6,code)) return false;
        ffxQueryGetProviderVersion active{};
        active.header.type=FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
        if (!ok(2,api.Query(&context,&active.header)) || !active.versionName) return false;
        provider=active.versionName;
        if (!allocate()) return false;
#ifdef FORGE_INTERPOLATION
        if (runtime.generator) {
            // An unsupported generator or output size must not disable upscaling.
            // Publish only a complete context and discard any partial resources.
            const auto upscalerState = state;
            auto next = std::make_unique<Interpolation>(runtime.api);
            if (next->init(*this)) interpolation = std::move(next);
            else state = upscalerState;
        }
#endif
        return true;
    }

    bool record(const ForgeDx12Frame& f) {
        const auto& camera=runtime.frame;
        if (!(camera.deltaMs>0)) {
            state.stage=11;
            previous=0;
            return false;
        }
        const float z0=reversed?camera.farPlane:camera.nearPlane;
        const float z1=reversed?camera.nearPlane:camera.farPlane;
        return convert(f, [&](List* list, ID3D12Resource* depth, ID3D12Resource* mask, bool reset) {
            ffxDispatchDescUpscale p{};
            p.header.type=FFX_API_DISPATCH_DESC_TYPE_UPSCALE;
            p.commandList=list;
            p.color=ffxApiGetResourceDX12(colour.Get());
            p.motionVectors=ffxApiGetResourceDX12(velocity.Get());
            p.depth=ffxApiGetResourceDX12(depth);
            if (mask) p.reactive=ffxApiGetResourceDX12(mask);
            p.output=ffxApiGetResourceDX12(result.Get(),FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
            p.jitterOffset={f.offset[0],f.offset[1]};
            p.motionVectorScale={1.f,1.f};
            p.renderSize={f.width,f.height};
            p.upscaleSize={width,height};
            p.enableSharpening=camera.sharpening>0;
            p.sharpness=camera.sharpening;
            p.frameTimeDelta=camera.deltaMs;
            p.preExposure=1.f;
            p.reset=reset;
            p.cameraNear=z0;
            p.cameraFar=z1;
            p.cameraFovAngleVertical=camera.verticalFov;
            p.viewSpaceToMetersFactor=camera.meters;
            if (!ok(8,runtime.api.Dispatch(&context,&p.header))) return false;
#ifdef FORGE_INTERPOLATION
            return !interpolation || interpolation->record(*this,f,p);
#else
            return true;
#endif
        },camera.orthographic?z0:1.f,camera.orthographic?z1:1.f);
    }
};
struct Session {
    Runtime runtime;
    ComPtr<ID3D12Device> device;
    std::unique_ptr<Feature> feature;
    bool configure(Config& cfg) {
        auto next=std::make_unique<Feature>(runtime,device.Get());
        bool active=next->prepare(cfg);
        cfg.state=next->state;
        if (active) feature=std::move(next);
        return active;
    }
};
}

EXPORT void forge_fsr_prepare(void* context, void* device) noexcept {
    auto* cfg=static_cast<Config*>(context);
    if (!cfg || cfg->size!=sizeof(Config) || cfg->mode>=std::size(modes) || !device || !cfg->directory) return;
    try {
        auto session=std::make_unique<Session>();
        if (!session->runtime.load(cfg->directory)) {
            cfg->state.stage=1;
            cfg->state.result=GetLastError();
            return;
        }
        session->device=static_cast<ID3D12Device*>(device);
        if (session->configure(*cfg)) cfg->session=session.release();
    } catch (...) { cfg->state.stage=10; }
}
EXPORT int32_t forge_fsr_configure(Config* cfg) noexcept {
    if (!cfg || cfg->size!=sizeof(Config) || cfg->mode>=std::size(modes) || !cfg->session) return 0;
    try { return static_cast<Session*>(cfg->session)->configure(*cfg); }
    catch (...) { cfg->state.stage=10; return 0; }
}
EXPORT int32_t forge_fsr_record(void* context, const ForgeDx12Frame* frame) noexcept {
    try {
        if (!context || !frame) return 0;
        auto& feature=*static_cast<Session*>(context)->feature;
#ifdef FORGE_INTERPOLATION
        if ((frame->version==3 || frame->version==5) && frame->size<sizeof(ForgeDx12Pair)) return 0;
#else
        if (frame->version==3 || frame->version==5) return 0;
#endif
        if (!feature.record(*frame)) return 0;
#ifdef FORGE_INTERPOLATION
        if (feature.interpolation && feature.interpolation->paired) return 2;
#endif
        return 1;
    }
    catch (...) { return 0; }
}
EXPORT void forge_fsr_range(void* context, uint32_t sizes[6]) noexcept {
    static_cast<Session*>(context)->feature->range(sizes);
}
EXPORT void forge_fsr_state(void* context, State* state) noexcept {
    *state=static_cast<Session*>(context)->feature->state;
}
EXPORT void forge_fsr_close(void* context) noexcept { delete static_cast<Session*>(context); }

EXPORT const char* forge_fsr_provider(void* context) noexcept {
    return static_cast<Session*>(context)->feature->provider.c_str();
}
EXPORT void forge_fsr_frame(void* context, const FrameInfo* frame) noexcept {
    auto* session=static_cast<Session*>(context);
    session->runtime.frame=*frame;
#ifdef FORGE_INTERPOLATION
    if (auto* fg=session->feature->interpolation.get()) fg->armed=fg->ready=false;
#endif
}
#ifdef FORGE_INTERPOLATION
#include "display_pair.h"

// Capability marker for hosts that understand the paired presentation ABI.
EXPORT int32_t forge_fsr_present_pair_v3() noexcept { return 1; }
EXPORT int32_t forge_fsr_present_pair_v5() noexcept { return 1; }
EXPORT const char* forge_fsr_interpolation_provider(void* context) noexcept {
    const auto& fg=static_cast<Session*>(context)->feature->interpolation;
    return fg ? fg->provider.c_str() : nullptr;
}
EXPORT int32_t forge_fsr_interpolation_pose(void* context,const InterpolationPose* pose) noexcept {
    auto& feature=*static_cast<Session*>(context)->feature;
    if (!feature.interpolation || !pose) return 0;
    auto& interpolation=*feature.interpolation;
    interpolation.ready=interpolation.armed=false;
    if (pose->capture && !interpolation.reserveCapture(feature.device)) return 0;
    interpolation.pose=*pose;
    interpolation.armed=true;
    return 1;
}
EXPORT int32_t forge_fsr_interpolation_capture(void* context,void* dst,uint64_t size) noexcept {
    auto& fg=static_cast<Session*>(context)->feature->interpolation;
    return fg && fg->capture(dst,size);
}
#endif
