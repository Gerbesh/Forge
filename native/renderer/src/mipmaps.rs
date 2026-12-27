//! Optional material pyramid. Reuse texture views and bind groups on each
//! revision. The base-only path needs no new pipeline or extra commands.
use super::*;

const FORMAT: TextureFormat = TextureFormat::Rgba8Unorm;

pub(super) fn sampler(device: &Device, filter: u32) -> Sampler {
    device.create_sampler(&SamplerDescriptor {
        address_mode_u: AddressMode::Repeat,
        address_mode_v: AddressMode::Repeat,
        min_filter: FilterMode::Linear,
        mag_filter: FilterMode::Linear,
        mipmap_filter: if filter == 0 {
            FilterMode::Nearest
        } else {
            FilterMode::Linear
        },
        anisotropy_clamp: filter.max(1) as u16,
        ..Default::default()
    })
}

#[derive(Default)]
pub(super) struct Chain {
    filter: u32,
    pub(super) program: Option<RenderPipeline>,
    levels: Vec<(TextureView, BindGroup)>,
}

impl Chain {
    pub(super) fn prepare(&mut self, device: &Device) {
        self.program.get_or_insert_with(|| {
            let shader = device.create_shader_module(include_wgsl!("mipmaps.wgsl"));
            pipeline(
                device,
                &shader,
                "vertex",
                Some("reduce_level"),
                &[FORMAT],
                None,
            )
        });
    }

    fn allocate(&mut self, device: &Device, width: u32, height: u32, count: u32) -> Image {
        self.levels.clear();
        let texture = device.create_texture(&TextureDescriptor {
            label: Some("Grade texture"),
            size: Extent3d {
                width,
                height,
                depth_or_array_layers: 1,
            },
            mip_level_count: count,
            sample_count: 1,
            dimension: TextureDimension::D2,
            format: FORMAT,
            usage: TextureUsages::RENDER_ATTACHMENT
                | TextureUsages::TEXTURE_BINDING
                | TextureUsages::COPY_DST,
            view_formats: &[],
        });
        if count > 1 {
            self.prepare(device);
            let pipeline = self.program.as_ref().unwrap();
            let one = |mip| {
                texture.create_view(&TextureViewDescriptor {
                    base_mip_level: mip,
                    mip_level_count: Some(1),
                    ..Default::default()
                })
            };
            let linear = device.create_sampler(&SamplerDescriptor {
                min_filter: FilterMode::Linear,
                mag_filter: FilterMode::Linear,
                ..Default::default()
            });
            let base = one(0);
            for level in 1..count {
                let input = self.levels.last().map_or(&base, |(view, _)| view);
                let group = bind(
                    device,
                    pipeline,
                    &[
                        BindingResource::TextureView(input),
                        BindingResource::Sampler(&linear),
                    ],
                );
                self.levels.push((one(level), group));
            }
        }
        let view = texture.create_view(&Default::default());
        Image { texture, view }
    }

    fn generate(&self, device: &Device, queue: &Queue) {
        if self.levels.is_empty() {
            return;
        }
        let mut encoder = device.create_command_encoder(&Default::default());
        for (view, group) in &self.levels {
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("Material mip"),
                color_attachments: &[Some(RenderPassColorAttachment {
                    view,
                    resolve_target: None,
                    ops: clear_ops(Color::TRANSPARENT),
                })],
                depth_stencil_attachment: None,
                timestamp_writes: None,
                occlusion_query_set: None,
            });
            pass.set_pipeline(self.program.as_ref().unwrap());
            pass.set_bind_group(0, group, &[]);
            pass.draw(0..3, 0..1);
        }
        queue.submit([encoder.finish()]);
    }
}

impl Gpu {
    pub fn set_texture(&mut self, w: u32, h: u32, bytes: &[u8], key: u64, filter: u32) {
        let empty = bytes.is_empty();
        if empty && self.lookup_key.is_none() {
            return;
        }
        let size = self.lookup.texture.size();
        // Keep dimensions for untextured previews. Clear every accessible level,
        // including textureLoad calls in shaders that ignore scene.options.z.
        let (w, h, filter) = if empty {
            (size.width, size.height, self.mipmaps.filter)
        } else {
            (w, h, filter)
        };
        let levels = if filter == 0 { 1 } else { 1 + w.max(h).ilog2() };
        let resized =
            size.width != w || size.height != h || self.lookup.texture.mip_level_count() != levels;
        let switched = self.mipmaps.filter != filter;
        if resized {
            self.lookup = self.mipmaps.allocate(&self.device, w, h, levels);
        }
        if switched {
            self.repeat = sampler(&self.device, filter);
            self.mipmaps.filter = filter;
        }
        if resized || switched {
            self.surface = None;
            self.small_surface = None;
        }
        if !resized && !empty && key != 0 && self.lookup_key == Some(key) {
            if switched {
                self.retained.invalidate();
            }
            return;
        }
        self.retained.invalidate();
        if empty {
            let mut encoder = self.device.create_command_encoder(&Default::default());
            for mip in 0..levels {
                let view = self.lookup.texture.create_view(&TextureViewDescriptor {
                    base_mip_level: mip,
                    mip_level_count: Some(1),
                    ..Default::default()
                });
                let _clear = encoder.begin_render_pass(&RenderPassDescriptor {
                    label: Some("Clear material"),
                    color_attachments: &[Some(RenderPassColorAttachment {
                        view: &view,
                        resolve_target: None,
                        ops: clear_ops(Color::TRANSPARENT),
                    })],
                    depth_stencil_attachment: None,
                    timestamp_writes: None,
                    occlusion_query_set: None,
                });
            }
            self.queue.submit([encoder.finish()]);
            self.lookup_key = None;
        } else {
            self.queue.write_texture(
                self.lookup.texture.as_image_copy(),
                bytes,
                TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(w * 4),
                    rows_per_image: None,
                },
                self.lookup.texture.size(),
            );
            self.mipmaps.generate(&self.device, &self.queue);
            self.lookup_key = Some(key);
        }
    }
}
