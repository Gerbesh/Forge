//! A trusted recorder borrows a dedicated open command list, never wgpu's
//! encoder. All three submissions run on the SAME direct queue. No raw
//! resource handle or plugin pointer is cached outside a recording call.
use super::native::{Inputs, SLOTS};
use super::*;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::time::{Duration, Instant};
use windows::{
    Win32::{
        Foundation::{HANDLE, WAIT_OBJECT_0, WAIT_TIMEOUT},
        Graphics::Direct3D12::*,
        System::Threading::{CreateEventW, WaitForSingleObject},
    },
    core::Interface,
};

/// # Safety
/// The visitor and context must obey the lifetime and locking contract in
/// forge_renderer.h. No device handle leaves this function without AddRef.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_visit_dx12(
    visit: Option<unsafe extern "C" fn(*mut c_void, *mut c_void)>,
    context: *mut c_void,
) -> i32 {
    call(|gpu| {
        let visitor = visit.ok_or("Missing DX12 device visitor")?;
        if gpu.adapter.get_info().backend != Backend::Dx12 {
            return Err("DX12 device unavailable".into());
        }
        let native = unsafe {
            gpu.device
                .as_hal::<hal::api::Dx12, _, _>(|d| d.map(|d| d.raw_device().clone()))
        }
        .ok_or("DX12 device unavailable")?;
        unsafe { visitor(context, native.as_raw()) };
        Ok(())
    })
}

#[repr(C)]
pub(super) struct Payload {
    size: u32,
    version: u32,
    slot: u32,
    flags: u32,
    device: *mut c_void,
    commands: *mut c_void,
    colour: *mut c_void,
    depth: *mut c_void,
    motion: *mut c_void,
    output: *mut c_void,
    width: u32,
    height: u32,
    output_width: u32,
    output_height: u32,
    scene_width: u32,
    scene_height: u32,
    offset: [f32; 2],
    current: u64,
    previous: u64,
}

#[repr(C)]
struct Reconstruction {
    frame: Payload,
    history: *mut c_void,
    prior_depth: *mut c_void,
    prior_offset: [f32; 2],
}

#[repr(C)]
struct Pair {
    real: Reconstruction,
    intermediate: *mut c_void,
}

#[repr(C)]
struct Guided {
    real: Reconstruction,
    guides: [*mut c_void; 4],
    camera: [f32; 32],
}

#[repr(C)]
struct GuidedPair {
    guided: Guided,
    intermediate: *mut c_void,
}

// The optional mask is the last pointer after the complete versioned
// payload. Never insert fields between v2, pair and ray guide data.
#[repr(C)]
struct Masked<T> {
    base: T,
    mask: *mut c_void,
}

fn emit<T>(effect: &NativeEffect, base: T, mask: *mut c_void) -> i32 {
    let frame = Masked { base, mask };
    unsafe { effect.record.unwrap()(effect.context, (&frame as *const Masked<T>).cast()) }
}

struct Slot {
    allocator: ID3D12CommandAllocator,
    list: ID3D12GraphicsCommandList,
    complete: u64,
    // Pin wgpu allocations too. COM references alone don't prevent a
    // suballocation from being recycled, e.g. on resize or failed present.
    planes: Vec<Texture>,
}

pub(crate) struct NativePass {
    device: ID3D12Device,
    queue: ID3D12CommandQueue,
    fence: ID3D12Fence,
    wake: Option<OwnedHandle>,
    armed: u64,
    last: u64,
    next: usize,
    slots: [Option<Slot>; SLOTS],
}

pub(super) fn raw(texture: &Texture) -> Result<*mut c_void, String> {
    // All owners remain pinned during recording and execution.
    unsafe { texture.as_hal::<hal::api::Dx12, _, _>(|t| t.map(|t| t.raw_resource().as_raw())) }
        .ok_or_else(|| "DX12 texture unavailable".into())
}

impl NativePass {
    pub(super) fn new(device: &Device) -> Result<Self, String> {
        let (native, queue) = unsafe {
            device.as_hal::<hal::api::Dx12, _, _>(|dev| {
                dev.map(|d| (d.raw_device().clone(), d.raw_queue().clone()))
            })
        }
        .ok_or("DX12 device unavailable")?;
        let fence =
            unsafe { native.CreateFence(0, D3D12_FENCE_FLAG_NONE) }.map_err(|e| e.to_string())?;
        Ok(Self {
            device: native,
            queue,
            fence,
            wake: None,
            armed: 0,
            last: 0,
            next: 0,
            slots: std::array::from_fn(|_| None),
        })
    }

    pub(super) fn available(&mut self, wait_us: u32) -> Result<bool, String> {
        let Some(slot) = &self.slots[self.next] else {
            return Ok(true);
        };
        let target = slot.complete;
        let ready = || {
            // D3D12 reports UINT64_MAX on device removal. Never treat that
            // sentinel as permission to reset a command allocator.
            match unsafe { self.fence.GetCompletedValue() } {
                u64::MAX => Err("DX12 fence lost its device".to_owned()),
                done => Ok(done >= target),
            }
        };
        if ready()? {
            return Ok(true);
        }
        if wait_us == 0 {
            return Ok(false);
        }
        let deadline = Instant::now() + Duration::from_micros(wait_us.into());
        loop {
            let left = deadline.saturating_duration_since(Instant::now());
            if left.is_zero() {
                return ready();
            }
            if left.as_millis() == 0 {
                // Win32 event waits only take whole milliseconds.
                std::thread::sleep(left.min(Duration::from_micros(100)));
            } else {
                if self.wake.is_none() {
                    let event = unsafe { CreateEventW(None, false, false, None) }
                        .map_err(|e| e.to_string())?;
                    // Unique owner. Drain completes before the event is closed.
                    self.wake = Some(unsafe { OwnedHandle::from_raw_handle(event.0) });
                }
                let event = HANDLE(self.wake.as_ref().unwrap().as_raw_handle());
                if self.armed < target {
                    unsafe { self.fence.SetEventOnCompletion(target, event) }
                        .map_err(|e| e.to_string())?;
                    self.armed = target;
                }
                // A notification left by an earlier timed-out wait may be
                // signalled. Only the monotonic fence value grants reuse.
                let ms = deadline
                    .saturating_duration_since(Instant::now())
                    .as_millis() as u32;
                match unsafe { WaitForSingleObject(event, ms) } {
                    WAIT_OBJECT_0 | WAIT_TIMEOUT => {}
                    _ => return Err(windows::core::Error::from_win32().to_string()),
                }
            }
            if ready()? {
                return Ok(true);
            }
        }
    }

    pub(super) fn idle(&self) -> Result<bool, String> {
        match unsafe { self.fence.GetCompletedValue() } {
            u64::MAX => Err("DX12 fence lost its device".to_owned()),
            done => Ok(done >= self.last),
        }
    }

    // Only explicit unload or renderer teardown drains the entire queue.
    pub(super) fn wait(&self) -> Result<(), String> {
        if self.last != 0 && unsafe { self.fence.GetCompletedValue() } < self.last {
            unsafe {
                self.fence
                    .SetEventOnCompletion(self.last, HANDLE::default())
            }
            .map_err(|e| e.to_string())?;
        }
        Ok(())
    }

    pub(super) fn drain(&mut self) -> Result<(), String> {
        self.wait()?;
        for slot in &mut self.slots {
            *slot = None;
        }
        Ok(())
    }

    fn begin(&mut self) -> windows::core::Result<()> {
        let slot = &mut self.slots[self.next];
        unsafe {
            if let Some(s) = slot {
                s.planes.clear();
                s.allocator.Reset()?;
                s.list.Reset(&s.allocator, None::<&ID3D12PipelineState>)?;
            } else {
                let allocator: ID3D12CommandAllocator = self
                    .device
                    .CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT)?;
                let list = self.device.CreateCommandList(
                    0,
                    D3D12_COMMAND_LIST_TYPE_DIRECT,
                    &allocator,
                    None::<&ID3D12PipelineState>,
                )?;
                *slot = Some(Slot {
                    allocator,
                    list,
                    complete: 0,
                    planes: Vec::with_capacity(4),
                });
            }
        }
        Ok(())
    }

    pub(super) fn record(
        &mut self,
        input: &Inputs<'_>,
        prior: Option<&native::History>,
        output: &Image,
        intermediate: Option<&Image>,
        effect: &mut NativeEffect,
    ) -> Result<bool, String> {
        let Inputs {
            colour,
            depth,
            motion,
            dst,
            reversed,
            temporal,
            token,
            ..
        } = *input;
        self.begin().map_err(|e| e.to_string())?;
        let slot = self.slots[self.next].as_mut().unwrap();
        let mask = input
            .mask
            .map(|m| raw(&m.texture))
            .transpose()?
            .unwrap_or_default();
        let data = Payload {
            size: if input.guides.is_some() && intermediate.is_some() {
                size_of::<GuidedPair>()
            } else if input.guides.is_some() {
                size_of::<Guided>()
            } else if intermediate.is_some() {
                size_of::<Pair>()
            } else if prior.is_some() {
                size_of::<Reconstruction>()
            } else {
                size_of::<Payload>()
            } as u32
                + if mask.is_null() {
                    0
                } else {
                    size_of::<*mut c_void>() as u32
                },
            version: effect.version,
            slot: self.next as u32,
            flags: (if prior.is_some() {
                4
            } else {
                u32::from(temporal.is_some())
            }) | (u32::from(reversed) << 1)
                | (u32::from(!mask.is_null()) << 3),
            device: self.device.as_raw(),
            commands: slot.list.as_raw(),
            colour: raw(colour)?,
            depth: raw(&depth.texture)?,
            motion: motion
                .map(|m| raw(&m.texture))
                .transpose()?
                .unwrap_or_default(),
            output: raw(&output.texture)?,
            width: colour.width(),
            height: colour.height(),
            output_width: dst.0,
            output_height: dst.1,
            scene_width: depth.texture.width(),
            scene_height: depth.texture.height(),
            offset: temporal.map_or([0.; 2], |t| t.offset),
            current: token,
            previous: prior.map_or_else(|| temporal.map_or(0, |t| t.previous), |h| h.token),
        };
        let payload = Reconstruction {
            frame: data,
            history: prior
                .map(|h| raw(&h.colour.texture))
                .transpose()?
                .unwrap_or_default(),
            prior_depth: prior
                .map(|h| raw(&h.depth.texture))
                .transpose()?
                .unwrap_or_default(),
            prior_offset: prior.map_or([0.; 2], |h| h.offset),
        };
        let has_previous = payload.frame.previous != 0;
        let code = if let Some((camera, g)) = input.guides {
            let frame = Guided {
                real: payload,
                guides: [
                    raw(&g[0].texture)?,
                    raw(&g[1].texture)?,
                    raw(&g[2].texture)?,
                    raw(&g[3].texture)?,
                ],
                camera: *camera,
            };
            if let Some(middle) = intermediate {
                let pair = GuidedPair {
                    guided: frame,
                    intermediate: raw(&middle.texture)?,
                };
                emit(effect, pair, mask)
            } else {
                emit(effect, frame, mask)
            }
        } else if let Some(middle) = intermediate {
            let pair = Pair {
                real: payload,
                intermediate: raw(&middle.texture)?,
            };
            emit(effect, pair, mask)
        } else {
            emit(effect, payload, mask)
        };
        let paired = code == 2 && intermediate.is_some() && has_previous;
        let accepted = code == 1 || paired;
        if let Err(e) = unsafe { slot.list.Close() } {
            self.slots[self.next] = None;
            if accepted {
                return Err(format!("Invalid native command list: {e}"));
            }
            return Ok(false);
        }
        if !accepted {
            return Ok(false);
        }
        let list = slot
            .list
            .cast::<ID3D12CommandList>()
            .map_err(|e| e.to_string())?;
        slot.planes.extend([
            colour.clone(),
            depth.texture.clone(),
            output.texture.clone(),
        ]);
        if let Some(m) = motion {
            slot.planes.push(m.texture.clone());
        }
        if let Some(m) = intermediate {
            slot.planes.push(m.texture.clone());
        }
        if let Some(m) = input.mask {
            slot.planes.push(m.texture.clone());
        }
        if let Some((_, g)) = input.guides {
            slot.planes.extend(g.iter().map(|t| t.texture.clone()));
        }
        if let Some(h) = prior {
            slot.planes
                .extend([h.colour.texture.clone(), h.depth.texture.clone()]);
        }
        unsafe {
            self.queue.ExecuteCommandLists(&[Some(list)]);
            self.queue
                .Signal(&self.fence, self.last + 1)
                .map_err(|e| e.to_string())?;
        }
        self.last += 1;
        slot.complete = self.last;
        self.next = (self.next + 1) % SLOTS;
        if paired {
            effect.status = 5;
        }
        Ok(true)
    }
}
impl Drop for NativePass {
    fn drop(&mut self) {
        let _ = self.drain();
    }
}
