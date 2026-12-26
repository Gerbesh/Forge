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
        )
    }
}
