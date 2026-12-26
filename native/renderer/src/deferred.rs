//! Deferred 3D only. Keep the two extra attachments out of ordinary views.
use super::*;

pub(super) struct Pipelines {
    pub material: [Pass; 2],
    pub lighting: RenderPipeline,
}

const OCT: TextureFormat = TextureFormat::Rg16Float;

impl Pipelines {
    pub fn new(gpu: &Gpu) -> Result<Self, String> {
        let device = &gpu.device;
        device.push_error_scope(ErrorFilter::Validation);
        let material = [CompareFunction::Less, CompareFunction::Greater].map(|compare| {
            let pipeline = pipeline(
                device,
                &gpu.scene_shader,
                "vertex",
                Some("material"),
                &[COLOR, ID, OCT],
                Some(compare),
            );
            let group = bind(
                device,
                &pipeline,
                &[
                    gpu.uniform.as_entire_binding(),
                    gpu.transforms.as_entire_binding(),
                ],
            );
            Pass { pipeline, group }
        });
        let lighting = pipeline(
            device,
            &gpu.scene_shader,
            "screen",
            Some("resolve_light"),
            &[COLOR, NORMAL],
            None,
        );
        if let Some(error) = pollster::block_on(device.pop_error_scope()) {
            return Err(error.to_string());
        }
        Ok(Self { material, lighting })
    }
}

pub(super) struct GBuffer {
    pub base: Image,
    pub normal: Image,
    pub group: BindGroup,
}

impl GBuffer {
    pub fn new(gpu: &Gpu, surface: &Surface, pipes: &Pipelines) -> Self {
        let device = &gpu.device;
        let image = |label, format| {
            Image::new(
                device,
                label,
                surface.depth.texture.width(),
                surface.depth.texture.height(),
                format,
                TextureUsages::TEXTURE_BINDING,
            )
        };
        let base = image("albedo and emissive flag", COLOR);
        let normal = image("octahedral surface normal", OCT);
        let group = Self::bind_light(gpu, surface, &pipes.lighting, &base, &normal);
        Self {
            base,
            normal,
            group,
        }
    }

    pub fn bind_light(
        gpu: &Gpu,
        surface: &Surface,
        pipeline: &RenderPipeline,
        base: &Image,
        normal: &Image,
    ) -> BindGroup {
        // The transform palette (binding 1) is only read by vertex shaders.
        let entries = [
            (0, gpu.uniform.as_entire_binding()),
            (2, BindingResource::TextureView(&gpu.shadow_map.view)),
            (3, BindingResource::Sampler(&gpu.comparison)),
            (4, BindingResource::TextureView(&base.view)),
            (5, BindingResource::TextureView(&normal.view)),
            (6, BindingResource::TextureView(&surface.depth.view)),
        ]
        .map(|(binding, resource)| BindGroupEntry { binding, resource });
        gpu.device.create_bind_group(&BindGroupDescriptor {
            label: Some("deferred lighting"),
            layout: &pipeline.get_bind_group_layout(0),
            entries: &entries,
        })
    }
}
