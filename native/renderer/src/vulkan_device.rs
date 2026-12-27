//! Optional Windows Vulkan device extensions for native reconstruction.
use super::*;
use ash::vk;
use std::ffi::c_char;

// Keep the normal wgpu feature chain. Bind the small, known XeSS 2.0
// feature set only as a unit. The module checks the live SDK requirements
// against that set again before creating a context.
unsafe fn supports_xess(instance: &ash::Instance, physical: vk::PhysicalDevice) -> bool {
    let mut mutable = vk::PhysicalDeviceMutableDescriptorTypeFeaturesEXT::default();
    let mut scalar = vk::PhysicalDeviceScalarBlockLayoutFeatures::default();
    let mut dot = vk::PhysicalDeviceShaderIntegerDotProductFeatures::default();
    let mut int8 = vk::PhysicalDeviceShaderFloat16Int8Features::default();
    let mut query = vk::PhysicalDeviceFeatures2::default()
        .push_next(&mut mutable)
        .push_next(&mut scalar)
        .push_next(&mut dot)
        .push_next(&mut int8);
    unsafe { instance.get_physical_device_features2(physical, &mut query) };
    query.features.shader_storage_image_write_without_format != 0
        && query.features.shader_storage_image_extended_formats != 0
        && mutable.mutable_descriptor_type != 0
        && scalar.scalar_block_layout != 0
        && dot.shader_integer_dot_product != 0
        && int8.shader_int8 != 0
}

pub(in crate::gpu) fn try_open(
    adapter: &Adapter,
    desc: &DeviceDescriptor<'_>,
) -> Option<(Device, Queue)> {
    let info = adapter.get_info();
    if info.backend != Backend::Vulkan {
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
            let caps = a.physical_device_capabilities();
            let ngx_names = [
                c"VK_NVX_binary_import",
                c"VK_NVX_image_view_handle",
                ash::khr::push_descriptor::NAME,
                ash::khr::buffer_device_address::NAME,
            ];
            let ngx = info.vendor == 0x10de && ngx_names.iter().all(|name| caps.supports_extension(name));
            let xess_name = ash::ext::mutable_descriptor_type::NAME;
            let xess = caps.supports_extension(xess_name)
                && a.shared_instance().instance_api_version() >= vk::API_VERSION_1_3
                && instance.get_physical_device_properties(physical).api_version >= vk::API_VERSION_1_3
                // wgpu would otherwise add the same Float16Int8 feature struct.
                && !features.contains(Features::SHADER_F16)
                && supports_xess(instance,physical);
            let queues = [vk::DeviceQueueCreateInfo::default()
                .queue_family_index(0)
                .queue_priorities(&[1., 0.5])];
            // If combined device creation fails, keep the previously working
            // NGX-only path, then let the caller request a normal wgpu device.
            for with_xess in [true, false] {
                if (with_xess && !xess) || (!with_xess && !ngx) {
                    continue;
                }
                let mut extensions = a.required_device_extensions(features);
                if ngx {
                    for name in ngx_names {
                        if !extensions.contains(&name) {
                            extensions.push(name)
                        }
                    }
                }
                if with_xess {
                    extensions.push(xess_name);
                }
                let names = extensions.iter().map(|s| s.as_ptr()).collect::<Vec<_>>();
                let mut flags = a.physical_device_features(&extensions, features);
                let mut mutable = vk::PhysicalDeviceMutableDescriptorTypeFeaturesEXT::default().mutable_descriptor_type(true);
                let mut scalar = vk::PhysicalDeviceScalarBlockLayoutFeatures::default().scalar_block_layout(true);
                let mut dot = vk::PhysicalDeviceShaderIntegerDotProductFeatures::default().shader_integer_dot_product(true);
                let mut int8 = vk::PhysicalDeviceShaderFloat16Int8Features::default().shader_int8(true);
                let core;
                let mut create = flags.add_to_device_create(
                    vk::DeviceCreateInfo::default()
                        .queue_create_infos(&queues)
                        .enabled_extension_names(&names),
                );
                if with_xess {
                    core = create.p_enabled_features.as_ref().copied().unwrap_or_default()
                        .shader_storage_image_write_without_format(true)
                        .shader_storage_image_extended_formats(true);
                    create = create.enabled_features(&core)
                        .push_next(&mut mutable)
                        .push_next(&mut scalar)
                        .push_next(&mut dot)
                        .push_next(&mut int8);
                }
                if let Ok(raw) = instance.create_device(physical, &create, None) {
                    return a.device_from_raw(raw, None, &extensions, features, &desc.memory_hints, 0, 0).ok();
                }
            }
            None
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

type Gate = unsafe extern "C" fn(Option<unsafe extern "C" fn(*mut c_void)>, *mut c_void) -> i32;
type SharedVisitor = unsafe extern "C" fn(*mut c_void, *const VulkanDevice, Gate);

unsafe extern "C" fn on_graphics_queue(
    work: Option<unsafe extern "C" fn(*mut c_void)>,
    context: *mut c_void,
) -> i32 {
    call(|gpu| {
        if !gpu.vulkan_setup {
            return Err("Vulkan device unavailable".into());
        }
        let work = work.ok_or("Missing Vulkan setup operation")?;
        unsafe { work(context) };
        Ok(())
    })
}

/// # Safety
/// Shared visitors must complete before shutdown and must not invoke
/// the gate inside recording or reenter the renderer while holding it.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_visit_vulkan_shared(
    visit: Option<SharedVisitor>,
    context: *mut c_void,
) -> i32 {
    struct Shared(SharedVisitor, *mut c_void);
    unsafe extern "C" fn forward(raw: *mut c_void, device: *const VulkanDevice) {
        let shared = unsafe { &*raw.cast::<Shared>() };
        unsafe { (shared.0)(shared.1, device, on_graphics_queue) };
    }
    let Some(visit) = visit else {
        return unsafe { forge_renderer_visit_vulkan(None, context) };
    };
    let mut shared = Shared(visit, context);
    unsafe { forge_renderer_visit_vulkan(Some(forward), (&raw mut shared).cast()) }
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
