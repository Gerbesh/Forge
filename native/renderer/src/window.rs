use super::*;
#[cfg(windows)]
#[path = "dx12.rs"]
mod dx12;
#[cfg(windows)]
#[path = "dx12_display.rs"]
mod dx12_display;
#[cfg(any(windows, target_os = "linux"))]
#[path = "native.rs"]
mod native;
#[cfg(any(windows, target_os = "linux"))]
#[path = "vulkan.rs"]
mod vulkan;
#[cfg(windows)]
#[path = "vulkan_device.rs"]
pub(super) mod vulkan_device;
#[cfg(any(windows, target_os = "linux"))]
pub(crate) use native::NativePass;
#[path = "canvas.rs"]
mod canvas;
#[path = "markers.rs"]
mod markers;
#[cfg(all(test, any(windows, target_os = "linux")))]
#[path = "plane_tests.rs"]
mod plane_tests;
#[path = "temporal.rs"]
mod temporal;
#[path = "window_filter.rs"]
mod window_filter;
use window_filter::Effect;
struct Filter<'a> {
    code: &'a str,
    front: &'a [u8],
    params: &'a [u8],
}
use std::ffi::c_void;
use std::panic::{AssertUnwindSafe, catch_unwind};

#[repr(C)]
pub struct NativeEffect {
    size: u32,
    version: u32,
    record: Option<unsafe extern "C" fn(*mut c_void, *const c_void) -> i32>,
    context: *mut c_void,
    status: u32,
}

impl NativeEffect {
    fn paired(&self) -> bool {
        matches!(self.version, 3 | 5 | 7 | 10)
    }
}

#[repr(C)]
struct RayEffect {
    base: NativeEffect,
    camera: [f32; 32],
}

// Only the host descriptor has this optional suffix. The vendor receives
// the same versioned GPU resources with or without a frame deadline.
#[repr(C)]
#[derive(Clone, Copy)]
struct PairBudget {
    remaining_us: u32,
    minimum_us: u32,
}

impl PairBudget {
    fn interval(self, target: u32, elapsed: std::time::Duration) -> u32 {
        std::time::Duration::from_micros(self.remaining_us.into())
            .saturating_sub(elapsed)
            .as_micros()
            .clamp(self.minimum_us.into(), target.into()) as u32
    }
}

#[test]
fn pair_budget_accounts_for_setup_without_squeezing_late_presents() {
    use std::time::Duration;
    let budget = PairBudget {
        remaining_us: 10_000,
        minimum_us: 4_000,
    };
    let schedule = |elapsed| budget.interval(8_000, Duration::from_micros(elapsed));
    assert_eq!(schedule(100), 8_000);
    assert_eq!(schedule(3_300), 6_700);
    assert_eq!(schedule(9_000), 4_000);
    assert_eq!(schedule(1_000_000), 4_000);
    assert_eq!(
        PairBudget {
            remaining_us: 0,
            minimum_us: 0
        }
        .interval(0, Duration::ZERO),
        0
    );
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_pair_budget() -> u32 {
    1
}

struct PairSchedule<'a> {
    timing: &'a mut PairTiming,
    budget: Option<(PairBudget, std::time::Instant)>,
}

type NativeRequest<'a> = (Backend, u32, &'a mut NativeEffect, Option<&'a [f32; 32]>);

#[repr(C)]
struct PairTiming {
    target_us: u32,
    measured_us: u32,
}

#[repr(C)]
struct PairEffect {
    base: NativeEffect,
    timing: PairTiming,
}

#[repr(C)]
struct GuidedPairEffect {
    guided: RayEffect,
    timing: PairTiming,
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_paired_guides() -> u32 {
    1
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_dynamic_guides() -> u32 {
    1
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_vulkan_guides() -> u32 {
    u32::from(cfg!(any(windows, target_os = "linux")))
}

const BGRA: TextureFormat = TextureFormat::Bgra8Unorm;
const MAX_QUADS: usize = 65536;
const RECORD: usize = 112;

struct Swap {
    handle: usize,
    sync: bool,
    blit: Option<BindGroup>,
    surface: wgpu::Surface<'static>,
}
// Shader compilation does not depend on surface size, atlas or window.
// Retain the pipelines across resizes and optional startup preparation.
pub(super) struct Programs {
    shader: String,
    world: RenderPipeline,
    decals: RenderPipeline,
    reactive_decals: RenderPipeline,
    tracked_decals: RenderPipeline,
    over: RenderPipeline,
    filter: Option<window_filter::Program>,
}

// Shaders survive viewport and atlas changes. The per-view visibility and
// history targets below still reset when the viewport changes or TAA stops.
#[derive(Default)]
pub(super) struct Scalers {
    temporal: Option<temporal::Programs>,
    spatial: Option<RenderPipeline>,
}
impl Scalers {
    pub fn mask(&self) -> u32 {
        (u32::from(self.temporal.is_some()) * super::TEMPORAL)
            | (u32::from(self.spatial.is_some()) * super::SPATIAL)
    }
    pub fn temporal(&mut self, d: &Device) -> Result<&temporal::Programs, String> {
        if self.temporal.is_none() {
            self.temporal = Some(temporal::Programs::compile(d)?);
        }
        Ok(self.temporal.as_ref().unwrap())
    }
    pub fn spatial(&mut self, d: &Device) -> Result<&RenderPipeline, String> {
        if self.spatial.is_none() {
            d.push_error_scope(ErrorFilter::Validation);
            let shader = d.create_shader_module(include_wgsl!("upscale.wgsl"));
            let pipe = pipeline(d, &shader, "vertex", Some("upscale"), &[BGRA], None);
            if let Some(error) = pollster::block_on(d.pop_error_scope()) {
                return Err(error.to_string());
            }
            self.spatial = Some(pipe);
        }
        Ok(self.spatial.as_ref().unwrap())
    }
}

pub(super) struct Screen {
    effect: Option<Effect>,
    world: RenderPipeline,
    temporal: Option<temporal::Reconstruction>,
    displacement: Buffer,
    world_layer: Option<(Image, Buffer)>,
    reactive_mask: Option<Image>,
    plane_motion: Option<(Image, Image)>,
    layered_history: bool,
    // Plane pose and material data belong to the resolved world. HUD-only
    // recomposition can update the atlas independently of that snapshot.
    temporal_prefix: Vec<u8>,
    temporal_atlas: Option<u64>,
    offset: [f32; 4],
    decals: RenderPipeline,
    reactive_decals: RenderPipeline,
    tracked_decals: RenderPipeline,
    hud: Pass,
    view: TextureView,
    hud_image: Image,
    ui_layer: Option<Image>,
    #[cfg(windows)]
    display_ui: dx12_display::Ui,
    hud_bytes: Vec<u8>,
    hud_revision: u64,
    atlas: Image,
    last_atlas: u64,
    quads: Buffer,
    capacity: usize,
    canvas: Option<canvas::Canvas>,
    pick: Option<Buffer>,
    swap: Option<Swap>,
    capture_next_pair: bool,
    captured_pair: Option<Image>,
    #[cfg(windows)]
    display_pass: Option<dx12_display::Display>,
    #[cfg(windows)]
    display_tracked: bool,
    pub(super) result: Image,
}

#[repr(C)]
pub struct Frame {
    handle: *mut c_void,
    width: u32,
    height: u32,
    sync: u32,
    count: u32,
    quads: *const u8,
    shader: *const u8,
    shader_len: u32,
    atlas_width: u32,
    atlas_height: u32,
    atlas: *const u8,
    atlas_revision: u64,
    hud: *const u8,
}

// Only an initial run of world planes may move ahead of the UI without
// changing painter order. Full poses use an adjacent zero-area record, so
// fallback compositing and older overlay layouts keep the same stride.
fn plane_prefix(quads: &[u8]) -> Result<(u32, bool, bool), String> {
    let records = quads.as_chunks::<RECORD>().0;
    let field = |q: &[u8; RECORD], i: usize| f32::from_ne_bytes(q[i..i + 4].try_into().unwrap());
    let mut count = 0;
    let mut mask = false;
    let mut motion = false;
    while let Some(q) = records.get(count) {
        if field(q, 12) >= 0. {
            break;
        }
        let mode = -field(q, 44);
        if (1.0..=2.0).contains(&mode) {
            mask |= mode > 1.;
        } else if (3.0..=4.0).contains(&mode) {
            mask |= mode > 3.;
            motion = true;
        } else if (5.0..=6.0).contains(&mode) {
            count += 1;
            if !records
                .get(count)
                .is_some_and(|pose| field(pose, 44) == -7. && pose[..44].iter().all(|&b| b == 0))
            {
                return Err("Missing previous world plane pose".into());
            }
            mask |= mode > 5.;
            motion = true;
        } else {
            break;
        }
        count += 1;
    }
    Ok((count as u32, mask, motion))
}

// Only the first submitted stage owns the opening timestamp. Later stages
// may share the same query pair, including a declined external dispatch.
fn take_start<'a>(
    writes: &mut Option<RenderPassTimestampWrites<'a>>,
) -> Option<RenderPassTimestampWrites<'a>> {
    let w = writes.as_mut()?;
    Some(RenderPassTimestampWrites {
        query_set: w.query_set,
        beginning_of_pass_write_index: Some(w.beginning_of_pass_write_index.take()?),
        end_of_pass_write_index: None,
    })
}

fn layer(device: &Device, module: &ShaderModule, entry: &str) -> RenderPipeline {
    let quad = entry != "overlay";
    let max = BlendComponent {
        src_factor: BlendFactor::One,
        dst_factor: BlendFactor::One,
        operation: BlendOperation::Max,
    };
    let targets = [
        Some(ColorTargetState {
            format: BGRA,
            blend: Some(BlendState::PREMULTIPLIED_ALPHA_BLENDING),
            write_mask: ColorWrites::ALL,
        }),
        Some(ColorTargetState {
            format: TextureFormat::R8Unorm,
            blend: Some(BlendState {
                color: max,
                alpha: max,
            }),
            write_mask: ColorWrites::RED,
        }),
        Some(ColorTargetState {
            format: TextureFormat::Rgba16Float,
            blend: None,
            write_mask: ColorWrites::ALL,
        }),
    ];
    device.create_render_pipeline(&RenderPipelineDescriptor {
        label: Some(entry),
        layout: None,
        vertex: VertexState {
            module,
            entry_point: Some(if quad { "corners" } else { "vertex" }),
            compilation_options: Default::default(),
            buffers: &[],
        },
        fragment: Some(FragmentState {
            module,
            entry_point: Some(entry),
            compilation_options: Default::default(),
            targets: match entry {
                "tracked_plane" => &targets[2..],
                "reactive_plane" => &targets[..2],
                _ => &targets[..1],
            },
        }),
        primitive: PrimitiveState {
            topology: PrimitiveTopology::TriangleStrip,
            ..Default::default()
        },
        depth_stencil: (entry == "tracked_plane").then_some(DepthStencilState {
            format: DEPTH,
            depth_write_enabled: true,
            depth_compare: CompareFunction::Always,
            stencil: Default::default(),
            bias: Default::default(),
        }),
        multisample: Default::default(),
        multiview: None,
        cache: None,
    })
}
fn upload(queue: &Queue, img: &Image, bytes: &[u8]) {
    queue.write_texture(
        img.texture.as_image_copy(),
        bytes,
        TexelCopyBufferLayout {
            offset: 0,
            bytes_per_row: Some(img.texture.width() * 4),
            rows_per_image: None,
        },
        img.texture.size(),
    );
}
impl Screen {
    fn acquire(&self, encoder: &mut CommandEncoder) -> Result<Option<SurfaceTexture>, String> {
        let swap = if let Some(window) = &self.swap {
            match window.surface.get_current_texture() {
                Ok(next) => {
                    if let Some(blit) = &window.blit {
                        let view = next.texture.create_view(&TextureViewDescriptor {
                            format: Some(BGRA),
                            ..Default::default()
                        });
                        let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                            label: Some("Window blit"),
                            color_attachments: &[Some(RenderPassColorAttachment {
                                view: &view,
                                resolve_target: None,
                                ops: Operations {
                                    load: LoadOp::Clear(Color::BLACK),
                                    store: StoreOp::Store,
                                },
                            })],
                            depth_stencil_attachment: None,
                            timestamp_writes: None,
                            occlusion_query_set: None,
                        });
                        pass.set_pipeline(&self.world);
                        pass.set_bind_group(0, blit, &[]);
                        pass.draw(0..3, 0..1);
                    } else {
                        encoder.copy_texture_to_texture(
                            self.display().texture.as_image_copy(),
                            next.texture.as_image_copy(),
                            next.texture.size(),
                        );
                    }
                    Some(next)
                }
                Err(e) => return Err(e.to_string()),
            }
        } else {
            None
        };
        Ok(swap)
    }

    // Keep an exact copy of the previous HUD. Most frames only change a few
    // controls. Coalesce adjacent changed rows to bound staging allocations.
    fn update_ui(queue: &Queue, image: &Image, previous: &mut Vec<u8>, bytes: &[u8]) {
        let texture = &image.texture;
        if previous.is_empty() {
            upload(queue, image, bytes);
            previous.extend_from_slice(bytes);
            return;
        }
        let pitch = texture.width() as usize * 4;
        let mut start = None;
        let mut changes = 0;
        for (i, (src, dst)) in bytes
            .chunks(8 * pitch)
            .zip(previous.chunks_mut(8 * pitch))
            .enumerate()
        {
            let top = i * 8;
            let dirty = changes >= 24 || src != dst;
            if dirty {
                dst.copy_from_slice(src);
                start.get_or_insert(top);
            }
            let end = top + src.len() / pitch;
            if dirty && end != texture.height() as usize {
                continue;
            }
            if let Some(y) = start {
                let end = if dirty { end } else { top };
                queue.write_texture(
                    TexelCopyTextureInfo {
                        origin: Origin3d {
                            x: 0,
                            y: y as u32,
                            z: 0,
                        },
                        ..texture.as_image_copy()
                    },
                    &bytes[y * pitch..end * pitch],
                    TexelCopyBufferLayout {
                        offset: 0,
                        bytes_per_row: Some(pitch as u32),
                        rows_per_image: None,
                    },
                    Extent3d {
                        height: (end - y) as u32,
                        ..texture.size()
                    },
                );
                changes += 1;
                start = None;
            }
        }
    }

    fn validate_body(shader: &str) -> Result<(), String> {
        let mut depth = 0;
        for line in shader.lines() {
            let code = line.split("//").next().unwrap();
            if code.contains('@') || code.contains("/*") {
                return Err("Expected pixel function body".into());
            }
            for c in code.chars() {
                if c == '{' {
                    depth += 1;
                }
                if c == '}' {
                    depth -= 1;
                }
                if depth < 0 {
                    return Err("Invalid pixel function scope".into());
                }
            }
        }
        if depth != 0 {
            return Err("Invalid pixel function scope".into());
        }
        Ok(())
    }
    fn compile(device: &Device, shader: &str) -> Result<Programs, String> {
        Self::validate_body(shader)?;
        let mut source = include_str!("window.wgsl").to_owned();
        if !shader.is_empty() {
            source = source.replace("return a; // FORGE_PIXEL", shader);
        }
        device.push_error_scope(ErrorFilter::Validation);
        let module = device.create_shader_module(ShaderModuleDescriptor {
            label: Some("window compositor"),
            source: ShaderSource::Wgsl(source.into()),
        });
        if let Some(err) = pollster::block_on(device.pop_error_scope()) {
            return Err(err.to_string());
        }
        device.push_error_scope(ErrorFilter::Validation);
        let world = pipeline(device, &module, "vertex", Some("background"), &[BGRA], None);
        let decals = layer(device, &module, "decal");
        let reactive_decals = layer(device, &module, "reactive_plane");
        let tracked_decals = layer(device, &module, "tracked_plane");
        let over = layer(device, &module, "overlay");
        if let Some(err) = pollster::block_on(device.pop_error_scope()) {
            return Err(err.to_string());
        }
        Ok(Programs {
            shader: shader.into(),
            world,
            decals,
            reactive_decals,
            tracked_decals,
            over,
            filter: None,
        })
    }

    fn new(gpu: &Gpu, f: &Frame, programs: &Programs) -> Self {
        let device = &gpu.device;
        let (w, h) = (f.width, f.height);
        let input = TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_DST;
        let hud_image = Image::new(device, "HUD", w, h, BGRA, input);
        let hud = Pass {
            group: bind(
                device,
                &programs.over,
                &[BindingResource::TextureView(&hud_image.view)],
            ),
            pipeline: programs.over.clone(),
        };
        let atlas = Image::new(
            device,
            "Sprite atlas",
            f.atlas_width.max(1),
            f.atlas_height.max(1),
            TextureFormat::Rgba8Unorm,
            input,
        );
        let view =
            gpu.surface
                .as_ref()
                .unwrap()
                .output
                .texture
                .create_view(&TextureViewDescriptor {
                    format: Some(BGRA),
                    ..Default::default()
                });
        let capacity = (f.count as usize).max(64).next_power_of_two();
        let quads = buffer(
            device,
            "Overlay quads",
            (capacity * RECORD) as u64,
            BufferUsages::STORAGE | BufferUsages::COPY_DST,
        );
        let result = Image::new(
            device,
            "Presentation frame",
            w,
            h,
            BGRA,
            TextureUsages::COPY_SRC | TextureUsages::TEXTURE_BINDING,
        );
        Self {
            effect: None,
            world: programs.world.clone(),
            temporal: None,
            world_layer: None,
            reactive_mask: None,
            plane_motion: None,
            layered_history: false,
            temporal_prefix: Vec::new(),
            temporal_atlas: None,
            displacement: buffer(
                device,
                "Overlay raster displacement",
                16,
                BufferUsages::UNIFORM | BufferUsages::COPY_DST,
            ),
            offset: [0.; 4],
            decals: programs.decals.clone(),
            reactive_decals: programs.reactive_decals.clone(),
            tracked_decals: programs.tracked_decals.clone(),
            hud,
            hud_image,
            ui_layer: None,
            #[cfg(windows)]
            display_ui: dx12_display::Ui::None,
            hud_bytes: Vec::new(),
            hud_revision: 0,
            view,
            atlas,
            last_atlas: 0,
            quads,
            capacity,
            canvas: None,
            pick: None,
            swap: None,
            capture_next_pair: false,
            captured_pair: None,
            #[cfg(windows)]
            display_pass: None,
            #[cfg(windows)]
            display_tracked: false,
            result,
        }
    }

    fn attach(
        &mut self,
        instance: &Instance,
        adapter: &Adapter,
        device: &Device,
        handle: usize,
        sync: bool,
    ) -> Result<(), String> {
        if handle == 0 {
            self.swap = None;
            return Ok(());
        }
        if self
            .swap
            .as_ref()
            .is_some_and(|s| s.handle == handle && sync == s.sync)
        {
            return Ok(());
        }
        self.swap = None;
        if !cfg!(target_os = "windows") {
            return Err("Native presentation requires Win32".into());
        }
        use wgpu::rwh::*;
        let raw = Win32WindowHandle::new(std::num::NonZeroIsize::new(handle as isize).unwrap());
        #[cfg(windows)]
        let raw = {
            #[link(name = "user32")]
            unsafe extern "system" {
                #[cfg_attr(target_pointer_width = "32", link_name = "GetWindowLongW")]
                fn GetWindowLongPtrW(hwnd: isize, index: i32) -> isize;
            }
            let mut raw = raw;
            // GWLP_HINSTANCE belongs to the window class, not the renderer DLL.
            raw.hinstance =
                std::num::NonZeroIsize::new(unsafe { GetWindowLongPtrW(raw.hwnd.get(), -6) });
            raw
        };
        // SAFETY: the caller owns this live window until detach or device shutdown.
        let surface = unsafe {
            instance.create_surface_unsafe(SurfaceTargetUnsafe::RawHandle {
                raw_display_handle: RawDisplayHandle::Windows(WindowsDisplayHandle::new()),
                raw_window_handle: RawWindowHandle::Win32(raw),
            })
        }
        .map_err(|e| e.to_string())?;
        let caps = surface.get_capabilities(adapter);
        if !caps.formats.contains(&BGRA) && !caps.formats.contains(&BGRA.add_srgb_suffix()) {
            return Err(format!("Window does not support BGRA8: {caps:?}"));
        }
        let copy = caps.usages.contains(TextureUsages::COPY_DST);
        let format = if caps.formats.contains(&BGRA) {
            BGRA
        } else {
            BGRA.add_srgb_suffix()
        };
        let config = SurfaceConfiguration {
            usage: if copy {
                TextureUsages::RENDER_ATTACHMENT | TextureUsages::COPY_DST
            } else {
                TextureUsages::RENDER_ATTACHMENT
            },
            format,
            width: self.display().texture.width(),
            height: self.display().texture.height(),
            present_mode: if sync {
                PresentMode::AutoVsync
            } else {
                PresentMode::AutoNoVsync
            },
            desired_maximum_frame_latency: 2,
            alpha_mode: CompositeAlphaMode::Auto,
            view_formats: if format != BGRA && !copy {
                vec![BGRA]
            } else {
                vec![]
            },
        };
        surface.configure(device, &config);
        self.swap = Some(Swap {
            blit: (!copy).then(|| {
                bind(
                    device,
                    &self.world,
                    &[BindingResource::TextureView(&self.display().view)],
                )
            }),
            handle,
            sync,
            surface,
        });
        Ok(())
    }
}

impl Gpu {
    pub(crate) fn prepare_compositor(&mut self, shader: &str) -> Result<(), String> {
        if self.programs.as_ref().is_none_or(|p| p.shader != shader) {
            // Replace only after successful validation. A broken reload must
            // not invalidate the last completed frame.
            self.programs = Some(Screen::compile(&self.device, shader)?);
            self.screen = None;
        }
        Ok(())
    }

    pub(crate) fn prepare_filter(&mut self, code: &str) -> Result<(), String> {
        let programs = self.programs.as_mut().ok_or("Missing compositor")?;
        if programs.filter.as_ref().is_none_or(|p| p.code != code) {
            programs.filter = Some(window_filter::Program::compile(&self.device, code)?);
            // Only retire the old bindings after a valid replacement.
            if let Some(screen) = &mut self.screen {
                screen.effect = None;
            }
        }
        Ok(())
    }

    #[allow(clippy::too_many_arguments)]
    unsafe fn present(
        &mut self,
        f: &Frame,
        filter: Option<Filter<'_>>,
        hud_revision: u64,
        source_size: Option<(u32, u32)>,
        temporal: Option<&temporal::Frame>,
        native: Option<NativeRequest<'_>>,
        timing: Option<PairSchedule<'_>>,
        canvas: Option<&canvas::CanvasFrame>,
        observer: Option<&markers::Observer>,
        ui_quads: Option<u32>,
        mut clock: markers::Clock<'_>,
    ) -> Result<(), String> {
        let src = self
            .surface
            .as_ref()
            .map(|s| (s.output.texture.width(), s.output.texture.height()))
            .ok_or("Missing frame")?;
        let dst = (f.width, f.height);
        let recompose = !self.submitted;
        if src != source_size.unwrap_or(dst) {
            return Err("No matching direct frame".into());
        }
        if let Some(t) = temporal {
            t.validate(self.motion_token)?;
        }
        if dst.0 < src.0
            || dst.1 < src.1
            || dst.0 > 8192
            || dst.1 > 8192
            || dst.0 * dst.1 > 16_777_216
        {
            return Err("Invalid presentation size".into());
        }
        if let Some(args) = canvas {
            args.validate(dst)?;
        }
        if f.count as usize > MAX_QUADS
            || (f.count > 0 && f.quads.is_null())
            || f.shader_len > 32768
            || (f.shader_len != 0 && f.shader.is_null())
            || f.atlas_width.max(f.atlas_height) > 4096
            || (f.atlas_width == 0) != (f.atlas_height == 0)
            || (f.atlas_width > 0 && f.atlas.is_null())
        {
            return Err("Invalid presentation inputs".into());
        }
        let shader = if f.shader_len == 0 {
            ""
        } else {
            std::str::from_utf8(unsafe {
                std::slice::from_raw_parts(f.shader, f.shader_len as usize)
            })
            .map_err(|e| e.to_string())?
        };
        let resize = self.screen.as_ref().is_none_or(|p| {
            (p.result.texture.width(), p.result.texture.height()) != dst
                || p.atlas.texture.width() != f.atlas_width.max(1)
                || p.atlas.texture.height() != f.atlas_height.max(1)
        });
        let quads = if f.count > 0 {
            unsafe { std::slice::from_raw_parts(f.quads, f.count as usize * RECORD) }
        } else {
            &[]
        };
        // A post-filter reads the composed HUD. Only its sharp foreground
        // can be separated without changing the filter's input.
        let ui_count = ui_quads.unwrap_or(0);
        let split = ui_quads.is_some();
        if split
            && (!f.handle.is_null()
                || self.motion_token == 0
                || self.adapter.get_info().backend != Backend::Dx12
                || ui_count > f.count
                || (filter.is_some() && ui_count != 0))
        {
            return Err(
                "Display layers need a tracked offscreen DX12 frame and a valid UI suffix".into(),
            );
        }
        let end = f.count - ui_count;
        if ui_count != 0
            && quads[end as usize * RECORD..]
                .as_chunks::<RECORD>()
                .0
                .iter()
                .any(|q| {
                    let kind = f32::from_ne_bytes(q[12..16].try_into().unwrap());
                    let mode = f32::from_ne_bytes(q[44..48].try_into().unwrap());
                    // Projected labels may depth-test against the scene. A world
                    // plane marked for reconstruction cannot also be display UI.
                    !kind.is_finite() || (kind < 0. && mode != 0.)
                })
        {
            return Err("Display UI cannot contain reconstruction planes".into());
        }
        let reconstruct = native.as_ref().is_some_and(|(_, _, e, _)| e.version >= 2);
        let builtin = temporal.is_some_and(temporal::Frame::planes);
        let (planes, mask_requested, motion_requested) = if reconstruct || builtin {
            plane_prefix(quads)?
        } else {
            (0, false, false)
        };
        let prefix = &quads[..planes as usize * RECORD];
        let baked = if builtin { prefix } else { &[] };
        // An unversioned texture may change without a new instance buffer.
        let atlas = if f.atlas_width == 0 {
            Some(0)
        } else {
            (f.atlas_revision != 0).then_some(f.atlas_revision)
        };
        let same_planes = |s: &Screen| {
            s.temporal_prefix == baked
                && (baked.is_empty() || (atlas.is_some() && s.temporal_atlas == atlas))
        };
        // Offscreen overlay comparisons can use an already resolved frame.
        // Validate before touching compositor resources or the stored history.
        if recompose {
            let history = self
                .screen
                .as_ref()
                .filter(|s| s.swap.is_none())
                .and_then(|s| s.temporal.as_ref());
            if !f.handle.is_null()
                || native.is_some()
                || (planes > 0 && !self.screen.as_ref().is_some_and(same_planes))
                || resize
                || self.programs.as_ref().is_none_or(|p| p.shader != shader)
                || !history
                    .zip(temporal)
                    .is_some_and(|(h, t)| h.matches_current(t, src))
            {
                return Err("No matching direct frame".into());
            }
        }
        let capture_pair = self
            .screen
            .as_mut()
            .is_some_and(|s| std::mem::take(&mut s.capture_next_pair));
        self.prepare_compositor(shader)?;
        if let Some(ref effect) = filter {
            self.prepare_filter(effect.code)?;
        }
        let s = self.surface.as_ref().unwrap();
        if resize || self.screen.is_none() {
            self.screen = None;
            self.screen = Some(Screen::new(self, f, self.programs.as_ref().unwrap()));
        }
        let screen = self.screen.as_mut().unwrap();
        if filter.is_some() && screen.effect.is_none() {
            let program = self
                .programs
                .as_ref()
                .and_then(|p| p.filter.as_ref())
                .ok_or("Missing filter program")?;
            screen.effect = Some(Effect::new(
                &self.device,
                &s.filter,
                f.width,
                f.height,
                program,
            ));
        }
        unsafe {
            screen.prepare_canvas(&self.device, &self.queue, canvas);
        }
        clock.split(|m| &mut m.setup);
        screen.attach(
            &self.instance,
            &self.adapter,
            &self.device,
            f.handle as usize,
            f.sync != 0,
        )?;
        clock.split(|m| &mut m.surface);
        if !f.hud.is_null() && (hud_revision == 0 || screen.hud_revision != hud_revision) {
            Screen::update_ui(
                &self.queue,
                &screen.hud_image,
                &mut screen.hud_bytes,
                unsafe { std::slice::from_raw_parts(f.hud, (f.width * f.height * 4) as usize) },
            );
            screen.hud_revision = hud_revision;
        }
        if f.atlas_width > 0 && (f.atlas_revision == 0 || screen.last_atlas != f.atlas_revision) {
            upload(&self.queue, &screen.atlas, unsafe {
                std::slice::from_raw_parts(f.atlas, (f.atlas_width * f.atlas_height * 4) as usize)
            });
            screen.last_atlas = f.atlas_revision;
        }
        if f.count as usize > screen.capacity {
            screen.capacity = (f.count as usize).next_power_of_two();
            screen.quads = buffer(
                &self.device,
                "Overlay quads",
                (screen.capacity * RECORD) as u64,
                BufferUsages::STORAGE | BufferUsages::COPY_DST,
            );
        }
        if !quads.is_empty() {
            self.queue.write_buffer(&screen.quads, 0, quads);
        }
        // A preview or grade reload may have replaced the world target.
        screen.view = s.output.texture.create_view(&TextureViewDescriptor {
            format: Some(BGRA),
            ..Default::default()
        });
        let mut encoder = self.device.create_command_encoder(&Default::default());
        let mut writes = self.present_timing.writes(self.timing.as_ref(), 0);
        let [x, y] = temporal.map_or([0.; 2], |t| t.offset);
        // The clip displacement changes with DRS even on a repeated jitter phase.
        let offset = [x, y, 2. * x / src.0 as f32, -2. * y / src.1 as f32];
        if offset != screen.offset {
            self.queue
                .write_buffer(&screen.displacement, 0, bytemuck::cast_slice(&offset));
            screen.offset = offset;
        }
        #[cfg(any(windows, target_os = "linux"))]
        let mut generated: Option<TextureView> = None;
        #[cfg(not(any(windows, target_os = "linux")))]
        let generated: Option<TextureView> = None;
        // Holding one jitter phase must not accumulate that sample again.
        // Changes to the plane prefix invalidate only the TAA result.
        let reuse_taa = recompose
            || (self.present_timing.graph.is_none()
                && screen
                    .temporal
                    .as_ref()
                    .zip(temporal)
                    .is_some_and(|(h, t)| h.can_reuse(t, src))
                && same_planes(screen));
        let native_mask = reconstruct
            && native.as_ref().is_some_and(|(b, _, e, _)| {
                *b == Backend::Dx12 || matches!(e.version, 8 | 11 | 12)
            });
        let masked = mask_requested && (builtin || native_mask);
        let tracked = motion_requested && self.motion.is_some() && self.motion_token != 0;
        if tracked
            && screen
                .plane_motion
                .as_ref()
                .is_none_or(|(m, _)| (m.texture.width(), m.texture.height()) != src)
        {
            screen.plane_motion = Some((
                Image::new(
                    &self.device,
                    "Tracked plane motion",
                    src.0,
                    src.1,
                    TextureFormat::Rgba16Float,
                    TextureUsages::TEXTURE_BINDING
                        | TextureUsages::COPY_DST
                        | TextureUsages::COPY_SRC,
                ),
                Image::new(
                    &self.device,
                    "Tracked plane depth",
                    src.0,
                    src.1,
                    DEPTH,
                    TextureUsages::TEXTURE_BINDING
                        | TextureUsages::COPY_SRC
                        | TextureUsages::COPY_DST,
                ),
            ));
        }
        let velocities = screen.plane_motion.as_ref().filter(|_| tracked);
        if masked
            && screen
                .reactive_mask
                .as_ref()
                .is_none_or(|m| (m.texture.width(), m.texture.height()) != src)
        {
            screen.reactive_mask = Some(Image::new(
                &self.device,
                "World plane reactivity",
                src.0,
                src.1,
                TextureFormat::R8Unorm,
                TextureUsages::TEXTURE_BINDING,
            ));
        }
        let mask = screen.reactive_mask.as_ref().filter(|_| masked);
        let bind_planes =
            |pipe: &RenderPipeline, output: &TextureView, shift: &Buffer, motion: bool| {
                let inputs = [
                    BindingResource::TextureView(&screen.view),
                    screen.quads.as_entire_binding(),
                    BindingResource::TextureView(&screen.atlas.view),
                    BindingResource::Sampler(&s.filter),
                    self.uniform.as_entire_binding(),
                    BindingResource::TextureView(&s.depth.view),
                    BindingResource::TextureView(output),
                    shift.as_entire_binding(),
                    self.motion
                        .as_ref()
                        .map_or(shift, |m| &m.params)
                        .as_entire_binding(),
                ];
                bind(&self.device, pipe, &inputs[..if motion { 9 } else { 8 }])
            };
        if planes > 0
            && screen
                .world_layer
                .as_ref()
                .is_none_or(|(img, _)| (img.texture.width(), img.texture.height()) != src)
        {
            screen.world_layer = Some((
                Image::new(
                    &self.device,
                    "Reconstruction planes",
                    src.0,
                    src.1,
                    BGRA,
                    TextureUsages::TEXTURE_BINDING
                        | TextureUsages::COPY_SRC
                        | TextureUsages::COPY_DST,
                ),
                buffer(&self.device, "Zero raster shift", 16, BufferUsages::UNIFORM),
            ));
        }
        // A separate input keeps the opaque graph immutable, even when a
        // native pass declines. Built-in and external TAA share one draw.
        let encoder_timing = writes.is_some()
            && self
                .device
                .features()
                .contains(Features::TIMESTAMP_QUERY_INSIDE_ENCODERS);
        let timed_planes = std::cell::Cell::new(false);
        let draw_planes =
            |encoder: &mut CommandEncoder, stamps: &mut Option<RenderPassTimestampWrites<'_>>| {
                // Include the scene, depth and motion copies when the device can
                // timestamp transfers. Otherwise begin at the first plane draw.
                if encoder_timing && let Some(start) = take_start(stamps) {
                    encoder.write_timestamp(
                        start.query_set,
                        start.beginning_of_pass_write_index.unwrap(),
                    );
                }
                let (layer, zero) = screen.world_layer.as_ref().unwrap();
                encoder.copy_texture_to_texture(
                    s.output.texture.as_image_copy(),
                    layer.texture.as_image_copy(),
                    s.output.texture.size(),
                );
                if let Some((motion, depth)) = velocities {
                    let pipe = &screen.tracked_decals;
                    let group = bind_planes(pipe, &screen.view, zero, true);
                    for (from, to) in [
                        (&self.motion.as_ref().unwrap().image, motion),
                        (&s.depth, depth),
                    ] {
                        encoder.copy_texture_to_texture(
                            from.texture.as_image_copy(),
                            to.texture.as_image_copy(),
                            from.texture.size(),
                        );
                    }
                    let mut draw = encoder.begin_render_pass(&RenderPassDescriptor {
                        label: Some("Tracked world plane motion and depth"),
                        timestamp_writes: take_start(stamps),
                        color_attachments: &[Some(RenderPassColorAttachment {
                            view: &motion.view,
                            resolve_target: None,
                            ops: Operations {
                                load: LoadOp::Load,
                                store: StoreOp::Store,
                            },
                        })],
                        depth_stencil_attachment: Some(RenderPassDepthStencilAttachment {
                            view: &depth.view,
                            depth_ops: Some(Operations {
                                load: LoadOp::Load,
                                store: StoreOp::Store,
                            }),
                            stencil_ops: None,
                        }),
                        ..Default::default()
                    });
                    draw.set_pipeline(pipe);
                    draw.set_bind_group(0, &group, &[]);
                    draw.draw(0..4, 0..planes);
                }
                let pipe = if masked {
                    &screen.reactive_decals
                } else {
                    &screen.decals
                };
                let sprites = bind_planes(pipe, &screen.view, zero, false);
                let targets = [
                    Some(RenderPassColorAttachment {
                        view: &layer.view,
                        resolve_target: None,
                        ops: Operations {
                            load: LoadOp::Load,
                            store: StoreOp::Store,
                        },
                    }),
                    mask.and_then(|m| m.attachment(Color::TRANSPARENT)),
                ];
                let mut draw = encoder.begin_render_pass(&RenderPassDescriptor {
                    label: Some("World planes before reconstruction"),
                    timestamp_writes: take_start(stamps),
                    color_attachments: &targets[..if masked { 2 } else { 1 }],
                    ..Default::default()
                });
                draw.set_pipeline(pipe);
                draw.set_bind_group(0, &sprites, &[]);
                draw.draw(0..4, 0..planes);
                drop(draw);
                if encoder_timing && let Some(s) = stamps {
                    encoder.write_timestamp(s.query_set, s.end_of_pass_write_index.unwrap() + 3);
                    timed_planes.set(true);
                }
            };
        if builtin && planes > 0 && (reconstruct || !reuse_taa) {
            draw_planes(&mut encoder, &mut writes);
        }
        let mut native = native;
        clock.split(|m| &mut m.setup);
        #[cfg(any(windows, target_os = "linux"))]
        let layered_history = screen.layered_history;
        let mut dispatch = |clock: &mut markers::Clock<'_>,
                            encoder: &mut CommandEncoder,
                            writes: &mut Option<RenderPassTimestampWrites<'_>>,
                            texture: &Texture,
                            view: &TextureView|
         -> Result<Option<TextureView>, String> {
            let has_pass = native.is_some();
            #[cfg(not(any(windows, target_os = "linux")))]
            let result = {
                let _ = (encoder, writes, texture, view);
                if let Some((_, _, effect, _)) = native.take() {
                    effect.status = if temporal.is_some_and(temporal::Frame::diagnostic) {
                        0
                    } else {
                        1
                    };
                }
                None
            };
            #[cfg(any(windows, target_os = "linux"))]
            let result = if let Some((backend, wait_us, effect, camera)) = native.take() {
                if temporal.is_some_and(temporal::Frame::diagnostic) {
                    effect.status = 0;
                    None
                } else if camera.is_some() && s.guides.is_none() {
                    effect.status = 3;
                    None
                } else if self
                    .native
                    .as_ref()
                    .map_or_else(|| self.adapter.get_info().backend, |p| p.backend)
                    != backend
                {
                    effect.status = 1;
                    None
                } else {
                    if self.native.is_none() {
                        self.native = Some(NativePass::new(&self.device, backend)?);
                    }
                    let pass = self.native.as_mut().unwrap();
                    let reversed = self.flags & crate::graph::REVERSED_Z != 0;
                    if reconstruct
                        && planes == 0
                        && !layered_history
                        && self.present_timing.graph.is_none()
                        && let Some(view) =
                            pass.retained(effect, temporal.unwrap(), src, dst, reversed)
                    {
                        effect.status = 4;
                        Some(view)
                    } else if pass.available(wait_us, clock)? {
                        let (texture, view) = if reconstruct && planes > 0 {
                            if !builtin {
                                draw_planes(encoder, writes);
                            }
                            let (layer, _) = screen.world_layer.as_ref().unwrap();
                            (&layer.texture, &layer.view)
                        } else {
                            (texture, view)
                        };
                        let velocities = velocities.filter(|_| reconstruct);
                        pass.run(
                            native::Inputs {
                                device: &self.device,
                                queue: &self.queue,
                                encoder,
                                mask: mask.filter(|_| native_mask),
                                guides: camera.zip(s.guides.as_ref()).map(|(c, g)| (c, &g.0)),
                                colour: texture,
                                view,
                                depth: velocities.map_or(&s.depth, |(_, depth)| depth),
                                motion: velocities.map(|(motion, _)| motion).or_else(|| {
                                    self.motion
                                        .as_ref()
                                        .filter(|_| self.motion_token != 0)
                                        .map(|m| &m.image)
                                }),
                                dst,
                                reversed,
                                temporal,
                                token: self.motion_token,
                                start: take_start(writes),
                            },
                            effect,
                            &mut generated,
                            clock,
                        )?
                    } else {
                        effect.status = 2;
                        None
                    }
                }
            } else {
                None
            };
            if has_pass {
                clock.split(|m| &mut m.resources);
            }
            Ok(result)
        };
        let mut external = if reconstruct {
            dispatch(
                &mut clock,
                &mut encoder,
                &mut writes,
                &s.output.texture,
                &screen.view,
            )?
        } else {
            None
        };
        if external.is_some() {
            screen.layered_history = planes > 0;
        }
        let first_overlay = if external.is_some() || builtin {
            planes
        } else {
            0
        };
        let temporal = temporal.filter(|_| external.is_none());
        let temporal_work = temporal.is_some() || screen.temporal.is_some();
        let resolved = if let Some(t) = temporal {
            let vectors = &self.motion.as_ref().ok_or("Missing motion vectors")?.image;
            let tracked = velocities.filter(|_| builtin);
            if screen.temporal.is_none() {
                let programs = self.scalers.temporal(&self.device)?;
                screen.temporal = Some(temporal::Reconstruction::new(
                    &self.device,
                    src,
                    dst,
                    programs,
                ));
            }
            let history = screen.temporal.as_mut().unwrap();
            if reuse_taa {
                Some(history.retained(t))
            } else {
                // Screen timing includes reconstruction, history copies and UI.
                let start = take_start(&mut writes);
                Some(history.resolve(temporal::Inputs {
                    device: &self.device,
                    queue: &self.queue,
                    encoder: &mut encoder,
                    surface: s,
                    colour: if first_overlay > 0 {
                        &screen.world_layer.as_ref().unwrap().0.view
                    } else {
                        &screen.view
                    },
                    vectors: tracked.map_or(vectors, |(m, _)| m),
                    depth: tracked.map_or(&s.depth, |(_, d)| d),
                    mask: mask.filter(|_| builtin),
                    src,
                    frame: t,
                    start,
                }))
            }
        } else {
            screen.temporal = None;
            None
        };
        if temporal_work {
            clock.split(|m| &mut m.temporal);
        }
        let colour = resolved.map_or(&screen.view, |r| &r.0.view);
        if !reconstruct {
            external = dispatch(
                &mut clock,
                &mut encoder,
                &mut writes,
                resolved.map_or(&s.output.texture, |r| &r.0.texture),
                colour,
            )?;
        }
        let full_size = src == dst || resolved.is_some() || external.is_some();
        let debug_pipe = resolved.and_then(|(_, debug)| debug.cloned());
        let world_pipe = if let Some(ref debug) = debug_pipe {
            debug
        } else if full_size {
            &screen.world
        } else {
            self.scalers.spatial(&self.device)?
        };
        let inputs = [
            BindingResource::TextureView(external.as_ref().unwrap_or(colour)),
            BindingResource::Sampler(&s.filter),
        ];
        let world = bind(
            &self.device,
            world_pipe,
            &inputs[..if full_size { 1 } else { 2 }],
        );
        if ui_count > 0 && screen.ui_layer.is_none() {
            screen.ui_layer = Some(Image::new(
                &self.device,
                "Display UI planes",
                f.width,
                f.height,
                BGRA,
                TextureUsages::TEXTURE_BINDING,
            ));
        }
        let sprites = bind_planes(
            &screen.decals,
            &screen.hud_image.view,
            &screen.displacement,
            false,
        );
        // A pair shares the current overlay inputs. Upload each UI plane once.
        let output = if let Some(ref effect) = filter {
            let pipeline = screen.effect.as_ref().unwrap();
            pipeline.upload(&self.queue, effect.front, effect.params, split);
            &pipeline.under
        } else {
            &screen.result
        };
        let layout = super::present_timing::ScreenLayout {
            detailed: encoder_timing,
            planes: timed_planes.get(),
            paired: generated.is_some(),
        };
        let compose = |encoder: &mut CommandEncoder,
                       world: &BindGroup,
                       mut stamps: Option<RenderPassTimestampWrites<'_>>,
                       first: bool| {
            // Retain the original Screen endpoint. Time postprocessing
            // separately, excluding readback and the gap between presents.
            let post = stamps.as_mut().filter(|_| encoder_timing).map(|s| {
                let end = s.end_of_pass_write_index.unwrap();
                if first {
                    if let Some(begin) = s.beginning_of_pass_write_index.take() {
                        encoder.write_timestamp(s.query_set, begin);
                    }
                    encoder.write_timestamp(s.query_set, end + 1);
                }
                (s.query_set, end + if first { 2 } else { 1 })
            });
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("Screen composite"),
                color_attachments: &[output.attachment(Color::BLACK)],
                depth_stencil_attachment: None,
                timestamp_writes: stamps,
                occlusion_query_set: None,
            });
            pass.set_pipeline(world_pipe);
            pass.set_bind_group(0, world, &[]);
            pass.draw(0..3, 0..1);
            if end > first_overlay {
                pass.set_pipeline(&screen.decals);
                pass.set_bind_group(0, &sprites, &[]);
                pass.draw(0..4, first_overlay..end);
            }
            if ui_count > 0 {
                drop(pass);
                pass = encoder.begin_render_pass(&RenderPassDescriptor {
                    label: Some("Separate display UI"),
                    color_attachments: &[screen
                        .ui_layer
                        .as_ref()
                        .unwrap()
                        .attachment(Color::TRANSPARENT)],
                    depth_stencil_attachment: None,
                    timestamp_writes: None,
                    occlusion_query_set: None,
                });
                pass.set_pipeline(&screen.decals);
                pass.set_bind_group(0, &sprites, &[]);
                pass.draw(0..4, end..f.count);
            }
            if !f.hud.is_null() && (!split || ui_count > 0 || filter.is_some()) {
                pass.set_pipeline(&screen.hud.pipeline);
                pass.set_bind_group(0, &screen.hud.group, &[]);
                pass.draw(0..3, 0..1);
            }
            drop(pass);
            if filter.is_some() {
                screen
                    .effect
                    .as_ref()
                    .unwrap()
                    .resolve(encoder, &screen.result);
            }
            screen.composite_canvas(encoder);
            if let Some((set, index)) = post {
                encoder.write_timestamp(set, index);
            }
        };
        let mut snapshot = None;
        let mut intermediate_start = None;
        if let Some(view) = generated {
            let target = bind(
                &self.device,
                world_pipe,
                &[BindingResource::TextureView(&view)],
            );
            compose(&mut encoder, &target, writes.take(), true);
            writes = self
                .present_timing
                .writes(self.timing.as_ref(), layout.first());
            if capture_pair {
                let src = &screen.display().texture;
                let image = Image::new(
                    &self.device,
                    "Presented intermediate",
                    src.width(),
                    src.height(),
                    BGRA,
                    TextureUsages::COPY_SRC | TextureUsages::COPY_DST,
                );
                encoder.copy_texture_to_texture(
                    src.as_image_copy(),
                    image.texture.as_image_copy(),
                    src.size(),
                );
                snapshot = Some(image);
            }
            clock.split(|m| &mut m.compose);
            let image = match screen.acquire(&mut encoder) {
                Ok(Some(image)) => image,
                Ok(None) => return Err("Missing intermediate swap chain".into()),
                Err(e) => {
                    screen.swap = None;
                    return Err(e);
                }
            };
            clock.split(|m| &mut m.acquire);
            self.queue.submit([encoder.finish()]);
            clock.split(|m| &mut m.submit);
            intermediate_start = Some(std::time::Instant::now());
            image.present();
            clock.split(|m| &mut m.present);
            encoder = self.device.create_command_encoder(&Default::default());
        }
        compose(&mut encoder, &world, writes, !layout.paired);
        screen.captured_pair = snapshot;
        clock.split(|m| &mut m.compose);
        let swap = match screen.acquire(&mut encoder) {
            Ok(image) => image,
            Err(e) => {
                screen.swap = None;
                return Err(e);
            }
        };
        if swap.is_some() {
            clock.split(|m| &mut m.acquire);
        }
        let sample =
            self.present_timing
                .resolve(&self.device, self.timing.as_ref(), &mut encoder, layout);
        clock.split(|m| &mut m.compose);
        self.queue.submit([encoder.finish()]);
        clock.split(|m| &mut m.submit);
        #[cfg(windows)]
        {
            // The plane targets can outlive a declined effect or a removed plane.
            // Match the geometry used by this frame's scene reconstruction.
            screen.display_tracked = tracked && first_overlay > 0;
            use dx12_display::Ui;
            screen.display_ui = match () {
                _ if !split => Ui::None,
                _ if filter.is_some() => Ui::Front,
                _ if ui_count > 0 => Ui::Planes,
                _ if !f.hud.is_null() => Ui::Hud,
                _ => Ui::None,
            };
        }
        if let Some(o) = observer {
            o.submitted();
        }
        if let Some(t) = temporal {
            let history = screen.temporal.as_mut().unwrap();
            history.commit(t, reuse_taa);
            if !reuse_taa {
                screen.temporal_prefix.clear();
                screen.temporal_prefix.extend_from_slice(baked);
                screen.temporal_atlas = atlas;
                // Rotate only after submission. No readback or per-frame
                // copy. Never apply an old mask twice after a disappearance.
                if builtin && masked {
                    std::mem::swap(&mut history.prior_mask, &mut screen.reactive_mask);
                } else {
                    history.prior_mask = None;
                }
            }
        }
        #[cfg(any(windows, target_os = "linux"))]
        if reconstruct && external.is_some() {
            self.native.as_mut().unwrap().commit(self.motion_token);
        }
        if let Some(data) = sample {
            self.present_timing.map(data, layout);
        }
        clock.split(|m| &mut m.compose);
        if let Some(image) = swap {
            if let (Some(start), Some(schedule)) = (intermediate_start, timing) {
                let pair = schedule.timing;
                if let Some((budget, entered)) = schedule.budget {
                    pair.target_us = budget.interval(pair.target_us, start.duration_since(entered));
                }
                // Both command buffers have already gone to the GPU. Account for
                // time spent in the first Present and acquiring the next image.
                let gap = std::time::Duration::from_micros(pair.target_us.into());
                if let Some(remaining) = gap.checked_sub(start.elapsed()) {
                    std::thread::sleep(remaining);
                }
                clock.split(|m| &mut m.pace);
                pair.measured_us = start.elapsed().as_micros().min(u32::MAX.into()) as u32;
            }
            if let Some(o) = observer {
                o.present_start();
            }
            image.present();
            if let Some(o) = observer {
                o.present_end();
            }
            clock.split(|m| &mut m.present);
        }
        self.submitted = false;
        Ok(())
    }

    unsafe fn read_screen(&self, out: *mut u8, width: u32, height: u32) -> Result<(), String> {
        let s = self.screen.as_ref().ok_or("No presented frame")?;
        unsafe { self.download(&s.result, out, width, height, 4) }
    }

    pub(super) unsafe fn download(
        &self,
        image: &Image,
        out: *mut u8,
        width: u32,
        height: u32,
        stride: u32,
    ) -> Result<(), String> {
        if out.is_null() || (width, height) != (image.texture.width(), image.texture.height()) {
            return Err("Unexpected capture dimensions".into());
        }
        let pitch = (width * stride).next_multiple_of(256);
        let buf = buffer(
            &self.device,
            "Screenshot",
            u64::from(pitch) * u64::from(height),
            BufferUsages::COPY_DST | BufferUsages::MAP_READ,
        );
        let mut encoder = self.device.create_command_encoder(&Default::default());
        encoder.copy_texture_to_buffer(
            image.texture.as_image_copy(),
            TexelCopyBufferInfo {
                buffer: &buf,
                layout: TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(pitch),
                    rows_per_image: None,
                },
            },
            image.texture.size(),
        );
        let index = self.queue.submit([encoder.finish()]);
        let slice = buf.slice(..);
        let (tx, rx) = mpsc::sync_channel(1);
        slice.map_async(MapMode::Read, move |r| {
            let _ = tx.send(r);
        });
        let _ = self.device.poll(Maintain::WaitForSubmissionIndex(index));
        rx.recv()
            .map_err(|e| e.to_string())?
            .map_err(|e| e.to_string())?;
        let view = slice.get_mapped_range();
        let row = (width * stride) as usize;
        for (i, pixels) in view.chunks(pitch as usize).enumerate() {
            unsafe {
                std::ptr::copy_nonoverlapping(pixels.as_ptr(), out.add(row * i), row);
            }
        }
        drop(view);
        buf.unmap();
        Ok(())
    }
}

pub(super) fn call(f: impl FnOnce(&mut Gpu) -> Result<(), String>) -> i32 {
    let result = catch_unwind(AssertUnwindSafe(|| {
        let mut gpu = crate::GPU.lock().unwrap_or_else(|e| e.into_inner());
        f(gpu.as_mut().ok_or("Renderer is not initialized")?)
    }));
    match result {
        Ok(Ok(())) => {
            crate::ERROR.set(Default::default());
            0
        }
        Ok(Err(e)) => {
            crate::ERROR.set(crate::message(&e));
            1
        }
        Err(_) => {
            crate::ERROR.set(crate::message("Window compositor error"));
            2
        }
    }
}
/// # Safety
/// Keep the input planes and the quad array readable during the call, and the HWND
/// alive until forge_renderer_detach or shutdown, as described in forge_renderer.h.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present(frame: *const Frame) -> i32 {
    call(|gpu| unsafe {
        gpu.present(
            frame.as_ref().ok_or("Missing presentation inputs")?,
            None,
            0,
            None,
            None,
            None,
            None,
            None,
            None,
            None,
            markers::Clock::default(),
        )
    })
}
/// # Safety
/// Same contract as present. A nonzero revision identifies immutable HUD
/// bytes across all hosts of this device until replaced by a different key.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_hud(frame: *const Frame, revision: u64) -> i32 {
    call(|gpu| unsafe {
        gpu.present(
            frame.as_ref().ok_or("Missing presentation inputs")?,
            None,
            revision,
            None,
            None,
            None,
            None,
            None,
            None,
            None,
            markers::Clock::default(),
        )
    })
}
/// # Safety
/// Same contract as present. Supply code_len readable UTF-8 bytes, 16 floats
/// and a full-size, tightly packed premultiplied BGRA8 foreground.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_filtered(
    frame: *const Frame,
    code: *const u8,
    code_len: u32,
    front: *const u8,
    params: *const f32,
) -> i32 {
    let Some(f) = (unsafe { frame.as_ref() }) else {
        return call(|_| Err("Missing frame".into()));
    };
    if code_len == 0 {
        return call(|_| Err("Missing filter".into()));
    }
    unsafe { forge_renderer_present_scaled(f, f.width, f.height, 0, code, code_len, front, params) }
}

/// # Safety
/// The frame and optional foreground are in output pixels. Source dimensions
/// must match the submitted scene. Filter pointers may be null together.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_scaled(
    frame: *const Frame,
    source_width: u32,
    source_height: u32,
    revision: u64,
    code: *const u8,
    code_len: u32,
    front: *const u8,
    params: *const f32,
) -> i32 {
    unsafe {
        forge_renderer_present_temporal(
            frame,
            source_width,
            source_height,
            revision,
            code,
            code_len,
            front,
            params,
            std::ptr::null(),
        )
    }
}

/// # Safety
/// Same contract as present_scaled. The optional reconstruction descriptor
/// must be valid and readable through the call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_temporal(
    frame: *const Frame,
    source_width: u32,
    source_height: u32,
    revision: u64,
    code: *const u8,
    code_len: u32,
    front: *const u8,
    params: *const f32,
    temporal: *const temporal::Frame,
) -> i32 {
    unsafe {
        forge_renderer_present_dx12(
            frame,
            source_width,
            source_height,
            revision,
            code,
            code_len,
            front,
            params,
            temporal,
            std::ptr::null_mut(),
        )
    }
}

/// # Safety
/// Same as present_temporal. effect must be null or a valid, writable v1/v2
/// descriptor. The trusted callback must obey forge_renderer.h.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_dx12(
    frame: *const Frame,
    source_width: u32,
    source_height: u32,
    revision: u64,
    code: *const u8,
    code_len: u32,
    front: *const u8,
    params: *const f32,
    temporal: *const temporal::Frame,
    effect: *mut NativeEffect,
) -> i32 {
    unsafe {
        forge_renderer_present_dx12_wait(
            frame,
            source_width,
            source_height,
            revision,
            code,
            code_len,
            front,
            params,
            temporal,
            effect,
            0,
        )
    }
}

/// # Safety
/// Same descriptor and pointer requirements as forge_renderer_present_dx12.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_dx12_wait(
    frame: *const Frame,
    source_width: u32,
    source_height: u32,
    revision: u64,
    code: *const u8,
    code_len: u32,
    front: *const u8,
    params: *const f32,
    temporal: *const temporal::Frame,
    effect: *mut NativeEffect,
    wait_us: u32,
) -> i32 {
    unsafe {
        present_native(
            frame,
            source_width,
            source_height,
            revision,
            code,
            code_len,
            front,
            params,
            temporal,
            effect,
            Backend::Dx12,
            wait_us,
            None,
            None,
            None,
            markers::Clock::default(),
        )
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_try_drain_dx12() -> i32 {
    try_drain(Backend::Dx12)
}

#[cfg(windows)]
#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_try_drain_vulkan() -> i32 {
    try_drain(Backend::Vulkan)
}

fn try_drain(_backend: Backend) -> i32 {
    #[cfg(windows)]
    {
        let mut gpu = crate::GPU.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(pass) = gpu.as_mut().and_then(|g| g.native.as_mut()) {
            match pass.try_drain(_backend) {
                Ok(true) => {}
                Ok(false) => return 2,
                Err(e) => {
                    crate::ERROR.set(crate::message(&e));
                    return 1;
                }
            }
        }
    }
    0
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_drain_dx12() -> i32 {
    drain_native(Backend::Dx12)
}

/// # Safety
/// Same as present_temporal. effect must be null or a valid, writable v1/v2
/// descriptor. The trusted callback must obey forge_renderer.h.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_vulkan(
    frame: *const Frame,
    source_width: u32,
    source_height: u32,
    revision: u64,
    code: *const u8,
    code_len: u32,
    front: *const u8,
    params: *const f32,
    temporal: *const temporal::Frame,
    effect: *mut NativeEffect,
) -> i32 {
    unsafe {
        forge_renderer_present_vulkan_wait(
            frame,
            source_width,
            source_height,
            revision,
            code,
            code_len,
            front,
            params,
            temporal,
            effect,
            0,
        )
    }
}

/// # Safety
/// Same descriptor and pointer requirements as forge_renderer_present_vulkan.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_vulkan_wait(
    frame: *const Frame,
    source_width: u32,
    source_height: u32,
    revision: u64,
    code: *const u8,
    code_len: u32,
    front: *const u8,
    params: *const f32,
    temporal: *const temporal::Frame,
    effect: *mut NativeEffect,
    wait_us: u32,
) -> i32 {
    unsafe {
        present_native(
            frame,
            source_width,
            source_height,
            revision,
            code,
            code_len,
            front,
            params,
            temporal,
            effect,
            Backend::Vulkan,
            wait_us,
            None,
            None,
            None,
            markers::Clock::default(),
        )
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_drain_vulkan() -> i32 {
    drain_native(Backend::Vulkan)
}

#[allow(clippy::too_many_arguments)]
unsafe fn present_native(
    frame: *const Frame,
    source_width: u32,
    source_height: u32,
    revision: u64,
    code: *const u8,
    code_len: u32,
    front: *const u8,
    params: *const f32,
    temporal: *const temporal::Frame,
    effect: *mut NativeEffect,
    backend: Backend,
    wait_us: u32,
    canvas: Option<&canvas::CanvasFrame>,
    observer: Option<&markers::Observer>,
    ui_quads: Option<u32>,
    mut clock: markers::Clock<'_>,
) -> i32 {
    let mut budget = None;
    if let Some(e) = unsafe { effect.as_ref() }.filter(|e| e.paired()) {
        let base_len = if matches!(e.version, 7 | 10) {
            size_of::<GuidedPairEffect>()
        } else {
            size_of::<PairEffect>()
        };
        if e.size as usize == base_len + size_of::<PairBudget>() {
            // SAFETY: the C caller provided a complete descriptor of this
            // size. Copy the suffix before borrowing its prefix exclusively.
            let extra = unsafe {
                effect
                    .cast::<u8>()
                    .add(base_len)
                    .cast::<PairBudget>()
                    .read()
            };
            budget = Some((extra, std::time::Instant::now()));
        }
    }
    let tail = if budget.is_some() {
        size_of::<PairBudget>()
    } else {
        0
    };
    call(|gpu| unsafe {
        clock.split(|m| &mut m.lock);
        let mut camera = None;
        let (native, mut timing) = match effect.as_ref() {
            None => (None, None),
            Some(e) if e.record.is_none() || (e.version >= 2 && temporal.is_null()) => {
                return Err("Missing recorder or temporal inputs".into());
            }
            Some(e)
                if (matches!(e.version, 1 | 2)
                    || (e.version == 4 && backend == Backend::Dx12)
                    || (matches!(e.version, 8 | 11) && backend == Backend::Vulkan))
                    && e.size as usize == size_of::<NativeEffect>() =>
            {
                (effect.as_mut(), None)
            }
            Some(e)
                if ((matches!(e.version, 6 | 9) && backend == Backend::Dx12)
                    || (e.version == 12 && backend == Backend::Vulkan))
                    && e.size as usize == size_of::<RayEffect>() =>
            {
                let ray = &mut *effect.cast::<RayEffect>();
                camera = Some(&ray.camera);
                (Some(&mut ray.base), None)
            }
            Some(e)
                if matches!(e.version, 7 | 10)
                    && backend == Backend::Dx12
                    && e.size as usize == size_of::<GuidedPairEffect>() + tail =>
            {
                let pair = &mut *effect.cast::<GuidedPairEffect>();
                camera = Some(&pair.guided.camera);
                (Some(&mut pair.guided.base), Some(&mut pair.timing))
            }
            Some(e)
                if matches!(e.version, 3 | 5)
                    && e.size as usize == size_of::<PairEffect>() + tail =>
            {
                let pair = &mut *effect.cast::<PairEffect>();
                (Some(&mut pair.base), Some(&mut pair.timing))
            }
            _ => return Err("Invalid native effect descriptor".into()),
        };
        if camera.is_some_and(|c| !c.iter().all(|v| v.is_finite())) {
            return Err("Invalid ray reconstruction camera".into());
        }
        if let Some(pair) = &mut timing {
            if pair.target_us > 32000 {
                return Err("Pair interval exceeds 32000 microseconds".into());
            }
            if budget.is_some_and(|(b, _)| b.minimum_us > pair.target_us) {
                return Err("Pair minimum exceeds requested interval".into());
            }
            pair.measured_us = 0;
        }
        let timing = timing.map(|timing| PairSchedule { timing, budget });
        if wait_us > 8000 {
            return Err("Native slot wait exceeds 8000 microseconds".into());
        }
        let native = native.map(|e| (backend, wait_us, e, camera));
        let f = frame.as_ref().ok_or("Missing frame")?;
        if native.as_ref().is_some_and(|(_, _, e, _)| e.paired())
            && (backend != Backend::Dx12 || f.handle.is_null() || f.sync == 0 || observer.is_some())
        {
            return Err("Paired output requires a synchronized DX12 window and no observer".into());
        }
        let temporal = temporal.as_ref();
        let source_size = Some((source_width, source_height));
        if code_len == 0 && code.is_null() && front.is_null() && params.is_null() {
            return gpu.present(
                f,
                None,
                revision,
                source_size,
                temporal,
                native,
                timing,
                canvas,
                observer,
                ui_quads,
                clock,
            );
        }
        if code_len == 0
            || code_len > 32768
            || code.is_null()
            || params.is_null()
            || front.is_null()
            || f.width == 0
            || f.height == 0
            || f.width > 8192
            || f.height > 8192
            || f.width * f.height > 16_777_216
        {
            return Err("Invalid filter inputs".into());
        }
        let code = std::str::from_utf8(std::slice::from_raw_parts(code, code_len as usize))
            .map_err(|e| e.to_string())?;
        let front = std::slice::from_raw_parts(front, (f.width * f.height * 4) as usize);
        let params = std::slice::from_raw_parts(params.cast::<u8>(), 64);
        gpu.present(
            f,
            Some(Filter {
                code,
                front,
                params,
            }),
            revision,
            source_size,
            temporal,
            native,
            timing,
            canvas,
            observer,
            ui_quads,
            clock,
        )
    })
}

/// # Safety
/// Supply writable storage for one u32. This pumps callbacks without requesting
/// a GPU wait. The result is a snapshot of all submissions on this wgpu device.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_poll_queue_idle(idle: *mut u32) -> i32 {
    call(|gpu| {
        let out = unsafe { idle.as_mut() }.ok_or("Missing queue status output")?;
        *out = u32::from(gpu.device.poll(Maintain::Poll).is_queue_empty());
        Ok(())
    })
}

/// Probe just the next native recorder slot. This does not reserve the slot,
/// pump the whole queue, create a device, or invalidate temporal history.
#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_poll_native_slot() -> i32 {
    #[cfg(any(windows, target_os = "linux"))]
    {
        let mut gpu = crate::GPU.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(pass) = gpu.as_mut().and_then(|g| g.native.as_mut()) {
            match pass.slot_ready(0) {
                Ok(true) => {}
                Ok(false) => return 2,
                Err(e) => {
                    crate::ERROR.set(crate::message(&e));
                    return 1;
                }
            }
        }
    }
    0
}

/// Wait for accepted recorder work without invalidating reconstruction history.
#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_wait_native() -> i32 {
    call(|_gpu| {
        #[cfg(any(windows, target_os = "linux"))]
        if let Some(pass) = _gpu.native.as_mut() {
            pass.wait()?;
        }
        Ok(())
    })
}

fn drain_native(_backend: Backend) -> i32 {
    #[cfg(any(windows, target_os = "linux"))]
    {
        let mut gpu = crate::GPU.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(pass) = gpu
            .as_mut()
            .and_then(|g| g.native.as_mut())
            .filter(|p| p.backend == _backend)
            && let Err(e) = pass.drain()
        {
            crate::ERROR.set(crate::message(&e));
            return 1;
        }
    }
    0
}
/// # Safety
/// bgra must be writable for width * height * 4 bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_capture(bgra: *mut u8, width: u32, height: u32) -> i32 {
    call(|gpu| unsafe { gpu.read_screen(bgra, width, height) })
}
/// Diagnostics only. Arm a single extra GPU copy for the next presentation.
#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_request_pair_capture(token: u64) -> i32 {
    call(|gpu| {
        if gpu.submitted || token == 0 || token != gpu.motion_token {
            return Err("Missing matching presentation".into());
        }
        let screen = gpu.screen.as_mut().ok_or("Missing screen")?;
        screen.capture_next_pair = true;
        Ok(())
    })
}

/// # Safety
/// bgra must be writable for width * height * 4 bytes and available for one u32.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_capture_pair(
    bgra: *mut u8,
    width: u32,
    height: u32,
    token: u64,
    available: *mut u32,
) -> i32 {
    call(|gpu| {
        let available = unsafe { available.as_mut() }.ok_or("Missing availability flag")?;
        *available = 0;
        if gpu.submitted || token == 0 || token != gpu.motion_token {
            return Ok(());
        }
        if let Some(image) = gpu.screen.as_mut().and_then(|s| s.captured_pair.take()) {
            unsafe {
                gpu.download(&image, bgra, width, height, 4)?;
            }
            *available = 1;
        }
        Ok(())
    })
}

/// Download the actual scene depth that was sampled by the screen compositor.
/// # Safety
/// depth must be writable for width * height floats.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_capture_depth(
    depth: *mut f32,
    width: u32,
    height: u32,
    token: u64,
) -> i32 {
    call(|gpu| {
        if gpu.submitted
            || gpu.screen.is_none()
            || gpu.flags & super::DIRECT == 0
            || token != gpu.motion_token
        {
            return Err("No matching presented scene".into());
        }
        let scene = gpu.surface.as_ref().ok_or("Missing scene depth")?;
        unsafe { gpu.download(&scene.depth, depth.cast(), width, height, 4) }
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_detach() {
    if let Some(gpu) = crate::GPU
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_mut()
    {
        gpu.screen = None;
    }
}
