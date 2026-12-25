use glam::{Mat4, Vec3};
use std::sync::mpsc;
use wgpu::*;

const SHADOW: u32 = 2048;
const DEPTH: TextureFormat = TextureFormat::Depth32Float;
const COLOR: TextureFormat = TextureFormat::Rgba16Float;
const ID: TextureFormat = TextureFormat::R32Uint;
const NORMAL: TextureFormat = TextureFormat::Rgba8Unorm;
const OUTPUT: TextureFormat = TextureFormat::Bgra8UnormSrgb;
// Three matrices and four vec4s; matches Scene in both WGSL modules.
const UNIFORM_FLOATS: usize = 3 * 16 + 4 * 4;
const ATTRS: [VertexAttribute; 4] = vertex_attr_array![
    0 => Float32x3, 1 => Float32x3, 2 => Float32x3, 3 => Uint32];

struct Pass {
    pipeline: RenderPipeline,
    group: BindGroup,
}

struct Image {
    texture: Texture,
    view: TextureView,
}
impl Image {
    fn new(
        device: &Device,
        name: &str,
        width: u32,
        height: u32,
        format: TextureFormat,
        extra: TextureUsages,
    ) -> Self {
        let texture = device.create_texture(&TextureDescriptor {
            label: Some(name),
            size: Extent3d {
                width,
                height,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: TextureDimension::D2,
            format,
            usage: TextureUsages::RENDER_ATTACHMENT | extra,
            view_formats: &[],
        });
        let view = texture.create_view(&Default::default());
        Self { texture, view }
    }
    fn attachment(&self, clear: Color) -> Option<RenderPassColorAttachment<'_>> {
        Some(RenderPassColorAttachment {
            view: &self.view,
            resolve_target: None,
            ops: clear_ops(clear),
        })
    }
    fn depth(&self) -> RenderPassDepthStencilAttachment<'_> {
        RenderPassDepthStencilAttachment {
            view: &self.view,
            depth_ops: Some(clear_ops(1.0)),
            stencil_ops: None,
        }
    }
}
fn clear_ops<T>(value: T) -> Operations<T> {
    Operations {
        load: LoadOp::Clear(value),
        store: StoreOp::Store,
    }
}
fn buffer(device: &Device, name: &str, size: u64, usage: BufferUsages) -> Buffer {
    device.create_buffer(&BufferDescriptor {
        label: Some(name),
        size,
        usage,
        mapped_at_creation: false,
    })
}
fn bind(
    device: &Device,
    pipeline: &RenderPipeline,
    resources: &[BindingResource<'_>],
) -> BindGroup {
    let entries: Vec<_> = resources
        .iter()
        .enumerate()
        .map(|(i, res)| BindGroupEntry {
            binding: i as u32,
            resource: res.clone(),
        })
        .collect();
    device.create_bind_group(&BindGroupDescriptor {
        label: Some("forge pass resources"),
        layout: &pipeline.get_bind_group_layout(0),
        entries: &entries,
    })
}

fn pipeline(
    device: &Device,
    shader: &ShaderModule,
    vs: &str,
    fs: Option<&str>,
    formats: &[TextureFormat],
    use_depth: bool,
) -> RenderPipeline {
    let layout = [VertexBufferLayout {
        array_stride: std::mem::size_of::<crate::Vertex>() as u64,
        step_mode: VertexStepMode::Vertex,
        attributes: &ATTRS,
    }];
    let targets: Vec<_> = formats
        .iter()
        .map(|&f| Some(ColorTargetState::from(f)))
        .collect();
    device.create_render_pipeline(&RenderPipelineDescriptor {
        label: Some(fs.unwrap_or(vs)),
        layout: None,
        vertex: VertexState {
            module: shader,
            entry_point: Some(vs),
            compilation_options: Default::default(),
            buffers: if use_depth { &layout } else { &[] },
        },
        fragment: fs.map(|entry| FragmentState {
            module: shader,
            entry_point: Some(entry),
            compilation_options: Default::default(),
            targets: &targets,
        }),
        primitive: PrimitiveState::default(),
        depth_stencil: use_depth.then_some(DepthStencilState {
            format: DEPTH,
            depth_write_enabled: true,
            depth_compare: CompareFunction::Less,
            stencil: Default::default(),
            bias: if fs.is_none() {
                DepthBiasState {
                    constant: 2,
                    slope_scale: 1.6,
                    clamp: 0.,
                }
            } else {
                Default::default()
            },
        }),
        multisample: MultisampleState::default(),
        multiview: None,
        cache: None,
    })
}

struct Surface {
    color: Image,
    ids: Image,
    normals: Image,
    depth: Image,
    output: Image,
    group: BindGroup,
    readback: Buffer,
    pitch: u32,
    plane: u64,
}
impl Surface {
    fn new(gpu: &Gpu, w: u32, h: u32) -> Self {
        let device = &gpu.device;
        let color = Image::new(
            device,
            "linear",
            w,
            h,
            COLOR,
            TextureUsages::TEXTURE_BINDING,
        );
        let ids = Image::new(device, "object IDs", w, h, ID, TextureUsages::COPY_SRC);
        let normals = Image::new(
            device,
            "normals",
            w,
            h,
            NORMAL,
            TextureUsages::TEXTURE_BINDING,
        );
        let depth = Image::new(
            device,
            "depth",
            w,
            h,
            DEPTH,
            TextureUsages::TEXTURE_BINDING | TextureUsages::COPY_SRC,
        );
        let output = Image::new(device, "BGRA", w, h, OUTPUT, TextureUsages::COPY_SRC);
        let filter = device.create_sampler(&SamplerDescriptor {
            mag_filter: FilterMode::Linear,
            min_filter: FilterMode::Linear,
            ..Default::default()
        });
        let group = bind(
            device,
            &gpu.composite,
            &[
                gpu.uniform.as_entire_binding(),
                BindingResource::TextureView(&color.view),
                BindingResource::TextureView(&depth.view),
                BindingResource::TextureView(&normals.view),
                BindingResource::Sampler(&filter),
            ],
        );
        let pitch = (w * 4).next_multiple_of(COPY_BYTES_PER_ROW_ALIGNMENT);
        let plane = u64::from(pitch) * u64::from(h);
        let readback = buffer(
            device,
            "frame staging",
            plane * 3 + 48,
            BufferUsages::COPY_DST | BufferUsages::MAP_READ,
        );
        Self {
            color,
            ids,
            normals,
            depth,
            output,
            group,
            readback,
            pitch,
            plane,
        }
    }
    fn copy(&self, encoder: &mut CommandEncoder, img: &Image, offset: u64) {
        encoder.copy_texture_to_buffer(
            img.texture.as_image_copy(),
            TexelCopyBufferInfo {
                buffer: &self.readback,
                layout: TexelCopyBufferLayout {
                    offset,
                    bytes_per_row: Some(self.pitch),
                    rows_per_image: None,
                },
            },
            img.texture.size(),
        );
    }
}

struct Timing {
    query: QuerySet,
    resolve: Buffer,
}

pub struct Gpu {
    device: Device,
    queue: Queue,
    uniform: Buffer,
    vertices: Buffer,
    shadow_map: Image,
    shadow: Pass,
    scene: Pass,
    flat: Pass,
    flags: u32,
    grade: String,
    composite: RenderPipeline,
    surface: Option<Surface>,
    timing: Option<Timing>,
    pub info: String,
}

impl Gpu {
    pub fn new() -> Result<Self, String> {
        let instance = Instance::new(
            &InstanceDescriptor {
                backends: Backends::VULKAN | Backends::DX12,
                ..Default::default()
            }
            .with_env(),
        );
        let adapter = pollster::block_on(instance.request_adapter(&RequestAdapterOptions {
            power_preference: PowerPreference::HighPerformance,
            compatible_surface: None,
            force_fallback_adapter: false,
        }))
        .ok_or("No compatible graphics adapter found")?;
        let features = adapter.features() & Features::TIMESTAMP_QUERY;
        let (device, queue) = pollster::block_on(adapter.request_device(
            &DeviceDescriptor {
                label: Some("Forge offscreen renderer"),
                required_features: features,
                required_limits: Limits::default(),
                memory_hints: MemoryHints::Performance,
            },
            None,
        ))
        .map_err(|e| e.to_string())?;
        let ad = adapter.get_info();
        let info = format!("{} / {:?} / wgpu 24", ad.name, ad.backend);
        device.push_error_scope(ErrorFilter::Validation);
        let timing = features
            .contains(Features::TIMESTAMP_QUERY)
            .then(|| Timing {
                query: device.create_query_set(&QuerySetDescriptor {
                    label: Some("GPU ticks"),
                    ty: QueryType::Timestamp,
                    count: 6,
                }),
                resolve: buffer(
                    &device,
                    "GPU ticks",
                    256,
                    BufferUsages::QUERY_RESOLVE | BufferUsages::COPY_SRC,
                ),
            });
        let uniform = buffer(
            &device,
            "cameras and lighting",
            std::mem::size_of::<[f32; UNIFORM_FLOATS]>() as u64,
            BufferUsages::UNIFORM | BufferUsages::COPY_DST,
        );
        let vertices = buffer(
            &device,
            "mesh",
            1024 * 1024,
            BufferUsages::VERTEX | BufferUsages::COPY_DST,
        );
        let shadow_map = Image::new(
            &device,
            "shadow map",
            SHADOW,
            SHADOW,
            DEPTH,
            TextureUsages::TEXTURE_BINDING,
        );
        let comparison = device.create_sampler(&SamplerDescriptor {
            compare: Some(CompareFunction::LessEqual),
            mag_filter: FilterMode::Linear,
            min_filter: FilterMode::Linear,
            ..Default::default()
        });
        let shader = device.create_shader_module(include_wgsl!("scene.wgsl"));
        let flat_shader = device.create_shader_module(include_wgsl!("flat.wgsl"));
        let flat = pipeline(
            &device,
            &flat_shader,
            "vertex",
            Some("paint"),
            &[COLOR, ID, NORMAL],
            true,
        );
        let post = device.create_shader_module(include_wgsl!("composite.wgsl"));
        let shadow = pipeline(&device, &shader, "shadow", None, &[], true);
        let scene = pipeline(
            &device,
            &shader,
            "vertex",
            Some("shade"),
            &[COLOR, ID, NORMAL],
            true,
        );
        let composite = pipeline(&device, &post, "vertex", Some("resolve"), &[OUTPUT], false);
        if let Some(e) = pollster::block_on(device.pop_error_scope()) {
            return Err(e.to_string());
        }
        let shadow = Pass {
            group: bind(&device, &shadow, &[uniform.as_entire_binding()]),
            pipeline: shadow,
        };
        let flat = Pass {
            group: bind(&device, &flat, &[uniform.as_entire_binding()]),
            pipeline: flat,
        };
        let scene = Pass {
            group: bind(
                &device,
                &scene,
                &[
                    uniform.as_entire_binding(),
                    BindingResource::TextureView(&shadow_map.view),
                    BindingResource::Sampler(&comparison),
                ],
            ),
            pipeline: scene,
        };
        Ok(Self {
            device,
            queue,
            uniform,
            vertices,
            shadow_map,
            shadow,
            scene,
            flat,
            flags: 0,
            grade: String::new(),
            composite,
            surface: None,
            timing,
            info,
        })
    }

    // Keep the installed pipeline and its auto-layout bind group until the
    // candidate compiles and validates. A rejected edit must be recoverable.
    pub fn configure(&mut self, flags: u32, grade: &str) -> Result<(), String> {
        if self.grade != grade {
            if grade.contains(['{', '}', '@']) {
                return Err(
                    "grade.wgsl accepts a function body without blocks or declarations".into(),
                );
            }
            let template = include_str!("composite.wgsl");
            let code = if grade.is_empty() {
                template.to_owned()
            } else {
                template.replace("return rgb; // FORGE_GRADE", grade)
            };
            self.device.push_error_scope(ErrorFilter::Validation);
            let shader = self.device.create_shader_module(ShaderModuleDescriptor {
                label: Some("shaders/grade.wgsl"),
                source: ShaderSource::Wgsl(code.into()),
            });
            if let Some(e) = pollster::block_on(self.device.pop_error_scope()) {
                return Err(format!("grade.wgsl: {e}"));
            }
            self.device.push_error_scope(ErrorFilter::Validation);
            let next = pipeline(
                &self.device,
                &shader,
                "vertex",
                Some("resolve"),
                &[OUTPUT],
                false,
            );
            if let Some(e) = pollster::block_on(self.device.pop_error_scope()) {
                return Err(format!("grade.wgsl: {e}"));
            }
            self.composite = next;
            self.surface = None;
            self.grade = grade.to_string();
        }
        self.flags = flags;
        Ok(())
    }
    fn timestamp(&self, i: u32) -> Option<RenderPassTimestampWrites<'_>> {
        self.timing.as_ref().map(|t| RenderPassTimestampWrites {
            query_set: &t.query,
            beginning_of_pass_write_index: Some(i * 2),
            end_of_pass_write_index: Some(i * 2 + 1),
        })
    }

    pub fn render(
        &mut self,
        w: u32,
        h: u32,
        triangles: &[u8],
        vp: Mat4,
        lighting: [f32; 8],
        outputs: [*mut u8; 3],
    ) -> Result<[f64; 4], String> {
        let len = triangles.len() as u64;
        if self.vertices.size() < len {
            self.vertices = buffer(
                &self.device,
                "mesh",
                len.next_power_of_two(),
                BufferUsages::VERTEX | BufferUsages::COPY_DST,
            );
        }
        let count = (triangles.len() / std::mem::size_of::<crate::Vertex>()) as u32;
        let inv = vp.inverse();
        let eye = (inv.project_point3(Vec3::ZERO) - inv.project_point3(Vec3::Z * 0.5)).normalize();
        if !eye.is_finite() || !inv.is_finite() {
            return Err("Invalid camera matrix".into());
        }
        let sun = Vec3::new(-0.56, 1., 0.37).normalize();
        let light = Mat4::orthographic_rh(-14., 14., -14., 14., 0.1, 50.)
            * Mat4::look_at_rh(sun * 25., Vec3::ZERO, Vec3::Y);
        let mut data = [0f32; UNIFORM_FLOATS];
        data[..16].copy_from_slice(&vp.to_cols_array());
        data[16..32].copy_from_slice(&light.to_cols_array());
        data[32..48].copy_from_slice(&inv.to_cols_array());
        data[48..51].copy_from_slice(&sun.to_array());
        data[52..55].copy_from_slice(&eye.to_array());
        data[55] = (self.flags & 255) as f32;
        let flat = self.flags & 0x100 != 0;
        data[56..].copy_from_slice(&lighting);
        self.queue
            .write_buffer(&self.uniform, 0, bytemuck::cast_slice(&data));
        if len > 0 {
            self.queue.write_buffer(&self.vertices, 0, triangles)
        }
        if self
            .surface
            .as_ref()
            .is_none_or(|s| s.output.texture.width() != w || s.output.texture.height() != h)
        {
            self.surface = Some(Surface::new(self, w, h));
        }
        let s = self.surface.as_ref().unwrap();
        let mut encoder = self.device.create_command_encoder(&Default::default());
        if !flat {
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("Directional shadow"),
                color_attachments: &[],
                depth_stencil_attachment: Some(self.shadow_map.depth()),
                timestamp_writes: self.timestamp(0),
                occlusion_query_set: None,
            });
            pass.set_pipeline(&self.shadow.pipeline);
            pass.set_bind_group(0, &self.shadow.group, &[]);
            pass.set_vertex_buffer(0, self.vertices.slice(..));
            pass.draw(0..count, 0..1);
        }
        {
            // Clear color is the linear-light equivalent of #142531.
            let sky = Color {
                r: 0.00699541,
                g: 0.01850022,
                b: 0.03071344,
                a: 1.,
            };
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("Light and object ID"),
                color_attachments: &[
                    s.color.attachment(sky),
                    s.ids.attachment(Color::TRANSPARENT),
                    s.normals.attachment(Color::TRANSPARENT),
                ],
                depth_stencil_attachment: Some(s.depth.depth()),
                timestamp_writes: self.timestamp(1),
                occlusion_query_set: None,
            });
            let geometry = if flat { &self.flat } else { &self.scene };
            pass.set_pipeline(&geometry.pipeline);
            pass.set_bind_group(0, &geometry.group, &[]);
            pass.set_vertex_buffer(0, self.vertices.slice(..));
            pass.draw(0..count, 0..1);
        }
        {
            let mut pass = encoder.begin_render_pass(&RenderPassDescriptor {
                label: Some("Contact shading and edge resolve"),
                color_attachments: &[s.output.attachment(Color::BLACK)],
                depth_stencil_attachment: None,
                timestamp_writes: self.timestamp(2),
                occlusion_query_set: None,
            });
            pass.set_pipeline(&self.composite);
            pass.set_bind_group(0, &s.group, &[]);
            pass.draw(0..3, 0..1);
        }
        // Pack only requested planes. All maps and the timestamp read use one synchronization point.
        let mut used = 0;
        for (image, out) in [&s.output, &s.ids, &s.depth].iter().zip(outputs) {
            if out.is_null() {
                continue;
            }
            s.copy(&mut encoder, image, used);
            used += s.plane;
        }
        if let Some(t) = &self.timing {
            let start = if flat { 2 } else { 0 };
            encoder.resolve_query_set(&t.query, start..6, &t.resolve, 0);
            encoder.copy_buffer_to_buffer(
                &t.resolve,
                0,
                &s.readback,
                used + u64::from(start) * 8,
                48 - u64::from(start) * 8,
            );
        }
        let idx = self.queue.submit([encoder.finish()]);
        let slice = s
            .readback
            .slice(0..used + if self.timing.is_some() { 48 } else { 0 });
        let (send, recv) = mpsc::sync_channel(1);
        slice.map_async(MapMode::Read, move |r| {
            let _ = send.send(r);
        });
        let _ = self.device.poll(Maintain::WaitForSubmissionIndex(idx));
        recv.recv()
            .map_err(|e| e.to_string())?
            .map_err(|e| e.to_string())?;
        let mapped = slice.get_mapped_range();
        let row = (w * 4) as usize;
        let mut offset = 0;
        for out in outputs {
            if out.is_null() {
                continue;
            }
            let pixels = &mapped[offset..offset + s.plane as usize];
            if row == s.pitch as usize {
                unsafe {
                    std::ptr::copy_nonoverlapping(pixels.as_ptr(), out, pixels.len());
                }
            } else {
                for (y, src) in pixels.chunks_exact(s.pitch as usize).enumerate() {
                    unsafe {
                        std::ptr::copy_nonoverlapping(src.as_ptr(), out.add(row * y), row);
                    }
                }
            }
            offset += s.plane as usize;
        }
        let mut result = [-1.; 4];
        if self.timing.is_some() {
            let ticks = |i: usize| {
                u64::from_ne_bytes(
                    mapped[offset + i * 8..offset + i * 8 + 8]
                        .try_into()
                        .unwrap(),
                )
            };
            let period = self.queue.get_timestamp_period() as f64 / 1e6;
            let first = usize::from(flat);
            result[0] = ticks(5).saturating_sub(ticks(first * 2)) as f64 * period;
            for i in first..3 {
                result[1 + i] = ticks(i * 2 + 1).saturating_sub(ticks(i * 2)) as f64 * period;
            }
        }
        drop(mapped);
        s.readback.unmap();
        Ok(result)
    }
}
