//! Optional MRT capture. No second camera, scene update, lighting pass or queue submission.
use super::*;

pub(super) struct Pipelines {
    pub forward: [Pass; 2],
    pub lighting: RenderPipeline,
}

impl Pipelines {
    pub fn new(gpu: &Gpu) -> Result<Self, String> {
        let device = &gpu.device;
        device.push_error_scope(ErrorFilter::Validation);
        let forward = [CompareFunction::Less, CompareFunction::Greater].map(|compare| {
            let pipeline = pipeline(
                device,
                &gpu.scene_shader,
                "vertex",
                Some("capture_surface"),
                &[COLOR, ID, NORMAL, COLOR],
                Some(compare),
            );
            let group = bind(
                device,
                &pipeline,
                &[
                    gpu.uniform.as_entire_binding(),
                    gpu.transforms.as_entire_binding(),
                    BindingResource::TextureView(&gpu.shadow_map.view),
                    BindingResource::Sampler(&gpu.comparison),
                ],
            );
            Pass { pipeline, group }
        });
        let lighting = pipeline(
            device,
            &gpu.scene_shader,
            "screen",
            Some("capture_light"),
            &[COLOR, NORMAL, COLOR],
            None,
        );
        if let Some(error) = pollster::block_on(device.pop_error_scope()) {
            return Err(error.to_string());
        }
        Ok(Self { forward, lighting })
    }
}

pub(super) struct Capture {
    pub light: Image,
    pub staging: Buffer,
    pub group: Option<BindGroup>,
}

impl Capture {
    pub fn new(gpu: &Gpu, s: &Surface, deferred: bool) -> Self {
        let size = s.depth.texture.size();
        let light = Image::new(
            &gpu.device,
            "linear light and peak",
            size.width,
            size.height,
            COLOR,
            TextureUsages::COPY_SRC,
        );
        // Keep this separate so even a maximum-size frame fits the per-buffer limit.
        let staging = buffer(
            &gpu.device,
            "diagnostic readback",
            s.plane * 3,
            BufferUsages::COPY_DST | BufferUsages::MAP_READ,
        );
        let group = deferred.then(|| {
            let g = s.gbuffer.as_ref().unwrap();
            deferred::GBuffer::bind_light(
                gpu,
                s,
                &gpu.layers.as_ref().unwrap().lighting,
                &g.base,
                &g.normal,
            )
        });
        Self {
            light,
            staging,
            group,
        }
    }
}

pub(super) fn map(slice: BufferSlice<'_>) -> impl FnOnce() -> Result<(), String> + use<> {
    let (send, recv) = mpsc::sync_channel(1);
    slice.map_async(MapMode::Read, move |r| {
        let _ = send.send(r);
    });
    move || {
        recv.recv()
            .map_err(|e| e.to_string())?
            .map_err(|e| e.to_string())
    }
}

// Each output pointer must cover row * height bytes and not alias mapped GPU memory.
pub(super) unsafe fn copy_rows(pixels: &[u8], pitch: usize, row: usize, out: *mut u8) {
    if row == pitch {
        unsafe { std::ptr::copy_nonoverlapping(pixels.as_ptr(), out, pixels.len()) };
    } else {
        for (y, src) in pixels.chunks_exact(pitch).enumerate() {
            unsafe { std::ptr::copy_nonoverlapping(src.as_ptr(), out.add(row * y), row) };
        }
    }
}
