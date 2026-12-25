// BGRA8 UNORM views expose display-space bytes. This keeps premultiplied
// desktop UI and translucent overlays in the same colour space.
struct Quad {
    centre: vec4f,
    across: vec4f,
    down: vec4f,
    a: vec4f, b: vec4f, c: vec4f, d: vec4f,
};
@group(0) @binding(0) var world_color: texture_2d<f32>;
@group(0) @binding(1) var<storage, read> instances: array<Quad>;
@group(0) @binding(2) var sheet: texture_2d<f32>;
@group(0) @binding(3) var linear_sampler: sampler;

struct Corner {
    @builtin(position) pos: vec4f,
    @location(0) @interpolate(flat) index: u32,
    @location(1) uv: vec2f,
    @location(2) limit: f32,
};
@vertex fn vertex(@builtin(vertex_index) ix: u32) -> @builtin(position) vec4f {
    return vec4f(vec2f(f32(ix & 2u), f32((ix << 1u) & 2u)) * 2. - 1., 0., 1.);
}
@fragment fn background(@builtin(position) pos: vec4f) -> @location(0) vec4f {
    return vec4f(textureLoad(world_color,vec2i(pos.xy),0).rgb,1.);
}
@fragment fn overlay(@builtin(position) pos: vec4f) -> @location(0) vec4f {
    return textureLoad(world_color,vec2i(pos.xy),0);
}
@vertex fn corners(@builtin(vertex_index) ix: u32,@builtin(instance_index) index:u32) -> Corner {
    let q=instances[index];
    let uv=vec2f(f32(ix&1u),f32(ix>>1u));
    let p=q.centre.xyz+(uv.x-.5)*q.across.xyz+(uv.y-.5)*q.down.xyz;
    return Corner(vec4f(p.xy,0.,1.),index,uv,p.z);
}
fn pixel(kind:u32,uv:vec2f,a:vec4f,b:vec4f,c:vec4f,d:vec4f,atlas:texture_2d<f32>,filter_linear:sampler)->vec4f {
    return a; // FORGE_PIXEL
}
@fragment fn decal(input: Corner) -> @location(0) vec4f {
    let q=instances[input.index];
    let depth=textureLoad(world_color,vec2i(input.pos.xy),0).a;
    if (depth>input.limit) {discard;}
    return pixel(u32(q.centre.w),input.uv,q.a,q.b,q.c,q.d,sheet,linear_sampler);
}
