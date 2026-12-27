#[path = "culling.rs"]
mod culling;
#[path = "deferred.rs"]
mod deferred;
#[path = "layers.rs"]
mod layers;
#[path = "motion.rs"]
pub mod motion;
#[path = "particles.rs"]
pub mod particles;
#[path = "present_timing.rs"]
mod present_timing;
#[path = "preview.rs"]
mod preview;
#[path = "ray.rs"]
mod ray;
#[path = "retained.rs"]
mod retained;
#[path = "ui.rs"]
mod ui;
#[path = "window.rs"]
mod window;
pub const DIRECT: u32 = 1 << 12;
const TEMPORAL: u32 = 16;
const SPATIAL: u32 = 32;
const DEFERRED: u32 = 64;
const CULLING: u32 = 128;
const PARTICLES: u32 = 256;
const RAY_SHADOWS: u32 = 512;
const RAY_REFLECTIONS: u32 = 1024;
pub const OPTIONAL: u32 =
    15 | TEMPORAL | SPATIAL | DEFERRED | CULLING | PARTICLES | RAY_SHADOWS | RAY_REFLECTIONS;
use crate::Phase;
use crate::graph::{FrameGraph, NO_TIMES, PASS_COUNT, Profile, Stage};
use glam::{Mat4, Vec3};
use std::sync::mpsc;
use wgpu::*;

const SHADOW: u32 = 2048;
const DEPTH: TextureFormat = TextureFormat::Depth32Float;
const COLOR: TextureFormat = TextureFormat::Rgba16Float;
const ID: TextureFormat = TextureFormat::R32Uint;
const NORMAL: TextureFormat = TextureFormat::Rgba8Unorm;
const OUTPUT: TextureFormat = TextureFormat::Bgra8UnormSrgb;
// Linear-light equivalent of #142531.
const SKY: Color = Color {
    r: 0.00699541,
    g: 0.01850022,
    b: 0.03071344,
    a: 1.,
};
// One 128-bit mask per row and column of 32 px tiles. Their intersection
// yields a conservative light list. Total size stays below a 16 KiB UBO.
pub const MAX_LIGHTS: usize = 128;
const OPTIONS: usize = 3 * 16 + 5 * 4 + MAX_LIGHTS * 8;
const MASKS: usize = OPTIONS + 16;
const FILTERS: usize = MASKS + 2 * 256 * 4;
pub const MAX_REFLECTORS: usize = 64;
const MIRRORS: usize = FILTERS + 4;
const INDIRECT: usize = MIRRORS + MAX_REFLECTORS * 4;
const UNIFORM_FLOATS: usize = INDIRECT + 4;

fn bin_lights(data: &mut [f32; UNIFORM_FLOATS], count: usize, vp: Mat4, width: u32, height: u32) {
    if count == 0 {
        return;
    }
    let m = vp.transpose();
    let bounds = [
        m.x_axis.truncate().length(),
        m.y_axis.truncate().length(),
        m.w_axis.truncate().length(),
    ];
    let (scene, masks) = data[..FILTERS].split_at_mut(MASKS);
    for (i, lamp) in scene[68..OPTIONS]
        .as_chunks::<8>()
        .0
        .iter()
        .take(count)
        .enumerate()
    {
        let p = vp * Vec3::from_slice(lamp).extend(1.);
        let range = lamp[3].abs();
        let dw = bounds[2] * range;
        if p.w + dw <= 0. || lamp[7] == 0. {
            continue;
        }
        for (axis, coordinate, size) in [(0, p.x, width), (1, -p.y, height)] {
            let tiles = size.div_ceil(32) as usize;
            let (mut begin, mut end) = (0, tiles);
            if p.w > dw + 1e-6 {
                // For any point inside the sphere, divide its possible
                // projected offsets by the nearest possible positive w.
                let centre = coordinate / p.w;
                let extent = (bounds[axis] * range + centre.abs() * dw) / (p.w - dw);
                let half = size as f32 * 0.5;
                begin = (((centre + 1. - extent) * half - 1.) as usize / 32).min(tiles);
                end = ((((centre + 1. + extent) * half + 1.) as usize / 32) + 1).min(tiles);
            }
            for tile in begin..end {
                let v = &mut masks[(axis * 256 + tile) * 4 + i / 32];
                *v = f32::from_bits(v.to_bits() | 1u32 << (i % 32));
            }
        }
    }
}
pub const MAX_TRANSFORMS: u32 = 65536;
pub struct Geometry<'a> {
    pub history: Option<motion::History<'a>>,
    pub emitters: &'a [u32],
    pub ranges: &'a [[u32; 2]],
    pub transforms: &'a [u8],
    pub bytes: &'a [u8],
    pub fixed_count: u32,
    pub revision: u64,
}
pub struct Lights<'a> {
    pub parameters: [f32; 4],
    pub lens: [f32; 5],
    pub lighting: [f32; 8],
    pub origin_scale: [f32; 4],
    pub sun: Vec3,
    pub lamps: &'a [[f32; 8]],
    pub mirrors: &'a [[u32; 4]],
    pub ambient: [f32; 2],
    pub indirect: [f32; 2],
}
const ATTRS: [VertexAttribute; 4] = vertex_attr_array![
    0 => Float32x3, 1 => Float32x3, 2 => Float32x3, 3 => Uint32];

struct Pass {
    pipeline: RenderPipeline,
    group: BindGroup,
}

struct Image {
    texture: Texture,
    view: TextureView,
}
impl Image {
    fn new(
        device: &Device,
        name: &str,
        width: u32,
        height: u32,
        format: TextureFormat,
        extra: TextureUsages,
    ) -> Self {
        let texture = device.create_texture(&TextureDescriptor {
            label: Some(name),
            size: Extent3d {
                width,
                height,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: TextureDimension::D2,
            format,
            usage: TextureUsages::RENDER_ATTACHMENT | extra,
            view_formats: if format == OUTPUT {
                &[TextureFormat::Bgra8Unorm]
            } else {
                &[]
            },
        });
        let view = texture.create_view(&Default::default());
        Self { texture, view }
    }
    fn attachment(&self, clear: Color) -> Option<RenderPassColorAttachment<'_>> {
        Some(RenderPassColorAttachment {
            view: &self.view,
            resolve_target: None,
            ops: clear_ops(clear),
        })
    }
    fn depth(&self, clear: f32) -> RenderPassDepthStencilAttachment<'_> {
        RenderPassDepthStencilAttachment {
            view: &self.view,
            depth_ops: Some(clear_ops(clear)),
            stencil_ops: None,
        }
    }
}
fn clear_ops<T>(value: T) -> Operations<T> {
    Operations {
        load: LoadOp::Clear(value),
        store: StoreOp::Store,
    }
}
fn buffer(device: &Device, name: &str, size: u64, usage: BufferUsages) -> Buffer {
    device.create_buffer(&BufferDescriptor {
        label: Some(name),
        size,
        usage,
        mapped_at_creation: false,
    })
}
fn bind(
    device: &Device,
    pipeline: &RenderPipeline,
    resources: &[BindingResource<'_>],
) -> BindGroup {
    bind_layout(device, &pipeline.get_bind_group_layout(0), resources)
}

fn bind_layout(
    device: &Device,
    layout: &BindGroupLayout,
    resources: &[BindingResource<'_>],
) -> BindGroup {
    let entries: Vec<_> = resources
        .iter()
        .enumerate()
        .map(|(i, res)| BindGroupEntry {
            binding: i as u32,
            resource: res.clone(),
        })
        .collect();
    device.create_bind_group(&BindGroupDescriptor {
        label: Some("forge pass resources"),
        layout,
        entries: &entries,
    })
}

fn pipeline(
    device: &Device,
    shader: &ShaderModule,
    vs: &str,
    fs: Option<&str>,
    formats: &[TextureFormat],
    compare: Option<CompareFunction>,
) -> RenderPipeline {
    let layout = [VertexBufferLayout {
        array_stride: std::mem::size_of::<crate::Vertex>() as u64,
        step_mode: VertexStepMode::Vertex,
        attributes: &ATTRS,
    }];
    let targets: Vec<_> = formats
        .iter()
        .map(|&f| Some(ColorTargetState::from(f)))
        .collect();
    device.create_render_pipeline(&RenderPipelineDescriptor {
        label: Some(fs.unwrap_or(vs)),
        layout: None,
        vertex: VertexState {
            module: shader,
            entry_point: Some(vs),
            compilation_options: Default::default(),
            buffers: if compare.is_some() { &layout } else { &[] },
        },
        fragment: fs.map(|entry| FragmentState {
            module: shader,
            entry_point: Some(entry),
            compilation_options: Default::default(),
            targets: &targets,
        }),
        primitive: PrimitiveState::default(),
        depth_stencil: compare.map(|depth_compare| DepthStencilState {
            format: DEPTH,
            depth_write_enabled: true,
            depth_compare,
            stencil: Default::default(),
            bias: if fs.is_none() {
                DepthBiasState {
                    constant: 2,
                    slope_scale: 1.6,
                    clamp: 0.,
                }
            } else {
                Default::default()
            },
        }),
        multisample: MultisampleState::default(),
        multiview: None,
        cache: None,
    })
}

fn parallel_shaders(backend: Backend) -> bool {
    backend == Backend::Dx12 && std::thread::available_parallelism().is_ok_and(|n| n.get() >= 4)
}

// FXC spends significant CPU time on each entry point. Keep at most one
// helper live and leave validation scopes and resource publication to the
// owner. A constrained host can always build the same variants in order.
fn shader_pair<T: Copy + Send>(
    parallel: bool,
    entries: [T; 2],
    compile: impl Fn(T) -> RenderPipeline + Sync,
) -> [RenderPipeline; 2] {
    if !parallel {
        return entries.map(compile);
    }
    let [a, b] = entries;
    std::thread::scope(|scope| {
        let worker = std::thread::Builder::new()
            .name("forge-shader".into())
            .stack_size(8 * 1024 * 1024)
            .spawn_scoped(scope, {
                let compile = &compile;
                move || compile(a)
            });
        let Ok(worker) = worker else {
            return entries.map(&compile);
        };
        let second = compile(b);
        let first = worker
            .join()
            .unwrap_or_else(|e| std::panic::resume_unwind(e));
        [first, second]
    })
}

pub(crate) const MATERIAL_BYTES: u32 = 2 * 16384 + 1;

// A NUL cannot occur in WGSL. Keep single-body grades byte-for-byte compatible.
fn material_bodies(source: &str) -> Result<(&str, &str), String> {
    let (grade, coating) = source.split_once('\0').unwrap_or((source, ""));
    if grade.len() > 16384 || coating.len() > 16384 || coating.contains('\0') {
        return Err("Expected up to two WGSL bodies of 16384 bytes each".into());
    }
    Ok((grade, coating))
}

fn validate_body(body: &str, name: &str) -> Result<(), String> {
    // Only a function body may be inserted. Permit conditional blocks,
    // retaining the enclosing function scope. The WGSL compiler checks types.
    let mut depth = 0i32;
    for line in body.lines() {
        let source = line.split("//").next().unwrap_or_default();
        if source.contains('@') || source.contains("/*") {
            return Err(format!(
                "{name} expects a function body with line comments only"
            ));
        }
        for c in source.chars() {
            if c == '{' {
                depth += 1;
            }
            if c == '}' {
                depth -= 1;
            }
            if depth < 0 {
                return Err(format!("{name} cannot close the enclosing function"));
            }
        }
    }
    if depth != 0 {
        return Err(format!("{name} has unmatched braces"));
    }
    Ok(())
}

fn compile_grade(
    device: &Device,
    grade: &str,
    parallel: bool,
) -> Result<[RenderPipeline; 2], String> {
    validate_body(grade, "grade.wgsl")?;
    let template = include_str!("composite.wgsl");
    let code = if grade.is_empty() {
        template.to_owned()
    } else {
        template.replace("return rgb; // FORGE_GRADE", grade)
    };
    device.push_error_scope(ErrorFilter::Validation);
    let shader = device.create_shader_module(ShaderModuleDescriptor {
        label: Some("shaders/grade.wgsl"),
        source: ShaderSource::Wgsl(code.into()),
    });
    if let Some(e) = pollster::block_on(device.pop_error_scope()) {
        return Err(format!("grade.wgsl: {e}"));
    }
    device.push_error_scope(ErrorFilter::Validation);
    let next = shader_pair(parallel, ["resolve", "resolve_bloom"], |entry| {
        pipeline(device, &shader, "vertex", Some(entry), &[OUTPUT], None)
    });
    if let Some(e) = pollster::block_on(device.pop_error_scope()) {
        return Err(format!("grade.wgsl: {e}"));
    }
    Ok(next)
}

struct BloomTargets {
    groups: [BindGroup; 3],
    composite: BindGroup,
    dispatch: [u32; 2],
}

impl BloomTargets {
    fn new(gpu: &Gpu, surface: &Surface) -> Self {
        let w = surface.color.texture.width().div_ceil(4);
        let h = surface.color.texture.height().div_ceil(4);
        let image = |label| {
            Image::new(
                &gpu.device,
                label,
                w,
                h,
                COLOR,
                TextureUsages::STORAGE_BINDING | TextureUsages::TEXTURE_BINDING,
            )
        };
        let a = image("highlights / vertical blur");
        let b = image("horizontal blur");
        // The bind groups retain both images. Once horizontal blur has consumed
        // the extracted highlights, vertical blur can reuse their storage.
        let io = [(&surface.color, &a), (&a, &b), (&b, &a)];
        let groups = std::array::from_fn(|i| {
            bind_layout(
                &gpu.device,
                &gpu.bloom[i].get_bind_group_layout(0),
                &[
                    BindingResource::TextureView(&io[i].0.view),
                    BindingResource::TextureView(&io[i].1.view),
                ],
            )
        });
        let composite = bind(
            &gpu.device,
            &gpu.composite[1],
            &[
                gpu.uniform.as_entire_binding(),
                BindingResource::TextureView(&surface.color.view),
                BindingResource::TextureView(&surface.depth.view),
                BindingResource::TextureView(&surface.normals.view),
                BindingResource::Sampler(&surface.filter),
                BindingResource::TextureView(&gpu.lookup.view),
                BindingResource::Sampler(&gpu.repeat),
                BindingResource::TextureView(&surface.ids.view),
                BindingResource::TextureView(&a.view),
            ],
        );
        Self {
            groups,
            composite,
            dispatch: [w.div_ceil(8), h.div_ceil(8)],
        }
    }
}

struct Surface {
    color: Image,
    ids: Image,
    normals: Image,
    depth: Image,
    output: Image,
    group: BindGroup,
    filter: Sampler,
    bloom: Option<BloomTargets>,
    gbuffer: Option<deferred::GBuffer>,
    guides: Option<ray::Guides>,
    ambient: Option<Image>,
    indirect: Option<Image>,
    focus: Option<(Image, BindGroup)>,
    readback: Option<Buffer>,
    pitch: u32,
    plane: u64,
}
impl Surface {
    fn new(gpu: &Gpu, w: u32, h: u32) -> Self {
        let device = &gpu.device;
        let color = Image::new(
            device,
            "linear",
            w,
            h,
            COLOR,
            TextureUsages::TEXTURE_BINDING,
        );
        let ids = Image::new(
            device,
            "object IDs",
            w,
            h,
            ID,
            TextureUsages::COPY_SRC | TextureUsages::TEXTURE_BINDING,
        );
        let normals = Image::new(
            device,
            "normals",
            w,
            h,
            NORMAL,
            TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_SRC,
        );
        let depth = Image::new(
            device,
            "depth",
            w,
            h,
            DEPTH,
            TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_SRC,
        );
        let output = Image::new(
            device,
            "BGRA",
            w,
            h,
            OUTPUT,
            TextureUsages::COPY_SRC | TextureUsages::TEXTURE_BINDING,
        );
        let filter = device.create_sampler(&SamplerDescriptor {
            mag_filter: FilterMode::Linear,
            min_filter: FilterMode::Linear,
            ..Default::default()
        });
        let group = bind(
            device,
            &gpu.composite[0],
            &[
                gpu.uniform.as_entire_binding(),
                BindingResource::TextureView(&color.view),
                BindingResource::TextureView(&depth.view),
                BindingResource::TextureView(&normals.view),
                BindingResource::Sampler(&filter),
                BindingResource::TextureView(&gpu.lookup.view),
                BindingResource::Sampler(&gpu.repeat),
                BindingResource::TextureView(&ids.view),
            ],
        );
        let pitch = (w * 4).next_multiple_of(COPY_BYTES_PER_ROW_ALIGNMENT);
        let plane = u64::from(pitch) * u64::from(h);
        Self {
            color,
            ids,
            normals,
            depth,
            output,
            group,
            filter,
            bloom: None,
            gbuffer: None,
            guides: None,
            ambient: None,
            indirect: None,
            focus: None,
            readback: None,
            pitch,
            plane,
        }
    }
    fn copy(
        &self,
        encoder: &mut CommandEncoder,
        img: &Image,
        dst: &Buffer,
        offset: u64,
        pitch: u32,
    ) {
        encoder.copy_texture_to_buffer(
            img.texture.as_image_copy(),
            TexelCopyBufferInfo {
                buffer: dst,
                layout: TexelCopyBufferLayout {
                    offset,
                    bytes_per_row: Some(pitch),
                    rows_per_image: None,
                },
            },
            img.texture.size(),
        );
    }
}

struct Timing {
    query: QuerySet,
    resolve: Buffer,
}

pub struct Gpu {
    #[cfg(any(windows, target_os = "linux"))]
    native: Option<window::NativePass>,
    motion: Option<motion::Motion>,
    motion_programs: motion::Programs,
    scalers: window::Scalers,
    motion_token: u64,
    retained: retained::RetainedWorld,
    preview: Option<preview::Preview>,
    preview_pipeline: RenderPipeline,
    screen: Option<window::Screen>,
    programs: Option<window::Programs>,
    ui: Option<RenderPipeline>,
    instance: Instance,
    adapter: Adapter,
    submitted: bool,
    present_timing: present_timing::Recorder,
    device: Device,
    queue: Queue,
    uniform: Buffer,
    transforms: Buffer,
    vertices: Buffer,
    fixed: Option<(Buffer, u64, u32)>,
    culler: Option<culling::Culler>,
    particles: Option<particles::System>,
    lookup: Image,
    repeat: Sampler,
    lookup_key: Option<u64>,
    shadow_map: Image,
    shadow: Pass,
    scene: [Pass; 2],
    scene_shader: ShaderModule,
    comparison: Sampler,
    deferred: Option<deferred::Pipelines>,
    rays: Option<ray::Shadows>,
    active_rays: u32,
    layers: Option<layers::Pipelines>,
    flat: Pass,
    flags: u32,
    grade: String,
    coverage: String,
    composite: [RenderPipeline; 2],
    focus: RenderPipeline,
    bloom: [ComputePipeline; 3],
    surface: Option<Surface>,
    small_surface: Option<Surface>,
    timing: Option<Timing>,
    pub info: String,
}

impl Gpu {
    pub fn warm_pipelines(&mut self, mask: u32) -> Result<(), String> {
        if mask & 15 != 0 {
            Phase::Motion.publish();
            let parallel = parallel_shaders(self.adapter.get_info().backend);
            self.motion_programs
                .compile(&self.device, mask & 15, parallel)?;
        }
        if mask & TEMPORAL != 0 {
            Phase::Temporal.publish();
            self.scalers.temporal(&self.device)?;
        }
        if mask & SPATIAL != 0 {
            Phase::Spatial.publish();
            self.scalers.spatial(&self.device)?;
        }
        let trace = mask & (RAY_SHADOWS | RAY_REFLECTIONS) != 0
            && self.device.features().contains(ray::FEATURES);
        if (trace || mask & DEFERRED != 0) && self.deferred.is_none() {
            Phase::Deferred.publish();
            self.deferred = Some(deferred::Pipelines::new(self)?);
        }
        if trace && self.rays.is_none() {
            Phase::RayShadows.publish();
            self.rays = Some(ray::Shadows::new(&self.device)?);
        }
        if trace && mask & RAY_REFLECTIONS != 0 {
            self.rays
                .as_mut()
                .unwrap()
                .prepare_reflections(&self.device, &self.coverage)?;
        }
        if mask & CULLING != 0 && self.supports_culling() {
            Phase::Culling.publish();
            self.ensure_culler()?;
        }
        if mask & PARTICLES != 0 && self.particles.is_none() {
            Phase::Particles.publish();
            self.particles = Some(particles::System::new(&self.device)?);
        }
        Ok(())
    }

    pub fn cached_pipelines(&self) -> u32 {
        self.motion_programs.mask()
            | self.scalers.mask()
            | (u32::from(self.deferred.is_some()) * DEFERRED)
            | (u32::from(self.culler.is_some()) * CULLING)
            | (u32::from(self.particles.is_some()) * PARTICLES)
            | (u32::from(self.rays.is_some()) * RAY_SHADOWS)
            | (u32::from(
                self.rays
                    .as_ref()
                    .is_some_and(ray::Shadows::has_reflections),
            ) * RAY_REFLECTIONS)
    }

    pub fn new(grade: &str) -> Result<Self, String> {
        let (grade, coverage) = material_bodies(grade)?;
        validate_body(coverage, "coverage.wgsl")?;
        Phase::Device.publish();
        let instance = Instance::new(
            &InstanceDescriptor {
                backends: Backends::VULKAN | Backends::DX12 | Backends::METAL,
                ..Default::default()
            }
            .with_env(),
        );
        let adapter = pollster::block_on(instance.request_adapter(&RequestAdapterOptions {
            power_preference: PowerPreference::HighPerformance,
            compatible_surface: None,
            force_fallback_adapter: false,
        }))
        .ok_or("No compatible graphics adapter found")?;
        #[cfg(windows)]
        let adapter = ray::dxr_adapter(&instance, &adapter).unwrap_or(adapter);
        let mut features = adapter.features() & Features::TIMESTAMP_QUERY;
        if !features.is_empty() {
            features |= adapter.features() & Features::TIMESTAMP_QUERY_INSIDE_ENCODERS;
        }
        if adapter.features().contains(ray::FEATURES) {
            features |= ray::FEATURES;
        }
        // Only use backends with native multi-draw. Other backends can emulate
        // thousands of commands as individual calls, negating the benefit.
        if matches!(adapter.get_info().backend, Backend::Vulkan | Backend::Dx12)
            && adapter
                .get_downlevel_capabilities()
                .flags
                .contains(DownlevelFlags::INDIRECT_EXECUTION | DownlevelFlags::COMPUTE_SHADERS)
        {
            features |= adapter.features() & Features::MULTI_DRAW_INDIRECT;
        }
        let (device, queue) = pollster::block_on(adapter.request_device(
            &DeviceDescriptor {
                label: Some("Forge offscreen renderer"),
                required_features: features,
                required_limits: Limits {
                    max_color_attachment_bytes_per_sample: if adapter.get_info().backend
                        == Backend::Dx12
                        && features.contains(ray::FEATURES)
                        && adapter.limits().max_color_attachment_bytes_per_sample
                            >= ray::GUIDE_BYTES
                    {
                        ray::GUIDE_BYTES
                    } else {
                        Limits::default().max_color_attachment_bytes_per_sample
                    },
                    ..Limits::default()
                },
                memory_hints: MemoryHints::Performance,
            },
            None,
        ))
        .map_err(|e| e.to_string())?;
        let ad = adapter.get_info();
        let info = format!("{} / {:?} / wgpu 24", ad.name, ad.backend);
        let parallel = parallel_shaders(ad.backend);
        Phase::World.publish();
        device.push_error_scope(ErrorFilter::Validation);
        let timing = features
            .contains(Features::TIMESTAMP_QUERY)
            .then(|| Timing {
                query: device.create_query_set(&QuerySetDescriptor {
                    label: Some("GPU ticks"),
                    ty: QueryType::Timestamp,
                    // Allow detailed timestamps for both views of a pair.
                    count: present_timing::QUERY_CAPACITY,
                }),
                resolve: buffer(
                    &device,
                    "GPU ticks",
                    u64::from(present_timing::QUERY_CAPACITY) * 8,
                    BufferUsages::QUERY_RESOLVE | BufferUsages::COPY_SRC,
                ),
            });
        let uniform = buffer(
            &device,
            "cameras and lighting",
            std::mem::size_of::<[f32; UNIFORM_FLOATS]>() as u64,
            BufferUsages::UNIFORM | BufferUsages::COPY_DST,
        );
        let vertices = buffer(
            &device,
            "mesh",
            1024 * 1024,
            BufferUsages::VERTEX | BufferUsages::COPY_DST | BufferUsages::STORAGE,
        );
        let shadow_map = Image::new(
            &device,
            "shadow map",
            SHADOW,
            SHADOW,
            DEPTH,
            TextureUsages::TEXTURE_BINDING,
        );
        let comparison = device.create_sampler(&SamplerDescriptor {
            compare: Some(CompareFunction::LessEqual),
            mag_filter: FilterMode::Linear,
            min_filter: FilterMode::Linear,
            ..Default::default()
        });
        let shader = device.create_shader_module(include_wgsl!("scene.wgsl"));
        let flat_shader = device.create_shader_module(include_wgsl!("flat.wgsl"));
        let flat = pipeline(
            &device,
            &flat_shader,
            "vertex",
            Some("paint"),
            &[COLOR, ID, NORMAL],
            Some(CompareFunction::Less),
        );
        let shadow = pipeline(
            &device,
            &shader,
            "shadow",
            None,
            &[],
            Some(CompareFunction::Less),
        );
        let scene = shader_pair(
            parallel,
            [CompareFunction::Less, CompareFunction::Greater],
            |compare| {
                pipeline(
                    &device,
                    &shader,
                    "vertex",
                    Some("shade"),
                    &[COLOR, ID, NORMAL],
                    Some(compare),
                )
            },
        );
        let lens = device.create_shader_module(include_wgsl!("focus.wgsl"));
        let focus = pipeline(&device, &lens, "vertex", Some("focus"), &[OUTPUT], None);
        let blur = device.create_shader_module(include_wgsl!("bloom.wgsl"));
        let bloom = ["extract", "horizontal", "vertical"].map(|entry| {
            device.create_compute_pipeline(&ComputePipelineDescriptor {
                label: Some(entry),
                layout: None,
                module: &blur,
                entry_point: Some(entry),
                compilation_options: Default::default(),
                cache: None,
            })
        });
        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(e.to_string());
        }
        // Compile the actual grade once, including on the first direct draw.
        Phase::Grade.publish();
        let composite = compile_grade(&device, grade, parallel)?;
        Phase::World.publish();
        let transforms = buffer(
            &device,
            "transform palette",
            u64::from(MAX_TRANSFORMS) * 80,
            BufferUsages::STORAGE | BufferUsages::COPY_DST,
        );
        let shadow = Pass {
            group: bind(
                &device,
                &shadow,
                &[uniform.as_entire_binding(), transforms.as_entire_binding()],
            ),
            pipeline: shadow,
        };
        let flat = Pass {
            group: bind(&device, &flat, &[uniform.as_entire_binding()]),
            pipeline: flat,
        };
        let scene = scene.map(|scene| Pass {
            group: bind(
                &device,
                &scene,
                &[
                    uniform.as_entire_binding(),
                    transforms.as_entire_binding(),
                    BindingResource::TextureView(&shadow_map.view),
                    BindingResource::Sampler(&comparison),
                ],
            ),
            pipeline: scene,
        });
        let lookup = Image::new(
            &device,
            "grade texture",
            1,
            1,
            TextureFormat::Rgba8Unorm,
            TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_DST,
        );
        let repeat = device.create_sampler(&SamplerDescriptor {
            address_mode_u: AddressMode::Repeat,
            address_mode_v: AddressMode::Repeat,
            min_filter: FilterMode::Linear,
            mag_filter: FilterMode::Linear,
            ..Default::default()
        });
        Ok(Self {
            #[cfg(any(windows, target_os = "linux"))]
            native: None,
            motion: None,
            motion_programs: Default::default(),
            scalers: Default::default(),
            motion_token: 0,
            screen: None,
            ui: None,
            programs: None,
            preview: None,
            retained: Default::default(),
            preview_pipeline: preview::make_pipeline(&device),
            instance,
            adapter,
            submitted: false,
            present_timing: Default::default(),
            device,
            lookup,
            repeat,
            lookup_key: None,
            queue,
            uniform,
            transforms,
            vertices,
            fixed: None,
            culler: None,
            particles: None,
            shadow_map,
            shadow,
            scene,
            scene_shader: shader,
            comparison,
            deferred: None,
            rays: None,
            active_rays: 0,
            layers: None,
            flat,
            flags: 0,
            grade: grade.to_owned(),
            coverage: coverage.to_owned(),
            composite,
            focus,
            bloom,
            surface: None,
            small_surface: None,
            timing,
            info,
        })
    }

    // Keep the installed pipeline and its auto-layout bind group until the
    // candidate compiles and validates. A rejected edit must be recoverable.
    pub fn set_texture(&mut self, w: u32, h: u32, bytes: &[u8], key: u64) {
        if bytes.is_empty() {
            // A thumbnail with no texture must not see the previous surface's texels.
            if self.lookup_key.is_none() {
                return;
            }
            self.lookup_key = None;
            self.retained.invalidate();
            self.queue.write_texture(
                self.lookup.texture.as_image_copy(),
                &vec![0; (self.lookup.texture.width() * self.lookup.texture.height() * 4) as usize],
                TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(self.lookup.texture.width() * 4),
                    rows_per_image: None,
                },
                self.lookup.texture.size(),
            );
            return;
        }
        if self.lookup.texture.width() != w || self.lookup.texture.height() != h {
            self.lookup = Image::new(
                &self.device,
                "grade texture",
                w,
                h,
                TextureFormat::Rgba8Unorm,
                TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_DST,
            );
            self.surface = None;
            self.small_surface = None;
        } else if key != 0 && self.lookup_key == Some(key) {
            return;
        }
        self.retained.invalidate();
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
        self.lookup_key = Some(key);
    }

    pub fn configure(&mut self, flags: u32, grade: &str) -> Result<(), String> {
        let (grade, coverage) = material_bodies(grade)?;
        if self.coverage != coverage {
            validate_body(coverage, "coverage.wgsl")?;
            self.retained.invalidate();
            coverage.clone_into(&mut self.coverage);
        }
        if self.grade != grade {
            self.retained.invalidate();
            self.composite = compile_grade(&self.device, grade, false)?;
            self.surface = None;
            self.small_surface = None;
            self.grade = grade.to_string();
        }
        self.flags = flags;
        Ok(())
    }
    fn timestamp(&self, i: u32) -> Option<RenderPassTimestampWrites<'_>> {
        self.timing.as_ref().map(|t| RenderPassTimestampWrites {
            query_set: &t.query,
            beginning_of_pass_write_index: Some(i * 2),
            end_of_pass_write_index: Some(i * 2 + 1),
        })
    }

    pub fn render(
        &mut self,
        w: u32,
        h: u32,
        Geometry {
            history,
            emitters,
            ranges,
            transforms,
            bytes,
            fixed_count,
            revision,
        }: Geometry<'_>,
        vp: Mat4,
        Lights {
            ambient,
            indirect,
            mirrors,
            lens,
            parameters,
            lighting,
            origin_scale,
            sun,
            lamps,
        }: Lights<'_>,
        [bgra, ids, depth, normals, hdr_out]: [*mut u8; 5],
    ) -> Result<Profile, String> {
        self.submitted = false;
        self.motion_token = 0;
        self.present_timing.begin_scene();
        let (prefix, triangles) =
            bytes.split_at(fixed_count as usize * std::mem::size_of::<crate::Vertex>());
        let len = triangles.len() as u64;
        if self.vertices.size() < len {
            self.vertices = buffer(
                &self.device,
                "mesh",
                len.next_power_of_two(),
                BufferUsages::VERTEX | BufferUsages::COPY_DST | BufferUsages::STORAGE,
            );
        }
        let count = (triangles.len() / std::mem::size_of::<crate::Vertex>()) as u32;
        let inv = vp.inverse();
        let reversed = self.flags & crate::graph::REVERSED_Z != 0;
        let near = if reversed { Vec3::Z } else { Vec3::ZERO };
        let eye = (inv.project_point3(near) - inv.project_point3(Vec3::Z * 0.5)).normalize();
        if !eye.is_finite() || !inv.is_finite() {
            return Err("Invalid camera matrix".into());
        }
        let up = if sun.y.abs() > 0.999 {
            Vec3::Z
        } else {
            Vec3::Y
        };
        let mut light = Mat4::orthographic_rh(-14., 14., -14., 14., 0.1, 50.)
            * Mat4::look_at_rh(sun * 25., Vec3::ZERO, up);
        // Keep the light's texel lattice fixed in world space while the
        // camera-relative origin moves. Never quantize camera motion or Z.
        let texels = f64::from(SHADOW) * 0.5;
        let anchor = -Vec3::from_slice(&origin_scale).as_dvec3() * f64::from(origin_scale[3]);
        let xy = light.as_dmat4().transform_point3(anchor).truncate() * texels;
        let shift = ((xy.round() - xy) / texels).as_vec2();
        light.w_axis.x += shift.x;
        light.w_axis.y += shift.y;
        let mut data = [0f32; UNIFORM_FLOATS];
        data[..16].copy_from_slice(&vp.to_cols_array());
        data[16..32].copy_from_slice(&light.to_cols_array());
        data[32..48].copy_from_slice(&inv.to_cols_array());
        data[48..51].copy_from_slice(&sun.to_array());
        data[51] = lamps.len() as f32;
        data[52..55].copy_from_slice(&eye.to_array());
        data[55] = (self.flags & crate::graph::VIEW) as f32;
        data[FILTERS] = if self.flags & crate::graph::UNSMOOTHED != 0 {
            1.
        } else {
            0.
        };
        let focused =
            lens[4] > 0. && (lens[1] > 0. || lens[3] > 0.) && self.flags & crate::graph::VIEW == 0;

        // Keep the material table in the frame key, including ID zero. An edit
        // changes lighting without invalidating the geometry acceleration data.
        data[FILTERS + 1] = f32::from_bits(mirrors.len() as u32);
        // Keep the requested AO in the retained-frame key. Activate the GPU
        // path only if the submitted geometry has a usable acceleration structure.
        data[FILTERS + 2..FILTERS + 4].copy_from_slice(&ambient);
        data[INDIRECT..INDIRECT + 2].copy_from_slice(&indirect);
        data[MIRRORS..MIRRORS + mirrors.len() * 4].copy_from_slice(bytemuck::cast_slice(mirrors));
        data[56..64].copy_from_slice(&lighting);
        data[64..68].copy_from_slice(&origin_scale);
        data[OPTIONS] = f32::from_bits(
            self.flags
                & (crate::graph::SHADOW_FLAGS
                    | crate::graph::NO_DIRECTIONAL_SHADOWS
                    | crate::graph::RAYS
                    | crate::graph::RAY_POINTS),
        );
        data[OPTIONS + 14] = if reversed { 1. } else { 0. };
        let radius = ((self.flags & crate::graph::LIGHT_RADIUS) >> 24) as f32 / 64.;
        data[OPTIONS + 15] = radius * radius;
        data[OPTIONS + 1] = f32::from_bits((self.flags & crate::graph::GRADE_MODE) >> 16);
        data[OPTIONS + 2] = f32::from_bits(u32::from(self.lookup_key.is_some()));
        data[OPTIONS + 3] = f32::from_bits((transforms.len() / 80) as u32);
        data[OPTIONS + 4..OPTIONS + 8].copy_from_slice(&parameters);
        data[OPTIONS + 8..OPTIONS + 13].copy_from_slice(&lens);
        data[OPTIONS + 13] = if self.flags & crate::graph::INVERSE_SQUARE != 0 {
            1.
        } else {
            0.
        };
        for (dst, src) in data[68..OPTIONS]
            .as_chunks_mut::<8>()
            .0
            .iter_mut()
            .zip(lamps)
        {
            dst.copy_from_slice(src);
            for i in 0..3 {
                dst[i] = (src[i] - origin_scale[i]) * origin_scale[3];
            }
            dst[3] = src[3] * origin_scale[3];
        }
        bin_lights(&mut data, lamps.len(), vp, w, h);
        // A zero revision makes the fixed prefix mutable. Don't copy large
        // streamed scenes, or reuse a world after another view drew into it.
        let previous = history
            .as_ref()
            .map(motion::History::inputs)
            .unwrap_or_default();
        let history_bytes = previous.iter().map(|bytes| bytes.len()).sum::<usize>();
        let retain = self.flags & DIRECT != 0
            && (fixed_count == 0 || revision != 0)
            && triangles.len()
                + transforms.len()
                + std::mem::size_of_val(ranges)
                + history_bytes
                + size_of_val(emitters)
                <= 512 * 1024;
        if !retain {
            self.retained.invalidate();
        } else if self.retained.matches(
            [
                w.into(),
                h.into(),
                self.flags.into(),
                fixed_count.into(),
                revision,
            ],
            [
                bytemuck::cast_slice(&data),
                bytemuck::cast_slice(ranges),
                transforms,
                triangles,
                previous[0],
                previous[1],
                previous[2],
                previous[3],
                previous[4],
                bytemuck::cast_slice(emitters),
            ],
        ) {
            self.retained.commit();
            if let Some(history) = history {
                self.motion_token = history.token();
            }
            self.submitted = true;
            if self.flags & crate::graph::GPU_CULLING != 0 {
                crate::VISIBILITY.set(crate::Visibility {
                    state: crate::CullingState::Retained,
                    ..crate::Visibility::OFF
                });
            }
            crate::REUSED.set(true);
            return Ok(NO_TIMES);
        }
        if !transforms.is_empty() {
            self.queue.write_buffer(&self.transforms, 0, transforms);
        }
        if len > 0 {
            self.queue.write_buffer(&self.vertices, 0, triangles)
        }
        if fixed_count > 0 {
            let needed = prefix.len() as u64;
            if self
                .fixed
                .as_ref()
                .is_none_or(|(buf, _, _)| buf.size() < needed)
            {
                self.fixed = Some((
                    buffer(
                        &self.device,
                        "static mesh",
                        needed.next_power_of_two(),
                        BufferUsages::VERTEX | BufferUsages::COPY_DST | BufferUsages::STORAGE,
                    ),
                    0,
                    0,
                ));
            }
            let (buf, key, n) = self.fixed.as_mut().unwrap();
            if revision == 0 || revision != *key || fixed_count != *n {
                let skip = if !ranges.is_empty()
                    && revision != 0
                    && *key == revision
                    && *n < fixed_count
                {
                    *n as usize * std::mem::size_of::<crate::Vertex>()
                } else {
                    0
                };
                self.queue.write_buffer(buf, skip as u64, &prefix[skip..]);
                *key = revision;
                *n = fixed_count;
            }
        }
        let cull = self.prepare_culling(prefix, revision, ranges)?;
        let mut flags = self.flags;
        if !cull {
            flags &= !crate::graph::GPU_CULLING;
        }
        let trace = self.prepare_rays(
            lamps.iter().any(|lamp| lamp[3] > 0.),
            !mirrors.is_empty() && self.flags & crate::graph::VIEW == 0,
            ambient[0] > 0.
                && ambient[1] != 0.
                && matches!(self.flags & crate::graph::VIEW, 0 | 3 | 4),
            indirect[0] > 0.
                && indirect[1] > 0.
                && matches!(self.flags & crate::graph::VIEW, 0 | 4),
            ray::Input {
                fixed: prefix,
                ranges,
                revision,
                streamed: triangles,
                transforms,
            },
        )?;
        let ray_ambient = self.active_rays & ray::AMBIENT != 0;
        let ray_indirect = self.active_rays & ray::INDIRECT != 0;
        if !ray_indirect {
            data[INDIRECT] = 0.;
        }
        if !ray_ambient {
            data[FILTERS + 2] = 0.;
        }
        self.queue
            .write_buffer(&self.uniform, 0, bytemuck::cast_slice(&data));
        if trace {
            flags |= crate::graph::DEFERRED;
            // Keep the sun's raster pass when only local lights use ray queries.
            if self.active_rays & crate::graph::RAYS != 0 {
                flags |= crate::graph::NO_DIRECTIONAL_SHADOWS;
            }
        }
        let graph = FrameGraph::with_effects(flags, !emitters.is_empty(), focused);
        if graph.particles {
            if self.particles.is_none() {
                self.particles = Some(particles::System::new(&self.device)?);
            }
            self.particles.as_mut().unwrap().upload(
                &self.device,
                &self.queue,
                &self.uniform,
                emitters,
            );
        }
        // Alternating a thumbnail with the main view must not reallocate the
        // full render graph. Retain at most one extra target up to 1 MP.
        if self
            .small_surface
            .as_ref()
            .is_some_and(|s| s.output.texture.width() == w && s.output.texture.height() == h)
        {
            std::mem::swap(&mut self.surface, &mut self.small_surface);
        }
        if self
            .surface
            .as_ref()
            .is_none_or(|s| s.output.texture.width() != w || s.output.texture.height() != h)
        {
            let next = Surface::new(self, w, h);
            if self
                .surface
                .as_ref()
                .is_some_and(|s| s.output.texture.width() * s.output.texture.height() <= 1_048_576)
                || w * h <= 1_048_576
            {
                self.small_surface = self.surface.take();
            } else {
                self.small_surface = None;
            }
            self.surface = Some(next);
        }
        if graph.deferred {
            if self.deferred.is_none() {
                self.deferred = Some(deferred::Pipelines::new(self)?);
            }
            let surface = self.surface.as_ref().unwrap();
            if surface.gbuffer.is_none() {
                let targets =
                    deferred::GBuffer::new(self, surface, self.deferred.as_ref().unwrap());
                self.surface.as_mut().unwrap().gbuffer = Some(targets);
            }
        }
        let surface = self.surface.as_mut().unwrap();
        if ray_ambient || ray_indirect {
            surface.ambient.get_or_insert_with(|| {
                Image::new(
                    &self.device,
                    "Ray ambient visibility",
                    w.div_ceil(2),
                    h.div_ceil(2),
                    NORMAL,
                    TextureUsages::TEXTURE_BINDING,
                )
            });
        } else {
            surface.ambient = None;
        }
        if ray_indirect {
            surface.indirect.get_or_insert_with(|| {
                Image::new(
                    &self.device,
                    "Diffuse bounce",
                    w.div_ceil(2),
                    h.div_ceil(2),
                    COLOR,
                    TextureUsages::TEXTURE_BINDING,
                )
            });
        } else {
            surface.indirect = None;
        }
        if history.as_ref().is_some_and(motion::History::guides)
            && self.active_rays & (ray::REFLECTIONS | ray::INDIRECT) != 0
            && self.device.limits().max_color_attachment_bytes_per_sample >= ray::GUIDE_BYTES
        {
            self.rays.as_mut().unwrap().prepare_guides(&self.device)?;
            surface
                .guides
                .get_or_insert_with(|| ray::Guides::new(&self.device, w, h));
        } else {
            surface.guides = None;
        }
        if graph.bloom && self.surface.as_ref().unwrap().bloom.is_none() {
            let bloom = BloomTargets::new(self, self.surface.as_ref().unwrap());
            self.surface.as_mut().unwrap().bloom = Some(bloom);
        }
        let moving = history
            .as_ref()
            .map(|h0| self.prepare_motion(h0, [w, h], graph.deferred, reversed))
            .transpose()?;
        let motion = moving.map(|index| {
            let m = self.motion.as_ref().unwrap();
            let (pass, bind) = m.pass(index);
            (pass, bind, &m.image)
        });
        let outputs = [bgra, ids, depth];
        let capture = if !hdr_out.is_null() {
            if self.layers.is_none() {
                self.layers = Some(layers::Pipelines::new(self)?);
            }
            Some(layers::Capture::new(
                self,
                self.surface.as_ref().unwrap(),
                graph.deferred,
            ))
        } else {
            None
        };
        let culler = self.culler.as_ref().filter(|_| cull);
        let batch = culler.map(culling::Culler::batch);
        if let Some(b) = batch {
            b.publish();
        }
        let s = self.surface.as_mut().unwrap();
        // Direct presentation never maps the world. In particular, changing
        // resolution must not allocate three full-sized CPU staging planes.
        if self.flags & DIRECT == 0 {
            let planes = outputs.iter().filter(|out| !out.is_null()).count() as u64;
            let bytes = planes * s.plane
                + self.timing.as_ref().map_or(0, |_| graph.query_bytes())
                + batch.map_or(0, culling::Batch::bytes);
            if s.readback.as_ref().is_none_or(|b| b.size() < bytes) {
                s.readback = Some(buffer(
                    &self.device,
                    "frame staging",
                    bytes,
                    BufferUsages::COPY_DST | BufferUsages::MAP_READ,
                ));
            }
        }
        if focused {
            s.focus.get_or_insert_with(|| {
                let image = Image::new(
                    &self.device,
                    "graded color",
                    w,
                    h,
                    OUTPUT,
                    TextureUsages::TEXTURE_BINDING,
                );
                let group = bind(
                    &self.device,
                    &self.focus,
                    &[
                        self.uniform.as_entire_binding(),
                        BindingResource::TextureView(&image.view),
                        BindingResource::TextureView(&s.depth.view),
                        BindingResource::Sampler(&s.filter),
                    ],
                );
                (image, group)
            });
        }
        let s = self.surface.as_ref().unwrap();
        let focal = s.focus.as_ref().filter(|_| focused);
        let target = focal.as_ref().map_or(&s.output, |f| &f.0);
        let mut encoder = self.device.create_command_encoder(&Default::default());
        if trace {
            self.rays
                .as_mut()
                .unwrap()
                .encode(&mut encoder, origin_scale);
        }
        for (index, &stage) in graph.stages().iter().enumerate() {
            let index = index as u32;
            let compute_time = || {
                self.timing.as_ref().map(|t| ComputePassTimestampWrites {
                    query_set: &t.query,
                    beginning_of_pass_write_index: Some(index * 2),
                    end_of_pass_write_index: Some(index * 2 + 1),
                })
            };
            match stage {
                Stage::Cull => culler.unwrap().encode(&mut encoder, compute_time()),
                Stage::ParticleUpdate => self.particles.as_ref().unwrap().update(
                    &mut encoder,
                    emitters[0],
                    compute_time(),
                ),
                Stage::ParticleDraw => self.particles.as_ref().unwrap().draw(
                    &mut encoder,
                    s,
                    emitters[0],
                    reversed,
                    self.timestamp(index),
                ),
                Stage::Shadow => {
                    let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                        label: Some("Directional shadow"),
                        color_attachments: &[],
                        depth_stencil_attachment: Some(self.shadow_map.depth(1.)),
                        timestamp_writes: self.timestamp(index),
                        occlusion_query_set: None,
                    });
                    pass.set_pipeline(&self.shadow.pipeline);
                    pass.set_bind_group(0, &self.shadow.group, &[]);
                    if fixed_count > 0 {
                        pass.set_vertex_buffer(0, self.fixed.as_ref().unwrap().0.slice(..));
                        if let Some(b) = batch {
                            b.draw(&mut pass, stage == Stage::Shadow);
                        } else if ranges.is_empty() {
                            pass.draw(0..fixed_count, 0..1);
                        } else {
                            for &[start, len] in ranges {
                                pass.draw(start..start + len, 0..1);
                            }
                        }
                    }
                    pass.set_vertex_buffer(0, self.vertices.slice(..));
                    pass.draw(0..count, 0..1);
                }
                Stage::Geometry => {
                    let (geometry, color, normals, clear) = if graph.deferred {
                        let g = s.gbuffer.as_ref().unwrap();
                        let pipes = self.deferred.as_ref().unwrap();
                        (
                            &pipes.material[reversed as usize],
                            &g.base,
                            &g.normal,
                            Color::TRANSPARENT,
                        )
                    } else {
                        let pass = if graph.flat {
                            &self.flat
                        } else if capture.is_some() {
                            &self.layers.as_ref().unwrap().forward[reversed as usize]
                        } else {
                            &self.scene[reversed as usize]
                        };
                        (pass, &s.color, &s.normals, SKY)
                    };
                    let extra = capture.as_ref().filter(|_| !graph.deferred);
                    let geometry = motion.map_or(geometry, |m| m.0);
                    let attachments = [
                        color.attachment(clear),
                        s.ids.attachment(Color::TRANSPARENT),
                        normals.attachment(Color::TRANSPARENT),
                        extra
                            .and_then(|c| c.light.attachment(Color::TRANSPARENT))
                            .or_else(|| motion.and_then(|m| m.2.attachment(Color::TRANSPARENT))),
                    ];
                    let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                        label: Some(if graph.deferred {
                            "G-buffer"
                        } else {
                            "Light and object ID"
                        }),
                        color_attachments: &attachments
                            [..3 + usize::from(extra.is_some() || motion.is_some())],
                        depth_stencil_attachment: Some(s.depth.depth(if reversed {
                            0.
                        } else {
                            1.
                        })),
                        timestamp_writes: self.timestamp(index),
                        occlusion_query_set: None,
                    });
                    pass.set_pipeline(&geometry.pipeline);
                    pass.set_bind_group(0, &geometry.group, &[]);
                    if let Some((_, history, _)) = motion {
                        pass.set_bind_group(1, history, &[]);
                    }
                    if fixed_count > 0 {
                        pass.set_vertex_buffer(0, self.fixed.as_ref().unwrap().0.slice(..));
                        if let Some(b) = batch {
                            b.draw(&mut pass, stage == Stage::Shadow);
                        } else if ranges.is_empty() {
                            pass.draw(0..fixed_count, 0..1);
                        } else {
                            for &[start, len] in ranges {
                                pass.draw(start..start + len, 0..1);
                            }
                        }
                    }
                    pass.set_vertex_buffer(0, self.vertices.slice(..));
                    // The motion pipeline uses the instance index to distinguish
                    // the streamed vertex buffer from the static prefix.
                    pass.draw(0..count, if motion.is_some() { 1..2 } else { 0..1 });
                }
                Stage::Lighting => {
                    let mut writes = self.timestamp(index);
                    if ray_ambient || ray_indirect {
                        let start = writes.as_mut().map(|t| RenderPassTimestampWrites {
                            query_set: t.query_set,
                            beginning_of_pass_write_index: t.beginning_of_pass_write_index.take(),
                            end_of_pass_write_index: None,
                        });
                        self.rays
                            .as_ref()
                            .unwrap()
                            .ambient(self, s, &mut encoder, start);
                    }
                    let rays = trace.then(|| {
                        self.rays
                            .as_ref()
                            .unwrap()
                            .lighting(self, s, capture.is_some())
                    });
                    let mut attachments = [
                        s.color.attachment(SKY),
                        s.normals.attachment(Color::TRANSPARENT),
                        capture
                            .as_ref()
                            .and_then(|c| c.light.attachment(Color::TRANSPARENT)),
                        None,
                        None,
                        None,
                    ];
                    let count = if let Some(g) = &s.guides {
                        let clear = |v| Color {
                            r: v,
                            g: v,
                            b: v,
                            a: 1.,
                        };
                        attachments[2] = g.0[0].attachment(clear(0.5));
                        attachments[3] = g.0[1].attachment(Color::BLACK);
                        attachments[4] = g.0[2].attachment(Color {
                            b: 1.,
                            ..Color::BLACK
                        });
                        attachments[5] = g.0[3].attachment(clear(65504.));
                        6
                    } else {
                        2 + usize::from(capture.is_some())
                    };
                    let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                        label: Some("Deferred lighting"),
                        color_attachments: &attachments[..count],
                        depth_stencil_attachment: None,
                        timestamp_writes: writes,
                        occlusion_query_set: None,
                    });
                    if let Some(rt) = &rays {
                        pass.set_pipeline(&rt.pipeline);
                        pass.set_bind_group(0, &rt.group, &[]);
                    } else if let Some(c) = &capture {
                        pass.set_pipeline(&self.layers.as_ref().unwrap().lighting);
                        pass.set_bind_group(0, c.group.as_ref().unwrap(), &[]);
                    } else {
                        pass.set_pipeline(&self.deferred.as_ref().unwrap().lighting);
                        pass.set_bind_group(0, &s.gbuffer.as_ref().unwrap().group, &[]);
                    }
                    pass.draw(0..3, 0..1);
                }
                Stage::Extract | Stage::Horizontal | Stage::Vertical => {
                    let bloom = s.bloom.as_ref().unwrap();
                    let i = stage as usize - Stage::Extract as usize;
                    let mut pass = encoder.begin_compute_pass(&ComputePassDescriptor {
                        label: Some(
                            [
                                "Bright-pass downsample",
                                "Horizontal bloom",
                                "Vertical bloom",
                            ][i],
                        ),
                        timestamp_writes: compute_time(),
                    });
                    pass.set_pipeline(&self.bloom[i]);
                    pass.set_bind_group(0, &bloom.groups[i], &[]);
                    pass.dispatch_workgroups(bloom.dispatch[0], bloom.dispatch[1], 1);
                }
                Stage::Composite => {
                    let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                        label: Some("Contact shading and edge resolve"),
                        color_attachments: &[target.attachment(Color::BLACK)],
                        depth_stencil_attachment: None,
                        timestamp_writes: self.timestamp(index),
                        occlusion_query_set: None,
                    });
                    let group = if graph.bloom {
                        &s.bloom.as_ref().unwrap().composite
                    } else {
                        &s.group
                    };
                    pass.set_pipeline(&self.composite[usize::from(graph.bloom)]);
                    pass.set_bind_group(0, group, &[]);
                    pass.draw(0..3, 0..1);
                }
                Stage::Focus => {
                    let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                        label: Some("Depth of field"),
                        color_attachments: &[s.output.attachment(Color::BLACK)],
                        depth_stencil_attachment: None,
                        timestamp_writes: self.timestamp(index),
                        occlusion_query_set: None,
                    });
                    pass.set_pipeline(&self.focus);
                    pass.set_bind_group(0, &focal.as_ref().unwrap().1, &[]);
                    pass.draw(0..3, 0..1);
                }
            }
        }
        if let Some(history) = history {
            if history.debug() {
                self.motion
                    .as_ref()
                    .unwrap()
                    .draw_debug(&mut encoder, &s.output);
            }
            self.motion_token = history.token();
        }
        if self.flags & DIRECT != 0 {
            self.queue.submit([encoder.finish()]);
            self.present_timing.graph = Some(graph);
            if retain {
                self.retained.commit();
            }
            self.submitted = true;
            return Ok(NO_TIMES);
        }
        // Pack only requested planes. All maps and the timestamp read use one synchronization point.
        let readback = s.readback.as_ref().unwrap();
        let mut used = 0;
        for (image, out) in [&s.output, &s.ids, &s.depth].iter().zip(outputs) {
            if out.is_null() {
                continue;
            }
            s.copy(&mut encoder, image, readback, used, s.pitch);
            used += s.plane;
        }
        if let Some(c) = &capture {
            s.copy(&mut encoder, &s.normals, &c.staging, 0, s.pitch);
            s.copy(&mut encoder, &c.light, &c.staging, s.plane, s.pitch * 2);
        }
        let mut query_bytes = 0;
        if let Some(t) = &self.timing {
            query_bytes = graph.query_bytes();
            encoder.resolve_query_set(&t.query, 0..graph.stages().len() as u32 * 2, &t.resolve, 0);
            encoder.copy_buffer_to_buffer(&t.resolve, 0, readback, used, query_bytes);
        }
        // Offscreen diagnostics share the existing transfer. A direct frame
        // never copies commands back to the CPU or waits on them.
        let commands_start = used + query_bytes;
        if let Some(b) = batch {
            b.copy(&mut encoder, readback, commands_start);
        }
        let idx = self.queue.submit([encoder.finish()]);
        let slice = readback.slice(0..commands_start + batch.map_or(0, culling::Batch::bytes));
        let pending = layers::map(slice);
        let extra = capture.as_ref().map(|c| layers::map(c.staging.slice(..)));
        let _ = self.device.poll(Maintain::WaitForSubmissionIndex(idx));
        pending()?;
        let mapped = slice.get_mapped_range();
        let row = (w * 4) as usize;
        let mut offset = 0;
        for out in outputs {
            if out.is_null() {
                continue;
            }
            let pixels = &mapped[offset..offset + s.plane as usize];
            unsafe { layers::copy_rows(pixels, s.pitch as usize, row, out) };
            offset += s.plane as usize;
        }
        if let Some(b) = batch {
            b.report(&mapped[commands_start as usize..]);
        }
        let result = if self.timing.is_some() {
            graph.profile(&mapped[offset..], self.queue.get_timestamp_period())
        } else {
            NO_TIMES
        };
        drop(mapped);
        readback.unmap();
        if let (Some(c), Some(wait)) = (capture, extra) {
            wait()?;
            let data = c.staging.slice(..).get_mapped_range();
            let (n, hdr) = data.split_at(s.plane as usize);
            unsafe {
                layers::copy_rows(n, s.pitch as usize, row, normals);
                layers::copy_rows(hdr, s.pitch as usize * 2, row * 2, hdr_out);
            }
            drop(data);
            c.staging.unmap();
        }
        Ok(result)
    }
}

#[test]
fn direct_resize_skips_staging_and_offscreen_grows_on_demand() {
    let mut gpu = Gpu::new("").unwrap();
    let mut draw = |w: u32, h: u32, planes: usize| {
        gpu.configure(if planes == 0 { DIRECT } else { 0 }, "")
            .unwrap();
        let mut pixels = vec![0u8; planes * (w * h * 4) as usize];
        let mut outputs = [std::ptr::null_mut(); 5];
        for (out, plane) in outputs
            .iter_mut()
            .zip(pixels.chunks_exact_mut((w * h * 4) as usize))
        {
            *out = plane.as_mut_ptr();
        }
        gpu.render(
            w,
            h,
            Geometry {
                history: None,
                emitters: &[],
                ranges: &[],
                transforms: &[],
                bytes: &[],
                fixed_count: 0,
                revision: 0,
            },
            Mat4::IDENTITY,
            Lights {
                parameters: [0.; 4],
                lens: [0.; 5],
                lighting: [1.; 8],
                origin_scale: [0., 0., 0., 1.],
                sun: Vec3::Y,
                lamps: &[],
                mirrors: &[],
                ambient: [0.; 2],
                indirect: [0.; 2],
            },
            outputs,
        )
        .unwrap();
        let surface = gpu.surface.as_ref().unwrap();
        if planes > 0 {
            assert_eq!(pixels[(w * h * 4) as usize - 1], 255);
        }
        surface
            .readback
            .as_ref()
            .map_or(0, |b| b.size() / surface.plane)
    };
    assert_eq!(draw(1920, 1080, 0), 0);
    assert_eq!(draw(2560, 1440, 0), 0);
    assert_eq!(draw(1286, 723, 0), 0);
    assert_eq!(draw(1286, 723, 1), 1);
    assert_eq!(draw(1286, 723, 3), 3);
    assert_eq!(draw(1286, 723, 1), 3);
    assert_eq!(draw(1920, 1080, 0), 0);
}
