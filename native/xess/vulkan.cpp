// Optional Windows x64 XeSS-SR on the Vulkan device prepared by Forge.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#define VK_NO_PROTOTYPES
#include <windows.h>
#include <vulkan/vulkan.hpp>
#include <xess/xess_vk.h>
#include <algorithm>
#include <condition_variable>
#include <mutex>
#include <thread>
#include <memory>
#include <string>
#include <cstring>
#include "forge_renderer.h"
#include "forge_reconstruction.h"
#include "vulkan_linear.h"

#define EXPORT extern "C" __declspec(dllexport)
namespace {
using forge::Config;
using forge::State;
constexpr xess_quality_settings_t modes[] = {
    XESS_QUALITY_SETTING_AA, XESS_QUALITY_SETTING_QUALITY, XESS_QUALITY_SETTING_BALANCED,
    XESS_QUALITY_SETTING_PERFORMANCE, XESS_QUALITY_SETTING_ULTRA_PERFORMANCE,
    XESS_QUALITY_SETTING_ULTRA_QUALITY, XESS_QUALITY_SETTING_ULTRA_QUALITY_PLUS
};

bool extensions(const char* const* names,uint32_t count,const char* const* enabled,uint32_t total) {
    for (uint32_t i=0;i<count;++i) {
        uint32_t n=0;
        while (n<total && std::strcmp(names[i],enabled[n])!=0) ++n;
        if (n==total) return false;
    }
    return true;
}

// Check the SDK's actual requested chain, not just what the adapter advertises.
// Only the subset enabled together in vulkan_device.rs is guaranteed here.
template<typename T> bool emptyFlags(const T& flags,VkBool32 T::*first,VkBool32 T::*last) {
    auto begin=reinterpret_cast<const unsigned char*>(&(flags.*first));
    auto end=reinterpret_cast<const unsigned char*>(&(flags.*last)+1);
    return std::all_of(begin,end,[](unsigned char value){return value==0;});
}
bool supported(const void* chain) {
    for (auto* p=static_cast<const VkBaseInStructure*>(chain); p; p=p->pNext) {
        switch (p->sType) {
        case VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2: {
            auto f=reinterpret_cast<const VkPhysicalDeviceFeatures2*>(p)->features;
            f.shaderStorageImageWriteWithoutFormat=f.shaderStorageImageExtendedFormats=0;
            if (!emptyFlags(f,&VkPhysicalDeviceFeatures::robustBufferAccess,&VkPhysicalDeviceFeatures::inheritedQueries))
                return false;
            break;
        }
        case VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MUTABLE_DESCRIPTOR_TYPE_FEATURES_EXT: break;
        case VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES: {
            using T=VkPhysicalDeviceVulkan12Features;
            auto f=*reinterpret_cast<const T*>(p);
            f.shaderInt8=f.scalarBlockLayout=0;
            if (!emptyFlags(f,&T::samplerMirrorClampToEdge,&T::subgroupBroadcastDynamicId)) return false;
            break;
        }
        case VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES: {
            using T=VkPhysicalDeviceVulkan13Features;
            auto f=*reinterpret_cast<const T*>(p);
            f.shaderIntegerDotProduct=0;
            if (!emptyFlags(f,&T::robustImageAccess,&T::maintenance4)) return false;
            break;
        }
        default: return false;
        }
    }
    return true;
}

struct Runtime {
    HMODULE library{};
    decltype(&xessVKGetRequiredInstanceExtensions) instanceExt{};
    decltype(&xessVKGetRequiredDeviceExtensions) deviceExt{};
    decltype(&xessVKGetRequiredDeviceFeatures) features{};
    decltype(&xessVKCreateContext) create{};
    decltype(&xessGetOptimalInputResolution) resolution{};
    decltype(&xessVKBuildPipelines) build{};
    decltype(&xessVKInit) init{};
    ForgeVulkanQueueGate gate{};
    template<typename F> bool exclusive(F work) {
        return gate([](void* fn){ (*static_cast<F*>(fn))(); },&work)==0;
    }
    decltype(&xessVKExecute) execute{};
    decltype(&xessDestroyContext) destroy{};
    VkInstance instance{};
    VkPhysicalDevice physical{};
    VkDevice device{};
    vk::DispatchLoaderDynamic api;
    ~Runtime() { if (library) FreeLibrary(library); }
    template<typename T> bool bind(T& method,const char* name) {
        FARPROC p=GetProcAddress(library,name);
        static_assert(sizeof(method)==sizeof(p));
        std::memcpy(&method,&p,sizeof(p));
        return p!=nullptr;
    }
    bool open(Config& cfg,const ForgeVulkanDevice& gpu) {
        std::wstring path=std::wstring(cfg.directory)+L"\\libxess.dll";
        library=LoadLibraryExW(path.c_str(),nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!library || !bind(instanceExt,"xessVKGetRequiredInstanceExtensions") ||
            !bind(deviceExt,"xessVKGetRequiredDeviceExtensions") || !bind(features,"xessVKGetRequiredDeviceFeatures") ||
            !bind(create,"xessVKCreateContext") || !bind(resolution,"xessGetOptimalInputResolution") ||
            !bind(build,"xessVKBuildPipelines") || !bind(init,"xessVKInit") || !bind(execute,"xessVKExecute") || !bind(destroy,"xessDestroyContext")) {
            cfg.state.stage=1;
            cfg.state.result=GetLastError();
            return false;
        }
        instance=static_cast<VkInstance>(gpu.instance);
        physical=static_cast<VkPhysicalDevice>(gpu.physical);
        device=static_cast<VkDevice>(gpu.device);
        cfg.state.stage=17;
        const char* marker=VK_EXT_MUTABLE_DESCRIPTOR_TYPE_EXTENSION_NAME;
        if (!extensions(&marker,1,gpu.device_extensions,gpu.device_count)) return false;
        uint32_t count=0,minVersion=0;
        const char* const* names=nullptr;
        void* chain=nullptr;
        if (instanceExt(&count,&names,&minVersion)<0 || minVersion>VK_API_VERSION_1_3 ||
            !extensions(names,count,gpu.instance_extensions,gpu.instance_count) ||
            deviceExt(instance,physical,&count,&names)<0 ||
            !extensions(names,count,gpu.device_extensions,gpu.device_count) ||
            features(instance,physical,&chain)<0 || !supported(chain)) return false;
        api.init(instance,reinterpret_cast<PFN_vkGetInstanceProcAddr>(gpu.get_instance_proc),
                 device,reinterpret_cast<PFN_vkGetDeviceProcAddr>(gpu.get_device_proc));
        return true;
    }
};

struct Feature : forge::VulkanConversion {
    Runtime& runtime;
    xess_context_handle_t context{};
    uint32_t minW{},minH{},maxW{},maxH{},lastW{},lastH{};
    uint64_t previous{};
    bool reversed{};
    explicit Feature(Runtime& rt) : VulkanConversion(rt.api,rt.device,rt.physical),runtime(rt) {}
    ~Feature() {
        if (context) runtime.exclusive([this]{ runtime.destroy(context); });
    }
    bool ok(uint32_t stage,xess_result_t rc) {
        state.stage=stage;
        state.result=uint32_t(rc);
        return rc>=XESS_RESULT_SUCCESS;
    }
    bool prepare(const Config& cfg) {
        if (!ok(2,runtime.create(runtime.instance,runtime.physical,device,&context))) return false;
        reversed=cfg.reversed!=0;
        xess_vk_init_params_t init{};
        init.outputResolution={cfg.width,cfg.height};
        init.qualitySetting=modes[cfg.mode];
        init.initFlags=XESS_INIT_FLAG_LDR_INPUT_COLOR|XESS_INIT_FLAG_RESPONSIVE_PIXEL_MASK;
        if (reversed) init.initFlags|=XESS_INIT_FLAG_INVERTED_DEPTH;
        xess_2d_t input{},lo{},hi{};
        if (!ok(4,runtime.resolution(context,&init.outputResolution,init.qualitySetting,&input,&lo,&hi))) return false;
        if (!input.x || !input.y || input.x>cfg.width || input.y>cfg.height ||
            (!cfg.mode && (input.x!=cfg.width || input.y!=cfg.height))) return false;
        minW=maxW=state.width=input.x;
        minH=maxH=state.height=input.y;
        if (cfg.mode && lo.x && lo.y && lo.x<=input.x && lo.y<=input.y &&
            hi.x>=input.x && hi.y>=input.y && hi.x<=cfg.width && hi.y<=cfg.height) {
            minW=lo.x; minH=lo.y; maxW=hi.x; maxH=hi.y;
        }
        // Build before locking queue 0. Only the SDK's short weight upload
        // and teardown can touch the graphics queue outside recording.
        if (!allocate(maxW,maxH,cfg.width,cfg.height) ||
            !ok(6,runtime.build(context,nullptr,true,init.initFlags))) return false;
        bool active=false;
        return runtime.exclusive([&]{ active=ok(6,runtime.init(context,&init)); }) && active;
    }

    bool record(const ForgeVulkanFrame& f) {
        const bool fixed=f.version==8 && f.size>=sizeof(ForgeVulkanReactive) &&
            f.width==state.width && f.height==state.height;
        const bool dynamic=f.version==11 && f.size>=sizeof(ForgeVulkanDynamic);
        if ((!fixed && !dynamic) || f.device!=device || f.slot>=FORGE_VULKAN_SLOTS ||
            !(f.flags&FORGE_VULKAN_RECONSTRUCT) || !f.motion || !f.colour || !f.depth || !f.output ||
            f.width<minW || f.width>maxW || f.height<minH || f.height>maxH ||
            f.output_width!=output.info.width || f.output_height!=output.info.height ||
            f.width!=f.scene_width || f.height!=f.scene_height ||
            ((f.flags&FORGE_VULKAN_REVERSED)!=0)!=reversed) {
            state.stage=7; state.result=0; previous=0;
            return false;
        }
        const auto& vkFrame=reinterpret_cast<const ForgeVulkanReactive&>(f);
        const auto& prior=vkFrame.base.prior_offset;
        const bool reset=!previous || f.previous!=previous;
        const float dx=reset?0:f.offset[0]-prior[0]*(float(f.width)/float(lastW));
        const float dy=reset?0:f.offset[1]-prior[1]*(float(f.height)/float(lastH));
        auto cmd=static_cast<VkCommandBuffer>(f.commands);
        const uint32_t masked=f.flags&FORGE_VULKAN_REACTIVE;
        if (masked && !vkFrame.mask) { previous=0; return false; }
        prepareInputs(cmd,f,{f.width,f.height,dx,dy,masked},masked?vkFrame.mask:0);
        xess_vk_execute_params_t p{};
        p.colorTexture=colour.info;
        p.velocityTexture=motion.info;
        p.depthTexture=depth.info;
        p.responsivePixelMaskTexture=mask.info;
        p.outputTexture=output.info;
        p.jitterOffsetX=f.offset[0];
        p.jitterOffsetY=f.offset[1];
        p.exposureScale=1.f;
        p.resetHistory=reset;
        p.inputWidth=f.width;
        p.inputHeight=f.height;
        if (!ok(8,runtime.execute(context,cmd,&p))) { previous=0; return false; }
        resolve(cmd,f);
        previous=f.current;
        lastW=f.width;
        lastH=f.height;
        ++state.evaluations;
        if (reset) ++state.resets;
        return true;
    }
};

// The host can prepare, render, resize and dispose on different threads.
// Keep every XeSS API call on one thread for the entire context lifetime.
// The caller owns the command buffer and waits until recording is finished.
// The exchange uses a borrowed stack closure, with no allocation per frame.
class Owner {
    std::mutex mutex;
    std::condition_variable changed;
    void (*invoke)(void*){};
    void* argument{};
    bool done{};
    std::thread thread;
    void loop() {
        std::unique_lock lock(mutex);
        for (;;) {
            changed.wait(lock,[this]{ return done || invoke; });
            if (done) return;
            invoke(argument);
            invoke=nullptr;
            argument=nullptr;
            changed.notify_one();
        }
    }
public:
    Owner() : thread([this]{ loop(); }) {}
    ~Owner() {
        {
            std::lock_guard lock(mutex);
            done=true;
        }
        changed.notify_one();
        thread.join();
    }
    template<typename F> bool call(F job) {
        bool ok=false;
        auto work=[&]() noexcept {
            try { ok=job(); } catch (...) { ok=false; }
        };
        std::unique_lock lock(mutex);
        argument=&work;
        invoke=[](void* p){ (*static_cast<decltype(work)*>(p))(); };
        changed.notify_one();
        changed.wait(lock,[this]{ return !invoke; });
        return ok;
    }
};

struct Session {
    Runtime runtime;
    Owner owner;
    std::unique_ptr<Feature> feature;
    ~Session() { owner.call([&]{ feature.reset(); return true; }); }
    bool configure(Config& cfg) {
        auto next=std::make_unique<Feature>(runtime);
        bool active=next->prepare(cfg);
        cfg.state=next->state;
        if (active) feature=std::move(next);
        return active;
    }
};
}

EXPORT void forge_vk_xess_prepare_shared(void* context,const ForgeVulkanDevice* gpu,
                                         ForgeVulkanQueueGate gate) noexcept {
    auto* cfg=static_cast<Config*>(context);
    if (!cfg || !gpu || gpu->size!=sizeof(*gpu) || cfg->size!=sizeof(Config) ||
        cfg->mode>=std::size(modes) || !cfg->directory || !gate) return;
    try {
        auto session=std::make_unique<Session>();
        session->runtime.gate=gate;
        if (session->owner.call([&]{ return session->runtime.open(*cfg,*gpu) && session->configure(*cfg); }))
            cfg->session=session.release();
    } catch (...) { cfg->state.stage=10; }
}
EXPORT void forge_vk_xess_configure(void* context,const ForgeVulkanDevice* gpu) noexcept {
    auto* cfg=static_cast<Config*>(context);
    if (!cfg || !cfg->session || !gpu || cfg->size!=sizeof(Config) || gpu->size!=sizeof(*gpu)) return;
    auto* session=static_cast<Session*>(cfg->session);
    cfg->session=nullptr;
    if (gpu->device!=session->runtime.device || cfg->mode>=std::size(modes)) return;
    try { if (session->owner.call([&]{ return session->configure(*cfg); })) cfg->session=session; }
    catch (...) { cfg->state.stage=10; }
}
EXPORT int32_t forge_vk_xess_record(void* context,const ForgeVulkanFrame* frame) noexcept {
    auto* session=static_cast<Session*>(context);
    return session && frame && session->owner.call([&]{ return session->feature->record(*frame); });
}
EXPORT void forge_vk_xess_range(void* context,uint32_t sizes[6]) noexcept {
    const auto& f=*static_cast<Session*>(context)->feature;
    sizes[0]=f.minW; sizes[1]=f.minH;
    sizes[2]=f.state.width; sizes[3]=f.state.height;
    sizes[4]=f.maxW; sizes[5]=f.maxH;
}
EXPORT void forge_vk_xess_state(void* context,State* state) noexcept {
    *state=static_cast<Session*>(context)->feature->state;
}
EXPORT void forge_vk_xess_close(void* context) noexcept { delete static_cast<Session*>(context); }
