// Rust declaration of ForgeVulkanFrame in forge_renderer.h. Include in a module
// with ash::vk in scope. All handles are borrowed during recording.
#[repr(C)]
pub struct ForgeVulkanFrame {
    pub size: u32,
    pub version: u32,
    pub slot: u32,
    pub flags: u32,
    pub device: vk::Device,
    pub commands: vk::CommandBuffer,
    pub colour: vk::ImageView,
    pub depth: vk::ImageView,
    pub motion: vk::ImageView,
    pub output: vk::ImageView,
    pub width: u32,
    pub height: u32,
    pub output_width: u32,
    pub output_height: u32,
    pub scene_width: u32,
    pub scene_height: u32,
    pub offset: [f32; 2],
    pub current: u64,
    pub previous: u64,
    pub instance: vk::Instance,
    pub physical: vk::PhysicalDevice,
    pub get_proc: vk::PFN_vkGetDeviceProcAddr,
    pub colour_image: vk::Image,
    pub depth_image: vk::Image,
    pub motion_image: vk::Image,
    pub output_image: vk::Image,
}

#[repr(C)]
pub struct ForgeVulkanReconstruction {
    pub frame: ForgeVulkanFrame,
    pub history: vk::ImageView,
    pub prior_depth: vk::ImageView,
    pub prior_offset: [f32; 2],
    pub history_image: vk::Image,
    pub prior_depth_image: vk::Image,
}

/// Optional v8. The mask is sampled R8_UNORM at scene resolution. Both
/// handles are null when FORGE_VULKAN_REACTIVE is absent in frame.flags.
#[repr(C)]
pub struct ForgeVulkanReactive {
    pub base: ForgeVulkanReconstruction,
    pub mask: vk::ImageView,
    pub mask_image: vk::Image,
}

/// v11 preserves history across source resolution changes.
#[repr(C)]
pub struct ForgeVulkanDynamic {
    pub reactive: ForgeVulkanReactive,
    pub prior_width: u32,
    pub prior_height: u32,
}

/// v12 appends scene-resolution sampled images, in the order specified by
/// ForgeVulkanGuided, and the two unjittered camera matrices.
#[repr(C)]
pub struct ForgeVulkanGuided {
    pub base: ForgeVulkanDynamic,
    pub views: [vk::ImageView; 4],
    pub images: [vk::Image; 4],
    pub camera: [f32; 32],
}
