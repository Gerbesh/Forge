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
    pub mask: Option<&'a Image>,
    pub dst: (u32, u32),
    pub reversed: bool,
    pub temporal: Option<&'a temporal::Frame>,
    pub token: u64,
    pub guides: Option<(&'a [f32; 32], &'a [Image; 4])>,
    pub start: Option<RenderPassTimestampWrites<'a>>,
}

pub(crate) struct NativePass {
    pub(super) backend: Backend,
    recorder: Recorder,
    prepare: RenderPipeline,
    output: Option<Image>,
    intermediate: Option<Image>,
    history: Option<History>,
}

// Each v2 recorder sees its own last accepted output, before HUD. A gap,
// different callback/context, cut, output resize or failed submit invalidates it.
// Dynamic versions can read the prior depth at its original raster dimensions.
pub(super) struct History {
    pub colour: Image,
    pub depth: Image,
    pub offset: [f32; 2],
    pub token: u64,
    owner: (usize, usize, bool, bool, bool),
}

impl NativeEffect {
    fn owner(&self, reversed: bool) -> (usize, usize, bool, bool, bool) {
        (
            self.record.unwrap() as usize,
            self.context as usize,
            reversed,
            matches!(self.version, 8 | 11 | 12),
            matches!(self.version, 6 | 7 | 9 | 10 | 12),
        )
    }
}

fn previous_depth(device: &Device, size: Extent3d) -> Image {
    Image::new(
        device,
        "Native previous depth",
        size.width,
        size.height,
        DEPTH,
        TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_DST,
    )
}

fn target(device: &Device, dst: (u32, u32)) -> Image {
    Image::new(
        device,
        "Native world output",
        dst.0,
        dst.1,
        FORMAT,
        TextureUsages::STORAGE_BINDING | TextureUsages::TEXTURE_BINDING,
    )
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
            intermediate: None,
            history: None,
        })
    }
    pub(super) fn available(
        &mut self,
        wait_us: u32,
        clock: &mut markers::Clock<'_>,
    ) -> Result<bool, String> {
        clock.split(|m| &mut m.resources);
        let result = self.slot_ready(wait_us);
        clock.split(|m| &mut m.slot_wait);
        result
    }
    pub(super) fn slot_ready(&mut self, wait_us: u32) -> Result<bool, String> {
        match &mut self.recorder {
            #[cfg(windows)]
            Recorder::Dx12(p) => p.available(wait_us),
            Recorder::Vulkan(p) => p.available(wait_us),
        }
    }
    #[cfg(windows)]
    pub(super) fn try_drain(&mut self, backend: Backend) -> Result<bool, String> {
        if self.backend != backend {
            return Ok(true);
        }
        let idle = match &self.recorder {
            Recorder::Dx12(p) => p.idle()?,
            Recorder::Vulkan(p) => p.idle()?,
        };
        if !idle {
            return Ok(false);
        }
        // Under the rendering lock, no newer submission can race this drain.
        self.drain()?;
        Ok(true)
    }
    pub(super) fn wait(&mut self) -> Result<(), String> {
        match &mut self.recorder {
            #[cfg(windows)]
            Recorder::Dx12(p) => p.wait(),
            Recorder::Vulkan(p) => p.drain(),
        }
    }
    pub(super) fn drain(&mut self) -> Result<(), String> {
        match &mut self.recorder {
            #[cfg(windows)]
            Recorder::Dx12(p) => p.drain()?,
            Recorder::Vulkan(p) => p.drain()?,
        }
        self.output = None;
        self.intermediate = None;
        self.history = None;
        Ok(())
    }
    // A held view has no new world sample. Keep its exact output while
    // allowing the HUD, screen filters and presentation to update.
    pub(super) fn retained(
        &self,
        effect: &NativeEffect,
        frame: &temporal::Frame,
        src: (u32, u32),
        dst: (u32, u32),
        reversed: bool,
    ) -> Option<TextureView> {
        let h = self.history.as_ref()?;
        (h.token != 0
            && h.token == frame.previous
            && h.offset == frame.offset
            && h.owner == effect.owner(reversed)
            && (h.depth.texture.width(), h.depth.texture.height()) == src
            && (h.colour.texture.width(), h.colour.texture.height()) == dst)
            .then(|| h.colour.view.clone())
    }
    pub(super) fn commit(&mut self, token: u64) {
        if let Some(history) = self.history.as_mut() {
            if history.token == 0 {
                std::mem::swap(&mut history.colour, self.output.as_mut().unwrap());
            }
            history.token = token;
        }
    }
    pub(super) fn run(
        &mut self,
        mut input: Inputs<'_>,
        effect: &mut NativeEffect,
        generated: &mut Option<TextureView>,
        clock: &mut markers::Clock<'_>,
    ) -> Result<Option<TextureView>, String> {
        let device = input.device;
        let dst = input.dst;
        if self
            .output
            .as_ref()
            .is_none_or(|i| (i.texture.width(), i.texture.height()) != dst)
        {
            self.output = Some(target(device, dst));
            self.intermediate = None;
            self.history = None;
        }
        let output = self.output.as_ref().unwrap();

        let view = input.view;
        let depth = input.depth;
        let motion = input.motion;
        let frame = input.temporal;
        let owner = effect.owner(input.reversed);
        let middle = if effect.paired() {
            Some(&*self.intermediate.get_or_insert_with(|| target(device, dst)))
        } else {
            self.intermediate = None;
            None
        };
        if effect.version >= 2 {
            let size = depth.texture.size();
            if self.history.as_ref().is_none_or(|h| {
                !matches!(effect.version, 4 | 5 | 9 | 10 | 11 | 12)
                    && h.depth.texture.size() != size
            }) {
                self.history = Some(History {
                    colour: target(device, dst),
                    depth: previous_depth(device, size),
                    offset: [0.; 2],
                    token: 0,
                    owner,
                });
            }
            let history = self.history.as_mut().unwrap();
            if history.token == 0
                || history.owner != owner
                || history.token != frame.unwrap().previous
            {
                history.token = 0;
                history.offset = [0.; 2];
            }
        } else {
            self.history = None;
        }
        let prior = self.history.as_ref();
        let start = input.start.take();
        let encoder = &mut *input.encoder;
        let queue = input.queue;
        // Declare all inputs as shader reads and the external output as
        // a rendered attachment in wgpu's state tracker. Never infer states
        // from the last pass (which may be retained, motion or a depth copy).
        let guide =
            |i: usize| BindingResource::TextureView(input.guides.map_or(view, |(_, g)| &g[i].view));
        let group = bind(
            device,
            &self.prepare,
            &[
                BindingResource::TextureView(view),
                BindingResource::TextureView(&depth.view),
                BindingResource::TextureView(motion.map_or(view, |m| &m.view)),
                BindingResource::TextureView(prior.map_or(view, |h| &h.colour.view)),
                BindingResource::TextureView(prior.map_or(&depth.view, |h| &h.depth.view)),
                guide(0),
                guide(1),
                guide(2),
                guide(3),
                BindingResource::TextureView(input.mask.map_or(view, |m| &m.view)),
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
        if let Some(m) = middle {
            // Declare the second target to wgpu before the recorder writes it.
            let _clear = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("Intermediate resource handoff"),
                color_attachments: &[m.attachment(Color::BLACK)],
                depth_stencil_attachment: None,
                timestamp_writes: None,
                occlusion_query_set: None,
            });
        }
        let before = std::mem::replace(encoder, device.create_command_encoder(&Default::default()));
        clock.split(|m| &mut m.resources);
        queue.submit([before.finish()]);
        clock.split(|m| &mut m.handoff);

        effect.status = 0;
        let accepted = match &mut self.recorder {
            #[cfg(windows)]
            Recorder::Dx12(p) => p.record(&input, prior, output, middle, effect)?,
            Recorder::Vulkan(p) => p.record(&input, prior, output, effect)?,
        };
        clock.split(|m| &mut m.native);
        if let Some(history) = self.history.as_mut() {
            history.token = 0;
            if accepted {
                // The recorder's fence slot now owns a reference to the old plane.
                if history.depth.texture.size() != depth.texture.size() {
                    history.depth = previous_depth(device, depth.texture.size());
                }
                input.encoder.copy_texture_to_texture(
                    depth.texture.as_image_copy(),
                    history.depth.texture.as_image_copy(),
                    depth.texture.size(),
                );
                history.owner = owner;
                history.offset = frame.unwrap().offset;
            }
        }
        if accepted && effect.status == 5 {
            *generated = middle.map(|m| m.view.clone());
        } else {
            effect.status = if accepted { 4 } else { 3 };
        }
        Ok(accepted.then(|| output.view.clone()))
    }
}
