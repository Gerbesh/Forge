//! A trusted recorder borrows a dedicated open command list, never wgpu's
//! encoder. All three submissions run on the SAME direct queue. No raw
//! resource handle or plugin pointer is cached outside a recording call.
use super::*;
use windows::{
    Win32::{Foundation::HANDLE, Graphics::Direct3D12::*},
    core::Interface,
};
const SLOTS: usize = 4;
const FORMAT: TextureFormat = TextureFormat::Rgba8Unorm;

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
    last: u64,
    next: usize,
    slots: [Option<Slot>; SLOTS],
    prepare: RenderPipeline,
    output: Option<Image>,
}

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

fn raw(texture: &Texture) -> Result<*mut c_void, String> {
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
        let shader = device.create_shader_module(include_wgsl!("dx12_prepare.wgsl"));
        Ok(Self {
            device: native,
            queue,
            fence,
            last: 0,
            next: 0,
            slots: std::array::from_fn(|_| None),
            prepare: pipeline(device, &shader, "vertex", Some("prepare"), &[FORMAT], None),
            output: None,
        })
    }

    pub(super) fn available(&self) -> bool {
        self.slots[self.next]
            .as_ref()
            .is_none_or(|s| unsafe { self.fence.GetCompletedValue() } >= s.complete)
    }

    // Only explicit unload or renderer teardown can wait on the CPU.
    pub(super) fn drain(&mut self) -> Result<(), String> {
        if self.last != 0 && unsafe { self.fence.GetCompletedValue() } < self.last {
            unsafe {
                self.fence
                    .SetEventOnCompletion(self.last, HANDLE::default())
            }
            .map_err(|e| e.to_string())?;
        }
        for slot in &mut self.slots {
            *slot = None;
        }
        self.output = None;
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

    pub(super) fn run(
        &mut self,
        input: Inputs<'_>,
        effect: &mut NativeEffect,
    ) -> Result<Option<&TextureView>, String> {
        let Inputs {
            device,
            queue,
            encoder,
            colour,
            view,
            depth,
            motion,
            dst,
            reversed,
            temporal,
            token,
            start,
        } = input;
        self.begin().map_err(|e| e.to_string())?;
        let slot = self.slots[self.next].as_mut().unwrap();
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
        let data = Payload {
            size: size_of::<Payload>() as u32,
            version: 1,
            slot: self.next as u32,
            flags: u32::from(temporal.is_some()) | (u32::from(reversed) << 1),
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
            previous: temporal.map_or(0, |t| t.previous),
        };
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
                label: Some("DX12 external resource handoff"),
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
        let accepted =
            unsafe { effect.record.unwrap()(effect.context, (&data as *const Payload).cast()) }
                == 1;
        if let Err(e) = unsafe { slot.list.Close() } {
            self.slots[self.next] = None;
            effect.status = 3;
            if accepted {
                return Err(format!("Invalid native command list: {e}"));
            }
            return Ok(None);
        }
        if !accepted {
            effect.status = 3;
            return Ok(None);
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
        unsafe {
            self.queue.ExecuteCommandLists(&[Some(list)]);
            self.queue
                .Signal(&self.fence, self.last + 1)
                .map_err(|e| e.to_string())?;
        }
        self.last += 1;
        slot.complete = self.last;
        self.next = (self.next + 1) % SLOTS;
        effect.status = 4;
        Ok(Some(&output.view))
    }
}
impl Drop for NativePass {
    fn drop(&mut self) {
        let _ = self.drain();
    }
}
