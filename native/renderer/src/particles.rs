//! Analytic emitters. Time belongs to the game, including pause and rewind.
//! Upload only the emitter records. All per-particle data stays on the GPU.
use super::*;

const LIMIT: u32 = 1 << 20;
const EMITTERS: usize = 64;
const INSTANCE_BYTES: u64 = 48;
const INPUT_BYTES: u64 = (16 + EMITTERS * 144) as u64;

#[repr(C)]
pub struct Emitter {
    origin_age: [f32; 4],
    extent_life: [f32; 4],
    velocity_spread: [f32; 4],
    acceleration_radius: [f32; 4],
    start: [f32; 4],
    end: [f32; 4],
    // End radius, time to release the entire batch, streak duration, floor height.
    shape: [f32; 4],
    count: u32,
    seed: u32,
    flags: u32,
    restitution: f32,
}
const _: () = assert!(size_of::<Emitter>() == 128);

impl Emitter {
    fn vectors(&self) -> [[f32; 4]; 7] {
        [
            self.origin_age,
            self.extent_life,
            self.velocity_spread,
            self.acceleration_radius,
            self.start,
            self.end,
            self.shape,
        ]
    }

    fn valid(&self) -> bool {
        let [end_radius, release, streak, floor] = self.shape;
        let life = self.extent_life[3];
        self.count != 0
            && self.flags & !7 == 0
            && self.vectors().iter().flatten().all(|v| v.is_finite())
            && (0.001..=86400.).contains(&life)
            && self.origin_age[3].abs() <= 1_000_000.
            && self.extent_life[..3].iter().all(|v| *v >= 0.)
            && self.velocity_spread[3] >= 0.
            && self.acceleration_radius[3] >= 0.
            && end_radius >= 0.
            && (0. ..=life).contains(&release)
            && (0. ..=life).contains(&streak)
            && (0. ..=1.).contains(&self.restitution)
            && (self.flags & 4 == 0
                || (self.origin_age[1] - self.extent_life[1] >= floor
                    && self.acceleration_radius[1] <= 0.))
            && [self.start, self.end].iter().all(|c| {
                c[..3].iter().all(|v| (0. ..=65504.).contains(v)) && (0. ..=1.).contains(&c[3])
            })
    }
}

/// Check the ABI limits before allocating GPU storage.
///
/// # Safety
/// For a non-null pointer and 1..=64 emitters, the caller must supply that
/// many initialized, aligned records which remain readable for this call.
pub(crate) unsafe fn inputs(ptr: *const Emitter, count: u32) -> Result<Vec<u32>, String> {
    if count == 0 {
        return Ok(Vec::new());
    }
    if count as usize > EMITTERS || ptr.is_null() {
        return Err("Expected up to 64 particle emitters".into());
    }
    let emitters = unsafe { std::slice::from_raw_parts(ptr, count as usize) };
    let mut result = Vec::with_capacity(4 + 36 * emitters.len());
    result.extend_from_slice(&[0, count, 0, 0]);
    let mut first = 0;
    for (i, e) in emitters.iter().enumerate() {
        if !e.valid() {
            return Err(format!("Invalid particle emitter {i}"));
        }
        if e.count > LIMIT - first {
            return Err("Expected at most 1048576 particles in total".into());
        }
        result.extend(e.vectors().into_iter().flatten().map(f32::to_bits));
        result.extend_from_slice(&[
            e.count,
            e.seed,
            e.flags,
            e.restitution.to_bits(),
            first,
            0,
            0,
            0,
        ]);
        first += e.count;
    }
    result[0] = first;
    Ok(result)
}

struct Batch {
    instances: Buffer,
    group: BindGroup,
}

pub(super) struct System {
    emitters: Buffer,
    batch: Option<Batch>,
    update: ComputePipeline,
    draw: [RenderPipeline; 2],
}

impl System {
    pub fn new(device: &Device) -> Result<Self, String> {
        device.push_error_scope(ErrorFilter::Validation);
        let module = device.create_shader_module(ShaderModuleDescriptor {
            label: Some("World particles"),
            source: ShaderSource::Wgsl(
                concat!(
                    include_str!("scene.wgsl"),
                    "\n",
                    include_str!("particles.wgsl")
                )
                .into(),
            ),
        });
        let update = device.create_compute_pipeline(&ComputePipelineDescriptor {
            label: Some("Evaluate emitters"),
            layout: None,
            module: &module,
            entry_point: Some("update_particles"),
            compilation_options: Default::default(),
            cache: None,
        });
        let draw = [CompareFunction::LessEqual, CompareFunction::GreaterEqual].map(|depth_compare| {
            device.create_render_pipeline(&RenderPipelineDescriptor {
                label: Some("World particles"),
                layout: None,
                vertex: VertexState {
                    module: &module,
                    entry_point: Some("particle_vertex"),
                    compilation_options: Default::default(),
                    buffers: &[VertexBufferLayout {
                        array_stride: INSTANCE_BYTES,
                        step_mode: VertexStepMode::Instance,
                        attributes: &vertex_attr_array![0 => Float32x4, 1 => Float32x4, 2 => Float32x4],
                    }],
                },
                fragment: Some(FragmentState {
                    module: &module,
                    entry_point: Some("particle_pixel"),
                    compilation_options: Default::default(),
                    targets: &[Some(ColorTargetState {
                        format: COLOR,
                        blend: Some(BlendState::PREMULTIPLIED_ALPHA_BLENDING),
                        write_mask: ColorWrites::RED | ColorWrites::GREEN | ColorWrites::BLUE,
                    })],
                }),
                primitive: PrimitiveState { topology: PrimitiveTopology::TriangleStrip, ..Default::default() },
                depth_stencil: Some(DepthStencilState {
                    format: DEPTH,
                    depth_write_enabled: false,
                    depth_compare,
                    stencil: Default::default(),
                    bias: Default::default(),
                }),
                multisample: Default::default(),
                multiview: None,
                cache: None,
            })
        });
        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(e.to_string());
        }
        let emitters = buffer(
            device,
            "Emitter parameters",
            INPUT_BYTES,
            BufferUsages::STORAGE | BufferUsages::COPY_DST,
        );
        Ok(Self {
            emitters,
            batch: None,
            update,
            draw,
        })
    }

    pub fn upload(&mut self, device: &Device, queue: &Queue, uniform: &Buffer, data: &[u32]) {
        let bytes = u64::from(data[0].next_power_of_two()) * INSTANCE_BYTES;
        if self
            .batch
            .as_ref()
            .is_none_or(|b| b.instances.size() < bytes)
        {
            let instances = buffer(
                device,
                "GPU particle instances",
                bytes,
                BufferUsages::STORAGE | BufferUsages::VERTEX,
            );
            let entries =
                [(0, uniform), (4, &self.emitters), (5, &instances)].map(|(binding, input)| {
                    BindGroupEntry {
                        binding,
                        resource: input.as_entire_binding(),
                    }
                });
            let group = device.create_bind_group(&BindGroupDescriptor {
                label: Some("Emitter evaluation"),
                layout: &self.update.get_bind_group_layout(0),
                entries: &entries,
            });
            self.batch = Some(Batch { instances, group });
        }
        queue.write_buffer(&self.emitters, 0, bytemuck::cast_slice(data));
    }

    pub fn update(
        &self,
        encoder: &mut CommandEncoder,
        count: u32,
        timestamp_writes: Option<ComputePassTimestampWrites<'_>>,
    ) {
        let mut pass = encoder.begin_compute_pass(&ComputePassDescriptor {
            label: Some("Evaluate emitters"),
            timestamp_writes,
        });
        pass.set_pipeline(&self.update);
        pass.set_bind_group(0, &self.batch.as_ref().unwrap().group, &[]);
        pass.dispatch_workgroups(count.div_ceil(64), 1, 1);
    }

    pub fn draw(
        &self,
        encoder: &mut CommandEncoder,
        surface: &Surface,
        count: u32,
        reversed: bool,
        timestamp_writes: Option<RenderPassTimestampWrites<'_>>,
    ) {
        let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
            label: Some("Depth-tested particles"),
            color_attachments: &[Some(RenderPassColorAttachment {
                view: &surface.color.view,
                resolve_target: None,
                ops: Operations {
                    load: LoadOp::Load,
                    store: StoreOp::Store,
                },
            })],
            depth_stencil_attachment: Some(RenderPassDepthStencilAttachment {
                view: &surface.depth.view,
                // Track the attachment store as a write for Vulkan barriers.
                // The pipeline itself still disables per-fragment depth writes.
                depth_ops: Some(Operations {
                    load: LoadOp::Load,
                    store: StoreOp::Store,
                }),
                stencil_ops: None,
            }),
            timestamp_writes,
            occlusion_query_set: None,
        });
        pass.set_pipeline(&self.draw[usize::from(reversed)]);
        pass.set_vertex_buffer(0, self.batch.as_ref().unwrap().instances.slice(..));
        pass.draw(0..4, 0..count);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn emitter() -> Emitter {
        Emitter {
            origin_age: [0., 1., 0., -1.],
            extent_life: [0., 1., 0., 1.],
            velocity_spread: [0.; 4],
            acceleration_radius: [0., -1., 0., 0.1],
            start: [1.; 4],
            end: [0.; 4],
            shape: [0., 1., 0., 0.],
            count: LIMIT / EMITTERS as u32,
            seed: 777,
            flags: 7,
            restitution: 0.5,
        }
    }

    #[test]
    fn packed_ranges_fit_exactly_and_reject_overflow() {
        let mut batch: [Emitter; EMITTERS] = std::array::from_fn(|_| emitter());
        let pack = |items: &[Emitter]| unsafe { inputs(items.as_ptr(), items.len() as u32) };
        let data = pack(&batch).unwrap();
        assert_eq!(data.len() as u64 * 4, INPUT_BYTES);
        assert_eq!(data[..4], [LIMIT, EMITTERS as u32, 0, 0]);
        for (i, item) in data[4..].as_chunks::<36>().0.iter().enumerate() {
            assert_eq!(item[32], i as u32 * batch[i].count);
            assert_eq!(item[29], batch[i].seed);
        }
        batch[EMITTERS - 1].count += 1;
        assert!(pack(&batch).is_err());
        batch[1].count = u32::MAX;
        assert!(pack(&batch).is_err());
        assert!(pack(&[]).unwrap().is_empty());
        assert!(unsafe { inputs(std::ptr::null(), 1) }.is_err());
    }

    #[test]
    fn invalid_time_color_and_floor_are_rejected() {
        let mut e = emitter();
        assert!(e.valid());
        e.origin_age[3] = 1_000_001.;
        assert!(!e.valid());
        e.origin_age[3] = 0.;
        e.end[2] = f32::NAN;
        assert!(!e.valid());
        e.end[2] = 65504.;
        e.end[3] = 1.01;
        assert!(!e.valid());
        e.end[3] = 1.;
        e.shape[3] = 0.01;
        assert!(!e.valid());
        e.shape[3] = 0.;
        e.acceleration_radius[1] = 0.1;
        assert!(!e.valid());
        e.flags = 3;
        assert!(e.valid());
        e.flags = 8;
        assert!(!e.valid());
    }
}
