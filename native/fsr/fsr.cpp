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

struct Runtime {
    HMODULE loader = nullptr;
    HMODULE upscaler = nullptr;
    ffxFunctions api{};
    FrameInfo frame{};

    bool load(const wchar_t* directory) {
        const auto open = [&](const wchar_t* name) {
            std::wstring path = std::wstring(directory) + L"\\" + name;
            return LoadLibraryExW(path.c_str(),nullptr,
                LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        };
        // Load both DLLs from beside this adapter. The AMD loader reuses
        // an already loaded provider before searching the executable directory.
        upscaler = open(L"amd_fidelityfx_upscaler_dx12.dll");
        if (!upscaler) return false;
        loader = open(L"amd_fidelityfx_loader_dx12.dll");
        if (!loader) return false;
        ffxLoadFunctions(&api,loader);
        return api.CreateContext && api.DestroyContext && api.Query && api.Dispatch;
    }
    ~Runtime() {
        if (loader) FreeLibrary(loader);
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

        version.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE_VERSION;
        version.version=FFX_UPSCALER_VERSION;
        backend.header.pNext=&version.header;
        desc.header.type=FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
        desc.header.pNext=&backend.header;
        desc.maxRenderSize={state.width,state.height};
        desc.maxUpscaleSize={width,height};
        if (reversed) desc.flags|=FFX_UPSCALE_ENABLE_DEPTH_INVERTED;
        if (!ok(6,api.CreateContext(&context,&desc.header,nullptr))) return false;
        ffxQueryGetProviderVersion active{};
        active.header.type=FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
        if (!ok(2,api.Query(&context,&active.header)) || !active.versionName) return false;
        provider=active.versionName;
        return allocate();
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
        return convert(f, [&](List* list, ID3D12Resource* depth, bool reset) {
            ffxDispatchDescUpscale p{};
            p.header.type=FFX_API_DISPATCH_DESC_TYPE_UPSCALE;
            p.commandList=list;
            p.color=ffxApiGetResourceDX12(colour.Get());
            p.motionVectors=ffxApiGetResourceDX12(velocity.Get());
            p.depth=ffxApiGetResourceDX12(depth);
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
            return ok(8,runtime.api.Dispatch(&context,&p.header));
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
    try { return context && frame && static_cast<Session*>(context)->feature->record(*frame); }
    catch (...) { return 0; }
}
EXPORT void forge_fsr_state(void* context, State* state) noexcept {
    *state=static_cast<Session*>(context)->feature->state;
}
EXPORT void forge_fsr_close(void* context) noexcept { delete static_cast<Session*>(context); }

EXPORT const char* forge_fsr_provider(void* context) noexcept {
    return static_cast<Session*>(context)->feature->provider.c_str();
}
EXPORT void forge_fsr_frame(void* context, const FrameInfo* frame) noexcept {
    static_cast<Session*>(context)->runtime.frame=*frame;
}
