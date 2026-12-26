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
#include "forge_renderer.h"
#include "forge_reconstruction.h"
#include "prepare.h"
#include "resolve.h"

#define EXPORT extern "C" __declspec(dllexport)
namespace {
using Microsoft::WRL::ComPtr;
using forge::Config;
using forge::State;
using Image = ComPtr<ID3D12Resource>;
using List = ID3D12GraphicsCommandList;
constexpr auto read = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
constexpr auto write = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
constexpr auto all = read | D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
constexpr auto rgba = DXGI_FORMAT_R16G16B16A16_FLOAT;
constexpr auto rg = DXGI_FORMAT_R16G16_FLOAT;
constexpr xess_quality_settings_t modes[] = {
    XESS_QUALITY_SETTING_AA, XESS_QUALITY_SETTING_QUALITY, XESS_QUALITY_SETTING_BALANCED,
    XESS_QUALITY_SETTING_PERFORMANCE, XESS_QUALITY_SETTING_ULTRA_PERFORMANCE,
    XESS_QUALITY_SETTING_ULTRA_QUALITY, XESS_QUALITY_SETTING_ULTRA_QUALITY_PLUS
};

struct Runtime {
    HMODULE library = nullptr;
    decltype(&xessD3D12CreateContext) create = nullptr;
    decltype(&xessGetInputResolution) resolution = nullptr;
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
        return library && bind(create,"xessD3D12CreateContext") && bind(resolution,"xessGetInputResolution")
            && bind(init,"xessD3D12Init") && bind(execute,"xessD3D12Execute") && bind(destroy,"xessDestroyContext");
    }
    ~Runtime() { if (library) FreeLibrary(library); }
};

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
             uint32_t width, uint32_t height, float dx=0, float dy=0) const {
        struct { uint32_t x,y; float dx,dy; } grid{width,height,dx,dy};
        list->SetPipelineState(pipeline.Get());
        list->SetComputeRootSignature(root.Get());
        list->SetDescriptorHeaps(1,&heap);
        list->SetComputeRoot32BitConstants(0,4,&grid,0);
        list->SetComputeRootDescriptorTable(1,table);
        list->Dispatch((width+7)/8,(height+7)/8,1);
    }
};

struct Feature {
    Runtime& runtime;
    ID3D12Device* device;
    xess_context_handle_t context = nullptr;
    State state{};
    uint32_t width=0, height=0;
    bool reversed=false;
    uint64_t previous=0;
    Image colour, velocity, result;
    Pipeline decode, encode;
    ComPtr<ID3D12DescriptorHeap> heap;
    UINT stride=0;

    Feature(Runtime& api, ID3D12Device* d) : runtime(api), device(d) {}
    ~Feature() { if (context) runtime.destroy(context); }
    bool ok(uint32_t stage, xess_result_t code) {
        state.stage=stage;
        state.result=static_cast<uint32_t>(code);
        return code >= XESS_RESULT_SUCCESS;
    }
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
    bool prepare(const Config& cfg) {
        if (!ok(2,runtime.create(device,&context))) return false;
        width=cfg.width;
        height=cfg.height;
        reversed=cfg.reversed!=0;
        xess_d3d12_init_params_t init{};
        init.outputResolution={width,height};
        init.qualitySetting=modes[cfg.mode];
        init.initFlags=XESS_INIT_FLAG_LDR_INPUT_COLOR;
        if (reversed) init.initFlags|=XESS_INIT_FLAG_INVERTED_DEPTH;
        xess_2d_t input{};
        if (!ok(4,runtime.resolution(context,&init.outputResolution,init.qualitySetting,&input))) return false;
        state.width=input.x;
        state.height=input.y;
        if (!input.x || !input.y || input.x>width || input.y>height ||
            (cfg.mode==0 && (input.x!=width || input.y!=height))) return false;
        D3D12_DESCRIPTOR_HEAP_DESC desc{};
        desc.Type=D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        desc.NumDescriptors=6*FORGE_DX12_SLOTS;
        desc.Flags=D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        stride=device->GetDescriptorHandleIncrementSize(desc.Type);
        return check(device->CreateDescriptorHeap(&desc,IID_PPV_ARGS(&heap))) &&
            check(decode.create(device,kPrepare,sizeof(kPrepare))) &&
            check(encode.create(device,kResolve,sizeof(kResolve))) &&
            image(colour,input.x,input.y,rgba) && image(velocity,input.x,input.y,rg) &&
            image(result,width,height,rgba) && ok(6,runtime.init(context,&init));
    }

    bool record(const ForgeDx12Frame& f) {
        if (f.version!=2 || f.size<sizeof(ForgeDx12Reconstruction) || f.slot>=FORGE_DX12_SLOTS ||
            !(f.flags&FORGE_DX12_RECONSTRUCT) || !f.motion || device!=f.device ||
            ((f.flags&FORGE_DX12_REVERSED)!=0)!=reversed ||
            f.width!=state.width || f.height!=state.height || f.output_width!=width || f.output_height!=height) {
            state.stage=7;
            state.result=0;
            previous=0;
            return false;
        }
        auto* list=static_cast<List*>(f.commands);
        auto* depth=static_cast<ID3D12Resource*>(f.depth);
        auto* dst=static_cast<ID3D12Resource*>(f.output);
        const auto& prior=reinterpret_cast<const ForgeDx12Reconstruction&>(f);
        // Fenced descriptor slots, shared scratch images serialized by the
        // single direct queue. Every pass ends in its initial resource states.
        auto cpu=heap->GetCPUDescriptorHandleForHeapStart();
        auto gpu=heap->GetGPUDescriptorHandleForHeapStart();
        cpu.ptr+=6*f.slot*stride;
        gpu.ptr+=6*f.slot*stride;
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
        store(colour.Get(),rgba);
        store(velocity.Get(),rg);
        sample(result.Get(),rgba);
        store(dst,DXGI_FORMAT_R8G8B8A8_UNORM);
        const bool reset=!previous || f.previous!=previous;
        decode.run(list,heap.Get(),gpu,f.width,f.height,reset?0:f.offset[0]-prior.prior_offset[0],
                   reset?0:f.offset[1]-prior.prior_offset[1]);
        auto barrier=[](ID3D12Resource* resource, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to) {
            D3D12_RESOURCE_BARRIER b{};
            b.Type=D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            b.Transition={resource,D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,from,to};
            return b;
        };
        D3D12_RESOURCE_BARRIER inputs[] = {barrier(colour.Get(),write,read),
            barrier(velocity.Get(),write,read),barrier(depth,all,read)};
        list->ResourceBarrier(3,inputs);
        xess_d3d12_execute_params_t p{};
        p.pColorTexture=colour.Get();
        p.pVelocityTexture=velocity.Get();
        p.pDepthTexture=depth;
        p.pOutputTexture=result.Get();
        p.jitterOffsetX=f.offset[0];
        p.jitterOffsetY=f.offset[1];
        p.exposureScale=1.f;
        p.resetHistory=reset;
        p.inputWidth=f.width;
        p.inputHeight=f.height;
        if (!ok(8,runtime.execute(context,list,&p))) { previous=0; return false; }
        D3D12_RESOURCE_BARRIER outputs[] = {barrier(result.Get(),write,read),
            barrier(dst,D3D12_RESOURCE_STATE_RENDER_TARGET,write)};
        list->ResourceBarrier(2,outputs);
        gpu.ptr+=4*stride;
        encode.run(list,heap.Get(),gpu,width,height);
        for (auto& b : outputs) std::swap(b.Transition.StateBefore,b.Transition.StateAfter);
        for (auto& b : inputs) std::swap(b.Transition.StateBefore,b.Transition.StateAfter);
        list->ResourceBarrier(2,outputs);
        list->ResourceBarrier(3,inputs);
        previous=f.current;
        ++state.evaluations;
        if (reset) ++state.resets;
        return true;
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
        if (session->configure(*cfg)) cfg->session=session.release();
    } catch (...) { cfg->state.stage=10; }
}
EXPORT int32_t forge_xess_configure(Config* cfg) noexcept {
    if (!cfg || cfg->size!=sizeof(Config) || cfg->mode>=std::size(modes) || !cfg->session) return 0;
    try { return static_cast<Session*>(cfg->session)->configure(*cfg); }
    catch (...) { cfg->state.stage=10; return 0; }
}
EXPORT int32_t forge_xess_record(void* context, const ForgeDx12Frame* frame) noexcept {
    try { return context && frame && static_cast<Session*>(context)->feature->record(*frame); }
    catch (...) { return 0; }
}
EXPORT void forge_xess_state(void* context, State* state) noexcept {
    *state=static_cast<Session*>(context)->feature->state;
}
EXPORT void forge_xess_close(void* context) noexcept { delete static_cast<Session*>(context); }
