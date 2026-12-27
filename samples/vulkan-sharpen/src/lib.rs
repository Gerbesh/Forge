//! Minimal native compute pass. No Vulkan loader, surface or queue of our own.
use ash::vk::{self, Handle};
use std::io::Cursor;
include!("../../../native/renderer/vulkan_frame.rs");
const SLOTS: usize = 4;
const COMPUTE: vk::ShaderStageFlags = vk::ShaderStageFlags::COMPUTE;

struct Pipeline {
    dev: ash::Device,
    sampler: vk::Sampler,
    layout: vk::DescriptorSetLayout,
    pool: vk::DescriptorPool,
    sets: Vec<vk::DescriptorSet>,
    root: vk::PipelineLayout,
    pipeline: vk::Pipeline,
}
impl Drop for Pipeline {
    fn drop(&mut self) {
        unsafe {
            self.dev.destroy_pipeline(self.pipeline, None);
            self.dev.destroy_pipeline_layout(self.root, None);
            self.dev.destroy_descriptor_pool(self.pool, None);
            self.dev.destroy_descriptor_set_layout(self.layout, None);
            self.dev.destroy_sampler(self.sampler, None);
        }
    }
}
impl Pipeline {
    fn new(frame: &ForgeVulkanFrame) -> Result<Self, vk::Result> {
        let module = ash::util::read_spv(&mut Cursor::new(include_bytes!(concat!(
            env!("OUT_DIR"),
            "/sharpen.spv"
        ))))
        .map_err(|_| vk::Result::ERROR_INITIALIZATION_FAILED)?;
        let dev = unsafe {
            ash::Device::load_with(
                |s| {
                    (frame.get_proc)(frame.device, s.as_ptr())
                        .map_or(std::ptr::null(), |p| p as *const _)
                },
                frame.device,
            )
        };
        let mut p = Self {
            dev,
            sampler: Default::default(),
            layout: Default::default(),
            pool: Default::default(),
            sets: Vec::new(),
            root: Default::default(),
            pipeline: Default::default(),
        };
        let types = [
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::STORAGE_IMAGE,
            vk::DescriptorType::SAMPLER,
        ];
        let bindings: Vec<_> = types
            .iter()
            .enumerate()
            .map(|(i, &t)| {
                vk::DescriptorSetLayoutBinding::default()
                    .binding(i as u32)
                    .descriptor_type(t)
                    .descriptor_count(1)
                    .stage_flags(COMPUTE)
            })
            .collect();
        let sizes = types.map(|ty| vk::DescriptorPoolSize {
            ty,
            descriptor_count: SLOTS as u32,
        });
        let clamp = vk::SamplerAddressMode::CLAMP_TO_EDGE;
        unsafe {
            p.sampler = p.dev.create_sampler(
                &vk::SamplerCreateInfo::default()
                    .mag_filter(vk::Filter::LINEAR)
                    .min_filter(vk::Filter::LINEAR)
                    .address_mode_u(clamp)
                    .address_mode_v(clamp)
                    .address_mode_w(clamp),
                None,
            )?;
            p.layout = p.dev.create_descriptor_set_layout(
                &vk::DescriptorSetLayoutCreateInfo::default().bindings(&bindings),
                None,
            )?;
            p.pool = p.dev.create_descriptor_pool(
                &vk::DescriptorPoolCreateInfo::default()
                    .pool_sizes(&sizes)
                    .max_sets(SLOTS as u32),
                None,
            )?;
            p.sets = p.dev.allocate_descriptor_sets(
                &vk::DescriptorSetAllocateInfo::default()
                    .descriptor_pool(p.pool)
                    .set_layouts(&[p.layout; SLOTS]),
            )?;
            p.root = p.dev.create_pipeline_layout(
                &vk::PipelineLayoutCreateInfo::default()
                    .set_layouts(&[p.layout])
                    .push_constant_ranges(&[vk::PushConstantRange::default()
                        .stage_flags(COMPUTE)
                        .size(44)]),
                None,
            )?;
            let shader = p
                .dev
                .create_shader_module(&vk::ShaderModuleCreateInfo::default().code(&module), None)?;
            let pipelines = p.dev.create_compute_pipelines(
                vk::PipelineCache::null(),
                &[vk::ComputePipelineCreateInfo::default()
                    .layout(p.root)
                    .stage(
                        vk::PipelineShaderStageCreateInfo::default()
                            .stage(COMPUTE)
                            .module(shader)
                            .name(c"sharpen"),
                    )],
                None,
            );
            p.dev.destroy_shader_module(shader, None);
            p.pipeline = match pipelines {
                Ok(v) => v[0],
                Err((partial, e)) => {
                    for h in partial {
                        p.dev.destroy_pipeline(h, None);
                    }
                    return Err(e);
                }
            };
        }
        Ok(p)
    }
    fn record(
        &self,
        frame: &ForgeVulkanFrame,
        temporal: Option<&ForgeVulkanReconstruction>,
        mask: Option<vk::ImageView>,
        strength: f32,
    ) {
        let set = self.sets[frame.slot as usize];
        let colour = vk::DescriptorImageInfo::default()
            .image_view(frame.colour)
            .image_layout(vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL);
        let mut sources = [colour; 5];
        // Bind a valid fallback view even when no mask is sampled.
        if let Some(view) = mask {
            sources[4] = colour.image_view(view);
        }
        if let Some(t) = temporal {
            sources[1] = colour.image_view(frame.motion);
            sources[2] = colour.image_view(t.history);
            sources[3] = colour
                .image_view(t.prior_depth)
                .image_layout(vk::ImageLayout::DEPTH_STENCIL_READ_ONLY_OPTIMAL);
        }
        let output = vk::DescriptorImageInfo::default()
            .image_view(frame.output)
            .image_layout(vk::ImageLayout::GENERAL);
        let sampler = vk::DescriptorImageInfo::default().sampler(self.sampler);
        let write = vk::WriteDescriptorSet::default().dst_set(set);
        let commands = frame.commands;
        let (w, h) = (frame.output_width, frame.output_height);
        let args = [
            w,
            h,
            (1.0 / w as f32).to_bits(),
            (1.0 / h as f32).to_bits(),
            strength.to_bits(),
            if temporal.is_none() {
                0
            } else if frame.previous == 0 {
                1
            } else {
                2
            },
            frame.offset[0].to_bits(),
            frame.offset[1].to_bits(),
            temporal.map_or(0, |t| t.prior_offset[0].to_bits()),
            temporal.map_or(0, |t| t.prior_offset[1].to_bits()),
            u32::from(mask.is_some()),
        ];
        unsafe {
            self.dev.update_descriptor_sets(
                &[
                    write
                        .dst_binding(0)
                        .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                        .image_info(&sources[0..1]),
                    write
                        .dst_binding(1)
                        .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                        .image_info(&sources[1..2]),
                    write
                        .dst_binding(2)
                        .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                        .image_info(&sources[2..3]),
                    write
                        .dst_binding(3)
                        .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                        .image_info(&sources[3..4]),
                    write
                        .dst_binding(4)
                        .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                        .image_info(&sources[4..5]),
                    write
                        .dst_binding(5)
                        .descriptor_type(vk::DescriptorType::STORAGE_IMAGE)
                        .image_info(&[output]),
                    write
                        .dst_binding(6)
                        .descriptor_type(vk::DescriptorType::SAMPLER)
                        .image_info(&[sampler]),
                ],
                &[],
            );
            self.dev
                .cmd_bind_pipeline(commands, vk::PipelineBindPoint::COMPUTE, self.pipeline);
            self.dev.cmd_bind_descriptor_sets(
                commands,
                vk::PipelineBindPoint::COMPUTE,
                self.root,
                0,
                &[set],
                &[],
            );
            self.dev.cmd_push_constants(
                commands,
                self.root,
                COMPUTE,
                0,
                std::slice::from_raw_parts(args.as_ptr().cast(), size_of_val(&args)),
            );
            self.dev
                .cmd_dispatch(commands, w.div_ceil(8), h.div_ceil(8), 1);
        }
    }
}

pub struct Effect {
    strength: f32,
    pipeline: Option<Pipeline>,
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_vulkan_sharpen_create(strength: f32) -> *mut Effect {
    if !(0.0..=1.0).contains(&strength) {
        return std::ptr::null_mut();
    }
    Box::into_raw(Box::new(Effect {
        strength,
        pipeline: None,
    }))
}

/// # Safety
/// Use an exclusive live context and the ABI v1, v2 or v8 frame supplied by Forge.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_vulkan_sharpen_record(
    context: *mut Effect,
    frame: *const ForgeVulkanFrame,
) -> i32 {
    let full = frame.cast::<ForgeVulkanReconstruction>();
    let responsive = frame.cast::<ForgeVulkanReactive>();
    let (Some(ctx), Some(frame)) = (unsafe { context.as_mut() }, unsafe { frame.as_ref() }) else {
        return 0;
    };
    let mask = if frame.version == 8 {
        if frame.size as usize != size_of::<ForgeVulkanReactive>() {
            return 0;
        }
        let ext = unsafe { &*responsive };
        let enabled = frame.flags & 8 != 0;
        if enabled == ext.mask.is_null() || enabled == ext.mask_image.is_null() {
            return 0;
        }
        enabled.then_some(ext.mask)
    } else {
        None
    };
    let temporal = match frame.version {
        1 if frame.size as usize == size_of::<ForgeVulkanFrame>() => None,
        2 | 8
            if frame.version == 8
                || frame.size as usize == size_of::<ForgeVulkanReconstruction>() =>
        {
            let ext = unsafe { &*full };
            if frame.flags & 4 == 0
                || frame.motion.is_null()
                || ext.history.is_null()
                || ext.prior_depth.is_null()
                || frame.width != frame.scene_width
                || frame.height != frame.scene_height
            {
                return 0;
            }
            Some(ext)
        }
        _ => return 0,
    };
    if frame.slot as usize >= SLOTS
        || frame.output_width == 0
        || frame.output_height == 0
        || frame.device.is_null()
        || frame.commands.is_null()
        || frame.colour.is_null()
        || frame.output.is_null()
    {
        return 0;
    }
    if ctx.pipeline.is_none() {
        ctx.pipeline = Pipeline::new(frame).ok();
    }
    let Some(p) = &ctx.pipeline else { return 0 };
    if p.dev.handle() != frame.device {
        return 0;
    }
    p.record(frame, temporal, mask, ctx.strength);
    1
}

/// # Safety
/// Release once after draining, before shutting down the Forge device.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_vulkan_sharpen_destroy(context: *mut Effect) {
    if !context.is_null() {
        unsafe {
            drop(Box::from_raw(context));
        }
    }
}
