// Appended to scene.wgsl for the optional velocity MRT only.
struct History {
    clip: mat4x4f,
    origin_scale: vec4f,
    extent_stream: vec4f,
};
@group(1) @binding(0) var<uniform> history: History;
@group(1) @binding(1) var<storage,read> poses: array<mat4x4f>;
@group(1) @binding(2) var<storage,read> previous_points: array<vec4f>;

struct Moving {
    @builtin(position) pos: vec4f,
    @location(0) world: vec3f,
    @location(1) normal: vec3f,
    @location(2) color: vec3f,
    @location(3) @interpolate(flat) id: u32,
    // Interpolate homogeneous coordinates with the CURRENT perspective.
    // The divide by previous w can only happen at the fragment.
    @location(4) old_clip: vec4f,
    @location(5) valid: f32,
};
@vertex fn moving_vertex(v:Vertex, @builtin(vertex_index) n:u32, @builtin(instance_index) stream:u32) -> Moving {
    let p=project_vertex(v);
    var before=vec4f(v.point,1.);
    let index=v.id-0x20000000u;
    if(index<scene.options.w) {
        before=poses[index]*before;
    } else if(stream!=0u) {
        before=vec4f(0.);
        if(history.extent_stream.z>0.) { before=previous_points[n]; }
    }
    let prev=history.origin_scale;
    let local=(before.xyz-prev.xyz)*prev.w;
    let clip=history.clip*vec4f(local,1.);
    let valid=select(0.,1.,prev.w>0. && before.w>.5);
    return Moving(p.pos,p.world,p.normal,p.color,p.id,clip,valid);
}
fn velocity(p:Moving)->vec4f {
    let h=p.old_clip;
    if(!(p.valid>=.99999 && h.w>0. && abs(h.x)<=h.w && abs(h.y)<=h.w && h.z>=0. && h.z<=h.w)) {
        return vec4f(0.);
    }
    let uv=h.xy/h.w*vec2f(.5,-.5)+.5;
    let delta=uv*history.extent_stream.xy-p.pos.xy;
    return vec4f(delta,h.z/h.w,1.);
}
fn attributes(p:Moving)->Interpolated {
    return Interpolated(p.pos,p.world,p.normal,p.color,p.id);
}
struct LitMotion {
    @location(0) color: vec4f,
    @location(1) id: u32,
    @location(2) normal: vec4f,
    @location(3) motion: vec4f,
};
@fragment fn shade_motion(p:Moving)->LitMotion {
    let c=illuminate(attributes(p),surface_normal(p.normal),any(p.color>vec3f(1.001)));
    return LitMotion(c.color,c.id,c.normal,velocity(p));
}
struct MaterialMotion {
    @location(0) base: vec4f,
    @location(1) id: u32,
    @location(2) oct: vec2f,
    @location(3) motion: vec4f,
};
@fragment fn material_motion(p:Moving)->MaterialMotion {
    let c=write_material(attributes(p));
    return MaterialMotion(c.base,c.id,c.oct,velocity(p));
}
