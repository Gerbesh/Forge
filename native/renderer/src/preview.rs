use super::window::call;
use super::*;

pub(in crate::gpu) struct Preview {
    w: u32,
    h: u32,
    pitch: u32,
    data: Buffer,
    completion: mpsc::Receiver<Result<(), BufferAsyncError>>,
}

pub(in crate::gpu) fn make_pipeline(device: &Device) -> RenderPipeline {
    let module = device.create_shader_module(include_wgsl!("preview.wgsl"));
    pipeline(
        device,
        &module,
        "vertex",
        Some("preview"),
        &[TextureFormat::Rgba8Unorm],
        false,
    )
}

/// Queue an asynchronous reduced RGBA snapshot of the last presented frame.
/// A new request supersedes an uncollected one. Detached windows may still
/// complete a queued snapshot, as the buffer belongs to the device.
#[unsafe(no_mangle)]
pub extern "C" fn forge_renderer_queue_preview(w: u32, h: u32) -> i32 {
    call(|g| {
        let screen = g.screen.as_ref().ok_or("No presented frame")?;
        if w == 0
            || h == 0
            || w > screen.result.texture.width()
            || h > screen.result.texture.height()
        {
            return Err("Invalid preview dimensions".into());
        }
        let target = Image::new(
            &g.device,
            "Reduced frame",
            w,
            h,
            TextureFormat::Rgba8Unorm,
            TextureUsages::COPY_SRC,
        );
        let pitch = (w * 4).next_multiple_of(256);
        let data = buffer(
            &g.device,
            "Preview readback",
            u64::from(pitch) * u64::from(h),
            BufferUsages::COPY_DST | BufferUsages::MAP_READ,
        );
        let mut encoder = g.device.create_command_encoder(&Default::default());
        let group = bind(
            &g.device,
            &g.preview_pipeline,
            &[
                BindingResource::TextureView(&screen.result.view),
                BindingResource::Sampler(&g.surface.as_ref().ok_or("Missing sampler")?.filter),
            ],
        );
        {
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("Preview"),
                color_attachments: &[target.attachment(Color::BLACK)],
                depth_stencil_attachment: None,
                timestamp_writes: None,
                occlusion_query_set: None,
            });
            pass.set_pipeline(&g.preview_pipeline);
            pass.set_bind_group(0, &group, &[]);
            pass.draw(0..3, 0..1);
        }
        encoder.copy_texture_to_buffer(
            target.texture.as_image_copy(),
            TexelCopyBufferInfo {
                buffer: &data,
                layout: TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(pitch),
                    rows_per_image: None,
                },
            },
            target.texture.size(),
        );
        g.queue.submit([encoder.finish()]);
        let (tx, completion) = mpsc::channel();
        data.slice(..).map_async(MapMode::Read, move |r| {
            let _ = tx.send(r);
        });
        g.preview = Some(Preview {
            w,
            h,
            pitch,
            data,
            completion,
        });
        Ok(())
    })
}

/// # Safety
/// Caller supplies a valid ready flag and w*h*4 writable bytes in rgba.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_poll_preview(
    rgba: *mut u8,
    w: u32,
    h: u32,
    ready: *mut u32,
) -> i32 {
    call(|g| {
        let preview = g.preview.as_ref().ok_or("No pending preview")?;
        if rgba.is_null() || ready.is_null() || w != preview.w || h != preview.h {
            return Err("Preview destination does not match request".into());
        }
        unsafe { *ready = 0 };
        let _ = g.device.poll(Maintain::Poll);
        match preview.completion.try_recv() {
            Err(mpsc::TryRecvError::Empty) => return Ok(()),
            Ok(Ok(())) => (),
            _ => {
                g.preview = None;
                return Err("Preview mapping failed".into());
            }
        }
        let preview = g.preview.take().unwrap();
        let bytes = preview.data.slice(..).get_mapped_range();
        let row = (w * 4) as usize;
        for (i, pixels) in bytes.chunks_exact(preview.pitch as usize).enumerate() {
            unsafe {
                std::ptr::copy_nonoverlapping(pixels.as_ptr(), rgba.add(i * row), row);
            }
        }
        drop(bytes);
        preview.data.unmap();
        unsafe { *ready = 1 };
        Ok(())
    })
}
