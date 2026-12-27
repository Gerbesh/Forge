//! Motion data is produced by the winning opaque fragment. The camera,
//! pose history and stable identities belong to the calling view, not the device.
use super::*;
use std::borrow::Cow;

#[repr(C)]
pub struct Descriptor {
    clip: [f32; 16],
    origin: [f32; 4],
    models: *const u8,
    positions: *const u8,
    token: u64,
    debug: u32,
}

pub(crate) struct History<'a> {
    frame: &'a Descriptor,
    models: &'a [u8],
    positions: &'a [u8],
}

#[test]
fn guided_reflection_reports_primary_material_and_world_hit() {
    let mut gpu = Gpu::new("").unwrap();
    if !gpu.device.features().contains(ray::FEATURES)
        || gpu.device.limits().max_color_attachment_bytes_per_sample < ray::GUIDE_BYTES
    {
        eprintln!("No guided ray pipeline");
        return;
    }
    gpu.configure(DIRECT, "").unwrap();
    // At the centre the +Z camera ray bounces towards +X. The side wall
    // is 1.6 world units away, or 0.8 in the scaled acceleration structure.
    let v = |x, y, z, id| [x, y, z, 1., 0., -1., 1., 0., 0., f32::from_bits(id)];
    let verts = [
        v(-0.75, -1.5, 0.25, 7),
        v(0.75, -1.5, 1.75, 7),
        v(0., 1.5, 1., 7),
        v(1.6, -2., 0., 8),
        v(1.6, 2., 0., 8),
        v(1.6, 0., 2., 8),
    ];
    let (w, h) = (1920, 1080);
    let frame = Descriptor {
        debug: 2,
        ..Descriptor::camera(1, Mat4::IDENTITY, [0.; 4])
    };
    let draw = |gpu: &mut Gpu, frame: &Descriptor| {
        gpu.render(
            w,
            h,
            Geometry {
                history: Some(unsafe { frame.read(0, 6) }.unwrap()),
                emitters: &[],
                ranges: &[],
                transforms: &[],
                bytes: bytemuck::cast_slice(&verts),
                fixed_count: 0,
                revision: 0,
            },
            Mat4::IDENTITY,
            Lights {
                parameters: [0.; 4],
                lens: [0.; 5],
                lighting: [1.; 8],
                origin_scale: [0., 0., 0., 0.5],
                sun: Vec3::Y,
                lamps: &[],
                ambient: [0.; 2],
                indirect: [0.; 2],
                mirrors: &[[7, 0.5f32.to_bits(), 0.03125f32.to_bits(), 0]],
            },
            [std::ptr::null_mut(); 5],
        )
        .unwrap();
    };
    draw(&mut gpu, &frame);
    let guides = &gpu.surface.as_ref().unwrap().guides.as_ref().unwrap().0;
    let centre = (h / 2 * w + w / 2) as usize;
    let mut data = vec![0u8; (w * h * 8) as usize];
    let load = |i: usize, stride, data: &mut [u8]| unsafe {
        gpu.download(&guides[i], data.as_mut_ptr(), w, h, stride)
            .unwrap();
    };
    load(0, 4, &mut data);
    assert!((126..=129).contains(&data[4 * centre]));
    assert_eq!(data[4 * centre + 1], 0);
    assert!(matches!(data[0], 127 | 128)); // 0.5 in UNORM8
    load(1, 4, &mut data);
    assert!(
        data[4 * centre..4 * centre + 3]
            .iter()
            .all(|n| (126..=129).contains(n))
    );
    assert_eq!(data[0], 0);
    load(2, 8, &mut data);
    let half = |i: usize, data: &[u8]| u16::from_le_bytes([data[i], data[i + 1]]);
    assert!((0x39a0..=0x39b0).contains(&half(8 * centre, &data)));
    assert!((0xb9a0..=0xb9b0).contains(&half(8 * centre + 4, &data)));
    assert_eq!(half(8 * centre + 6, &data), 0x2800);
    load(3, 2, &mut data);
    assert_eq!(half(0, &data), 0x7bff);
    let t = half(2 * centre, &data);
    assert!((0x3e60..=0x3e6a).contains(&t), "hit {t:04x}");
    draw(
        &mut gpu,
        &Descriptor {
            debug: 0,
            token: 2,
            ..frame
        },
    );
    assert!(gpu.surface.as_ref().unwrap().guides.is_none());
}

impl Descriptor {
    #[cfg(test)]
    pub(super) fn camera(token: u64, clip: Mat4, origin: [f32; 4]) -> Self {
        Self {
            clip: clip.to_cols_array(),
            origin,
            models: std::ptr::null(),
            positions: std::ptr::null(),
            token,
            debug: 0,
        }
    }

    pub(crate) unsafe fn read(
        &self,
        transforms: u32,
        streamed: u32,
    ) -> Result<History<'_>, String> {
        if self.token == 0
            || self.debug > 2
            || self.origin[3] < 0.
            || !self.clip.iter().chain(&self.origin).all(|n| n.is_finite())
            || (transforms > 0 && self.models.is_null())
        {
            return Err("Invalid previous camera, palette or motion token".into());
        }
        let models = if transforms > 0 {
            unsafe { std::slice::from_raw_parts(self.models, transforms as usize * 64) }
        } else {
            &[]
        };
        let positions = if self.positions.is_null() || streamed == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(self.positions, streamed as usize * 16) }
        };
        Ok(History {
            frame: self,
            models,
            positions,
        })
    }
}

struct Mode {
    pass: Pass,
    history: BindGroup,
}

// A prepared device can own the immutable shader variants without creating
// a velocity texture, pose buffers or a fictitious first frame.
#[derive(Default)]
pub(super) struct Programs {
    shader: Option<ShaderModule>,
    inspect: Option<RenderPipeline>,
    modes: [Option<RenderPipeline>; 4],
}

impl Programs {
    pub fn mask(&self) -> u32 {
        self.modes
            .iter()
            .enumerate()
            .fold(0, |mask, (i, p)| mask | (u32::from(p.is_some()) << i))
    }
    pub fn ensure(&mut self, device: &Device, index: usize) -> Result<(), String> {
        if self.modes[index].is_some() {
            return Ok(());
        }
        self.compile(device, 1 << index, false)
    }

    pub fn compile(&mut self, device: &Device, mask: u32, parallel: bool) -> Result<(), String> {
        if self.shader.is_none() {
            device.push_error_scope(ErrorFilter::Validation);
            let shader = device.create_shader_module(ShaderModuleDescriptor {
                label: Some("Motion vectors"),
                source: ShaderSource::Wgsl(Cow::Borrowed(concat!(
                    include_str!("scene.wgsl"),
                    "\n",
                    include_str!("motion.wgsl")
                ))),
            });
            let inspect = pipeline(
                device,
                &device.create_shader_module(include_wgsl!("motion_view.wgsl")),
                "vertex",
                Some("display"),
                &[OUTPUT],
                None,
            );

            if let Some(error) = pollster::block_on(device.pop_error_scope()) {
                return Err(error.to_string());
            }
            self.shader = Some(shader);
            self.inspect = Some(inspect);
        }
        let shader = self.shader.as_ref().unwrap();
        let build = |index: usize| {
            let deferred = index & 2 != 0;
            let reversed = index & 1 != 0;
            let (fs, normal) = if deferred {
                ("material_motion", TextureFormat::Rg16Float)
            } else {
                ("shade_motion", NORMAL)
            };
            let compare = if reversed {
                CompareFunction::Greater
            } else {
                CompareFunction::Less
            };
            pipeline(
                device,
                shader,
                "moving_vertex",
                Some(fs),
                &[COLOR, ID, normal, TextureFormat::Rgba16Float],
                Some(compare),
            )
        };
        let pending = mask & !self.mask();
        for i in [0, 2] {
            let bits = (pending >> i) & 3;
            if bits == 0 {
                continue;
            }
            device.push_error_scope(ErrorFilter::Validation);
            let pair = match bits {
                1 => [Some(build(i)), None],
                2 => [None, Some(build(i + 1))],
                _ => shader_pair(parallel, [i, i + 1], build).map(Some),
            };
            if let Some(error) = pollster::block_on(device.pop_error_scope()) {
                return Err(error.to_string());
            }
            for (slot, compiled) in self.modes[i..i + 2].iter_mut().zip(pair) {
                if compiled.is_some() {
                    *slot = compiled;
                }
            }
        }
        Ok(())
    }
}

pub(super) struct Motion {
    modes: [Option<Mode>; 4],
    pub(super) params: Buffer,
    models: Buffer,
    points: Buffer,
    inspect: RenderPipeline,
    view: BindGroup,
    pub image: Image,
    // Velocity survives compositor recompiles and target resizes. Keep the
    // preceding normalized sample offset for the same lifetime.
    #[cfg(windows)]
    pub display_jitter: [f32; 2],
}

fn storage(device: &Device, label: &str, bytes: u64) -> Buffer {
    buffer(
        device,
        label,
        bytes,
        BufferUsages::STORAGE | BufferUsages::COPY_DST,
    )
}

impl Motion {
    fn target(d: &Device, w: u32, h: u32, inspect: &RenderPipeline) -> (Image, BindGroup) {
        let image = Image::new(
            d,
            "Previous pixel offset and depth",
            w,
            h,
            TextureFormat::Rgba16Float,
            TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_SRC,
        );
        let view = bind(d, inspect, &[BindingResource::TextureView(&image.view)]);
        (image, view)
    }
    fn new(device: &Device, w: u32, h: u32, programs: &Programs) -> Self {
        let inspect = programs.inspect.as_ref().unwrap().clone();
        let (image, view) = Self::target(device, w, h, &inspect);
        Self {
            modes: Default::default(),
            #[cfg(windows)]
            display_jitter: [0.; 2],
            params: buffer(
                device,
                "Previous camera",
                96,
                BufferUsages::UNIFORM | BufferUsages::COPY_DST,
            ),
            models: storage(device, "Previous poses", u64::from(MAX_TRANSFORMS) * 64),
            points: storage(device, "Previous positions", 16),
            inspect,
            view,
            image,
        }
    }

    fn history_group(&self, d: &Device, pass: &Pass) -> BindGroup {
        bind_layout(
            d,
            &pass.pipeline.get_bind_group_layout(1),
            &[
                self.params.as_entire_binding(),
                self.models.as_entire_binding(),
                self.points.as_entire_binding(),
            ],
        )
    }

    fn mode(&self, gpu: &Gpu, deferred: bool, pipeline: RenderPipeline) -> Mode {
        let d = &gpu.device;
        let sources = [
            gpu.uniform.as_entire_binding(),
            gpu.transforms.as_entire_binding(),
            BindingResource::TextureView(&gpu.shadow_map.view),
            BindingResource::Sampler(&gpu.comparison),
        ];
        let group = bind(d, &pipeline, &sources[..if deferred { 2 } else { 4 }]);
        let pass = Pass { pipeline, group };
        let history = self.history_group(d, &pass);
        Mode { pass, history }
    }

    pub fn draw_debug(&self, encoder: &mut CommandEncoder, output: &Image) {
        let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
            label: Some("Motion directions"),
            color_attachments: &[output.attachment(Color::BLACK)],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
        });
        pass.set_pipeline(&self.inspect);
        pass.set_bind_group(0, &self.view, &[]);
        pass.draw(0..3, 0..1);
    }

    pub fn pass(&self, index: usize) -> (&Pass, &BindGroup) {
        let mode = self.modes[index].as_ref().unwrap();
        (&mode.pass, &mode.history)
    }
}

impl Gpu {
    pub(super) fn prepare_motion(
        &mut self,
        h: &History<'_>,
        size: [u32; 2],
        deferred: bool,
        reversed: bool,
    ) -> Result<usize, String> {
        let [width, height] = size;
        let index = 2 * usize::from(deferred) + usize::from(reversed);
        let d = &self.device;
        self.motion_programs.ensure(d, index)?;
        let programs = &self.motion_programs;
        let mut m = self
            .motion
            .take()
            .unwrap_or_else(|| Motion::new(d, width, height, programs));
        if (m.image.texture.width(), m.image.texture.height()) != (width, height) {
            (m.image, m.view) = Motion::target(d, width, height, &m.inspect);
        }
        let bytes = h.positions.len() as u64;
        if bytes > m.points.size() {
            m.points = storage(
                d,
                "Previous positions",
                bytes.next_power_of_two().min(96_000_000),
            );
            for i in 0..m.modes.len() {
                if let Some(mut mode) = m.modes[i].take() {
                    mode.history = m.history_group(d, &mode.pass);
                    m.modes[i] = Some(mode);
                }
            }
        }
        if m.modes[index].is_none() {
            m.modes[index] = Some(m.mode(
                self,
                deferred,
                programs.modes[index].as_ref().unwrap().clone(),
            ));
        }
        let mut params = [0f32; 24];
        params[..16].copy_from_slice(&h.frame.clip);
        params[16..20].copy_from_slice(&h.frame.origin);
        params[20..23].copy_from_slice(&[
            width as f32,
            height as f32,
            if bytes > 0 { 1. } else { 0. },
        ]);
        self.queue
            .write_buffer(&m.params, 0, bytemuck::cast_slice(&params));
        if !h.models.is_empty() {
            self.queue.write_buffer(&m.models, 0, h.models);
        }
        if bytes > 0 {
            self.queue.write_buffer(&m.points, 0, h.positions);
        }
        self.motion = Some(m);
        Ok(index)
    }
}

impl History<'_> {
    // Include both frames when reusing the world. In particular A -> B and
    // B -> B have identical colour but different velocities. The readback
    // token identifies the submission, never the contents of the plane.
    pub fn inputs(&self) -> [&[u8]; 5] {
        [
            bytemuck::bytes_of(&self.frame.clip),
            bytemuck::bytes_of(&self.frame.origin),
            bytemuck::bytes_of(&self.frame.debug),
            self.models,
            self.positions,
        ]
    }

    pub fn token(&self) -> u64 {
        self.frame.token
    }
    pub fn debug(&self) -> bool {
        self.frame.debug == 1
    }
    pub fn guides(&self) -> bool {
        self.frame.debug == 2
    }
}

/// # Safety
/// out points to a writable RGBA16Float plane with width * height pixels.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_read_motion(
    token: u64,
    width: u32,
    height: u32,
    out: *mut u16,
) -> i32 {
    window::call(|g| {
        if token == 0 || token != g.motion_token {
            return Err("Motion frame unavailable or expired".into());
        }
        let m = g.motion.as_ref().ok_or("Missing motion target")?;
        unsafe { g.download(&m.image, out.cast(), width, height, 8) }
    })
}
