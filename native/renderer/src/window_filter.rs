use super::*;

pub(super) struct Effect {
    pub(super) under: Image,
    pub(super) front: Image,
    uniform: Buffer,
    filter: Pass,
}

// Keep only the most recent validated program. No frame-sized textures or
// bind groups are needed to compile it on the loading thread.
pub(super) struct Program {
    pub(super) code: String,
    pipeline: RenderPipeline,
}

impl Program {
    pub(super) fn compile(device: &Device, code: &str) -> Result<Self, String> {
        Screen::validate_body(code)?;
        let source =
            include_str!("window_filter.wgsl").replace("return base; // FORGE_FILTER", code);
        device.push_error_scope(ErrorFilter::Validation);
        let module = device.create_shader_module(ShaderModuleDescriptor {
            label: Some("Window filter"),
            source: ShaderSource::Wgsl(source.into()),
        });
        if let Some(err) = pollster::block_on(device.pop_error_scope()) {
            return Err(err.to_string());
        }
        device.push_error_scope(ErrorFilter::Validation);
        let pipeline = pipeline(device, &module, "vertex", Some("resolve"), &[BGRA], None);
        if let Some(err) = pollster::block_on(device.pop_error_scope()) {
            return Err(err.to_string());
        }
        Ok(Self {
            code: code.into(),
            pipeline,
        })
    }
}

impl Effect {
    pub(super) fn new(
        device: &Device,
        sampler: &Sampler,
        width: u32,
        height: u32,
        program: &Program,
    ) -> Self {
        let pipeline = program.pipeline.clone();
        let under = Image::new(
            device,
            "Filter input",
            width,
            height,
            BGRA,
            TextureUsages::TEXTURE_BINDING,
        );
        let front = Image::new(
            device,
            "Foreground",
            width,
            height,
            BGRA,
            TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_DST,
        );
        let uniform = buffer(
            device,
            "Filter parameters",
            80,
            BufferUsages::UNIFORM | BufferUsages::COPY_DST,
        );
        let group = bind(
            device,
            &pipeline,
            &[
                BindingResource::TextureView(&under.view),
                BindingResource::Sampler(sampler),
                BindingResource::TextureView(&front.view),
                uniform.as_entire_binding(),
            ],
        );
        Self {
            under,
            front,
            uniform,
            filter: Pass { pipeline, group },
        }
    }

    pub(super) fn upload(&self, queue: &Queue, front: &[u8], params: &[u8], defer: bool) {
        upload(queue, &self.front, front);
        let mut data = [0u8; 80];
        data[..64].copy_from_slice(params);
        data[64..68].copy_from_slice(&u32::from(defer).to_ne_bytes());
        queue.write_buffer(&self.uniform, 0, &data);
    }

    pub(super) fn resolve(&self, encoder: &mut CommandEncoder, result: &Image) {
        let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
            label: Some("Window filter"),
            color_attachments: &[result.attachment(Color::BLACK)],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
        });
        pass.set_pipeline(&self.filter.pipeline);
        pass.set_bind_group(0, &self.filter.group, &[]);
        pass.draw(0..3, 0..1);
    }
}
