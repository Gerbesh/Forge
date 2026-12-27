//! Per-invocation observation of submission and actual swap-chain boundaries.
//! No callback is retained on the GPU, a surface or a worker thread.
use super::*;

#[repr(C)]
pub struct Observer {
    record: Option<unsafe extern "C" fn(*mut c_void, u64, u32)>,
    context: *mut c_void,
    id: u64,
}

impl Observer {
    fn send(&self, phase: u32) {
        if let Some(record) = self.record {
            // SAFETY: the observer is borrowed only during present_marked.
            unsafe { record(self.context, self.id, phase) };
        }
    }

    pub(super) fn submitted(&self) {
        self.send(0);
    }
    pub(super) fn present_start(&self) {
        self.send(1);
    }
    pub(super) fn present_end(&self) {
        self.send(2);
    }
}

/// # Safety
/// Follows the native world pass and canvas contracts. The observer and its
/// context must remain valid for the call. Callbacks run under the renderer
/// lock, must not re-enter Forge and must return without unwinding.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_marked(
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
    vulkan: u32,
    wait_us: u32,
    canvas: *const canvas::CanvasFrame,
    observer: *const Observer,
) -> i32 {
    let Some(o) = (unsafe { observer.as_ref() }) else {
        return call(|_| Err("Missing frame observer".into()));
    };
    if o.record.is_none() || o.id == 0 || vulkan > 1 {
        return call(|_| Err("Invalid frame observer or backend".into()));
    }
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
            if vulkan != 0 {
                Backend::Vulkan
            } else {
                Backend::Dx12
            },
            wait_us,
            canvas.as_ref(),
            Some(o),
            None,
            Clock::default(),
        )
    }
}

/// # Safety
/// Follows present_profiled. The optional cost and observer belong to this
/// call. Pass the count of screen quads at the end of the array to separate.
#[cfg(windows)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_display(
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
    canvas: *const canvas::CanvasFrame,
    observer: *const Observer,
    cost: *mut Cost,
    ui_quads: u32,
) -> i32 {
    let observer = unsafe { observer.as_ref() };
    if observer.is_some_and(|o| o.record.is_none() || o.id == 0) {
        return call(|_| Err("Invalid frame observer".into()));
    }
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
            canvas.as_ref(),
            observer,
            Some(ui_quads),
            cost.as_mut().map(Clock::new).unwrap_or_default(),
        )
    }
}

/// Non-overlapping CPU wall times in milliseconds, summed for both images of a pair.
#[derive(Default)]
#[repr(C)]
pub struct Cost {
    pub(super) lock: f64,
    pub(super) setup: f64,
    pub(super) surface: f64,
    pub(super) resources: f64,
    pub(super) slot_wait: f64,
    pub(super) handoff: f64,
    pub(super) native: f64,
    pub(super) temporal: f64,
    pub(super) compose: f64,
    pub(super) acquire: f64,
    pub(super) submit: f64,
    pub(super) pace: f64,
    pub(super) present: f64,
}

#[derive(Default)]
pub(super) struct Clock<'a>(Option<(&'a mut Cost, std::time::Instant)>);

impl<'a> Clock<'a> {
    fn new(cost: &'a mut Cost) -> Self {
        *cost = Cost::default();
        Self(Some((cost, std::time::Instant::now())))
    }

    #[inline]
    pub(super) fn split(&mut self, field: fn(&mut Cost) -> &mut f64) {
        if let Some((cost, last)) = &mut self.0 {
            let now = std::time::Instant::now();
            *field(cost) += now.duration_since(*last).as_secs_f64() * 1000.0;
            *last = now;
        }
    }
}

/// # Safety
/// Follows present_marked. The observer is optional. Supply exclusive writable
/// storage for one Cost. Read it only on successful return.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_profiled(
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
    vulkan: u32,
    wait_us: u32,
    canvas: *const canvas::CanvasFrame,
    observer: *const Observer,
    cost: *mut Cost,
) -> i32 {
    let Some(cost) = (unsafe { cost.as_mut() }) else {
        return call(|_| Err("Missing presentation timing output".into()));
    };
    let observer = unsafe { observer.as_ref() };
    if observer.is_some_and(|o| o.record.is_none() || o.id == 0) || vulkan > 1 {
        return call(|_| Err("Invalid frame observer or backend".into()));
    }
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
            if vulkan != 0 {
                Backend::Vulkan
            } else {
                Backend::Dx12
            },
            wait_us,
            canvas.as_ref(),
            observer,
            None,
            Clock::new(cost),
        )
    }
}
