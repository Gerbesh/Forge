//! An external presenter owns its flip chain. Never export wgpu's own
//! backbuffer or expose its command encoder to third-party middleware.
use super::*;
use windows::{
    Win32::{Foundation::HANDLE, Graphics::Direct3D12::*},
    core::Interface,
};

#[repr(C)]
pub struct FrameData {
    size: u32,
    version: u32,
    width: u32,
    height: u32,
    x: u32,
    y: u32,
    viewport_width: u32,
    viewport_height: u32,
    device: *mut c_void,
    queue: *mut c_void,
    resources: [*mut c_void; 5],
}
type Presenter = unsafe extern "C" fn(*mut c_void, *const FrameData) -> i32;

pub(super) enum Ui {
    None,
    Hud,
    Front,
    Planes,
}

pub(super) struct Display {
    device: ID3D12Device,
    queue: ID3D12CommandQueue,
    fence: ID3D12Fence,
    pipeline: RenderPipeline,
    targets: [Image; 5],
    hud: Image,
    params: Buffer,
    last: u64,
}

impl Drop for Display {
    fn drop(&mut self) {
        // wgpu cannot see external reads after its last submission.
        unsafe {
            if self.queue.Signal(&self.fence, 1).is_ok() {
                let _ = self.fence.SetEventOnCompletion(1, HANDLE::default());
            }
        }
    }
}

impl Display {
    fn new(device: &Device, w: u32, h: u32) -> Result<Self, String> {
        let (native, queue) = unsafe {
            device.as_hal::<hal::api::Dx12, _, _>(|dev| {
                dev.map(|d| (d.raw_device().clone(), d.raw_queue().clone()))
            })
        }
        .ok_or("DX12 device unavailable")?;
        let fence =
            unsafe { native.CreateFence(0, D3D12_FENCE_FLAG_NONE) }.map_err(|e| e.to_string())?;
        use TextureFormat::{R32Float, Rg16Float, Rgba8Unorm};
        let formats = [Rgba8Unorm, Rgba8Unorm, R32Float, Rg16Float, Rgba8Unorm];
        let shader = device.create_shader_module(include_wgsl!("dx12_display.wgsl"));
        Ok(Self {
            device: native,
            queue,
            fence,
            pipeline: pipeline(device, &shader, "vertex", Some("resolve"), &formats, None),
            targets: formats.map(|f| {
                Image::new(
                    device,
                    "DX12 display",
                    w,
                    h,
                    f,
                    TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_SRC,
                )
            }),
            hud: Image::new(
                device,
                "Display UI",
                w,
                h,
                BGRA,
                TextureUsages::COPY_DST | TextureUsages::TEXTURE_BINDING,
            ),
            params: buffer(
                device,
                "Display viewport",
                32,
                BufferUsages::COPY_DST | BufferUsages::UNIFORM,
            ),
            last: 0,
        })
    }
}

/// # Safety
/// overlay must be null or contain width*height*4 premultiplied bytes.
/// The trusted presenter must follow forge_renderer.h's queue contract.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_display_dx12(
    token: u64,
    overlay: *const u8,
    width: u32,
    height: u32,
    display: Option<Presenter>,
    context: *mut c_void,
) -> i32 {
    call(|gpu| {
        let present = display.ok_or("Missing external presenter")?;
        if gpu.submitted
            || token == 0
            || token != gpu.motion_token
            || gpu.flags & super::super::DIRECT == 0
        {
            return Err("Missing matching tracked presentation".into());
        }
        let screen = gpu.screen.as_mut().ok_or("Missing screen")?;
        let src = &screen.display().texture;
        if screen.swap.is_some() || (width, height) != (src.width(), src.height()) {
            return Err("Expected an offscreen resolve at display size".into());
        }
        if screen
            .display_pass
            .as_ref()
            .is_none_or(|d| (d.hud.texture.width(), d.hud.texture.height()) != (width, height))
        {
            screen.display_pass = Some(Display::new(&gpu.device, width, height)?);
        }
        // Split the borrows of scene color and presentation scratch.
        let scene = screen.canvas.as_ref().map_or(&screen.result, |c| &c.image);
        let history = gpu.motion.as_mut().ok_or("Missing motion")?;
        let (motion, depth) = if screen.display_tracked {
            let (m, d) = screen
                .plane_motion
                .as_ref()
                .ok_or("Missing tracked display planes")?;
            (m, d)
        } else {
            (
                &history.image,
                &gpu.surface.as_ref().ok_or("Missing depth")?.depth,
            )
        };
        let ui = match screen.display_ui {
            Ui::None => None,
            Ui::Hud => Some(&screen.hud_image),
            Ui::Front => Some(&screen.effect.as_ref().unwrap().front),
            Ui::Planes => screen.ui_layer.as_ref(),
        };
        let d = screen.display_pass.as_mut().unwrap();
        if d.last == token {
            return Err("Display token already presented".into());
        }
        let (x, y) = screen.canvas.as_ref().map_or((0, 0), |c| c.origin);
        let viewport_width = screen.result.texture.width();
        let viewport_height = screen.result.texture.height();
        if !overlay.is_null() {
            upload(&gpu.queue, &d.hud, unsafe {
                std::slice::from_raw_parts(overlay, (width * height * 4) as usize)
            });
        }
        let jitter = [screen.offset[2] * 0.5, screen.offset[3] * -0.5];
        let values = [
            x as f32,
            y as f32,
            viewport_width as f32,
            viewport_height as f32,
            jitter[0] - history.display_jitter[0],
            jitter[1] - history.display_jitter[1],
            u8::from(!overlay.is_null()) as f32,
            u8::from(ui.is_some()) as f32,
        ];
        gpu.queue
            .write_buffer(&d.params, 0, bytemuck::cast_slice(&values));
        use BindingResource::TextureView as View;
        let group = bind(
            &gpu.device,
            &d.pipeline,
            &[
                View(&scene.view),
                View(&depth.view),
                View(&motion.view),
                View(&d.hud.view),
                d.params.as_entire_binding(),
                View(&ui.unwrap_or(&d.hud).view),
            ],
        );
        let mut encoder = gpu.device.create_command_encoder(&Default::default());
        {
            let attachments = d
                .targets
                .each_ref()
                .map(|img| img.attachment(Color::TRANSPARENT));
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("DX12 external display"),
                color_attachments: &attachments,
                depth_stencil_attachment: None,
                timestamp_writes: None,
                occlusion_query_set: None,
            });
            pass.set_pipeline(&d.pipeline);
            pass.set_bind_group(0, &group, &[]);
            pass.draw(0..3, 0..1);
        }
        gpu.queue.submit([encoder.finish()]);
        let mut resources = [std::ptr::null_mut(); 5];
        for (resource, target) in resources.iter_mut().zip(&d.targets) {
            *resource = dx12::raw(&target.texture)?;
        }
        let frame = FrameData {
            size: std::mem::size_of::<FrameData>() as u32,
            version: 1,
            width,
            height,
            x,
            y,
            viewport_width,
            viewport_height,
            device: d.device.as_raw(),
            queue: d.queue.as_raw(),
            resources,
        };
        if unsafe { present(context, &frame) } != 0 {
            return Err("External DX12 presentation failed".into());
        }
        history.display_jitter = jitter;
        d.last = token;
        Ok(())
    })
}

fn shown(gpu: &Gpu, token: u64) -> Result<&Display, String> {
    gpu.screen
        .as_ref()
        .and_then(|s| s.display_pass.as_ref())
        .filter(|d| !gpu.submitted && token != 0 && token == gpu.motion_token && token == d.last)
        .ok_or_else(|| "Missing matching display frame".into())
}

/// # Safety
/// Provide non-overlapping writable width * height * 4 byte buffers.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_display_geometry(
    token: u64,
    depth: *mut f32,
    flow: *mut u16,
    width: u32,
    height: u32,
) -> i32 {
    call(|gpu| {
        let d = shown(gpu, token)?;
        if depth.is_null() || flow.is_null() {
            return Err("Missing display geometry buffer".into());
        }
        unsafe {
            gpu.download(&d.targets[2], depth.cast(), width, height, 4)?;
            gpu.download(&d.targets[3], flow.cast(), width, height, 4)
        }
    })
}

/// # Safety
/// The two RGBA8 output planes must be writable, full size and disjoint.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_display_layers(
    token: u64,
    hudless: *mut u8,
    ui: *mut u8,
    width: u32,
    height: u32,
) -> i32 {
    call(|gpu| {
        let d = shown(gpu, token)?;
        if hudless.is_null() || ui.is_null() {
            return Err("Missing display layer output".into());
        }
        unsafe {
            gpu.download(&d.targets[1], hudless, width, height, 4)?;
            gpu.download(&d.targets[4], ui, width, height, 4)
        }
    })
}

/// # Safety
/// rgba must be writable for width * height * 4 bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_display_capture(
    token: u64,
    rgba: *mut u8,
    width: u32,
    height: u32,
) -> i32 {
    call(|gpu| {
        let d = shown(gpu, token)?;
        unsafe { gpu.download(&d.targets[0], rgba, width, height, 4) }
    })
}
