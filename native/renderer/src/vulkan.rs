//! Dedicated primary command buffers on wgpu's graphics queue. The renderer
//! lock serializes submissions. Images, views and descriptor slots stay live
//! until the matching VkFence completes, including across target replacement.
use super::native::{Inputs, SLOTS};
use super::*;
use ash::vk::{self, Handle};

include!("../vulkan_frame.rs");

fn view(v: &TextureView) -> Result<vk::ImageView, String> {
    unsafe { v.as_hal::<hal::api::Vulkan, _, _>(|v| v.map(|v| v.raw_handle())) }
        .ok_or_else(|| "Missing Vulkan view".into())
}
fn image(t: &Texture) -> Result<vk::Image, String> {
    unsafe { t.as_hal::<hal::api::Vulkan, _, _>(|t| t.map(|t| t.raw_handle())) }
        .ok_or_else(|| "Missing Vulkan image".into())
}
fn err(e: vk::Result) -> String {
    format!("Vulkan native pass: {e}")
}
#[derive(Default)]
struct Slot {
    fence: vk::Fence,
    pending: bool,
    held: Vec<(TextureView, Texture)>,
}
pub(super) struct NativePass {
    device: ash::Device,
    queue: vk::Queue,
    instance: vk::Instance,
    physical: vk::PhysicalDevice,
    get_proc: vk::PFN_vkGetDeviceProcAddr,
    pool: vk::CommandPool,
    buffers: Vec<vk::CommandBuffer>,
    slots: [Slot; SLOTS],
    next: usize,
}
impl NativePass {
    pub(super) fn new(device: &Device) -> Result<Self, String> {
        let (device, queue, instance, physical, get_proc, family) = unsafe {
            device.as_hal::<hal::api::Vulkan, _, _>(|d| {
                d.map(|d| {
                    let instance = d.shared_instance().raw_instance();
                    (
                        d.raw_device().clone(),
                        d.raw_queue(),
                        instance.handle(),
                        d.raw_physical_device(),
                        instance.fp_v1_0().get_device_proc_addr,
                        d.queue_family_index(),
                    )
                })
            })
        }
        .ok_or("Vulkan device unavailable")?;
        let pool = unsafe {
            device.create_command_pool(
                &vk::CommandPoolCreateInfo::default()
                    .flags(vk::CommandPoolCreateFlags::RESET_COMMAND_BUFFER)
                    .queue_family_index(family),
                None,
            )
        }
        .map_err(err)?;
        let mut pass = Self {
            device,
            queue,
            instance,
            physical,
            get_proc,
            pool,
            buffers: Vec::new(),
            slots: std::array::from_fn(|_| Slot::default()),
            next: 0,
        };
        unsafe {
            pass.buffers = pass
                .device
                .allocate_command_buffers(
                    &vk::CommandBufferAllocateInfo::default()
                        .command_pool(pool)
                        .level(vk::CommandBufferLevel::PRIMARY)
                        .command_buffer_count(SLOTS as u32),
                )
                .map_err(err)?;
            for slot in &mut pass.slots {
                slot.fence = pass
                    .device
                    .create_fence(&Default::default(), None)
                    .map_err(err)?;
            }
        }
        Ok(pass)
    }
    pub(super) fn available(&self, wait_us: u32) -> Result<bool, String> {
        let slot = &self.slots[self.next];
        if !slot.pending {
            return Ok(true);
        }
        let ready = unsafe { self.device.get_fence_status(slot.fence) }.map_err(err)?;
        if ready || wait_us == 0 {
            return Ok(ready);
        }
        // Wait only on the oldest slot, never the entire queue. A missed
        // budget skips the effect without resetting a live descriptor set.
        match unsafe {
            self.device
                .wait_for_fences(&[slot.fence], true, u64::from(wait_us) * 1000)
        } {
            Ok(()) => Ok(true),
            Err(vk::Result::TIMEOUT) => Ok(false),
            Err(e) => Err(err(e)),
        }
    }
    #[cfg(windows)]
    pub(super) fn idle(&self) -> Result<bool, String> {
        for slot in &self.slots {
            if slot.pending && !unsafe { self.device.get_fence_status(slot.fence) }.map_err(err)? {
                return Ok(false);
            }
        }
        Ok(true)
    }
    pub(super) fn drain(&mut self) -> Result<(), String> {
        for slot in &mut self.slots {
            if slot.pending {
                unsafe { self.device.wait_for_fences(&[slot.fence], true, u64::MAX) }
                    .map_err(err)?;
                slot.pending = false;
            }
            slot.held.clear();
        }
        Ok(())
    }

    pub(super) fn record(
        &mut self,
        input: &Inputs<'_>,
        prior: Option<&native::History>,
        output: &Image,
        effect: &mut NativeEffect,
    ) -> Result<bool, String> {
        let Inputs {
            colour,
            view: colour_view,
            depth,
            motion,
            mask,
            dst,
            reversed,
            temporal,
            token,
            ..
        } = *input;
        let commands = self.buffers[self.next];
        let frame = ForgeVulkanFrame {
            size: if effect.version == 12 {
                size_of::<ForgeVulkanGuided>()
            } else if effect.version == 11 {
                size_of::<ForgeVulkanDynamic>()
            } else if effect.version == 8 {
                size_of::<ForgeVulkanReactive>()
            } else if prior.is_some() {
                size_of::<ForgeVulkanReconstruction>()
            } else {
                size_of::<ForgeVulkanFrame>()
            } as u32,
            version: effect.version,
            slot: self.next as u32,
            flags: (if prior.is_some() {
                4
            } else {
                u32::from(temporal.is_some())
            }) | (u32::from(reversed) << 1)
                | (u32::from(mask.is_some()) << 3),
            device: self.device.handle(),
            commands,
            colour: view(colour_view)?,
            depth: view(&depth.view)?,
            motion: motion
                .map(|m| view(&m.view))
                .transpose()?
                .unwrap_or_default(),
            output: view(&output.view)?,
            width: colour.width(),
            height: colour.height(),
            output_width: dst.0,
            output_height: dst.1,
            scene_width: depth.texture.width(),
            scene_height: depth.texture.height(),
            offset: temporal.map_or([0.; 2], |t| t.offset),
            current: token,
            previous: prior.map_or_else(|| temporal.map_or(0, |t| t.previous), |h| h.token),
            instance: self.instance,
            physical: self.physical,
            get_proc: self.get_proc,
            colour_image: image(colour)?,
            depth_image: image(&depth.texture)?,
            motion_image: motion
                .map(|m| image(&m.texture))
                .transpose()?
                .unwrap_or_default(),
            output_image: image(&output.texture)?,
        };
        let payload = ForgeVulkanReconstruction {
            frame,
            history: prior
                .map(|h| view(&h.colour.view))
                .transpose()?
                .unwrap_or_default(),
            prior_depth: prior
                .map(|h| view(&h.depth.view))
                .transpose()?
                .unwrap_or_default(),
            prior_offset: prior.map_or([0.; 2], |h| h.offset),
            history_image: prior
                .map(|h| image(&h.colour.texture))
                .transpose()?
                .unwrap_or_default(),
            prior_depth_image: prior
                .map(|h| image(&h.depth.texture))
                .transpose()?
                .unwrap_or_default(),
        };
        let payload = ForgeVulkanReactive {
            base: payload,
            mask: mask.map(|m| view(&m.view)).transpose()?.unwrap_or_default(),
            mask_image: mask
                .map(|m| image(&m.texture))
                .transpose()?
                .unwrap_or_default(),
        };
        let payload = ForgeVulkanDynamic {
            reactive: payload,
            prior_width: prior.map_or(0, |h| h.depth.texture.width()),
            prior_height: prior.map_or(0, |h| h.depth.texture.height()),
        };
        // The v12 payload owns the entire prefix so a C recorder may
        // safely inspect the suffix using the original pointer provenance.
        let mut payload = ForgeVulkanGuided {
            base: payload,
            views: Default::default(),
            images: Default::default(),
            camera: [0.; 32],
        };
        if let Some((camera, guides)) = input.guides {
            payload.camera = *camera;
            for (i, plane) in guides.iter().enumerate() {
                payload.views[i] = view(&plane.view)?;
                payload.images[i] = image(&plane.texture)?;
            }
        }
        let frame = &payload.base.reactive.base.frame;
        let slot = &mut self.slots[self.next];
        let dev = &self.device;
        let attachment = vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL;
        let general = vk::ImageLayout::GENERAL;
        let out = vk::ImageMemoryBarrier::default()
            .image(frame.output_image)
            .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
            .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
            .subresource_range(
                vk::ImageSubresourceRange::default()
                    .aspect_mask(vk::ImageAspectFlags::COLOR)
                    .level_count(1)
                    .layer_count(1),
            );
        let all = vk::PipelineStageFlags::ALL_COMMANDS;
        let write = vk::AccessFlags::MEMORY_WRITE;
        let read = vk::AccessFlags::MEMORY_READ;
        // The resource handoff submitted immediately before us declared all
        // sampled views, and the output as a colour attachment. Restore the
        // same layout before the next wgpu encoder takes ownership.
        unsafe {
            dev.reset_command_buffer(commands, Default::default())
                .map_err(err)?;
            slot.pending = false;
            slot.held.clear();
            dev.begin_command_buffer(
                commands,
                &vk::CommandBufferBeginInfo::default()
                    .flags(vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT),
            )
            .map_err(err)?;
            dev.cmd_pipeline_barrier(
                commands,
                all,
                all,
                Default::default(),
                &[vk::MemoryBarrier::default()
                    .src_access_mask(write)
                    .dst_access_mask(read)],
                &[],
                &[out
                    .old_layout(attachment)
                    .new_layout(general)
                    .src_access_mask(write)
                    .dst_access_mask(write | read)],
            );
            if effect.record.unwrap()(
                effect.context,
                (&payload as *const ForgeVulkanGuided).cast(),
            ) != 1
            {
                // A recorder may decline after recording some commands.
                dev.reset_command_buffer(commands, Default::default())
                    .map_err(err)?;
                return Ok(false);
            }
            dev.cmd_pipeline_barrier(
                commands,
                all,
                all,
                Default::default(),
                &[],
                &[],
                &[out
                    .old_layout(general)
                    .new_layout(attachment)
                    .src_access_mask(write)
                    .dst_access_mask(read | write)],
            );
            dev.end_command_buffer(commands).map_err(err)?;
            slot.held.extend([
                (colour_view.clone(), colour.clone()),
                (depth.view.clone(), depth.texture.clone()),
                (output.view.clone(), output.texture.clone()),
            ]);
            for m in [motion, mask].into_iter().flatten() {
                slot.held.push((m.view.clone(), m.texture.clone()));
            }
            if let Some((_, guides)) = input.guides {
                for plane in guides {
                    slot.held.push((plane.view.clone(), plane.texture.clone()));
                }
            }
            if let Some(h) = prior {
                for plane in [&h.colour, &h.depth] {
                    slot.held.push((plane.view.clone(), plane.texture.clone()));
                }
            }
            dev.reset_fences(&[slot.fence]).map_err(err)?;
            dev.queue_submit(
                self.queue,
                &[vk::SubmitInfo::default().command_buffers(&[commands])],
                slot.fence,
            )
            .map_err(err)?;
            slot.pending = true;
        }
        self.next = (self.next + 1) % SLOTS;
        Ok(true)
    }
}
impl Drop for NativePass {
    fn drop(&mut self) {
        let _ = self.drain();
        unsafe {
            for s in &self.slots {
                if !s.fence.is_null() {
                    self.device.destroy_fence(s.fence, None);
                }
            }
            self.device.destroy_command_pool(self.pool, None);
        }
    }
}
