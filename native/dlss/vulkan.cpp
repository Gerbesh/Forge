// Optional NGX plug-in for Forge's Windows Vulkan device. No import library
// for Vulkan: use exactly the loader and dispatch table owned by wgpu.
#define VK_NO_PROTOTYPES
#include <vulkan/vulkan.h>
#include <nvsdk_ngx_helpers.h>
#include <nvsdk_ngx_helpers_vk.h>
#ifdef FORGE_RAY_RECONSTRUCTION
#include <nvsdk_ngx_helpers_dlssd_d3d.h>
#include <nvsdk_ngx_helpers_dlssd_vk.h>
#endif
#include <atomic>
#include <cstring>
#include <iterator>
#include <memory>
#include <string>
#include "forge_renderer.h"
#include "forge_reconstruction.h"

#define EXPORT extern "C" __declspec(dllexport)
namespace {
using forge::Config;
using forge::State;
std::atomic_flag occupied = ATOMIC_FLAG_INIT;
constexpr NVSDK_NGX_PerfQuality_Value modes[] = {
    NVSDK_NGX_PerfQuality_Value_DLAA, NVSDK_NGX_PerfQuality_Value_MaxQuality,
    NVSDK_NGX_PerfQuality_Value_Balanced, NVSDK_NGX_PerfQuality_Value_MaxPerf,
    NVSDK_NGX_PerfQuality_Value_UltraPerformance
};

bool extensions(const VkExtensionProperties* required, uint32_t count,
                const char* const* names, uint32_t n) {
    for (uint32_t i = 0; i < count; ++i) {
        uint32_t k = 0;
        while (k < n && strcmp(names[k], required[i].extensionName)) ++k;
        if (k == n) return false;
    }
    return true;
}

struct Setup {
    VkDevice device;
    PFN_vkGetDeviceProcAddr proc;
    VkCommandPool pool{};
    VkCommandBuffer cmd{};
    VkFence fence{};
    State& state;
    Setup(const ForgeVulkanDevice& gpu, State& s) :
        device(static_cast<VkDevice>(gpu.device)),
        proc(reinterpret_cast<PFN_vkGetDeviceProcAddr>(gpu.get_device_proc)), state(s) {}
    ~Setup() {
        if (pool) get<PFN_vkDestroyCommandPool>("vkDestroyCommandPool")(device, pool, nullptr);
        if (fence) get<PFN_vkDestroyFence>("vkDestroyFence")(device, fence, nullptr);
    }
    template<typename T> T get(const char* name) {
        return reinterpret_cast<T>(proc(device, name));
    }
    bool check(VkResult result) {
        if (!result) return true;
        state.stage = 16;
        state.result = static_cast<uint32_t>(result);
        return false;
    }
    bool begin(uint32_t family) {
        VkCommandPoolCreateInfo pc{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
        pc.queueFamilyIndex = family;
        if (!check(get<PFN_vkCreateCommandPool>("vkCreateCommandPool")(device, &pc, nullptr, &pool))) return false;
        VkCommandBufferAllocateInfo ac{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
        ac.commandPool = pool;
        ac.commandBufferCount = 1;
        ac.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
        VkCommandBufferBeginInfo bc{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
        bc.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
        return check(get<PFN_vkAllocateCommandBuffers>("vkAllocateCommandBuffers")(device, &ac, &cmd)) &&
            check(get<PFN_vkBeginCommandBuffer>("vkBeginCommandBuffer")(cmd, &bc));
    }
    bool finish(VkQueue queue) {
        VkFenceCreateInfo fc{VK_STRUCTURE_TYPE_FENCE_CREATE_INFO};
        VkSubmitInfo info{VK_STRUCTURE_TYPE_SUBMIT_INFO};
        info.commandBufferCount = 1;
        info.pCommandBuffers = &cmd;
        return check(get<PFN_vkEndCommandBuffer>("vkEndCommandBuffer")(cmd)) &&
            check(get<PFN_vkCreateFence>("vkCreateFence")(device, &fc, nullptr, &fence)) &&
            check(get<PFN_vkQueueSubmit>("vkQueueSubmit")(queue, 1, &info, fence)) &&
            check(get<PFN_vkWaitForFences>("vkWaitForFences")(device, 1, &fence, VK_TRUE, UINT64_MAX));
    }
};

struct Feature {
    State state{};
    NVSDK_NGX_Parameter* params = nullptr;
    NVSDK_NGX_Handle* handle = nullptr;
    uint32_t width = 0, height = 0, minW = 0, minH = 0, maxW = 0, maxH = 0;
    bool reversed = false, guided = false;
    uint64_t previous = 0;

    ~Feature() {
        if (handle) NVSDK_NGX_VULKAN_ReleaseFeature(handle);
        if (params) NVSDK_NGX_VULKAN_DestroyParameters(params);
    }
    bool ok(uint32_t stage, NVSDK_NGX_Result result) {
        state.stage = stage;
        state.result = static_cast<uint32_t>(result);
        return NVSDK_NGX_SUCCEED(result);
    }
    bool create(const ForgeVulkanDevice& gpu, const Config& cfg) {
        if (!ok(2, NVSDK_NGX_VULKAN_GetCapabilityParameters(&params))) return false;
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
            int error = 0;
            NVSDK_NGX_Parameter_GetI(params, failure, &error);
            state.result = static_cast<uint32_t>(error);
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
            (!cfg.mode && (state.width != width || state.height != height))) return false;
        if (!cfg.mode || !minW || !minH || minW > state.width || minH > state.height ||
            maxW < state.width || maxH < state.height || maxW > width || maxH > height) {
            minW = maxW = state.width;
            minH = maxH = state.height;
        }
        Setup setup(gpu, state);
        if (!setup.begin(gpu.family)) return false;
        NVSDK_NGX_DLSS_Create_Params p{};
        p.Feature.InWidth = state.width;
        p.Feature.InHeight = state.height;
        p.Feature.InTargetWidth = width;
        p.Feature.InTargetHeight = height;
        p.Feature.InPerfQualityValue = mode;
        p.InFeatureCreateFlags = NVSDK_NGX_DLSS_Feature_Flags_MVLowRes |
            NVSDK_NGX_DLSS_Feature_Flags_MVJittered | NVSDK_NGX_DLSS_Feature_Flags_AutoExposure;
        if (reversed) p.InFeatureCreateFlags |= NVSDK_NGX_DLSS_Feature_Flags_DepthInverted;
#ifdef FORGE_RAY_RECONSTRUCTION
        if (guided) {
            NVSDK_NGX_DLSSD_Create_Params ray{};
            ray.InWidth = state.width;
            ray.InHeight = state.height;
            ray.InTargetWidth = width;
            ray.InTargetHeight = height;
            ray.InPerfQualityValue = mode;
            ray.InFeatureCreateFlags = p.InFeatureCreateFlags & ~NVSDK_NGX_DLSS_Feature_Flags_AutoExposure;
            ray.InDenoiseMode = NVSDK_NGX_DLSS_Denoise_Mode_DLUnified;
            ray.InRoughnessMode = NVSDK_NGX_DLSS_Roughness_Mode_Packed;
            ray.InUseHWDepth = NVSDK_NGX_DLSS_Depth_Type_HW;
            if (!ok(6, NGX_VULKAN_CREATE_DLSSD_EXT1(setup.device, setup.cmd, 1, 1, &handle, params, &ray))) return false;
        } else
#endif
        if (!ok(6, NGX_VULKAN_CREATE_DLSS_EXT1(setup.device, setup.cmd, 1, 1, &handle, params, &p))) return false;
        return setup.finish(static_cast<VkQueue>(gpu.queue));
    }
    bool record(const ForgeVulkanFrame& f) {
        const bool fixed = f.version == 8 && f.size >= sizeof(ForgeVulkanReactive) &&
            f.width == state.width && f.height == state.height;
        const bool dynamic = f.version == 11 && f.size >= sizeof(ForgeVulkanDynamic);
        const bool guides = f.version == 12 && f.size >= sizeof(ForgeVulkanGuided);
        if ((guided ? !guides : !fixed && !dynamic) ||
            !(f.flags & FORGE_VULKAN_RECONSTRUCT) || !f.motion || !f.motion_image ||
            f.width < minW || f.width > maxW || f.height < minH || f.height > maxH ||
            f.output_width != width || f.output_height != height ||
            f.width != f.scene_width || f.height != f.scene_height ||
            ((f.flags & FORGE_VULKAN_REVERSED) != 0) != reversed) {
            state.stage = 7; state.result = 0; previous = 0;
            return false;
        }
        const auto& vk = reinterpret_cast<const ForgeVulkanReactive&>(f);
        auto image = [&](uint64_t view, uint64_t img, VkFormat fmt, bool out = false) {
            const VkImageAspectFlags aspect = fmt == VK_FORMAT_D32_SFLOAT ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
            return NVSDK_NGX_Create_ImageView_Resource_VK(reinterpret_cast<VkImageView>(view),
                reinterpret_cast<VkImage>(img), {aspect,0,1,0,1}, fmt, out ? width : f.width, out ? height : f.height, out);
        };
        auto colour = image(f.colour, f.colour_image, VK_FORMAT_B8G8R8A8_UNORM);
        auto output = image(f.output, f.output_image, VK_FORMAT_R8G8B8A8_UNORM, true);
        auto motion = image(f.motion, f.motion_image, VK_FORMAT_R16G16B16A16_SFLOAT);
        auto depth = image(f.depth, f.depth_image, VK_FORMAT_D32_SFLOAT);
        auto mask = image(vk.mask, vk.mask_image, VK_FORMAT_R8_UNORM);
        NVSDK_NGX_VK_DLSS_Eval_Params p{};
        p.Feature.pInColor = &colour;
        p.Feature.pInOutput = &output;
        p.pInMotionVectors = &motion;
        p.pInDepth = &depth;
        if (f.flags & FORGE_VULKAN_REACTIVE) p.pInBiasCurrentColorMask = &mask;
        p.InRenderSubrectDimensions = { f.width, f.height };
        p.InJitterOffsetX = f.offset[0];
        p.InJitterOffsetY = f.offset[1];
        p.InMVScaleX = p.InMVScaleY = 1.f;
        p.InReset = !previous || previous != f.previous;
        const auto cmd = static_cast<VkCommandBuffer>(f.commands);
        NVSDK_NGX_Result result;
#ifdef FORGE_RAY_RECONSTRUCTION
        if (guided) {
            const auto& g = reinterpret_cast<const ForgeVulkanGuided&>(f);
            for (size_t i = 0; i < std::size(g.views); ++i) {
                if (!g.views[i] || !g.images[i]) {
                    state.stage = 7; state.result = 0; previous = 0;
                    return false;
                }
            }
            auto diffuse = image(g.views[0], g.images[0], VK_FORMAT_R8G8B8A8_UNORM);
            auto specular = image(g.views[1], g.images[1], VK_FORMAT_R8G8B8A8_UNORM);
            auto normal = image(g.views[2], g.images[2], VK_FORMAT_R16G16B16A16_SFLOAT);
            auto distance = image(g.views[3], g.images[3], VK_FORMAT_R16_SFLOAT);
            NVSDK_NGX_VK_DLSSD_Eval_Params ray{};
            ray.pInColor = &colour;
            ray.pInOutput = &output;
            ray.pInDepth = &depth;
            ray.pInMotionVectors = &motion;
            ray.pInBiasCurrentColorMask = p.pInBiasCurrentColorMask;
            ray.InRenderSubrectDimensions = p.InRenderSubrectDimensions;
            ray.InJitterOffsetX = p.InJitterOffsetX;
            ray.InJitterOffsetY = p.InJitterOffsetY;
            ray.InMVScaleX = ray.InMVScaleY = 1.f;
            ray.InReset = p.InReset;
            ray.pInDiffuseAlbedo = &diffuse;
            ray.pInSpecularAlbedo = &specular;
            ray.pInNormals = &normal;
            ray.pInSpecularHitDistance = &distance;
            ray.pInWorldToViewMatrix = const_cast<float*>(g.world_to_view);
            ray.pInViewToClipMatrix = const_cast<float*>(g.view_to_clip);
            result = NGX_VULKAN_EVALUATE_DLSSD_EXT(cmd, handle, params, &ray);
        } else
#endif
        result = NGX_VULKAN_EVALUATE_DLSS_EXT(cmd, handle, params, &p);
        if (!ok(8, result)) {
            previous = 0;
            return false;
        }
        previous = f.current;
        ++state.evaluations;
        if (p.InReset) ++state.resets;
        return true;
    }
};

struct Session {
    VkDevice device{};
    std::wstring directory, cache;
    std::string project;
    const wchar_t* path = nullptr;
    NVSDK_NGX_FeatureCommonInfo common{};
    bool initialized = false;
    std::unique_ptr<Feature> feature;
    ~Session() {
        feature.reset();
        if (initialized) NVSDK_NGX_VULKAN_Shutdown1(device);
    }
    bool configure(Config& cfg, const ForgeVulkanDevice& gpu, bool guided) {
        if (feature && guided != feature->guided && !supports(cfg, gpu, guided)) return false;
        auto next = std::make_unique<Feature>();
        next->guided = guided;
        bool active = next->create(gpu, cfg);
        cfg.state = next->state;
        if (active) feature = std::move(next);
        return active;
    }
    bool supports(Config& cfg, const ForgeVulkanDevice& gpu, bool guided) {
        auto instance = static_cast<VkInstance>(gpu.instance);
        auto physical = static_cast<VkPhysicalDevice>(gpu.physical);
        NVSDK_NGX_FeatureDiscoveryInfo di{};
        di.SDKVersion = NVSDK_NGX_Version_API;
        di.FeatureID = guided ? NVSDK_NGX_Feature_RayReconstruction : NVSDK_NGX_Feature_SuperSampling;
        di.Identifier.IdentifierType = NVSDK_NGX_Application_Identifier_Type_Project_Id;
        di.Identifier.v.ProjectDesc = {project.c_str(), NVSDK_NGX_ENGINE_TYPE_CUSTOM, "Forge 0.4"};
        di.ApplicationDataPath = cache.c_str();
        di.FeatureInfo = &common;
        uint32_t count = 0;
        VkExtensionProperties* list = nullptr;
        cfg.state.stage = 17;
        auto r = NVSDK_NGX_VULKAN_GetFeatureInstanceExtensionRequirements(&di, &count, &list);
        cfg.state.result = static_cast<uint32_t>(r);
        if (!NVSDK_NGX_SUCCEED(r) || !extensions(list, count, gpu.instance_extensions, gpu.instance_count)) return false;
        count = 0;
        list = nullptr;
        r = NVSDK_NGX_VULKAN_GetFeatureDeviceExtensionRequirements(instance, physical, &di, &count, &list);
        cfg.state.result = static_cast<uint32_t>(r);
        return NVSDK_NGX_SUCCEED(r) && extensions(list, count, gpu.device_extensions, gpu.device_count);
    }
    bool prepare(Config& cfg, const ForgeVulkanDevice& gpu, bool guided) {
        device = static_cast<VkDevice>(gpu.device);
        auto instance = static_cast<VkInstance>(gpu.instance);
        auto physical = static_cast<VkPhysicalDevice>(gpu.physical);
        directory = cfg.directory;
        cache = cfg.cache;
        project = cfg.project;
        path = directory.c_str();
        common.PathListInfo = { &path, 1 };
        if (!supports(cfg, gpu, guided)) return false;
        auto r = NVSDK_NGX_VULKAN_Init_with_ProjectID(project.c_str(), NVSDK_NGX_ENGINE_TYPE_CUSTOM, "Forge 0.4",
            cache.c_str(), instance, physical, device, reinterpret_cast<PFN_vkGetInstanceProcAddr>(gpu.get_instance_proc),
            reinterpret_cast<PFN_vkGetDeviceProcAddr>(gpu.get_device_proc), &common);
        cfg.state.stage = 1;
        cfg.state.result = static_cast<uint32_t>(r);
        initialized = NVSDK_NGX_SUCCEED(r);
        return initialized && configure(cfg, gpu, guided);
    }
};
}

static void prepare(void* context, const ForgeVulkanDevice* gpu, bool guided) noexcept {
    auto* cfg = static_cast<Config*>(context);
    if (!cfg || cfg->size != sizeof(Config) || cfg->mode >= std::size(modes) ||
        !gpu || gpu->size != sizeof(*gpu) || !cfg->directory || !cfg->cache || !cfg->project) return;
    if (occupied.test_and_set()) { cfg->state.stage = 9; return; }
    try {
        auto session = std::make_unique<Session>();
        if (session->prepare(*cfg, *gpu, guided)) {
            cfg->session = session.release();
            return;
        }
    } catch (...) { cfg->state.stage = 10; }
    occupied.clear();
}

EXPORT void forge_vk_dlss_prepare(void* context, const ForgeVulkanDevice* gpu) noexcept {
    prepare(context, gpu, false);
}
#ifdef FORGE_RAY_RECONSTRUCTION
EXPORT void forge_vk_dlss_prepare_ray(void* context, const ForgeVulkanDevice* gpu) noexcept {
    prepare(context, gpu, true);
}
#endif

// Reconfiguration also uses the dedicated setup queue. Only the renderer
// submits the evaluation command buffer, on its own graphics queue.
static void configure(void* context, const ForgeVulkanDevice* gpu, bool toggle) noexcept {
    auto* cfg = static_cast<Config*>(context);
    if (!cfg || !cfg->session || !gpu || cfg->size != sizeof(Config) || gpu->size != sizeof(*gpu)) return;
    auto* session = static_cast<Session*>(cfg->session);
    cfg->session = nullptr;
    if (gpu->device != session->device || cfg->mode >= std::size(modes)) return;
    try {
        if (session->configure(*cfg, *gpu, session->feature->guided != toggle)) cfg->session = session;
    } catch (...) { cfg->state.stage = 10; }
}

EXPORT void forge_vk_dlss_configure(void* context, const ForgeVulkanDevice* gpu) noexcept {
    configure(context, gpu, false);
}
#ifdef FORGE_RAY_RECONSTRUCTION
// The host requests this visitor exactly once when crossing between SR and RR.
EXPORT void forge_vk_dlss_switch(void* context, const ForgeVulkanDevice* gpu) noexcept {
    configure(context, gpu, true);
}
#endif

EXPORT int32_t forge_vk_dlss_record(void* context, const ForgeVulkanFrame* frame) noexcept {
    auto* session = static_cast<Session*>(context);
    return session && frame && session->device == frame->device && session->feature->record(*frame);
}
EXPORT void forge_vk_dlss_range(void* context, uint32_t dimensions[6]) noexcept {
    const auto& f = *static_cast<Session*>(context)->feature;
    dimensions[0] = f.minW; dimensions[1] = f.minH;
    dimensions[2] = f.state.width; dimensions[3] = f.state.height;
    dimensions[4] = f.maxW; dimensions[5] = f.maxH;
}
EXPORT void forge_vk_dlss_state(void* context, State* state) noexcept {
    *state = static_cast<Session*>(context)->feature->state;
}
EXPORT void forge_vk_dlss_close(void* context) noexcept {
    delete static_cast<Session*>(context);
    occupied.clear();
}
