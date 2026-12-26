use super::window::call;
use super::*;
use wgpu::util::{BufferInitDescriptor, DeviceExt};

const FORMAT: TextureFormat = TextureFormat::Bgra8Unorm;
const STRIDE: usize = 20;

fn pipeline(device: &Device) -> RenderPipeline {
    let module = device.create_shader_module(include_wgsl!("ui.wgsl"));
    device.create_render_pipeline(&RenderPipelineDescriptor {
        label: Some("Forge UI"),
        layout: None,
        vertex: VertexState {
            module: &module,
            entry_point: Some("vertex"),
            compilation_options: Default::default(),
            buffers: &[],
        },
        fragment: Some(FragmentState {
            module: &module,
            entry_point: Some("paint"),
            compilation_options: Default::default(),
            targets: &[Some(ColorTargetState {
                format: FORMAT,
                blend: Some(BlendState::PREMULTIPLIED_ALPHA_BLENDING),
                write_mask: ColorWrites::ALL,
            })],
        }),
        primitive: PrimitiveState {
            topology: PrimitiveTopology::TriangleStrip,
            ..Default::default()
        },
        depth_stencil: None,
        multisample: Default::default(),
        multiview: None,
        cache: None,
    })
}

type UiItem = [f32; STRIDE];

fn validate(items: &[UiItem], mw: u32, mh: u32) -> Result<(), String> {
    for q in items {
        if !q.iter().all(|n| n.is_finite())
            || q[2] <= 0.0
            || q[3] <= 0.0
            || q[6] < q[4]
            || q[7] < q[5]
            || q[8..12].iter().any(|c| !(0.0..=1.0).contains(c))
            || q[17] < 0.0
            || q[18] < 0.0
            || q[19] != 0.0
        {
            return Err("Invalid UI item".into());
        }
        match q[16] {
            0.0 => {}
            1.0 if q[12] >= 0.0
                && q[13] >= 0.0
                && q[14] > 0.0
                && q[15] > 0.0
                && q[12] + q[14] <= mw as f32
                && q[13] + q[15] <= mh as f32 => {}
            2.0 if q[18] > 0.0 => {}
            _ => return Err("Invalid UI kind, mask region or line width".into()),
        }
    }
    Ok(())
}

impl Gpu {
    fn paint_ui(
        &mut self,
        [w, h]: [u32; 2],
        items: &[UiItem],
        [mw, mh]: [u32; 2],
        mask: &[u8],
        pixels: &mut [u8],
    ) -> Result<(), String> {
        validate(items, mw, mh)?;
        let device = &self.device;
        let queue = &self.queue;
        if w.max(h).max(mw).max(mh) > device.limits().max_texture_dimension_2d {
            return Err("UI exceeds device dimensions".into());
        }
        let program = self.ui.get_or_insert_with(|| pipeline(device));
        let list = device.create_buffer_init(&BufferInitDescriptor {
            label: Some("UI draw list"),
            contents: bytemuck::cast_slice(items),
            usage: BufferUsages::STORAGE,
        });
        let viewport = device.create_buffer_init(&BufferInitDescriptor {
            label: Some("UI pixel scale"),
            contents: bytemuck::cast_slice(&[2.0 / w as f32, -2.0 / h as f32, 0.0, 0.0]),
            usage: BufferUsages::UNIFORM,
        });
        let atlas = Image::new(
            device,
            "UI coverage",
            mw,
            mh,
            TextureFormat::R8Unorm,
            TextureUsages::COPY_DST | TextureUsages::TEXTURE_BINDING,
        );
        queue.write_texture(
            atlas.texture.as_image_copy(),
            mask,
            TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(mw),
                rows_per_image: None,
            },
            atlas.texture.size(),
        );
        let group = bind(
            device,
            program,
            &[
                list.as_entire_binding(),
                viewport.as_entire_binding(),
                BindingResource::TextureView(&atlas.view),
            ],
        );
        let target = Image::new(device, "UI output", w, h, FORMAT, TextureUsages::COPY_SRC);
        let pitch = (w * 4).next_multiple_of(COPY_BYTES_PER_ROW_ALIGNMENT);
        let data = buffer(
            device,
            "UI readback",
            u64::from(pitch) * u64::from(h),
            BufferUsages::COPY_DST | BufferUsages::MAP_READ,
        );
        let mut encoder = device.create_command_encoder(&Default::default());
        {
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("UI"),
                color_attachments: &[target.attachment(Color::TRANSPARENT)],
                depth_stencil_attachment: None,
                timestamp_writes: None,
                occlusion_query_set: None,
            });
            pass.set_pipeline(program);
            pass.set_bind_group(0, &group, &[]);
            pass.draw(0..4, 0..items.len() as u32);
        }
        encoder.copy_texture_to_buffer(
            target.texture.as_image_copy(),
            TexelCopyBufferInfo {
                buffer: &data,
                layout: TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(pitch),
                    rows_per_image: None,
                },
            },
            target.texture.size(),
        );
        let index = queue.submit([encoder.finish()]);
        let (tx, rx) = mpsc::channel();
        data.slice(..).map_async(MapMode::Read, move |result| {
            let _ = tx.send(result);
        });
        let _ = device.poll(Maintain::WaitForSubmissionIndex(index));
        rx.recv()
            .map_err(|e| e.to_string())?
            .map_err(|e| e.to_string())?;
        {
            let view = data.slice(..).get_mapped_range();
            for (dst, src) in pixels
                .chunks_exact_mut(w as usize * 4)
                .zip(view.chunks_exact(pitch as usize))
            {
                dst.copy_from_slice(&src[..dst.len()]);
            }
        }
        data.unmap();
        Ok(())
    }
}

/// # Safety
/// Keep the draw list and mask readable and the disjoint output writable for
/// the lengths specified in forge_renderer.h until the call returns.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_ui(
    w: u32,
    h: u32,
    items: *const f32,
    count: u32,
    mask: *const u8,
    mw: u32,
    mh: u32,
    bgra: *mut u8,
) -> i32 {
    call(|g| {
        if ![w, h, mw, mh].iter().all(|n| (1..=4096).contains(n))
            || !(1..=65536).contains(&count)
            || items.is_null()
            || !items.is_aligned()
            || mask.is_null()
            || bgra.is_null()
        {
            return Err("Invalid UI dimensions or buffers".into());
        }
        unsafe {
            g.paint_ui(
                [w, h],
                std::slice::from_raw_parts(items.cast::<UiItem>(), count as usize),
                [mw, mh],
                std::slice::from_raw_parts(mask, (mw * mh) as usize),
                std::slice::from_raw_parts_mut(bgra, (w * h * 4) as usize),
            )
        }
    })
}
