//! Synchronous offscreen C ABI. An instance is shared across calls, while status
//! and profiling information are local to the thread making the last call.
mod gpu;
mod graph;
use glam::Mat4;
use std::cell::{Cell, RefCell};
use std::ffi::{CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex};

static GPU: Mutex<Option<gpu::Gpu>> = Mutex::new(None);
// Published under the GPU lock, queried independently by hosts loading on
// another thread. Never wait for a draw or shader compilation to read this.
struct DeviceInfo {
    label: Arc<CString>,
    backend: u32,
}
static DEVICE_INFO: Mutex<Option<DeviceInfo>> = Mutex::new(None);

fn publish_device(gpu: Option<&gpu::Gpu>) {
    let next = gpu.map(|g| {
        let ad = &g.info;
        DeviceInfo {
            label: Arc::new(message(&format!(
                "{} / {:?} / wgpu 24",
                ad.name, ad.backend
            ))),
            backend: match ad.backend {
                wgpu::Backend::Dx12 => 1,
                wgpu::Backend::Vulkan => 2,
                wgpu::Backend::Metal => 3,
                _ => 4,
            },
        }
    });
    *DEVICE_INFO.lock().unwrap_or_else(|e| e.into_inner()) = next;
}
// Only the cold initializer publishes a phase, under the GPU lock. The
// loading screen can sample this independently while the driver compiles.
static PREPARATION: AtomicU32 = AtomicU32::new(0);

#[repr(u32)]
enum Phase {
    Idle,
    Device,
    World,
    Grade,
    Compositor,
    Motion,
    Temporal,
    Spatial,
    Deferred,
    Culling,
    Particles,
    RayShadows,
}
impl Phase {
    fn publish(self) {
        PREPARATION.store(self as u32, Ordering::Relaxed);
    }
}
struct ColdStart;
impl Drop for ColdStart {
    fn drop(&mut self) {
        Phase::Idle.publish();
    }
}
#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_preparation_stage() -> u32 {
    PREPARATION.load(Ordering::Relaxed)
}
thread_local! {
    static ERROR:RefCell<CString>=RefCell::new(CString::default());
    static INFO: Cell<Option<Arc<CString>>> = const { Cell::new(None) };
    static PROFILE:Cell<graph::Profile>=const {Cell::new(graph::NO_TIMES)};
    static VISIBILITY: Cell<Visibility> = const { Cell::new(Visibility::OFF) };
    static REUSED:Cell<bool>=const {Cell::new(false)};
}

#[derive(Copy, Clone)]
#[repr(u32)]
enum CullingState {
    Disabled,
    Unsupported,
    NoImmutableGeometry,
    Retained,
    Active,
}

#[derive(Copy, Clone)]
#[repr(C)]
pub struct Visibility {
    state: CullingState,
    clusters: u32,
    camera_vertices: i32,
    shadow_vertices: i32,
}
impl Visibility {
    const OFF: Self = Self {
        state: CullingState::Disabled,
        clusters: 0,
        camera_vertices: -1,
        shadow_vertices: -1,
    };
}
#[unsafe(no_mangle)]
pub extern "C" fn forge_gpu_visibility() -> Visibility {
    VISIBILITY.get()
}

#[repr(C)]
pub struct Vertex {
    position: [f32; 3],
    normal: [f32; 3],
    color: [f32; 3],
    id: u32,
}
const _: () = assert!(std::mem::size_of::<Vertex>() == 40);

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_backend() -> u32 {
    DEVICE_INFO
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_ref()
        .map_or(0, |ad| ad.backend)
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_info() -> *const c_char {
    let snapshot = DEVICE_INFO
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_ref()
        .map(|ad| ad.label.clone());
    let ptr = snapshot
        .as_ref()
        .map_or(c"Not initialized".as_ptr(), |s| s.as_ptr());
    // Pin the bytes until this thread queries again, even across a shutdown.
    INFO.set(snapshot);
    ptr
}
#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_error() -> *const c_char {
    ERROR.with_borrow(|s| s.as_ptr())
}
#[unsafe(no_mangle)]
pub extern "C" fn forge_gpu_ms() -> f64 {
    PROFILE.get()[0]
}
#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_reused_scene() -> u32 {
    u32::from(REUSED.get())
}
#[unsafe(no_mangle)]
pub extern "C" fn forge_gpu_pass_ms(pass: u32) -> f64 {
    PROFILE.get().get(1 + pass as usize).copied().unwrap_or(-1.)
}
#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_shutdown() {
    let _ = catch_unwind(|| {
        let mut gpu = GPU.lock().unwrap_or_else(|e| e.into_inner());
        *gpu = None;
        publish_device(None);
        PROFILE.set(graph::NO_TIMES);
        VISIBILITY.set(Visibility::OFF);
        REUSED.set(false);
    });
}

fn message(s: &str) -> CString {
    CString::new(s.replace('\0', " ")).unwrap_or_default()
}

/// # Safety
/// Both nonempty UTF-8 bodies must remain readable for their indicated
/// length. The output must be writable and distinct from the source bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_prepare(
    grade: *const u8,
    grade_len: u32,
    pixel: *const u8,
    pixel_len: u32,
    created: *mut u32,
) -> i32 {
    unsafe { forge_renderer_prepare_pipelines(grade, grade_len, pixel, pixel_len, 0, created) }
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_ray_status() -> u32 {
    GPU.lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_ref()
        .map_or(0, gpu::Gpu::ray_status)
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_cached_pipelines() -> u32 {
    GPU.lock()
        .unwrap_or_else(|e| e.into_inner())
        .as_ref()
        .map_or(0, gpu::Gpu::cached_pipelines)
}

/// # Safety
/// Same buffer and lifetime rules as forge_renderer_prepare.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_prepare_pipelines(
    grade: *const u8,
    grade_len: u32,
    pixel: *const u8,
    pixel_len: u32,
    mask: u32,
    created: *mut u32,
) -> i32 {
    unsafe {
        forge_renderer_prepare_with_filter(
            grade,
            grade_len,
            pixel,
            pixel_len,
            std::ptr::null(),
            0,
            mask,
            created,
        )
    }
}

/// # Safety
/// Same rules as forge_renderer_prepare for all three UTF-8 shader bodies.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_prepare_with_filter(
    grade: *const u8,
    grade_len: u32,
    pixel: *const u8,
    pixel_len: u32,
    filter: *const u8,
    filter_len: u32,
    mask: u32,
    created: *mut u32,
) -> i32 {
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<(), String> {
        let installed = unsafe { created.as_mut() }.ok_or("Missing preparation result")?;
        *installed = 0;
        if mask & !gpu::OPTIONAL != 0 {
            return Err("Unknown preparation pipeline mask".into());
        }
        let body = |ptr: *const u8, len: u32, max: u32| {
            if len == 0 {
                return Ok("");
            }
            if len > max || ptr.is_null() {
                return Err("Invalid preparation shader length".to_string());
            }
            std::str::from_utf8(unsafe { std::slice::from_raw_parts(ptr, len as usize) })
                .map_err(|e| e.to_string())
        };
        let grade = body(grade, grade_len, gpu::MATERIAL_BYTES)?;
        let pixel = body(pixel, pixel_len, 32768)?;
        let filter = body(filter, filter_len, 32768)?;
        let mut slot = GPU.lock().unwrap_or_else(|e| e.into_inner());
        if slot.is_some() {
            return Ok(());
        }
        let _cold = ColdStart;
        let mut gpu = gpu::Gpu::new(grade)?;
        Phase::Compositor.publish();
        gpu.prepare_compositor(pixel)?;
        if !filter.is_empty() {
            gpu.prepare_filter(filter)?;
        }
        gpu.warm_pipelines(mask)?;
        *slot = Some(gpu);
        publish_device(slot.as_ref());
        *installed = 1;
        Ok(())
    }));
    match result {
        Ok(Ok(())) => {
            ERROR.set(CString::default());
            0
        }
        Ok(Err(e)) => {
            ERROR.set(message(&e));
            1
        }
        Err(_) => {
            ERROR.set(message("Renderer preparation failed"));
            2
        }
    }
}

/// # Safety
/// All non-null output pointers must be writable and disjoint, with at least
/// width * height * 4 bytes each. The 16 matrix floats and count vertices must
/// remain readable and unmoved for the entire call. See forge_renderer.h.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
) -> i32 {
    unsafe {
        forge_render_lit(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            [1.; 8].as_ptr(),
        )
    }
}

/// # Safety
/// Same requirements as [`forge_render`]. A non-null lighting pointer must
/// point to eight readable floats for the duration of this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_lit(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
) -> i32 {
    unsafe {
        forge_render_frame(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            0,
            std::ptr::null(),
            0,
        )
    }
}

/// # Safety
/// Same requirements as forge_render_lit. When grade_len is nonzero, grade
/// must point to grade_len readable UTF-8 bytes for the duration of this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_frame(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
) -> i32 {
    unsafe {
        forge_render_world(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            std::ptr::null(),
        )
    }
}

/// Render world vertices with a camera in normalized space. A null transform
/// preserves the existing C ABI's input coordinate space.
/// # Safety
/// As for forge_render_frame. A non-null origin_scale must reference four
/// readable floats (origin xyz, positive uniform scale) for this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_world(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
) -> i32 {
    unsafe {
        forge_render_lights(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            std::ptr::null(),
            std::ptr::null(),
            0,
        )
    }
}

/// # Safety
/// Same requirements as forge_render_world. Sun points towards the source and
/// has three floats, or is null for the default. Each point light consists of
/// eight floats: world position xyz, range, linear RGB and energy.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_lights(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
) -> i32 {
    unsafe {
        forge_render_stream(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            0,
            0,
            std::ptr::null(),
        )
    }
}

/// # Safety
/// Same requirements as forge_render_lights. The entire vertex slice remains readable
/// on every call, even on a cache hit. A nonzero revision identifies one immutable
/// prefix across all clients of this device. Parameters are null or four floats.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_stream(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
) -> i32 {
    unsafe {
        forge_render_composite(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            0,
            0,
            std::ptr::null(),
            0,
        )
    }
}

/// # Safety
/// Same requirements as forge_render_stream. When present, rgba points to a
/// tightly packed texture with 4 * tex_width * tex_height bytes. A nonzero
/// texture_revision denotes a unique immutable texture for the shared device.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_composite(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
) -> i32 {
    unsafe {
        forge_render_transformed(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            std::ptr::null(),
            0,
        )
    }
}

/// # Safety
/// Same requirements as forge_render_composite. transforms points to
/// transform_count tightly packed records, each 80 bytes as in forge_renderer.h.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_transformed(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
) -> i32 {
    unsafe {
        forge_render_camera(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            transforms,
            transform_count,
            std::ptr::null(),
        )
    }
}

/// # Safety
/// Same requirements as forge_render_transformed. If not null, lens points
/// to five floats describing two focus limits, transitions and disk radius.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_camera(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
    lens: *const f32,
) -> i32 {
    unsafe {
        forge_render_ranges(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            transforms,
            transform_count,
            lens,
            std::ptr::null(),
            0,
        )
    }
}

/// # Safety
/// Same requirements as forge_render_camera. Ranges, if present, must point to
/// range_count pairs of vertex offsets and lengths within the static prefix.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_ranges(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
    lens: *const f32,
    ranges: *const [u32; 2],
    range_count: u32,
) -> i32 {
    unsafe {
        forge_render_layers(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            transforms,
            transform_count,
            lens,
            ranges,
            range_count,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    }
}

/// # Safety
/// As for forge_render_ranges. Provide either two null pointers or disjoint,
/// writable 4 and 8 byte per pixel planes (RGBA8 normal/visibility and
/// RGBA16Float diffuse/peak) that do not overlap any other input or output.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_layers(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
    lens: *const f32,
    ranges: *const [u32; 2],
    range_count: u32,
    normal_visibility: *mut u8,
    diffuse_peak: *mut u16,
) -> i32 {
    unsafe {
        forge_render_motion(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            transforms,
            transform_count,
            lens,
            ranges,
            range_count,
            normal_visibility,
            diffuse_peak,
            std::ptr::null(),
        )
    }
}

/// # Safety
/// Same buffers as forge_render_layers. If supplied, motion points to a valid
/// descriptor with one prior matrix per transform and optionally one vec4 per
/// streamed vertex. All data must remain readable for the duration of this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_motion(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
    lens: *const f32,
    ranges: *const [u32; 2],
    range_count: u32,
    normal_visibility: *mut u8,
    diffuse_peak: *mut u16,
    motion: *const gpu::motion::Descriptor,
) -> i32 {
    unsafe {
        forge_render_particles(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            transforms,
            transform_count,
            lens,
            ranges,
            range_count,
            normal_visibility,
            diffuse_peak,
            motion,
            std::ptr::null(),
            0,
        )
    }
}

/// # Safety
/// As for forge_render_motion. Nonzero emitter_count requires that many
/// aligned, initialized Emitter records readable for the duration of this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_particles(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
    lens: *const f32,
    ranges: *const [u32; 2],
    range_count: u32,
    normal_visibility: *mut u8,
    diffuse_peak: *mut u16,
    motion: *const gpu::motion::Descriptor,
    emitters: *const gpu::particles::Emitter,
    emitter_count: u32,
) -> i32 {
    unsafe {
        forge_render_reflections(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            transforms,
            transform_count,
            lens,
            ranges,
            range_count,
            normal_visibility,
            diffuse_peak,
            motion,
            emitters,
            emitter_count,
            std::ptr::null(),
            0,
        )
    }
}

/// # Safety
/// As for forge_render_particles. A nonzero material count requires as many
/// readable ForgeReflector records. The array need not outlive this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_reflections(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
    lens: *const f32,
    ranges: *const [u32; 2],
    range_count: u32,
    normal_visibility: *mut u8,
    diffuse_peak: *mut u16,
    motion: *const gpu::motion::Descriptor,
    emitters: *const gpu::particles::Emitter,
    emitter_count: u32,
    materials: *const [u32; 4],
    material_count: u32,
) -> i32 {
    unsafe {
        forge_render_ray_lighting(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            transforms,
            transform_count,
            lens,
            ranges,
            range_count,
            normal_visibility,
            diffuse_peak,
            motion,
            emitters,
            emitter_count,
            materials,
            material_count,
            0.,
            0.,
        )
    }
}

/// # Safety
/// Same borrowed inputs as forge_render_reflections. Occlusion radius is
/// measured in world units. Zero radius or strength requests screen-space AO.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_ray_lighting(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
    lens: *const f32,
    ranges: *const [u32; 2],
    range_count: u32,
    normal_visibility: *mut u8,
    diffuse_peak: *mut u16,
    motion: *const gpu::motion::Descriptor,
    emitters: *const gpu::particles::Emitter,
    emitter_count: u32,
    materials: *const [u32; 4],
    material_count: u32,
    ambient_radius: f32,
    ambient_strength: f32,
) -> i32 {
    unsafe {
        forge_render_indirect_lighting(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            transforms,
            transform_count,
            lens,
            ranges,
            range_count,
            normal_visibility,
            diffuse_peak,
            motion,
            emitters,
            emitter_count,
            materials,
            material_count,
            ambient_radius,
            ambient_strength,
            0.,
            0.,
        )
    }
}

/// # Safety
/// Same borrowed inputs as forge_render_ray_lighting. The single diffuse
/// bounce has an independent world-space radius and a gain from zero to one.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_indirect_lighting(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
    lens: *const f32,
    ranges: *const [u32; 2],
    range_count: u32,
    normal_visibility: *mut u8,
    diffuse_peak: *mut u16,
    motion: *const gpu::motion::Descriptor,
    emitters: *const gpu::particles::Emitter,
    emitter_count: u32,
    materials: *const [u32; 4],
    material_count: u32,
    ambient_radius: f32,
    ambient_strength: f32,
    indirect_radius: f32,
    indirect_strength: f32,
) -> i32 {
    unsafe {
        forge_render_filtered_lighting(
            width,
            height,
            vertices,
            count,
            view_projection,
            bgra,
            ids,
            depth,
            lighting,
            flags,
            grade,
            grade_len,
            origin_scale,
            sun,
            points,
            point_count,
            fixed_count,
            revision,
            grade_parameters,
            tex_width,
            tex_height,
            rgba,
            texture_revision,
            transforms,
            transform_count,
            lens,
            ranges,
            range_count,
            normal_visibility,
            diffuse_peak,
            motion,
            emitters,
            emitter_count,
            materials,
            material_count,
            ambient_radius,
            ambient_strength,
            indirect_radius,
            indirect_strength,
            0,
        )
    }
}

/// # Safety
/// Same borrowed inputs as forge_render_indirect_lighting. A nonzero
/// filter requests mipmaps and specifies maximum sampling anisotropy.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_render_filtered_lighting(
    width: u32,
    height: u32,
    vertices: *const Vertex,
    count: u32,
    view_projection: *const f32,
    bgra: *mut u8,
    ids: *mut u32,
    depth: *mut f32,
    lighting: *const f32,
    flags: u32,
    grade: *const u8,
    grade_len: u32,
    origin_scale: *const f32,
    sun: *const f32,
    points: *const f32,
    point_count: u32,
    fixed_count: u32,
    revision: u64,
    grade_parameters: *const f32,
    tex_width: u32,
    tex_height: u32,
    rgba: *const u8,
    texture_revision: u64,
    transforms: *const u8,
    transform_count: u32,
    lens: *const f32,
    ranges: *const [u32; 2],
    range_count: u32,
    normal_visibility: *mut u8,
    diffuse_peak: *mut u16,
    motion: *const gpu::motion::Descriptor,
    emitters: *const gpu::particles::Emitter,
    emitter_count: u32,
    materials: *const [u32; 4],
    material_count: u32,
    ambient_radius: f32,
    ambient_strength: f32,
    indirect_radius: f32,
    indirect_strength: f32,
    texture_filter: u32,
) -> i32 {
    PROFILE.set(graph::NO_TIMES);
    VISIBILITY.set(Visibility::OFF);
    REUSED.set(false);
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<(), String> {
        let emitters = unsafe { gpu::particles::inputs(emitters, emitter_count) }?;
        if !(0. ..=1.0e12).contains(&indirect_radius)
            || !(0. ..=1.).contains(&indirect_strength)
            || (indirect_radius > 0. && indirect_strength > 0. && flags & graph::FLAT != 0)
        {
            return Err("Invalid indirect light radius, strength or 3D options".into());
        }
        if !(0. ..=1.0e12).contains(&ambient_radius)
            || !(-1. ..=1.).contains(&ambient_strength)
            || (ambient_radius > 0. && ambient_strength != 0. && flags & graph::FLAT != 0)
        {
            return Err("Invalid ray ambient radius, strength or 3D options".into());
        }
        let mut mirrors = [[0u32; 4]; gpu::MAX_REFLECTORS];
        if material_count as usize > mirrors.len()
            || (material_count != 0 && (materials.is_null() || flags & graph::FLAT != 0))
        {
            return Err("Expected up to 64 reflection materials for a 3D frame".into());
        }
        let mirrors = &mut mirrors[..material_count as usize];
        for (i, dst) in mirrors.iter_mut().enumerate() {
            *dst = unsafe { materials.add(i).read_unaligned() };
            let [_, strength, roughness, range] = dst.map(f32::from_bits);
            if !(strength > 0. && strength <= 1.)
                || !(0. ..=1.).contains(&roughness)
                || !(0. ..=1.0e12).contains(&range)
            {
                return Err("Invalid reflection strength, roughness or range".into());
            }
        }
        mirrors.sort_unstable_by_key(|m| m[0]);
        if mirrors.windows(2).any(|p| p[0][0] == p[1][0]) {
            return Err("Repeated reflection material ID".into());
        }
        let lens = if lens.is_null() {
            [0.; 5]
        } else {
            unsafe { lens.cast::<[f32; 5]>().read_unaligned() }
        };
        if !lens.iter().all(|v| v.is_finite())
            || lens[0] > lens[2]
            || lens[1] < 0.
            || lens[3] < 0.
            || !(0.0..=32.0).contains(&lens[4])
        {
            return Err("Invalid depth of field".into());
        }
        if transform_count > gpu::MAX_TRANSFORMS
            || (transform_count > 0 && (transforms.is_null() || flags & graph::FLAT != 0))
        {
            return Err("Invalid transform palette".into());
        }
        let transforms = if transform_count == 0 {
            &[][..]
        } else {
            unsafe { std::slice::from_raw_parts(transforms, transform_count as usize * 80) }
        };
        if !matches!(texture_filter, 0 | 1 | 2 | 4 | 8 | 16)
            || tex_width > 4096
            || tex_height > 4096
            || (tex_width == 0) != (tex_height == 0)
            || (tex_width > 0 && rgba.is_null())
        {
            return Err("Invalid grade texture".into());
        }
        let ranges = if range_count == 0 {
            &[][..]
        } else {
            if ranges.is_null() || range_count > 4096 {
                return Err("Invalid mesh ranges".into());
            }
            let slices = unsafe { std::slice::from_raw_parts(ranges, range_count as usize) };
            let mut shown = u64::from(count.saturating_sub(fixed_count));
            for &[start, len] in slices {
                shown += u64::from(len);
                if shown > 6_000_000
                    || start > fixed_count
                    || len > fixed_count - start
                    || !start.is_multiple_of(3)
                    || !len.is_multiple_of(3)
                {
                    return Err("Invalid mesh range".into());
                }
            }
            slices
        };
        if fixed_count > count || !fixed_count.is_multiple_of(3) {
            return Err("Invalid static triangle prefix".into());
        }
        let parameters = if grade_parameters.is_null() {
            [0.; 4]
        } else {
            unsafe { grade_parameters.cast::<[f32; 4]>().read_unaligned() }
        };
        if !parameters.iter().all(|v| v.is_finite()) {
            return Err("Non-finite grade parameters".into());
        }
        if point_count as usize > gpu::MAX_LIGHTS || (point_count > 0 && points.is_null()) {
            return Err("Expected up to 128 point lights".into());
        }
        let direction = if sun.is_null() {
            glam::Vec3::new(-0.56, 1., 0.37)
        } else {
            glam::Vec3::from_array(unsafe { sun.cast::<[f32; 3]>().read_unaligned() })
        };
        let sun = direction.try_normalize().ok_or("Invalid sun direction")?;
        let mut lamps = [[0.; 8]; gpu::MAX_LIGHTS];
        let lamps = &mut lamps[..point_count as usize];
        for (i, p) in lamps.iter_mut().enumerate() {
            *p = unsafe { points.cast::<[f32; 8]>().add(i).read_unaligned() };
            if !p.iter().all(|v| v.is_finite())
                || p[3] == 0.
                || (p[3] < 0. && flags & graph::RAY_POINTS == 0)
                || p[4..].iter().any(|v| *v < 0.)
            {
                return Err(format!("Invalid point light {i}"));
            }
        }
        let origin_scale = if origin_scale.is_null() {
            [0., 0., 0., 1.]
        } else {
            unsafe { origin_scale.cast::<[f32; 4]>().read_unaligned() }
        };
        if origin_scale[3] <= 0.
            || (ambient_strength != 0. && !(ambient_radius * origin_scale[3]).is_finite())
            || (indirect_strength > 0. && !(indirect_radius * origin_scale[3]).is_finite())
            || !origin_scale.iter().all(|v| v.is_finite())
            || (flags & graph::FLAT != 0 && origin_scale != [0., 0., 0., 1.])
        {
            return Err("Invalid 3D world transform".into());
        }
        if normal_visibility.is_null() != diffuse_peak.is_null()
            || (!diffuse_peak.is_null() && flags & (graph::FLAT | gpu::DIRECT | graph::VIEW) != 0)
        {
            return Err("Both diagnostic planes require an offscreen 3D color frame".into());
        }
        let allowed = graph::VIEW
            | graph::RAYS
            | graph::RAY_POINTS
            | graph::NO_DIRECTIONAL_SHADOWS
            | graph::GPU_CULLING
            | graph::UNSMOOTHED
            | gpu::DIRECT
            | graph::INVERSE_SQUARE
            | graph::REVERSED_Z
            | graph::DEFERRED
            | graph::LIGHT_RADIUS
            | graph::FLAT
            | graph::BLOOM
            | graph::SHADOW_FLAGS
            | graph::GRADE_MODE;
        if flags & !allowed != 0
            || (flags & graph::FLAT != 0
                && flags
                    & (graph::NO_DIRECTIONAL_SHADOWS
                        | graph::SHADOW_FLAGS
                        | graph::RAYS
                        | graph::RAY_POINTS
                        | graph::REVERSED_Z
                        | graph::DEFERRED)
                    != 0)
            || flags & graph::VIEW > 4
            || flags & graph::RAYS == graph::RAYS
            || grade_len > gpu::MATERIAL_BYTES
            || (grade_len != 0 && grade.is_null())
        {
            return Err("Invalid frame options or grade.wgsl length".into());
        }
        let grade = if grade_len == 0 {
            ""
        } else {
            std::str::from_utf8(unsafe { std::slice::from_raw_parts(grade, grade_len as usize) })
                .map_err(|_| "grade.wgsl must use UTF-8")?
        };
        if width == 0 || height == 0 || width > 8192 || height > 8192 || width * height > 16_777_216
        {
            return Err("Invalid frame dimensions (maximum 8192 per side and 16 Mi pixels)".into());
        }
        if count > 6_000_000 || !count.is_multiple_of(3) {
            return Err("Invalid triangle list size".into());
        }
        if (flags & gpu::DIRECT == 0 && bgra.is_null())
            || (flags & gpu::DIRECT != 0 && (!bgra.is_null() || !ids.is_null() || !depth.is_null()))
            || view_projection.is_null()
            || (count != 0 && vertices.is_null())
        {
            return Err("A required buffer pointer is null".into());
        }
        if lighting.is_null() {
            return Err("Lighting requires eight multipliers".into());
        }
        let lighting = unsafe { lighting.cast::<[f32; 8]>().read_unaligned() };
        if let Some(i) = lighting.iter().position(|v| !(0.0..=16.0).contains(v)) {
            return Err(format!("Lighting[{i}] must be finite and in [0,16]"));
        }
        let matrix =
            Mat4::from_cols_array(&unsafe { view_projection.cast::<[f32; 16]>().read_unaligned() });
        if !matrix.is_finite() || matrix.determinant() == 0. {
            return Err("Non-finite or singular view-projection matrix".into());
        }
        let bytes = if count == 0 {
            &[][..]
        } else {
            unsafe {
                std::slice::from_raw_parts(
                    vertices.cast::<u8>(),
                    count as usize * std::mem::size_of::<Vertex>(),
                )
            }
        };
        let mut gpu = GPU.lock().unwrap_or_else(|e| e.into_inner());
        if gpu.is_none() {
            let _cold = ColdStart;
            *gpu = Some(gpu::Gpu::new(grade)?);
            publish_device(gpu.as_ref());
        }
        let gpu = gpu.as_mut().unwrap();
        gpu.configure(flags, grade)?;
        let texels = if tex_width == 0 {
            &[][..]
        } else {
            unsafe { std::slice::from_raw_parts(rgba, (tex_width * tex_height * 4) as usize) }
        };
        gpu.set_texture(
            tex_width,
            tex_height,
            texels,
            texture_revision,
            texture_filter,
        );
        let history = if let Some(desc) = unsafe { motion.as_ref() } {
            if flags & graph::FLAT != 0 || !normal_visibility.is_null() {
                return Err("Motion requires 3D without a simultaneous HDR layer capture".into());
            }
            Some(unsafe { desc.read(transform_count, count - fixed_count) }?)
        } else {
            None
        };
        let profile = gpu.render(
            width,
            height,
            gpu::Geometry {
                history,
                emitters: &emitters,
                ranges,
                transforms,
                bytes,
                fixed_count,
                revision,
            },
            matrix,
            gpu::Lights {
                ambient: [ambient_radius, ambient_strength],
                indirect: [indirect_radius, indirect_strength],
                mirrors,
                lens,
                parameters,
                lighting,
                origin_scale,
                sun,
                lamps,
            },
            [
                bgra,
                ids.cast(),
                depth.cast(),
                normal_visibility,
                diffuse_peak.cast(),
            ],
        )?;
        PROFILE.set(profile);
        Ok(())
    }));
    match result {
        Ok(Ok(())) => {
            ERROR.set(CString::default());
            0
        }
        Ok(Err(e)) => {
            ERROR.set(message(&e));
            1
        }
        Err(e) => {
            let reason = e
                .downcast_ref::<String>()
                .map(|s| s.as_str())
                .or_else(|| e.downcast_ref::<&str>().copied())
                .unwrap_or("Renderer failure");
            forge_renderer_shutdown();
            ERROR.set(message(reason));
            2
        }
    }
}

#[cfg(test)]
mod tests;
