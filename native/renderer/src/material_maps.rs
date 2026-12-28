//! Device-wide texture array for repeating materials in the composite shader.
//! Each layer is independently replaceable and filtered without atlas gutters.
use super::*;
use std::panic::{AssertUnwindSafe, catch_unwind};

pub(super) fn allocate(device: &Device, edge: u32, count: u32) -> Image {
    let texture = device.create_texture(&TextureDescriptor {
        label: Some("Material layers"),
        size: Extent3d {
            width: edge,
            height: edge,
            depth_or_array_layers: count,
        },
        mip_level_count: edge.ilog2() + 1,
        sample_count: 1,
        dimension: TextureDimension::D2,
        format: TextureFormat::Rgba8Unorm,
        usage: TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_DST,
        view_formats: &[],
    });
    let view = texture.create_view(&TextureViewDescriptor {
        dimension: Some(TextureViewDimension::D2Array),
        ..Default::default()
    });
    Image { texture, view }
}

impl Gpu {
    fn set_layer(
        &mut self,
        edge: u32,
        count: u32,
        index: u32,
        pixels: &[u8],
    ) -> Result<(), String> {
        let size = self.material_maps.texture.size();
        if size.width != edge || size.depth_or_array_layers != count {
            if self.submitted {
                return Err("Cannot resize material array between submit and present".into());
            }
            self.material_maps = allocate(&self.device, edge, count);
            self.surface = None;
            self.small_surface = None;
        }
        self.retained.invalidate();
        // Generate only the updated layer. Averaging the four linear channels
        // independently also supports masks and packed material parameters.
        let mut data = pixels.to_vec();
        let mut side = edge;
        for level in 0..=edge.ilog2() {
            self.queue.write_texture(
                TexelCopyTextureInfo {
                    origin: Origin3d {
                        x: 0,
                        y: 0,
                        z: index,
                    },
                    mip_level: level,
                    ..self.material_maps.texture.as_image_copy()
                },
                &data,
                TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(side * 4),
                    rows_per_image: None,
                },
                Extent3d {
                    width: side,
                    height: side,
                    depth_or_array_layers: 1,
                },
            );
            let row = side as usize * 4;
            side /= 2;
            for y in 0..side as usize {
                for x in 0..side as usize {
                    for c in 0..4 {
                        let k = 2 * y * row + 8 * x + c;
                        let sum = data[k] as u16
                            + data[k + 4] as u16
                            + data[k + row] as u16
                            + data[k + row + 4] as u16;
                        data[(y * side as usize + x) * 4 + c] = ((sum + 2) / 4) as u8;
                    }
                }
            }
            data.truncate((side * side * 4) as usize);
        }
        Ok(())
    }
}

/// # Safety
/// The caller must provide length readable bytes for the duration of this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_set_material_layer(
    edge: u32,
    count: u32,
    index: u32,
    rgba: *const u8,
    length: u32,
) -> i32 {
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<(), String> {
        if !edge.is_power_of_two()
            || edge > 1024
            || count > 256
            || index >= count
            || edge * edge * count > 16 * 1024 * 1024
            || length != edge * edge * 4
            || rgba.is_null()
        {
            return Err("Invalid material layer dimensions, index or byte count".into());
        }
        let bytes = unsafe { std::slice::from_raw_parts(rgba, length as usize) };
        let mut slot = crate::GPU.lock().unwrap_or_else(|e| e.into_inner());
        slot.as_mut()
            .ok_or("Prepare the renderer before uploading materials")?
            .set_layer(edge, count, index, bytes)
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
            crate::ERROR.set(crate::message("Material layer upload failed"));
            2
        }
    }
}
