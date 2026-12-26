//! Coarse immutable-mesh bounds and ordered multi-draw submission.
//! Dynamic vertices are submitted normally, including during temporal reconstruction.
use super::*;

const STRIDE: usize = size_of::<crate::Vertex>();
const BLOCK: u32 = 3 * 256;
const DRAW_BYTES: u64 = 16;
type Cluster = [u32; 12]; // WGSL Cluster, including trailing padding

fn bounds(bytes: &[u8]) -> Cluster {
    let mut lo = Vec3::splat(f32::INFINITY);
    let mut hi = Vec3::splat(f32::NEG_INFINITY);
    let mut model = MAX_TRANSFORMS;
    for (i, v) in bytes.as_chunks::<STRIDE>().0.iter().enumerate() {
        let p = Vec3::from_array(bytemuck::pod_read_unaligned(&v[..12]));
        let id = u32::from_ne_bytes(v[36..].try_into().unwrap());
        let index = id.wrapping_sub(0x20000000).min(MAX_TRANSFORMS);
        if !p.is_finite() || (i != 0 && index != model) {
            let mut mixed = [0; 12];
            mixed[8] = u32::MAX;
            return mixed;
        }
        model = index;
        lo = lo.min(p);
        hi = hi.max(p);
    }
    let mut block = [0; 12];
    block[..3].copy_from_slice(&lo.to_array().map(f32::to_bits));
    block[4..7].copy_from_slice(&hi.to_array().map(f32::to_bits));
    block[8] = model;
    block
}

#[derive(Default)]
struct Mesh {
    revision: u64,
    count: u32,
    blocks: Vec<Cluster>,
    ranges: Vec<[u32; 2]>,
    selected: Vec<Cluster>,
}

impl Mesh {
    fn update(&mut self, prefix: &[u8], revision: u64, ranges: &[[u32; 2]]) -> bool {
        let count = (prefix.len() / STRIDE) as u32;
        if self.revision != revision || self.count != count {
            // The ranged API allows immutable append with no revision change.
            // Recompute only the old partial block and the appended tail.
            let keep = if self.revision == revision && count > self.count && !ranges.is_empty() {
                (self.count / BLOCK) as usize
            } else {
                0
            };
            let size = BLOCK as usize * STRIDE;
            self.blocks.truncate(keep);
            self.blocks
                .extend(prefix[keep * size..].chunks(size).map(bounds));
            self.revision = revision;
            self.count = count;
        } else if self.ranges == ranges {
            return false;
        }
        self.ranges.clear();
        self.ranges.extend_from_slice(ranges);
        self.selected.clear();
        let whole = [[0, count]];
        for &[first, len] in if ranges.is_empty() { &whole } else { ranges } {
            let mut start = first;
            while start < first + len {
                let i = start / BLOCK;
                let end = (first + len).min((i + 1) * BLOCK);
                // A partial block may overestimate visibility but cannot draw
                // triangles belonging to a neighboring, unselected range.
                let mut part = self.blocks[i as usize];
                part[3] = start;
                part[7] = end - start;
                self.selected.push(part);
                start = end;
            }
        }
        true
    }
}

pub(super) struct Culler {
    pipeline: ComputePipeline,
    mesh: Mesh,
    batch: Option<Batch>,
}
pub(super) struct Batch {
    bounds: Buffer,
    commands: Buffer,
    group: BindGroup,
    count: u32,
}

impl Gpu {
    pub(super) fn supports_culling(&self) -> bool {
        self.device
            .features()
            .contains(Features::MULTI_DRAW_INDIRECT)
    }

    pub(super) fn ensure_culler(&mut self) -> Result<(), String> {
        if self.culler.is_none() {
            self.culler = Some(Culler::new(&self.device)?);
        }
        Ok(())
    }

    pub(super) fn prepare_culling(
        &mut self,
        prefix: &[u8],
        revision: u64,
        ranges: &[[u32; 2]],
    ) -> Result<bool, String> {
        use crate::CullingState::*;
        if self.flags & crate::graph::GPU_CULLING == 0 {
            return Ok(false);
        }
        let state = if self.flags & crate::graph::FLAT != 0
            || revision == 0
            || prefix.is_empty()
            || (!ranges.is_empty() && ranges.iter().all(|r| r[1] == 0))
        {
            NoImmutableGeometry
        } else if !self.supports_culling() {
            Unsupported
        } else {
            self.ensure_culler()?;
            let culler = self.culler.as_mut().unwrap();
            if culler.mesh.update(prefix, revision, ranges) {
                culler.upload(&self.device, &self.queue, &self.uniform, &self.transforms);
            }
            return Ok(true);
        };
        crate::VISIBILITY.set(crate::Visibility {
            state,
            ..crate::Visibility::OFF
        });
        Ok(false)
    }
}

impl Culler {
    fn new(device: &Device) -> Result<Self, String> {
        device.push_error_scope(ErrorFilter::Validation);
        let module = device.create_shader_module(ShaderModuleDescriptor {
            label: Some("Static visibility"),
            source: ShaderSource::Wgsl(
                concat!(
                    include_str!("scene.wgsl"),
                    "\n",
                    include_str!("culling.wgsl")
                )
                .into(),
            ),
        });
        let pipeline = device.create_compute_pipeline(&ComputePipelineDescriptor {
            label: Some("Cull for camera and light"),
            layout: None,
            module: &module,
            entry_point: Some("cull"),
            compilation_options: Default::default(),
            cache: None,
        });
        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(e.to_string());
        }
        Ok(Self {
            pipeline,
            mesh: Mesh::default(),
            batch: None,
        })
    }

    fn upload(&mut self, device: &Device, queue: &Queue, uniform: &Buffer, transforms: &Buffer) {
        let count = self.mesh.selected.len() as u32;
        // Put logical length in the padding of the first descriptor. Bindings
        // survive selection edits, including shrinking and growing again.
        self.mesh.selected[0][9] = count;
        let bytes = bytemuck::cast_slice(&self.mesh.selected);
        if self
            .batch
            .as_ref()
            .is_none_or(|b| b.bounds.size() < bytes.len() as u64)
        {
            let capacity = u64::from(count.next_power_of_two());
            let bounds = buffer(
                device,
                "Static bounds",
                capacity * size_of::<Cluster>() as u64,
                BufferUsages::STORAGE | BufferUsages::COPY_DST,
            );
            let commands = buffer(
                device,
                "Camera and shadow draws",
                capacity * DRAW_BYTES * 2,
                BufferUsages::STORAGE | BufferUsages::INDIRECT | BufferUsages::COPY_SRC,
            );
            let entries = [(0, uniform), (1, transforms), (4, &bounds), (5, &commands)].map(
                |(binding, input)| BindGroupEntry {
                    binding,
                    resource: input.as_entire_binding(),
                },
            );
            let group = device.create_bind_group(&BindGroupDescriptor {
                label: Some("Static visibility"),
                layout: &self.pipeline.get_bind_group_layout(0),
                entries: &entries,
            });
            self.batch = Some(Batch {
                bounds,
                commands,
                group,
                count,
            });
        }
        let batch = self.batch.as_mut().unwrap();
        batch.count = count;
        queue.write_buffer(&batch.bounds, 0, bytes);
    }

    pub fn batch(&self) -> &Batch {
        self.batch.as_ref().unwrap()
    }

    pub fn encode(
        &self,
        encoder: &mut CommandEncoder,
        timestamp_writes: Option<ComputePassTimestampWrites<'_>>,
    ) {
        let batch = self.batch();
        let mut pass = encoder.begin_compute_pass(&ComputePassDescriptor {
            label: Some("Cull for camera and light"),
            timestamp_writes,
        });
        pass.set_pipeline(&self.pipeline);
        pass.set_bind_group(0, &batch.group, &[]);
        pass.dispatch_workgroups(batch.count.div_ceil(64), 1, 1);
    }
}

impl Batch {
    pub fn draw(&self, pass: &mut RenderPass<'_>, shadow: bool) {
        let offset = if shadow { self.bytes() / 2 } else { 0 };
        pass.multi_draw_indirect(&self.commands, offset, self.count);
    }

    pub fn publish(&self) {
        crate::VISIBILITY.set(crate::Visibility {
            state: crate::CullingState::Active,
            clusters: self.count,
            ..crate::Visibility::OFF
        });
    }

    pub fn bytes(&self) -> u64 {
        u64::from(self.count) * DRAW_BYTES * 2
    }

    pub fn copy(&self, encoder: &mut CommandEncoder, target: &Buffer, offset: u64) {
        encoder.copy_buffer_to_buffer(&self.commands, 0, target, offset, self.bytes());
    }

    pub fn report(&self, data: &[u8]) {
        let (camera, shadow) = data.split_at(self.bytes() as usize / 2);
        let total = |draws: &[u8]| {
            draws
                .as_chunks::<{ DRAW_BYTES as usize }>()
                .0
                .iter()
                .map(|cmd| i32::from_ne_bytes(cmd[..4].try_into().unwrap()))
                .sum()
        };
        crate::VISIBILITY.set(crate::Visibility {
            camera_vertices: total(camera),
            shadow_vertices: total(shadow),
            ..crate::VISIBILITY.get()
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unaligned_vertices_mixed_palettes_and_bad_data() {
        let mut bytes = [0u8; STRIDE * 3 + 1];
        let tri = &mut bytes[1..];
        tri[36..40].copy_from_slice(&0x20000001u32.to_ne_bytes());
        assert_eq!(bounds(tri)[8], u32::MAX);
        for v in tri.as_chunks_mut::<STRIDE>().0 {
            v[36..].copy_from_slice(&0x20000001u32.to_ne_bytes());
        }
        assert_eq!(bounds(tri)[8], 1);
        tri[..4].copy_from_slice(&f32::NAN.to_ne_bytes());
        assert_eq!(bounds(tri)[8], u32::MAX);
    }

    #[test]
    fn append_rebuilds_partial_bounds_and_preserves_order_and_duplicates() {
        let mut mesh = Mesh::default();
        let stride = BLOCK as usize * STRIDE;
        let mut bytes = vec![0; stride * 2];
        bytes[stride - STRIDE..stride - STRIDE + 4].copy_from_slice(&37f32.to_ne_bytes());
        let initial = &bytes[..stride - STRIDE * 3];
        assert!(mesh.update(initial, 5, &[]));
        assert_eq!(mesh.selected[0][4], 0);
        let ranges = [[BLOCK - 3, 6], [0, 0], [3, 6], [3, 6]];
        assert!(mesh.update(&bytes, 5, &ranges));
        assert_eq!(mesh.selected[0][4], 37f32.to_bits());
        let order: Vec<_> = mesh.selected.iter().map(|b| [b[3], b[7]]).collect();
        assert_eq!(order, [[BLOCK - 3, 3], [BLOCK, 3], [3, 6], [3, 6]]);
        assert!(!mesh.update(&bytes, 5, &ranges));
        assert!(mesh.update(&bytes, 5, &[[BLOCK, 3]]));
        assert_eq!(mesh.selected.len(), 1);
        bytes.fill(0);
        assert!(mesh.update(&bytes, 6, &[]));
        assert_eq!(mesh.selected[0][4], 0);
    }
}
