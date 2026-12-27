#pragma once
#include "prepare_vk.h"
#include "resolve_vk.h"

namespace forge {
constexpr VkImageSubresourceRange colourRange{VK_IMAGE_ASPECT_COLOR_BIT,0,1,0,1};
constexpr auto readLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
constexpr auto writeLayout = VK_IMAGE_LAYOUT_GENERAL;

// Private linear surfaces are shared in command-buffer order. Each host slot
// owns two descriptor sets, recycled only after its fence has completed.
struct VulkanConversion {
    const vk::DispatchLoaderDynamic& api;
    VkDevice device;
    VkPhysicalDeviceMemoryProperties memory{};
    State state{};
    struct Surface {
        xess_vk_image_view_info info{};
        VkDeviceMemory allocation{};
    } colour, motion, depth, mask, output;
    VkDescriptorSetLayout bindings{};
    VkPipelineLayout layout{};
    VkDescriptorPool pool{};
    VkPipeline decode{}, encode{};
    VkDescriptorSet sets[FORGE_VULKAN_SLOTS*2]{};
    struct Grid { uint32_t w,h; float dx,dy; uint32_t masked; };

    VulkanConversion(const vk::DispatchLoaderDynamic& vkApi, VkDevice d, VkPhysicalDevice gpu)
        : api(vkApi), device(d) {
        api.vkGetPhysicalDeviceMemoryProperties(gpu,&memory);
    }
    VulkanConversion(const VulkanConversion&) = delete;
    ~VulkanConversion() {
        api.vkDestroyDescriptorPool(device,pool,nullptr);
        api.vkDestroyPipeline(device,decode,nullptr);
        api.vkDestroyPipeline(device,encode,nullptr);
        api.vkDestroyPipelineLayout(device,layout,nullptr);
        api.vkDestroyDescriptorSetLayout(device,bindings,nullptr);
        for (auto* s : {&colour,&motion,&depth,&mask,&output}) {
            api.vkDestroyImageView(device,s->info.imageView,nullptr);
            api.vkDestroyImage(device,s->info.image,nullptr);
            api.vkFreeMemory(device,s->allocation,nullptr);
        }
    }

    bool check(VkResult rc) {
        state.stage=5;
        state.result=uint32_t(rc);
        return rc==VK_SUCCESS;
    }
    bool image(Surface& target, VkFormat fmt, uint32_t width, uint32_t height) {
        auto& i=target.info;
        i={nullptr,nullptr,colourRange,fmt,width,height};
        VkImageCreateInfo ci{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
        ci.imageType=VK_IMAGE_TYPE_2D;
        ci.format=fmt;
        ci.extent={width,height,1};
        ci.mipLevels=ci.arrayLayers=1;
        ci.samples=VK_SAMPLE_COUNT_1_BIT;
        ci.usage=VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_STORAGE_BIT;
        if (!check(api.vkCreateImage(device,&ci,nullptr,&i.image))) return false;
        VkMemoryRequirements req{};
        api.vkGetImageMemoryRequirements(device,i.image,&req);
        VkMemoryAllocateInfo alloc{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
        alloc.allocationSize=req.size;
        for (uint32_t n=0;n<memory.memoryTypeCount;++n) {
            if (!(req.memoryTypeBits&(1u<<n)) ||
                !(memory.memoryTypes[n].propertyFlags&VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)) continue;
            alloc.memoryTypeIndex=n;
            if (check(api.vkAllocateMemory(device,&alloc,nullptr,&target.allocation))) break;
        }
        if (!target.allocation || !check(api.vkBindImageMemory(device,i.image,target.allocation,0))) return false;
        VkImageViewCreateInfo view{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
        view.image=i.image;
        view.viewType=VK_IMAGE_VIEW_TYPE_2D;
        view.format=fmt;
        view.subresourceRange=colourRange;
        return check(api.vkCreateImageView(device,&view,nullptr,&i.imageView));
    }

    template<size_t N> bool pipeline(const unsigned char (&bytes)[N], VkPipeline& target) {
        static_assert(N%4==0);
        uint32_t words[N/4];
        std::memcpy(words,bytes,N);
        VkShaderModuleCreateInfo shader{VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO};
        shader.codeSize=N;
        shader.pCode=words;
        VkShaderModule mod{};
        if (!check(api.vkCreateShaderModule(device,&shader,nullptr,&mod))) return false;
        VkComputePipelineCreateInfo ci{VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO};
        ci.stage={VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,nullptr,0,VK_SHADER_STAGE_COMPUTE_BIT,mod,"main"};
        ci.layout=layout;
        VkResult rc=api.vkCreateComputePipelines(device,nullptr,1,&ci,nullptr,&target);
        api.vkDestroyShaderModule(device,mod,nullptr);
        return check(rc);
    }
    static VkDescriptorType type(uint32_t n) {
        return (n<3 || n==6) ? VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE : VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
    }
    bool allocate(uint32_t w,uint32_t h,uint32_t outW,uint32_t outH) {
        if (!image(colour,VK_FORMAT_R16G16B16A16_SFLOAT,w,h) ||
            !image(motion,VK_FORMAT_R16G16_SFLOAT,w,h) ||
            !image(depth,VK_FORMAT_R32_SFLOAT,w,h) ||
            !image(mask,VK_FORMAT_R8_UNORM,w,h) ||
            !image(output,VK_FORMAT_R16G16B16A16_SFLOAT,outW,outH)) return false;
        VkDescriptorSetLayoutBinding entries[8]{};
        for (uint32_t n=0;n<8;++n) entries[n]={n,type(n),1,VK_SHADER_STAGE_COMPUTE_BIT};
        VkDescriptorSetLayoutCreateInfo desc{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};
        desc.bindingCount=8;
        desc.pBindings=entries;
        if (!check(api.vkCreateDescriptorSetLayout(device,&desc,nullptr,&bindings))) return false;
        VkPushConstantRange range{VK_SHADER_STAGE_COMPUTE_BIT,0,sizeof(Grid)};
        VkPipelineLayoutCreateInfo ci{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
        ci.setLayoutCount=ci.pushConstantRangeCount=1;
        ci.pSetLayouts=&bindings;
        ci.pPushConstantRanges=&range;
        if (!check(api.vkCreatePipelineLayout(device,&ci,nullptr,&layout))) return false;

        constexpr uint32_t count=FORGE_VULKAN_SLOTS*2;
        VkDescriptorPoolSize sizes[]={{type(0),4*count},{type(3),4*count}};
        VkDescriptorPoolCreateInfo pc{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};
        pc.maxSets=count;
        pc.poolSizeCount=2;
        pc.pPoolSizes=sizes;
        if (!check(api.vkCreateDescriptorPool(device,&pc,nullptr,&pool))) return false;
        VkDescriptorSetLayout layouts[count];
        for (auto& item:layouts) item=bindings;
        VkDescriptorSetAllocateInfo alloc{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};
        alloc.descriptorPool=pool;
        alloc.descriptorSetCount=count;
        alloc.pSetLayouts=layouts;
        return check(api.vkAllocateDescriptorSets(device,&alloc,sets)) &&
            pipeline(kPrepare,decode) && pipeline(kResolve,encode);
    }

    void transition(VkCommandBuffer cmd, std::initializer_list<Surface*> surfaces, bool ready) {
        VkImageMemoryBarrier barriers[5]{};
        uint32_t count=0;
        for (auto* surface:surfaces) {
            auto& b=barriers[count++];
            b.sType=VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
            b.image=surface->info.image;
            b.subresourceRange=colourRange;
            b.srcQueueFamilyIndex=b.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;
            b.oldLayout=ready ? writeLayout : VK_IMAGE_LAYOUT_UNDEFINED;
            b.newLayout=ready ? readLayout : writeLayout;
            b.srcAccessMask=VK_ACCESS_MEMORY_WRITE_BIT;
            b.dstAccessMask=ready ? VK_ACCESS_MEMORY_READ_BIT : VK_ACCESS_MEMORY_WRITE_BIT;
        }
        api.vkCmdPipelineBarrier(cmd,VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
            0,0,nullptr,0,nullptr,count,barriers);
    }
    void run(VkCommandBuffer cmd,VkPipeline pass,VkDescriptorSet set,const Grid& grid,
             const VkDescriptorImageInfo* views) {
        VkWriteDescriptorSet writes[8]{};
        uint32_t count=0;
        for (uint32_t n=0;n<8;++n) {
            if (!views[n].imageView) continue;
            writes[count++]={VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,nullptr,set,n,0,1,type(n),views+n};
        }
        api.vkUpdateDescriptorSets(device,count,writes,0,nullptr);
        api.vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_COMPUTE,pass);
        api.vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_COMPUTE,layout,0,1,&set,0,nullptr);
        api.vkCmdPushConstants(cmd,layout,VK_SHADER_STAGE_COMPUTE_BIT,0,sizeof(Grid),&grid);
        api.vkCmdDispatch(cmd,(grid.w+7)/8,(grid.h+7)/8,1);
    }
    void prepareInputs(VkCommandBuffer cmd,const ForgeVulkanFrame& f,const Grid& grid,uint64_t sourceMask) {
        // Keep the entire input set at the same allocation extent. A small
        // transient world mask may appear or disappear on any DRS step.
        transition(cmd,{&colour,&motion,&depth,&mask,&output},false);
        VkDescriptorImageInfo views[]={
            {nullptr,reinterpret_cast<VkImageView>(f.colour),readLayout},
            {nullptr,reinterpret_cast<VkImageView>(f.motion),readLayout},
            {nullptr,reinterpret_cast<VkImageView>(f.depth),VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL},
            {nullptr,colour.info.imageView,writeLayout},
            {nullptr,motion.info.imageView,writeLayout},
            {nullptr,depth.info.imageView,writeLayout},
            {nullptr,reinterpret_cast<VkImageView>(sourceMask?sourceMask:f.colour),readLayout},
            {nullptr,mask.info.imageView,writeLayout}};
        run(cmd,decode,sets[2*f.slot],grid,views);
        transition(cmd,{&colour,&motion,&depth,&mask},true);
    }
    void resolve(VkCommandBuffer cmd,const ForgeVulkanFrame& f) {
        transition(cmd,{&output},true);
        VkDescriptorImageInfo views[8]={
            {nullptr,output.info.imageView,readLayout},{},{},
            {nullptr,reinterpret_cast<VkImageView>(f.output),writeLayout}};
        run(cmd,encode,sets[2*f.slot+1],{f.output_width,f.output_height,0,0,0},views);
    }
};
}
