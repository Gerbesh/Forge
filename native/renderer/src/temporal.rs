//! Output-resolution history sits before the full-size overlay pass. The
//! previous depth and identity planes stay in the original raster space.
use super::*;

#[repr(C)]
pub struct Frame {
    pub(super) current: u64,
    pub previous: u64,
    pub offset: [f32; 2],
    pub(super) debug: u32,
}

impl Frame {
    pub fn validate(&self, submitted: u64) -> Result<(), String> {
        if self.current == 0
            || self.current != submitted
            || self.previous == self.current
            || self.debug > 1
            || !self.offset.iter().all(|n| n.abs() <= 0.5)
        {
            return Err("Invalid temporal offsets or expired motion plane".into());
        }
        Ok(())
    }
}

pub(super) struct Inputs<'a> {
    pub device: &'a Device,
    pub queue: &'a Queue,
    pub encoder: &'a mut CommandEncoder,
    pub surface: &'a super::super::Surface,
    pub colour: &'a TextureView,
    pub vectors: &'a Image,
    pub src: (u32, u32),
    pub frame: &'a Frame,
    pub start: Option<RenderPassTimestampWrites<'a>>,
}

/// Reuse pipelines if only the source resolution changes.
struct Visibility {
    size: (u32, u32),
    depth: Image,
    ids: Image,
}
impl Visibility {
    fn new(device: &Device, size: (u32, u32)) -> Self {
        let flags = TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_DST;
        Self {
            size,
            depth: Image::new(device, "Prior depth", size.0, size.1, DEPTH, flags),
            ids: Image::new(device, "Prior surface IDs", size.0, size.1, ID, flags),
        }
    }
}

#[derive(Clone)]
pub(in crate::gpu) struct Programs {
    pipe: RenderPipeline,
    debug: RenderPipeline,
}

pub(super) struct Reconstruction {
    programs: Programs,
    params: Buffer,
    visibility: Visibility,
    history: [Image; 2],
    offset: [f32; 2],
    token: u64,
}

impl Programs {
    pub fn compile(device: &Device) -> Result<Self, String> {
        device.push_error_scope(ErrorFilter::Validation);
        let module = device.create_shader_module(include_wgsl!("temporal.wgsl"));
        let pipe = pipeline(
            device,
            &module,
            "vertex",
            Some("reconstruct"),
            &[BGRA],
            None,
        );
        let debug = pipeline(device, &module, "vertex", Some("accepted"), &[BGRA], None);
        if let Some(error) = pollster::block_on(device.pop_error_scope()) {
            return Err(error.to_string());
        }
        Ok(Self { pipe, debug })
    }
}

impl Reconstruction {
    pub fn new(device: &Device, src: (u32, u32), dst: (u32, u32), programs: &Programs) -> Self {
        Self {
            programs: programs.clone(),
            offset: [0.; 2],
            token: 0,
            params: buffer(
                device,
                "Reprojection",
                32,
                BufferUsages::UNIFORM | BufferUsages::COPY_DST,
            ),
            visibility: Visibility::new(device, src),
            history: std::array::from_fn(|_| {
                Image::new(
                    device,
                    "Temporal colour",
                    dst.0,
                    dst.1,
                    BGRA,
                    TextureUsages::TEXTURE_BINDING,
                )
            }),
        }
    }

    // A second composition of the very same submission must not advance TAA.
    pub fn matches_current(&self, frame: &Frame, src: (u32, u32)) -> bool {
        self.token != 0
            && self.token == frame.current
            && self.offset == frame.offset
            && self.visibility.size == src
    }

    pub fn can_reuse(&self, frame: &Frame, src: (u32, u32)) -> bool {
        self.token != 0
            && self.token == frame.previous
            && self.offset == frame.offset
            && self.visibility.size == src
    }

    pub fn retained(&self, frame: &Frame) -> (&Image, Option<&RenderPipeline>) {
        (
            &self.history[0],
            (frame.debug == 1).then_some(&self.programs.debug),
        )
    }

    pub fn resolve(&mut self, inputs: Inputs<'_>) -> (&Image, Option<&RenderPipeline>) {
        let Inputs {
            device,
            queue,
            encoder,
            surface,
            colour,
            vectors,
            src,
            frame,
            start,
        } = inputs;
        let valid = self.token != 0 && self.token == frame.previous;
        let output = &self.history[1];
        let params = [
            frame.offset[0],
            frame.offset[1],
            self.offset[0],
            self.offset[1],
            src.0 as f32 / output.texture.width() as f32,
            src.1 as f32 / output.texture.height() as f32,
            if valid { 1. } else { 0. },
            0.,
        ];
        queue.write_buffer(&self.params, 0, bytemuck::cast_slice(&params));
        let group = bind(
            device,
            &self.programs.pipe,
            &[
                BindingResource::TextureView(colour),
                BindingResource::Sampler(&surface.filter),
                BindingResource::TextureView(&self.history[0].view),
                BindingResource::TextureView(&vectors.view),
                BindingResource::TextureView(&surface.ids.view),
                BindingResource::TextureView(&self.visibility.ids.view),
                BindingResource::TextureView(&self.visibility.depth.view),
                self.params.as_entire_binding(),
            ],
        );
        {
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("Temporal reconstruction"),
                color_attachments: &[output.attachment(Color::BLACK)],
                depth_stencil_attachment: None,
                timestamp_writes: start,
                occlusion_query_set: None,
            });
            pass.set_pipeline(&self.programs.pipe);
            pass.set_bind_group(0, &group, &[]);
            pass.draw(0..3, 0..1);
        }
        // The resolve above still samples the old grid. Only replace it when
        // recording the copy for the next submission.
        if self.visibility.size != src {
            self.visibility = Visibility::new(device, src);
        }
        for (now, old) in [
            (&surface.depth, &self.visibility.depth),
            (&surface.ids, &self.visibility.ids),
        ] {
            encoder.copy_texture_to_texture(
                now.texture.as_image_copy(),
                old.texture.as_image_copy(),
                now.texture.size(),
            );
        }
        (output, (frame.debug == 1).then_some(&self.programs.debug))
    }

    // Never expose a failed presentation as the previous frame.
    pub fn commit(&mut self, frame: &Frame, reused: bool) {
        if !reused {
            self.history.swap(0, 1);
        }
        self.offset = frame.offset;
        self.token = frame.current;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validate_offsets_and_submission() {
        let mut f = Frame {
            current: 12,
            previous: 0,
            offset: [-0.5, 0.5],
            debug: 1,
        };
        assert!(f.validate(12).is_ok());
        assert!(f.validate(8).is_err());
        f.previous = 12;
        assert!(f.validate(12).is_err());
        f.previous = 11;
        for offset in [0.51, -0.75, f32::NAN, f32::INFINITY] {
            f.offset[0] = offset;
            assert!(f.validate(12).is_err());
        }
    }
}
