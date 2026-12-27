//! Optional inline shadows and reflections. The base shader never requires ray capabilities.
//! Keep immutable geometry resident, including casters outside the camera frustum.
#[path = "ray/materials.rs"]
mod materials;
#[path = "ray/selection.rs"]
mod selection;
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
    expansion: Option<materials::Dispatch>,
}

impl Mesh {
    fn upload(
        slot: &mut Option<Self>,
        device: &Device,
        queue: &Queue,
        batch: &Batch,
        immutable: bool,
    ) {
        let count = batch.count();
        if count == 0 {
            *slot = None;
            return;
        }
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
                u64::from(count) * 12,
                BufferUsages::BLAS_INPUT | BufferUsages::COPY_DST | BufferUsages::STORAGE,
            );
            *slot = Some(Self {
                desc,
                buffer,
                indices,
                blas,
                expansion: None,
            });
        }
        if !batch.points.is_empty() {
            let mesh = slot.as_mut().unwrap();
            mesh.expansion = None;
            queue.write_buffer(&mesh.buffer, 0, bytemuck::cast_slice(&batch.points));
        }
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

// Instances are partitioned by visibility. A non-caster is still visible
// in a mirror, and invisible proxy geometry must never appear in one.
const SHADOW: u8 = 1;
const MIRROR: u8 = 2;
const VISIBLE_CASTER: u8 = 4;
const MASKS: [u8; 3] = [SHADOW | MIRROR | VISIBLE_CASTER, MIRROR, SHADOW];
pub(super) const AMBIENT: u32 = 4;
pub(super) const INDIRECT: u32 = 32; // ray_status bit only
pub(super) const REFLECTIONS: u32 = 2; // ray_status bit, not a draw flag

#[derive(Default)]
struct Batch {
    points: Vec<[f32; 3]>,
    // The first word is the hit buffer offset. Each remaining word
    // addresses a triangle by its first vertex, with bit 31 for streaming.
    sources: Vec<u32>,
}

impl Batch {
    fn count(&self) -> u32 {
        (self.points.len() + self.sources.len().saturating_sub(1) * 3) as u32
    }
}

fn read3(src: &[u8]) -> Vec3 {
    Vec3::from_array(bytemuck::pod_read_unaligned(&src[..12]))
}

fn bin(id: u32, mirrors: bool) -> Option<usize> {
    match id >> 30 {
        0 => Some(0),
        1 if mirrors => Some(1),
        2 => Some(2),
        _ => None,
    }
}

#[derive(Default)]
struct Staging {
    bins: [Batch; 3],
    flags: bool,
    mirrors: bool,
}

impl Staging {
    fn clear(&mut self, flags: bool, mirrors: bool) {
        self.flags = flags;
        self.mirrors = mirrors;
        for bin in &mut self.bins {
            bin.points.clear();
            bin.sources.clear();
        }
    }

    fn append(&mut self, tri: &[u8], transforms: &[u8], source: u32) {
        let model =
            |v: &[u8]| palette(v, transforms.len() / 80).map(|i| &transforms[i * 80..][..80]);
        let id = if self.flags {
            model(tri).map_or_else(
                || vertex_id(tri),
                |m| bytemuck::pod_read_unaligned(&m[76..]),
            )
        } else {
            0
        };
        let Some(bin) = bin(id, self.mirrors) else {
            return;
        };
        let batch = &mut self.bins[bin];
        if self.mirrors && MASKS[bin] & MIRROR != 0 {
            if batch.sources.is_empty() {
                batch.sources.push(0);
            }
            batch.sources.push(source);
            return;
        }
        // Shadow-only queries need no material reads or compute dispatch.
        for v in tri.as_chunks::<STRIDE>().0 {
            let p = read3(v);
            let world = model(v).map_or(p, |m| {
                Mat4::from_cols_array(&bytemuck::pod_read_unaligned(&m[..64])).transform_point3(p)
            });
            batch.points.push(world.to_array());
        }
    }
}

#[derive(Default)]
struct Casters {
    meshes: [[Option<Mesh>; 3]; 2],
    hits: [Option<Buffer>; 2],
    expansion: Option<ComputePipeline>,
    selection: selection::Selection,
    stage: Staging,
    dirty: [bool; 2],
    placement: [f32; 4],
}

impl Casters {
    fn update(&mut self, gpu: &Gpu, bank: usize, immutable: bool) {
        let bins = &mut self.stage.bins;
        for (mesh, bin) in self.meshes[bank].iter_mut().zip(bins.iter()) {
            Mesh::upload(mesh, &gpu.device, &gpu.queue, bin, immutable);
        }
        let storage = &mut self.hits[bank];
        if self.stage.mirrors {
            // Fixed and changing triangles have separate storage. Even an
            // empty bank needs a valid binding when the other one is visible.
            let bytes = bins
                .iter()
                .map(|b| b.sources.len().saturating_sub(1) as u64 * 48)
                .sum::<u64>()
                .max(16);
            if storage.as_ref().is_none_or(|b| b.size() < bytes) {
                *storage = Some(buffer(
                    &gpu.device,
                    "ray hit materials",
                    bytes.next_power_of_two(),
                    BufferUsages::STORAGE | BufferUsages::COPY_DST,
                ));
            }
            let mut offset = 0;
            for (slot, batch) in self.meshes[bank].iter_mut().zip(bins) {
                if !batch.sources.is_empty() {
                    let mesh = slot.as_mut().unwrap();
                    batch.sources[0] = offset;
                    materials::Dispatch::prepare(
                        &mut mesh.expansion,
                        gpu,
                        self.expansion.as_ref().unwrap(),
                        &batch.sources,
                        &mesh.buffer,
                        storage.as_ref().unwrap(),
                    );
                    offset += mesh.desc.vertex_count;
                }
            }
        } else {
            *storage = None;
        }
        self.dirty[bank] = true;
    }

    fn upload(&mut self, gpu: &Gpu, data: Input<'_>, mirrors: bool) -> bool {
        let flags = gpu.flags & SHADOW_FLAGS != 0;
        if self.selection.update(&data, flags, mirrors) {
            self.stage.clear(flags, mirrors);
            self.selection.stage(&mut self.stage, &data, false);
            self.update(gpu, 0, data.revision != 0);
        }
        self.stage.clear(flags, mirrors);
        self.selection.stage(&mut self.stage, &data, true);
        for (i, tri) in data.streamed.as_chunks::<TRIANGLE>().0.iter().enumerate() {
            self.stage
                .append(tri, data.transforms, 0x80000000 | (i as u32 * 3));
        }
        if self.meshes[1].iter().any(Option::is_some)
            || self.stage.bins.iter().any(|bin| bin.count() > 0)
            || self.hits[1].is_some() != mirrors
        {
            self.update(gpu, 1, false);
        }
        self.meshes.iter().flatten().any(Option::is_some)
    }

    fn encode(&mut self, encoder: &mut CommandEncoder, top: &mut TlasPackage, placement: [f32; 4]) {
        if !self.dirty.contains(&true) && self.placement == placement {
            return;
        }
        let [x, y, z, s] = placement;
        let local = [s, 0., 0., -x * s, 0., s, 0., -y * s, 0., 0., s, -z * s];
        if let Some(pipeline) = &self.expansion {
            for mesh in self.meshes.iter_mut().flatten().flatten() {
                if let Some(dispatch) = &mut mesh.expansion {
                    dispatch.encode(pipeline, encoder, mesh.desc.vertex_count);
                }
            }
        }
        let mut builds = Vec::with_capacity(6);
        for (bank, meshes) in self.meshes.iter().enumerate() {
            let mut first = 0;
            for (i, mesh) in meshes.iter().enumerate() {
                top[bank * MASKS.len() + i] = mesh.as_ref().map(|m| {
                    if self.dirty[bank] {
                        builds.push(m.build());
                    }
                    // Bit 0 selects the hit buffer. Encode the mask class and
                    // primitive base together so the diffuse query can reuse
                    // a visible caster for both visibility and radiance.
                    let tag = match MASKS[i] {
                        SHADOW => 1,         // proxy, no hit attributes
                        MIRROR => first + 2, // visible non-caster
                        _ => 0,              // visible casters always come first
                    };
                    let index = tag * 2 + bank as u32;
                    first += m.desc.vertex_count / 3;
                    TlasInstance::new(&m.blas, local, index, MASKS[i])
                });
            }
        }
        encoder.build_acceleration_structures(&builds, [top as &TlasPackage]);
        self.placement = placement;
        self.dirty = [false; 2];
    }
}

// Six simultaneous targets. Devices limited to the WebGPU minimum keep
// ordinary reflections and decline the optional guided native pass.
pub(super) const GUIDE_BYTES: u32 = 48;
pub(super) struct Guides(pub [Image; 4]);

const FORMATS: [TextureFormat; 4] = [NORMAL, NORMAL, COLOR, TextureFormat::R16Float];

impl Guides {
    pub fn new(device: &Device, w: u32, h: u32) -> Self {
        Self(FORMATS.map(|format| {
            Image::new(
                device,
                "Ray guide",
                w,
                h,
                format,
                if cfg!(test) {
                    TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_SRC
                } else {
                    TextureUsages::TEXTURE_BINDING
                },
            )
        }))
    }
}

struct RayPipelines {
    coverage: String,
    ambient: RenderPipeline,
    guided: Option<RenderPipeline>,
    lighting: RenderPipeline,
    capture: RenderPipeline,
}

impl RayPipelines {
    fn shader(
        device: &Device,
        reflections: bool,
        guided: bool,
        coverage: &str,
    ) -> Result<ShaderModule, String> {
        let mut code = include_str!("scene.wgsl")
            .replace("fn light_visibility(", "fn raster_visibility(")
            .replace(
                "// FORGE_POINT_SHADOW",
                "if (light.w > 0.) { weight *= point_visibility(p.world, n, delta, d2, cosine * radiance.w); }",
            );
        code.push_str(include_str!("ray_shadow.wgsl"));
        code = code.replace(
            "// FORGE_RAY_AMBIENT",
            r#"
            let hemisphere=ambient_visibility(p,n);
            local_ambient=hemisphere.w;
            indirect=hemisphere.xyz;
            if (scene.eye.w == 3. && scene.filters.z != 0u) {
                out.color=vec4f(vec3f(local_ambient),1.);
                return out;
            }
        "#,
        );
        code.push_str(include_str!("ray_ambient.wgsl"));
        if reflections {
            code = code.replace("// FORGE_REFLECTIONS", "lit = reflect_surface(p,n,lit);");
            code.push_str(include_str!("ray_reflection.wgsl"));
            code = code.replace(
                "// FORGE_GI_RAY",
                "if (reach > 0.) { return indirect_bounce(origin,ray,reach,radius); }",
            );
            code.push_str(include_str!("ray_indirect.wgsl"));
        }
        if guided {
            code = code
                .replace(
                    "// FORGE_HIT_DISTANCE",
                    "distance_to_hit = min(distance_to_hit,hit.t/scene.origin_scale.w);",
                )
                .replace(
                    "// FORGE_REFLECTANCE",
                    "reflectance = fresnel; linear_roughness = rough;",
                );
            code.push_str(include_str!("ray_guides.wgsl"));
        }
        if reflections && !coverage.is_empty() {
            code = code.replace("return 1.; // FORGE_COVERAGE", coverage);
        }
        device.push_error_scope(ErrorFilter::Validation);
        let shader = device.create_shader_module(ShaderModuleDescriptor {
            label: Some("inline shadow queries"),
            source: ShaderSource::Wgsl(code.into()),
        });
        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(format!("ray_shadow.wgsl: {e}"));
        }
        Ok(shader)
    }
    fn new(device: &Device, reflections: bool, coverage: &str) -> Result<Self, String> {
        let shader = Self::shader(device, reflections, false, coverage)?;
        device.push_error_scope(ErrorFilter::Validation);
        let ambient = if reflections {
            pipeline(
                device,
                &shader,
                "screen",
                Some("trace_indirect"),
                &[NORMAL, COLOR],
                None,
            )
        } else {
            pipeline(
                device,
                &shader,
                "screen",
                Some("trace_ambient"),
                &[NORMAL],
                None,
            )
        };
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

        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(format!("ray lighting: {e}"));
        }
        Ok(Self {
            coverage: coverage.to_owned(),
            ambient,
            lighting,
            capture,
            guided: None,
        })
    }

    fn prepare_guided(&mut self, device: &Device) -> Result<(), String> {
        if self.guided.is_some() {
            return Ok(());
        }
        let shader = Self::shader(device, true, true, &self.coverage)?;
        device.push_error_scope(ErrorFilter::Validation);
        let [a, b, c, d] = FORMATS;
        let guided = pipeline(
            device,
            &shader,
            "screen",
            Some("resolve_guided"),
            &[COLOR, NORMAL, a, b, c, d],
            None,
        );
        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(format!("ray guides: {e}"));
        }
        self.guided = Some(guided);
        Ok(())
    }
}

pub(super) struct Shadows {
    shadows: RayPipelines,
    reflections: Option<RayPipelines>,
    casters: Casters,
    top: TlasPackage,
}

impl Shadows {
    pub(super) fn new(device: &Device) -> Result<Self, String> {
        let shadows = RayPipelines::new(device, false, "")?;
        device.push_error_scope(ErrorFilter::Validation);
        let top = TlasPackage::new(device.create_tlas(&CreateTlasDescriptor {
            label: Some("opaque shadow instances"),
            max_instances: 6,
            flags: AccelerationStructureFlags::PREFER_FAST_BUILD,
            update_mode: AccelerationStructureUpdateMode::Build,
        }));
        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(format!("ray lighting: {e}"));
        }
        Ok(Self {
            shadows,
            reflections: None,
            casters: Casters::default(),
            top,
        })
    }

    pub(super) fn prepare_reflections(
        &mut self,
        device: &Device,
        coverage: &str,
    ) -> Result<(), String> {
        if self.casters.expansion.is_none() {
            self.casters.expansion = Some(materials::pipeline(device)?);
        }
        if self
            .reflections
            .as_ref()
            .is_none_or(|p| p.coverage != coverage)
        {
            self.reflections = Some(RayPipelines::new(device, true, coverage)?);
        }
        Ok(())
    }

    pub(super) fn prepare_guides(&mut self, device: &Device) -> Result<(), String> {
        self.reflections.as_mut().unwrap().prepare_guided(device)
    }

    pub(super) fn has_reflections(&self) -> bool {
        self.reflections.is_some()
    }

    pub fn encode(&mut self, encoder: &mut CommandEncoder, placement: [f32; 4]) {
        self.casters.encode(encoder, &mut self.top, placement);
    }

    pub(super) fn ambient(
        &self,
        gpu: &Gpu,
        s: &Surface,
        encoder: &mut CommandEncoder,
        timestamp_writes: Option<RenderPassTimestampWrites<'_>>,
    ) {
        let g = s.gbuffer.as_ref().unwrap();
        let base = [
            (0, gpu.uniform.as_entire_binding()),
            (4, BindingResource::TextureView(&g.base.view)),
            (5, BindingResource::TextureView(&g.normal.view)),
            (6, BindingResource::TextureView(&s.depth.view)),
            (7, self.top.as_binding()),
        ]
        .map(|(binding, resource)| BindGroupEntry { binding, resource });
        let mut expanded;
        let mut attachments = [
            s.ambient.as_ref().unwrap().attachment(Color::TRANSPARENT),
            None,
        ];
        let (pipeline, entries, count): (&RenderPipeline, &[BindGroupEntry], usize) =
            if let Some(target) = &s.indirect {
                attachments[1] = target.attachment(Color::TRANSPARENT);
                expanded = base.to_vec();
                for (i, b) in self.casters.hits.iter().enumerate() {
                    expanded.push(BindGroupEntry {
                        binding: 9 + i as u32,
                        resource: b.as_ref().unwrap().as_entire_binding(),
                    });
                }
                (&self.reflections.as_ref().unwrap().ambient, &expanded, 2)
            } else {
                (&self.shadows.ambient, &base, 1)
            };
        let group = gpu.device.create_bind_group(&BindGroupDescriptor {
            label: Some("Ray ambient receivers"),
            layout: &pipeline.get_bind_group_layout(0),
            entries,
        });
        let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
            label: Some("Ambient visibility rays"),
            color_attachments: &attachments[..count],
            depth_stencil_attachment: None,
            timestamp_writes,
            occlusion_query_set: None,
        });
        pass.set_pipeline(pipeline);
        pass.set_bind_group(0, &group, &[]);
        pass.draw(0..3, 0..1);
    }

    pub fn lighting(&self, gpu: &Gpu, s: &Surface, capture: bool) -> Pass {
        let g = s.gbuffer.as_ref().unwrap();
        // A diffuse-only guided frame uses the material pipeline with an
        // empty coating table. Its specular albedo is zero on every pixel.
        let reflect = gpu.active_rays & REFLECTIONS != 0 || s.guides.is_some();
        let p = if reflect {
            self.reflections.as_ref().unwrap()
        } else {
            &self.shadows
        };
        let pipeline = if s.guides.is_some() {
            p.guided.as_ref().unwrap()
        } else if capture {
            &p.capture
        } else {
            &p.lighting
        };
        let base = [
            (0, gpu.uniform.as_entire_binding()),
            (2, BindingResource::TextureView(&gpu.shadow_map.view)),
            (3, BindingResource::Sampler(&gpu.comparison)),
            (4, BindingResource::TextureView(&g.base.view)),
            (5, BindingResource::TextureView(&g.normal.view)),
            (6, BindingResource::TextureView(&s.depth.view)),
            (7, self.top.as_binding()),
            (
                11,
                BindingResource::TextureView(&s.ambient.as_ref().unwrap_or(&g.base).view),
            ),
            (
                12,
                BindingResource::TextureView(&s.indirect.as_ref().unwrap_or(&g.base).view),
            ),
        ]
        .map(|(binding, resource)| BindGroupEntry { binding, resource });
        let mut expanded;
        let entries: &[BindGroupEntry] = if reflect {
            expanded = base.to_vec();
            expanded.push(BindGroupEntry {
                binding: 8,
                resource: BindingResource::TextureView(&s.ids.view),
            });
            expanded.push(BindGroupEntry {
                binding: 13,
                resource: BindingResource::TextureView(&gpu.lookup.view),
            });
            expanded.push(BindGroupEntry {
                binding: 14,
                resource: BindingResource::Sampler(&gpu.repeat),
            });
            for (i, b) in self.casters.hits.iter().enumerate() {
                expanded.push(BindGroupEntry {
                    binding: 9 + i as u32,
                    resource: b.as_ref().unwrap().as_entire_binding(),
                });
            }
            &expanded
        } else {
            &base
        };
        let group = gpu.device.create_bind_group(&BindGroupDescriptor {
            label: Some("ray lighting"),
            layout: &pipeline.get_bind_group_layout(0),
            entries,
        });
        Pass {
            pipeline: pipeline.clone(),
            group,
        }
    }
}

impl Gpu {
    pub fn ray_status(&self) -> u32 {
        let inline = self.device.features().contains(FEATURES);
        let guides =
            inline && self.device.limits().max_color_attachment_bytes_per_sample >= GUIDE_BYTES;
        u32::from(inline) | (u32::from(guides) << 6) | self.active_rays
    }

    pub(super) fn prepare_rays(
        &mut self,
        has_lamps: bool,
        mirrors: bool,
        ambient: bool,
        indirect: bool,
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
        if ambient {
            requested |= AMBIENT;
        }
        if indirect {
            requested |= INDIRECT;
        }
        if mirrors {
            requested |= REFLECTIONS;
        }
        if requested == 0 || !self.device.features().contains(FEATURES) {
            return Ok(false);
        }
        let mut state = match self.rays.take() {
            Some(s) => s,
            None => Shadows::new(&self.device)?,
        };
        if mirrors || indirect {
            state.prepare_reflections(&self.device, &self.coverage)?;
        }
        if state.casters.upload(self, data, mirrors || indirect) {
            self.active_rays = requested;
        }
        self.rays = Some(state);
        Ok(self.active_rays != 0)
    }
}
