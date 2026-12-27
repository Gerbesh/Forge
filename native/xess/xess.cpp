// Optional XeSS-SR adapter for the v2 Direct3D 12 world pass.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <wrl/client.h>
#include <xess/xess_d3d12.h>
#include <memory>
#include <string>
#include <iterator>
#include <cstring>
#include "../reconstruction/linear_dx12.h"
#include "../reconstruction/uncover.h"
#include "owner.h"

#define EXPORT extern "C" __declspec(dllexport)
namespace {
using Microsoft::WRL::ComPtr;
using forge::Config;
using forge::State;
using forge::List;
constexpr xess_quality_settings_t modes[] = {
    XESS_QUALITY_SETTING_AA, XESS_QUALITY_SETTING_QUALITY, XESS_QUALITY_SETTING_BALANCED,
    XESS_QUALITY_SETTING_PERFORMANCE, XESS_QUALITY_SETTING_ULTRA_PERFORMANCE,
    XESS_QUALITY_SETTING_ULTRA_QUALITY, XESS_QUALITY_SETTING_ULTRA_QUALITY_PLUS
};

struct Runtime {
    HMODULE library = nullptr;
    decltype(&xessD3D12CreateContext) create = nullptr;
    decltype(&xessGetOptimalInputResolution) resolution = nullptr;
    decltype(&xessD3D12Init) init = nullptr;
    decltype(&xessD3D12Execute) execute = nullptr;
    decltype(&xessDestroyContext) destroy = nullptr;

    template<typename T> bool bind(T& method, const char* name) {
        FARPROC p = GetProcAddress(library, name);
        static_assert(sizeof(method) == sizeof(p));
        std::memcpy(&method, &p, sizeof(p));
        return p != nullptr;
    }
    bool load(const wchar_t* directory) {
        std::wstring path = std::wstring(directory) + L"\\libxess.dll";
        library = LoadLibraryExW(path.c_str(), nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        return library && bind(create,"xessD3D12CreateContext") && bind(resolution,"xessGetOptimalInputResolution")
            && bind(init,"xessD3D12Init") && bind(execute,"xessD3D12Execute") && bind(destroy,"xessDestroyContext");
    }
    ~Runtime() { if (library) FreeLibrary(library); }
};

struct Feature : forge::Conversion<false> {
    Runtime& runtime;
    // XeSS requires a mask on every execute once the flag is set. A zero
    // image at the largest raster is shared across unmarked frames. Clear it
    // only on first use or reset, including recovery after a discarded list.
    forge::UncoveredPixels uncovered;
    forge::Image blank;
    ComPtr<ID3D12DescriptorHeap> clearHeap;

    bool clearMask(List* list, bool reset) {
        if (blank && !reset) return true;
        constexpr auto target=D3D12_RESOURCE_STATE_RENDER_TARGET;
        if (!blank) {
            D3D12_HEAP_PROPERTIES props{};
            props.Type=D3D12_HEAP_TYPE_DEFAULT;
            props.CreationNodeMask=props.VisibleNodeMask=1;
            D3D12_RESOURCE_DESC desc{};
            desc.Dimension=D3D12_RESOURCE_DIMENSION_TEXTURE2D;
            desc.Width=maxW;
            desc.Height=maxH;
            desc.DepthOrArraySize=desc.MipLevels=1;
            desc.Format=DXGI_FORMAT_R8_UNORM;
            desc.SampleDesc.Count=1;
            desc.Flags=D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
            D3D12_DESCRIPTOR_HEAP_DESC heapDesc{};
            heapDesc.Type=D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
            heapDesc.NumDescriptors=1;
            if (!check(device->CreateDescriptorHeap(&heapDesc,IID_PPV_ARGS(&clearHeap))) ||
                !check(device->CreateCommittedResource(&props,D3D12_HEAP_FLAG_NONE,&desc,
                    forge::read,nullptr,IID_PPV_ARGS(&blank)))) return false;
            device->CreateRenderTargetView(blank.Get(),nullptr,clearHeap->GetCPUDescriptorHandleForHeapStart());
        }
        D3D12_RESOURCE_BARRIER b{};
        b.Type=D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        b.Transition={blank.Get(),D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,forge::read,target};
        list->ResourceBarrier(1,&b);
        const float black[4]{};
        list->ClearRenderTargetView(clearHeap->GetCPUDescriptorHandleForHeapStart(),black,0,nullptr);
        std::swap(b.Transition.StateBefore,b.Transition.StateAfter);
        list->ResourceBarrier(1,&b);
        return true;
    }

    xess_context_handle_t context = nullptr;
    Feature(Runtime& api, ID3D12Device* d) : Conversion(d), runtime(api) {}
    ~Feature() { if (context) runtime.destroy(context); }
    bool ok(uint32_t stage, xess_result_t code) {
        state.stage=stage;
        state.result=static_cast<uint32_t>(code);
        return code >= XESS_RESULT_SUCCESS;
    }
    bool prepare(const Config& cfg) {
        if (!ok(2,runtime.create(device,&context))) return false;
        width=cfg.width;
        height=cfg.height;
        reversed=cfg.reversed!=0;
        xess_d3d12_init_params_t init{};
        init.outputResolution={width,height};
        init.qualitySetting=modes[cfg.mode];
        init.initFlags=XESS_INIT_FLAG_LDR_INPUT_COLOR | XESS_INIT_FLAG_RESPONSIVE_PIXEL_MASK;
        if (reversed) init.initFlags|=XESS_INIT_FLAG_INVERTED_DEPTH;
        xess_2d_t input{}, lo{}, hi{};
        if (!ok(4,runtime.resolution(context,&init.outputResolution,init.qualitySetting,&input,&lo,&hi))) return false;
        state.width=input.x;
        state.height=input.y;
        if (!input.x || !input.y || input.x>width || input.y>height ||
            (cfg.mode==0 && (input.x!=width || input.y!=height))) return false;
        fixedSize();
        if (cfg.mode!=0 && lo.x && lo.y && lo.x<=input.x && lo.y<=input.y &&
            hi.x>=input.x && hi.y>=input.y && hi.x<=width && hi.y<=height) {
            minW=lo.x; minH=lo.y; maxW=hi.x; maxH=hi.y;
        }
        uncovered.prepare(device);
        return allocate() && ok(6,runtime.init(context,&init));
    }

    bool record(const ForgeDx12Frame& f) {
        return convert(f, [&](List* list, ID3D12Resource* depth, ID3D12Resource* mask, bool reset) {
            xess_d3d12_execute_params_t p{};
            p.pColorTexture=colour.Get();
            p.pVelocityTexture=velocity.Get();
            p.pDepthTexture=depth;
            if ((!mask || (reset && blank)) && !clearMask(list,reset)) return false;
            p.pResponsivePixelMaskTexture=mask?mask:blank.Get();
            p.pOutputTexture=result.Get();
            p.jitterOffsetX=f.offset[0];
            p.jitterOffsetY=f.offset[1];
            p.exposureScale=1.f;
            p.resetHistory=reset;
            p.inputWidth=f.width;
            p.inputHeight=f.height;
            return ok(8,runtime.execute(context,list,&p));
        },0,0,[&](ID3D12Resource* mask,bool reset) {
            uncovered.record(f,mask,reset);
        });
    }
};
struct Session {
    Runtime runtime;
    ComPtr<ID3D12Device> device;
    forge::xess::Owner owner;
    std::unique_ptr<Feature> feature;
    ~Session() { owner.call([&]{ feature.reset(); return true; }); }
    bool configure(Config& cfg) {
        auto next=std::make_unique<Feature>(runtime,device.Get());
        bool active=next->prepare(cfg);
        cfg.state=next->state;
        if (active) feature=std::move(next);
        return active;
    }
};
}

EXPORT void forge_xess_prepare(void* context, void* device) noexcept {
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
        if (session->owner.call([&]{ return session->configure(*cfg); })) cfg->session=session.release();
    } catch (...) { cfg->state.stage=10; }
}
EXPORT int32_t forge_xess_configure(Config* cfg) noexcept {
    if (!cfg || cfg->size!=sizeof(Config) || cfg->mode>=std::size(modes) || !cfg->session) return 0;
    auto* session=static_cast<Session*>(cfg->session);
    try { return session->owner.call([&]{ return session->configure(*cfg); }); }
    catch (...) { cfg->state.stage=10; return 0; }
}
EXPORT int32_t forge_xess_record(void* context, const ForgeDx12Frame* frame) noexcept {
    auto* session=static_cast<Session*>(context);
    try { return session && frame && session->owner.call([&]{ return session->feature->record(*frame); }); }
    catch (...) { return 0; }
}
EXPORT void forge_xess_range(void* context, uint32_t sizes[6]) noexcept {
    static_cast<Session*>(context)->feature->range(sizes);
}
EXPORT void forge_xess_state(void* context, State* state) noexcept {
    *state=static_cast<Session*>(context)->feature->state;
}
EXPORT void forge_xess_close(void* context) noexcept { delete static_cast<Session*>(context); }
