//! Optional Windows Vulkan device extensions for native reconstruction.
use super::*;
use ash::vk;
use std::ffi::c_char;

// Ask wgpu for its normal extensions and feature chain, adding only extensions
// advertised by this NVIDIA adapter. On any failure use request_device instead.
// Plug-ins must still check their actual requirements against the enabled lists.
pub(in crate::gpu) fn try_open(
    adapter: &Adapter,
    desc: &DeviceDescriptor<'_>,
) -> Option<(Device, Queue)> {
    let info = adapter.get_info();
    if info.backend != Backend::Vulkan || info.vendor != 0x10de {
        return None;
    }
    let features = desc.required_features;
    // SAFETY: The device, feature chain and queue all belong to this exact
    // adapter. As in wgpu-hal's Vulkan open, queue 0 in family 0 is used.
    let open = unsafe {
        adapter.as_hal::<hal::api::Vulkan, _, _>(|a| {
            let a = a?;
            let physical = a.raw_physical_device();
            let instance = a.shared_instance().raw_instance();
            let queues = instance.get_physical_device_queue_family_properties(physical);
            if queues.first()?.queue_count < 2
                || !queues
                    .first()?
                    .queue_flags
                    .contains(vk::QueueFlags::GRAPHICS | vk::QueueFlags::COMPUTE)
            {
                return None;
            }
            let mut extensions = a.required_device_extensions(features);
            for name in [
                c"VK_NVX_binary_import",
                c"VK_NVX_image_view_handle",
                ash::khr::push_descriptor::NAME,
                ash::khr::buffer_device_address::NAME,
            ] {
                if !a.physical_device_capabilities().supports_extension(name) {
                    return None;
                }
                if !extensions.contains(&name) {
                    extensions.push(name)
                }
            }
            let names = extensions.iter().map(|s| s.as_ptr()).collect::<Vec<_>>();
            let mut flags = a.physical_device_features(&extensions, features);
            let queues = [vk::DeviceQueueCreateInfo::default()
                .queue_family_index(0)
                .queue_priorities(&[1., 0.5])];
            let create = flags.add_to_device_create(
                vk::DeviceCreateInfo::default()
                    .queue_create_infos(&queues)
                    .enabled_extension_names(&names),
            );
            let raw = instance.create_device(physical, &create, None).ok()?;
            a.device_from_raw(raw, None, &extensions, features, &desc.memory_hints, 0, 0)
                .ok()
        })
    }?;
    unsafe { adapter.create_device_from_hal::<hal::api::Vulkan>(open, desc, None) }.ok()
}

#[repr(C)]
pub struct VulkanDevice {
    size: u32,
    family: u32,
    instance: vk::Instance,
    physical: vk::PhysicalDevice,
    device: vk::Device,
    queue: vk::Queue,
    get_instance_proc: vk::PFN_vkGetInstanceProcAddr,
    get_device_proc: vk::PFN_vkGetDeviceProcAddr,
    instance_count: u32,
    device_count: u32,
    instance_extensions: *const *const c_char,
    device_extensions: *const *const c_char,
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_vulkan_setup_available() -> u32 {
    let gpu = crate::GPU.lock().unwrap_or_else(|e| e.into_inner());
    u32::from(gpu.as_ref().is_some_and(|g| g.vulkan_setup))
}

/// # Safety
/// The callback must obey the borrowed pointer and queue rules in forge_renderer.h.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_visit_vulkan(
    visit: Option<unsafe extern "C" fn(*mut c_void, *const VulkanDevice)>,
    context: *mut c_void,
) -> i32 {
    // Host access to queue 1 is serialized independently from queue 0. Keep
    // the wgpu device alive, but drop the global GPU lock before NGX setup.
    static SETUP: std::sync::Mutex<()> = std::sync::Mutex::new(());
    let _guard = SETUP.lock().unwrap_or_else(|e| e.into_inner());
    let mut lease = None;
    let status = call(|gpu| {
        let visitor = visit.ok_or("Missing Vulkan device visitor")?;
        if !gpu.vulkan_setup {
            return Err("Vulkan device unavailable".into());
        }
        // Finish the HAL borrow before the plug-in starts creating resources.
        let (mut data, ie, de) = unsafe {
            gpu.device.as_hal::<hal::api::Vulkan, _, _>(|d| {
                d.map(|d| {
                    let shared = d.shared_instance();
                    let instance = shared.raw_instance();
                    let ie = shared
                        .extensions()
                        .iter()
                        .map(|s| s.as_ptr())
                        .collect::<Vec<_>>();
                    let de = d
                        .enabled_device_extensions()
                        .iter()
                        .map(|s| s.as_ptr())
                        .collect::<Vec<_>>();
                    (
                        VulkanDevice {
                            size: size_of::<VulkanDevice>() as u32,
                            family: d.queue_family_index(),
                            instance: instance.handle(),
                            physical: d.raw_physical_device(),
                            device: d.raw_device().handle(),
                            queue: d.raw_device().get_device_queue(d.queue_family_index(), 1),
                            get_instance_proc: shared.entry().static_fn().get_instance_proc_addr,
                            get_device_proc: instance.fp_v1_0().get_device_proc_addr,
                            instance_count: ie.len() as u32,
                            device_count: de.len() as u32,
                            instance_extensions: std::ptr::null(),
                            device_extensions: std::ptr::null(),
                        },
                        ie,
                        de,
                    )
                })
            })
        }
        .ok_or("Vulkan device unavailable")?;
        data.instance_extensions = ie.as_ptr();
        data.device_extensions = de.as_ptr();
        lease = Some((gpu.device.clone(), ie, de, visitor, data));
        Ok(())
    });
    if let Some((_device, _ie, _de, visitor, data)) = lease {
        unsafe { visitor(context, &data) }
    }
    status
}
