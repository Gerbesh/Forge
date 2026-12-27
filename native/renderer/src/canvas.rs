//! Place a resolved 3D viewport in a native-size BGRA window. Only the
//! viewport participates in reconstruction. The surrounding UI can persist
//! across frames and updates with the same dirty-row logic as the HUD.
use super::*;

#[repr(C)]
pub struct CanvasFrame {
    width: u32,
    height: u32,
    x: u32,
    y: u32,
    revision: u64,
    bgra: *const u8,
}

pub(super) struct Canvas {
    pub(super) image: Image,
    pub(super) origin: (u32, u32),
    bytes: Vec<u8>,
    revision: u64,
}

impl CanvasFrame {
    pub(super) fn validate(&self, (w, h): (u32, u32)) -> Result<(), String> {
        if self.width > 8192
            || self.height > 8192
            || self.width * self.height > 16_777_216
            || self.width < w
            || self.height < h
            || self.x > self.width - w
            || self.y > self.height - h
            || self.bgra.is_null()
        {
            return Err("Invalid window canvas or viewport".into());
        }
        Ok(())
    }
}

impl Screen {
    pub(super) fn display(&self) -> &Image {
        self.canvas.as_ref().map_or(&self.result, |c| &c.image)
    }

    pub(super) unsafe fn prepare_canvas(
        &mut self,
        device: &Device,
        queue: &Queue,
        frame: Option<&CanvasFrame>,
    ) {
        let Some(f) = frame else {
            if self.canvas.take().is_some() {
                self.swap = None;
            }
            return;
        };
        let size = (f.width, f.height);
        if self
            .canvas
            .as_ref()
            .is_none_or(|c| (c.image.texture.width(), c.image.texture.height()) != size)
        {
            self.swap = None;
            self.canvas = Some(Canvas {
                image: Image::new(
                    device,
                    "Window canvas",
                    f.width,
                    f.height,
                    BGRA,
                    TextureUsages::COPY_SRC
                        | TextureUsages::COPY_DST
                        | TextureUsages::TEXTURE_BINDING,
                ),
                origin: (f.x, f.y),
                bytes: Vec::new(),
                revision: 0,
            });
        }
        let canvas = self.canvas.as_mut().unwrap();
        if canvas.origin != (f.x, f.y) {
            // Moving the viewport exposes old scene pixels. Even an identical
            // background must be uploaded again at those coordinates.
            canvas.bytes.clear();
            canvas.origin = (f.x, f.y);
        }
        if canvas.bytes.is_empty() || f.revision == 0 || canvas.revision != f.revision {
            let bytes =
                unsafe { std::slice::from_raw_parts(f.bgra, (f.width * f.height * 4) as usize) };
            Self::update_ui(queue, &canvas.image, &mut canvas.bytes, bytes);
            canvas.revision = f.revision;
        }
    }

    pub(super) fn composite_canvas(&self, encoder: &mut CommandEncoder) {
        if let Some(c) = &self.canvas {
            encoder.copy_texture_to_texture(
                self.result.texture.as_image_copy(),
                TexelCopyTextureInfo {
                    origin: Origin3d {
                        x: c.origin.0,
                        y: c.origin.1,
                        z: 0,
                    },
                    ..c.image.texture.as_image_copy()
                },
                self.result.texture.size(),
            );
        }
    }
}

/// # Safety
/// Keep the frame, optional effect, temporal inputs and full-size canvas
/// background readable until return. See forge_renderer.h for ownership.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_present_canvas(
    frame: *const Frame,
    source_width: u32,
    source_height: u32,
    temporal: *const temporal::Frame,
    effect: *mut NativeEffect,
    vulkan: u32,
    wait_us: u32,
    canvas: *const CanvasFrame,
) -> i32 {
    if canvas.is_null() || vulkan > 1 {
        return call(|_| Err("Invalid canvas or backend".into()));
    }
    unsafe {
        present_native(
            frame,
            source_width,
            source_height,
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            std::ptr::null(),
            temporal,
            effect,
            if vulkan != 0 {
                Backend::Vulkan
            } else {
                Backend::Dx12
            },
            wait_us,
            canvas.as_ref(),
            None,
            None,
            markers::Clock::default(),
        )
    }
}

/// # Safety
/// Output must hold width * height tightly packed BGRA pixels.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_capture_canvas(
    out: *mut u8,
    width: u32,
    height: u32,
    token: u64,
) -> i32 {
    call(|gpu| {
        if gpu.submitted || token != gpu.motion_token || gpu.flags & super::super::DIRECT == 0 {
            return Err("No matching presentation".into());
        }
        let canvas = gpu
            .screen
            .as_ref()
            .and_then(|s| s.canvas.as_ref())
            .ok_or("Missing window canvas")?;
        unsafe { gpu.download(&canvas.image, out, width, height, 4) }
    })
}

/// # Safety
/// out must be writable and aligned for one u32. Coordinates address the
/// actual jittered source, before reconstruction and overlays.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_presented_id(
    token: u64,
    x: u32,
    y: u32,
    out: *mut u32,
) -> i32 {
    call(|gpu| {
        if out.is_null()
            || !out.is_aligned()
            || gpu.submitted
            || token == 0
            || token != gpu.motion_token
            || gpu.flags & super::super::DIRECT == 0
        {
            return Err("No matching presented scene".into());
        }
        let tex = &gpu.surface.as_ref().ok_or("Missing scene")?.ids.texture;
        if x >= tex.width() || y >= tex.height() {
            return Err("Outside scene".into());
        }
        let screen = gpu.screen.as_mut().ok_or("No presented frame")?;
        let readback = screen.pick.get_or_insert_with(|| {
            buffer(
                &gpu.device,
                "Direct pick",
                4,
                BufferUsages::COPY_DST | BufferUsages::MAP_READ,
            )
        });
        let mut encoder = gpu.device.create_command_encoder(&Default::default());
        encoder.copy_texture_to_buffer(
            TexelCopyTextureInfo {
                origin: Origin3d { x, y, z: 0 },
                ..tex.as_image_copy()
            },
            TexelCopyBufferInfo {
                buffer: readback,
                layout: TexelCopyBufferLayout::default(),
            },
            Extent3d {
                width: 1,
                height: 1,
                depth_or_array_layers: 1,
            },
        );
        let index = gpu.queue.submit([encoder.finish()]);
        let slice = readback.slice(..);
        let pending = layers::map(slice);
        let _ = gpu.device.poll(Maintain::WaitForSubmissionIndex(index));
        pending()?;
        let id = u32::from_ne_bytes(slice.get_mapped_range()[..4].try_into().unwrap());
        readback.unmap();
        unsafe { out.write(id) };
        Ok(())
    })
}
