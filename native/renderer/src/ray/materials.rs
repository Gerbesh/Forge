//! Expand one source index per visible ray triangle into world positions
//! and hit attributes. The CPU still selects draw ranges and shadow masks.
use super::*;

pub(super) fn pipeline(device: &Device) -> Result<ComputePipeline, String> {
    device.push_error_scope(ErrorFilter::Validation);
    let module = device.create_shader_module(ShaderModuleDescriptor {
        label: Some("Ray material expansion"),
        source: ShaderSource::Wgsl(
            concat!(
                include_str!("../scene.wgsl"),
                "\n",
                include_str!("materials.wgsl")
            )
            .into(),
        ),
    });
    let pipeline = device.create_compute_pipeline(&ComputePipelineDescriptor {
        label: Some("Ray material expansion"),
        layout: None,
        module: &module,
        entry_point: Some("expand_materials"),
        compilation_options: Default::default(),
        cache: None,
    });
    if let Some(e) = pollster::block_on(device.pop_error_scope()) {
        return Err(format!("ray material expansion: {e}"));
    }
    Ok(pipeline)
}

const PAGE: u64 = 3_200_000 * STRIDE as u64;

fn window(vertices: &Buffer, high: bool) -> BindingResource<'_> {
    // When the high page is absent it is never accessed. Reusing the low
    // binding avoids an extra buffer for empty or small scenes.
    let offset = if high && vertices.size() > PAGE {
        PAGE
    } else {
        0
    };
    BindingResource::Buffer(BufferBinding {
        buffer: vertices,
        offset,
        size: BufferSize::new((vertices.size() - offset).min(PAGE)),
    })
}

pub(super) struct Dispatch {
    jobs: Buffer,
    group: Option<BindGroup>,
}

impl Dispatch {
    pub(super) fn prepare(
        slot: &mut Option<Self>,
        gpu: &Gpu,
        pipeline: &ComputePipeline,
        sources: &[u32],
        positions: &Buffer,
        hits: &Buffer,
    ) {
        let bytes = bytemuck::cast_slice(sources);
        let work = slot.get_or_insert_with(|| Self {
            jobs: buffer(
                &gpu.device,
                "Ray triangle indices",
                bytes.len() as u64,
                BufferUsages::STORAGE | BufferUsages::COPY_DST,
            ),
            group: None,
        });
        gpu.queue.write_buffer(&work.jobs, 0, bytes);
        let stream = &gpu.vertices;
        let fixed = gpu.fixed.as_ref().map_or(stream, |f| &f.0);
        let entries = [
            (0, gpu.uniform.as_entire_binding()),
            (1, gpu.transforms.as_entire_binding()),
            (8, window(fixed, false)),
            (9, window(fixed, true)),
            (10, window(stream, false)),
            (11, window(stream, true)),
            (12, work.jobs.as_entire_binding()),
            (13, positions.as_entire_binding()),
            (14, hits.as_entire_binding()),
        ]
        .map(|(binding, resource)| BindGroupEntry { binding, resource });
        work.group = Some(gpu.device.create_bind_group(&BindGroupDescriptor {
            label: Some("Ray material vertices"),
            layout: &pipeline.get_bind_group_layout(0),
            entries: &entries,
        }));
    }

    pub(super) fn encode(
        &mut self,
        pipeline: &ComputePipeline,
        encoder: &mut CommandEncoder,
        count: u32,
    ) {
        let Some(group) = self.group.take() else {
            return;
        };
        let mut pass = encoder.begin_compute_pass(&ComputePassDescriptor {
            label: Some("Ray material vertices"),
            timestamp_writes: None,
        });
        pass.set_pipeline(pipeline);
        pass.set_bind_group(0, &group, &[]);
        pass.dispatch_workgroups(count.div_ceil(128), 1, 1);
    }
}
