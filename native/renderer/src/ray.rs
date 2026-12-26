//! Optional inline shadow rays. The base shader never requires ray capabilities.
//! Keep immutable geometry resident, including casters outside the camera frustum.
use super::*;
use crate::graph::{NO_DIRECTIONAL_SHADOWS, RAY_POINTS, RAYS, SHADOW_FLAGS};

pub(super) const FEATURES: Features = Features::EXPERIMENTAL_RAY_QUERY
    .union(Features::EXPERIMENTAL_RAY_TRACING_ACCELERATION_STRUCTURE);

// wgpu-hal 24 checks DXR tier == 1.1. Newer drivers can return 1.2.
// Only recover that specific case, with DXC/SM 6.6 confirmed by HAL and an
// independent driver query on the exact DXGI adapter selected by wgpu.
#[cfg(windows)]
pub(super) fn dxr_adapter(instance: &Instance, selected: &Adapter) -> Option<Adapter> {
    use wgpu::hal::{Instance as _, api::Dx12};
    use windows::Win32::Graphics::{Direct3D::D3D_FEATURE_LEVEL_11_0, Direct3D12::*};

    let info = selected.get_info();
    if info.backend != Backend::Dx12
        || selected.features().contains(FEATURES)
        || !selected.features().contains(Features::TEXTURE_INT64_ATOMIC)
    {
        return None;
    }
    // SAFETY: all DXGI and D3D12 handles stay borrowed or COM-owned. Only
    // re-import an adapter enumerated from this very instance. Never infer
    // support from vendor name, driver version or a different device.
    unsafe {
        let luid = selected
            .as_hal::<Dx12, _, _>(|a| Some(a?.raw_adapter().GetDesc1().ok()?.AdapterLuid))?;
        let mut candidate = instance
            .as_hal::<Dx12>()?
            .enumerate_adapters(None)
            .into_iter()
            .find(|a| {
                a.info == info
                    && a.adapter
                        .raw_adapter()
                        .GetDesc1()
                        .is_ok_and(|desc| desc.AdapterLuid == luid)
            })?;
        let mut device: Option<ID3D12Device> = None;
        D3D12CreateDevice(
            &**candidate.adapter.raw_adapter(),
            D3D_FEATURE_LEVEL_11_0,
            &mut device,
        )
        .ok()?;
        let mut caps = D3D12_FEATURE_DATA_D3D12_OPTIONS5::default();
        device?
            .CheckFeatureSupport(
                D3D12_FEATURE_D3D12_OPTIONS5,
                (&raw mut caps).cast(),
                size_of_val(&caps) as u32,
            )
            .ok()?;
        // windows 0.58 predates D3D12_RAYTRACING_TIER_1_2.
        if caps.RaytracingTier.0 != 12 {
            return None;
        }
        candidate.features |= FEATURES;
        Some(instance.create_adapter_from_hal::<Dx12>(candidate))
    }
}

const STRIDE: usize = size_of::<crate::Vertex>();
const TRIANGLE: usize = STRIDE * 3;

pub(super) struct Input<'a> {
    pub fixed: &'a [u8],
    pub ranges: &'a [[u32; 2]],
    pub revision: u64,
    pub streamed: &'a [u8],
    pub transforms: &'a [u8],
}

struct Mesh {
    desc: BlasTriangleGeometrySizeDescriptor,
    buffer: Buffer,
    indices: Buffer,
    blas: Blas,
}

impl Mesh {
    fn upload(
        slot: &mut Option<Self>,
        device: &Device,
        queue: &Queue,
        points: &[[f32; 3]],
        immutable: bool,
    ) {
        if points.is_empty() {
            *slot = None;
            return;
        }
        let count = points.len() as u32;
        let bytes = bytemuck::cast_slice(points);
        if slot.as_ref().is_none_or(|m| m.desc.vertex_count != count) {
            let desc = BlasTriangleGeometrySizeDescriptor {
                vertex_format: VertexFormat::Float32x3,
                vertex_count: count,
                index_format: Some(IndexFormat::Uint32),
                index_count: Some(count),
                flags: AccelerationStructureGeometryFlags::OPAQUE,
            };
            let blas = device.create_blas(
                &CreateBlasDescriptor {
                    label: Some("opaque casters"),
                    flags: if immutable {
                        AccelerationStructureFlags::PREFER_FAST_TRACE
                    } else {
                        AccelerationStructureFlags::PREFER_FAST_BUILD
                    },
                    update_mode: AccelerationStructureUpdateMode::Build,
                },
                BlasGeometrySizeDescriptors::Triangles {
                    descriptors: vec![desc.clone()],
                },
            );
            // Explicit indices are required for an exact primitive count on
            // wgpu-hal 24 Vulkan. Its unindexed path counts vertices as triangles.
            let indices = buffer(
                device,
                "caster indices",
                u64::from(count) * 4,
                BufferUsages::BLAS_INPUT | BufferUsages::COPY_DST,
            );
            let order: Vec<_> = (0..count).collect();
            queue.write_buffer(&indices, 0, bytemuck::cast_slice(&order));
            let buffer = buffer(
                device,
                "caster positions",
                bytes.len() as u64,
                BufferUsages::BLAS_INPUT | BufferUsages::COPY_DST,
            );
            *slot = Some(Self {
                desc,
                buffer,
                indices,
                blas,
            });
        }
        queue.write_buffer(&slot.as_ref().unwrap().buffer, 0, bytes);
    }

    fn build(&self) -> BlasBuildEntry<'_> {
        BlasBuildEntry {
            blas: &self.blas,
            geometry: BlasGeometries::TriangleGeometries(vec![BlasTriangleGeometry {
                size: &self.desc,
                vertex_buffer: &self.buffer,
                first_vertex: 0,
                vertex_stride: 12,
                index_buffer: Some(&self.indices),
                first_index: Some(0),
                transform_buffer: None,
                transform_buffer_offset: None,
            }]),
        }
    }
}

fn vertex_id(v: &[u8]) -> u32 {
    bytemuck::pod_read_unaligned(&v[36..40])
}

fn palette(v: &[u8], count: usize) -> Option<usize> {
    let index = vertex_id(v).wrapping_sub(0x20000000) as usize;
    (index < count).then_some(index)
}

// Mirror apply_transform and shadow in scene.wgsl. The C ABI allows unaligned input.
// NoCast is evaluated on the resolved ID. Invisible shadow-only geometry stays.
fn append(points: &mut Vec<[f32; 3]>, tri: &[u8], transforms: &[u8], flags: bool) {
    let model = |v: &[u8]| palette(v, transforms.len() / 80).map(|i| &transforms[i * 80..][..80]);
    if flags
        && model(tri).map_or_else(
            || vertex_id(tri),
            |m| bytemuck::pod_read_unaligned(&m[76..]),
        ) & 0x40000000
            != 0
    {
        return;
    }
    for v in tri.as_chunks::<STRIDE>().0 {
        let p: [f32; 3] = bytemuck::pod_read_unaligned(&v[..12]);
        points.push(if let Some(m) = model(v) {
            let matrix = Mat4::from_cols_array(&bytemuck::pod_read_unaligned(&m[..64]));
            matrix.transform_point3(Vec3::from_array(p)).to_array()
        } else {
            p
        });
    }
}

#[derive(Default)]
struct Casters {
    meshes: [Option<Mesh>; 2],
    key: (u64, usize, usize, bool),
    ranges: Vec<[u32; 2]>,
    moving: Vec<usize>,
    points: Vec<[f32; 3]>,
    dirty: [bool; 2],
    placement: [f32; 4],
}

impl Casters {
    fn fixed(&mut self, data: &Input<'_>, flags: bool) {
        self.moving.clear();
        self.points.clear();
        let count = data.transforms.len() / 80;
        let mut add = |start: usize, len: usize| {
            for offset in (start..start + len).step_by(TRIANGLE) {
                let t = &data.fixed[offset..][..TRIANGLE];
                if count != 0
                    && t.as_chunks::<STRIDE>()
                        .0
                        .iter()
                        .any(|v| palette(v, count).is_some())
                {
                    self.moving.push(offset);
                } else {
                    append(&mut self.points, t, &[], flags);
                }
            }
        };
        if data.ranges.is_empty() {
            add(0, data.fixed.len());
        } else {
            for &[first, len] in data.ranges {
                add(first as usize * STRIDE, len as usize * STRIDE);
            }
        }
    }

    fn upload(&mut self, gpu: &Gpu, data: Input<'_>) -> bool {
        let flags = gpu.flags & SHADOW_FLAGS != 0;
        let key = (
            data.revision,
            data.fixed.len(),
            data.transforms.len(),
            flags,
        );
        if key != self.key
            || self.ranges != data.ranges
            || (data.revision == 0 && !data.fixed.is_empty())
        {
            self.fixed(&data, flags);
            Mesh::upload(
                &mut self.meshes[0],
                &gpu.device,
                &gpu.queue,
                &self.points,
                data.revision != 0,
            );
            self.key = key;
            self.ranges.clear();
            self.ranges.extend_from_slice(data.ranges);
            self.dirty[0] = true;
        }

        self.points.clear();
        for &offset in &self.moving {
            append(
                &mut self.points,
                &data.fixed[offset..][..TRIANGLE],
                data.transforms,
                flags,
            );
        }
        for tri in data.streamed.as_chunks::<TRIANGLE>().0 {
            append(&mut self.points, tri, data.transforms, flags);
        }
        if self.meshes[1].is_some() || !self.points.is_empty() {
            Mesh::upload(
                &mut self.meshes[1],
                &gpu.device,
                &gpu.queue,
                &self.points,
                false,
            );
            self.dirty[1] = true;
        }
        self.meshes.iter().any(Option::is_some)
    }

    fn encode(&mut self, encoder: &mut CommandEncoder, top: &mut TlasPackage, placement: [f32; 4]) {
        if !self.dirty.contains(&true) && self.placement == placement {
            return;
        }
        let [x, y, z, s] = placement;
        // Row-major 3x4 world -> render-local. A camera rebase only changes the TLAS.
        let local = [s, 0., 0., -x * s, 0., s, 0., -y * s, 0., 0., s, -z * s];
        let mut builds = Vec::with_capacity(2);
        for (i, mesh) in self.meshes.iter().enumerate() {
            top[i] = mesh.as_ref().map(|m| {
                if self.dirty[i] {
                    builds.push(m.build());
                }
                TlasInstance::new(&m.blas, local, 0, 255)
            });
        }
        encoder.build_acceleration_structures(&builds, [top as &TlasPackage]);
        self.placement = placement;
        self.dirty = [false; 2];
    }
}

pub(super) struct Shadows {
    lighting: RenderPipeline,
    capture: RenderPipeline,
    casters: Casters,
    top: TlasPackage,
}

impl Shadows {
    pub(super) fn new(device: &Device) -> Result<Self, String> {
        let mut code = include_str!("scene.wgsl")
            .replace("fn light_visibility(", "fn raster_visibility(")
            .replace(
                "// FORGE_POINT_SHADOW",
                "weight *= point_visibility(p.world, n, delta, d2, cosine * radiance.w);",
            );
        code.push_str(include_str!("ray_shadow.wgsl"));
        device.push_error_scope(ErrorFilter::Validation);
        let shader = device.create_shader_module(ShaderModuleDescriptor {
            label: Some("inline shadow queries"),
            source: ShaderSource::Wgsl(code.into()),
        });
        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(format!("ray_shadow.wgsl: {e}"));
        }
        device.push_error_scope(ErrorFilter::Validation);
        let lighting = pipeline(
            device,
            &shader,
            "screen",
            Some("resolve_light"),
            &[COLOR, NORMAL],
            None,
        );
        let capture = pipeline(
            device,
            &shader,
            "screen",
            Some("capture_light"),
            &[COLOR, NORMAL, COLOR],
            None,
        );
        let top = TlasPackage::new(device.create_tlas(&CreateTlasDescriptor {
            label: Some("opaque shadow instances"),
            max_instances: 2,
            flags: AccelerationStructureFlags::PREFER_FAST_BUILD,
            update_mode: AccelerationStructureUpdateMode::Build,
        }));
        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(format!("ray lighting: {e}"));
        }
        Ok(Self {
            lighting,
            capture,
            casters: Casters::default(),
            top,
        })
    }

    pub fn encode(&mut self, encoder: &mut CommandEncoder, placement: [f32; 4]) {
        self.casters.encode(encoder, &mut self.top, placement);
    }

    pub fn lighting(&self, gpu: &Gpu, s: &Surface, capture: bool) -> Pass {
        let g = s.gbuffer.as_ref().unwrap();
        let pipeline = if capture {
            &self.capture
        } else {
            &self.lighting
        };
        let entries = [
            (0, gpu.uniform.as_entire_binding()),
            (2, BindingResource::TextureView(&gpu.shadow_map.view)),
            (3, BindingResource::Sampler(&gpu.comparison)),
            (4, BindingResource::TextureView(&g.base.view)),
            (5, BindingResource::TextureView(&g.normal.view)),
            (6, BindingResource::TextureView(&s.depth.view)),
            (7, self.top.as_binding()),
        ]
        .map(|(binding, resource)| BindGroupEntry { binding, resource });
        let group = gpu.device.create_bind_group(&BindGroupDescriptor {
            label: Some("ray lighting"),
            layout: &pipeline.get_bind_group_layout(0),
            entries: &entries,
        });
        Pass {
            pipeline: pipeline.clone(),
            group,
        }
    }
}

impl Gpu {
    pub fn ray_status(&self) -> u32 {
        u32::from(self.device.features().contains(FEATURES)) | self.active_rays
    }

    pub(super) fn prepare_rays(
        &mut self,
        has_lamps: bool,
        data: Input<'_>,
    ) -> Result<bool, String> {
        self.active_rays = 0;
        let mut requested = self.flags & (RAYS | RAY_POINTS);
        if self.flags & NO_DIRECTIONAL_SHADOWS != 0 {
            requested &= !RAYS;
        }
        if !has_lamps {
            requested &= !RAY_POINTS;
        }
        if requested == 0 || !self.device.features().contains(FEATURES) {
            return Ok(false);
        }
        let mut state = match self.rays.take() {
            Some(s) => s,
            None => Shadows::new(&self.device)?,
        };
        if state.casters.upload(self, data) {
            self.active_rays = requested;
        }
        self.rays = Some(state);
        Ok(self.active_rays != 0)
    }
}
