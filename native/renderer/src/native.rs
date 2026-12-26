//! Common handoff between the world graph and the native graphics queue.
//! Preparing all views through wgpu fixes their states even on retained frames.
use super::*;
const FORMAT: TextureFormat = TextureFormat::Rgba8Unorm;
pub(super) const SLOTS: usize = 4;
pub(super) struct Inputs<'a> {
    pub device: &'a Device,
    pub queue: &'a Queue,
    pub encoder: &'a mut CommandEncoder,
    pub colour: &'a Texture,
    pub view: &'a TextureView,
    pub depth: &'a Image,
    pub motion: Option<&'a Image>,
    pub dst: (u32, u32),
    pub reversed: bool,
    pub temporal: Option<&'a temporal::Frame>,
    pub token: u64,
    pub start: Option<RenderPassTimestampWrites<'a>>,
}

pub(crate) struct NativePass {
    pub(super) backend: Backend,
    recorder: Recorder,
    prepare: RenderPipeline,
    output: Option<Image>,
}
enum Recorder {
    #[cfg(windows)]
    Dx12(Box<dx12::NativePass>),
    Vulkan(Box<vulkan::NativePass>),
}

impl NativePass {
    pub(super) fn new(device: &Device, backend: Backend) -> Result<Self, String> {
        let recorder = match backend {
            #[cfg(windows)]
            Backend::Dx12 => Recorder::Dx12(Box::new(dx12::NativePass::new(device)?)),
            Backend::Vulkan => Recorder::Vulkan(Box::new(vulkan::NativePass::new(device)?)),
            _ => return Err("Unsupported native backend".into()),
        };
        let shader = device.create_shader_module(include_wgsl!("native_prepare.wgsl"));
        Ok(Self {
            backend,
            recorder,
            prepare: pipeline(device, &shader, "vertex", Some("prepare"), &[FORMAT], None),
            output: None,
        })
    }
    pub(super) fn available(&self, wait_us: u32) -> Result<bool, String> {
        match &self.recorder {
            #[cfg(windows)]
            Recorder::Dx12(p) => Ok(p.available()),
            Recorder::Vulkan(p) => p.available(wait_us),
        }
    }
    pub(super) fn drain(&mut self) -> Result<(), String> {
        match &mut self.recorder {
            #[cfg(windows)]
            Recorder::Dx12(p) => p.drain()?,
            Recorder::Vulkan(p) => p.drain()?,
        }
        self.output = None;
        Ok(())
    }
    pub(super) fn run(
        &mut self,
        mut input: Inputs<'_>,
        effect: &mut NativeEffect,
    ) -> Result<Option<&TextureView>, String> {
        let device = input.device;
        let dst = input.dst;
        if self
            .output
            .as_ref()
            .is_none_or(|i| (i.texture.width(), i.texture.height()) != dst)
        {
            self.output = Some(Image::new(
                device,
                "Native world output",
                dst.0,
                dst.1,
                FORMAT,
                TextureUsages::STORAGE_BINDING | TextureUsages::TEXTURE_BINDING,
            ));
        }
        let output = self.output.as_ref().unwrap();

        let view = input.view;
        let depth = input.depth;
        let motion = input.motion;
        let start = input.start.take();
        let encoder = &mut *input.encoder;
        let queue = input.queue;
        // Declare all inputs as shader reads and the external output as
        // a rendered attachment in wgpu's state tracker. Never infer states
        // from the last pass (which may be retained, motion or a depth copy).
        let group = bind(
            device,
            &self.prepare,
            &[
                BindingResource::TextureView(view),
                BindingResource::TextureView(&depth.view),
                BindingResource::TextureView(motion.map_or(view, |m| &m.view)),
            ],
        );
        {
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("Native external resource handoff"),
                color_attachments: &[output.attachment(Color::BLACK)],
                depth_stencil_attachment: None,
                timestamp_writes: start,
                occlusion_query_set: None,
            });
            pass.set_pipeline(&self.prepare);
            pass.set_bind_group(0, &group, &[]);
            pass.set_scissor_rect(0, 0, 1, 1);
            pass.draw(0..3, 0..1);
        }
        let before = std::mem::replace(encoder, device.create_command_encoder(&Default::default()));
        queue.submit([before.finish()]);

        let accepted = match &mut self.recorder {
            #[cfg(windows)]
            Recorder::Dx12(p) => p.record(input, output, effect)?,
            Recorder::Vulkan(p) => p.record(input, output, effect)?,
        };
        effect.status = if accepted { 4 } else { 3 };
        Ok(accepted.then_some(&output.view))
    }
}
