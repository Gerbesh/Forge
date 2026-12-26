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
// Same view as opaque geometry, including the scene-local origin and scale.
struct View {
    clip: mat4x4f, light_clip: mat4x4f, world: mat4x4f,
    sun: vec4f, eye: vec4f, sun_rgb_intensity: vec4f, ambient_rgb_exposure: vec4f,
    origin_scale: vec4f, lamps: array<vec4f, 256>, options: vec4u,
    grade_parameters: vec4f, lens: vec4f, disk: vec4f,
};
@group(0) @binding(4) var<uniform> view: View;
@group(0) @binding(5) var world_depth: texture_depth_2d;
// This plane always has the output extent, even on frames without a HUD.
@group(0) @binding(6) var output_plane: texture_2d<f32>;
// XY = raster displacement in scene pixels, ZW = the same in clip space.
@group(0) @binding(7) var<uniform> raster_shift: vec4f;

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
    if(q.centre.w<0.) {
        let local=(p-view.origin_scale.xyz)*view.origin_scale.w;
        let clip=view.clip*vec4f(local,1.);
        return Corner(clip-vec4f(raster_shift.zw*clip.w,0.,0.),index,uv,q.across.w);
    }
    return Corner(vec4f(p.xy,0.,1.),index,uv,p.z);
}
fn pixel(kind:u32,uv:vec2f,a:vec4f,b:vec4f,c:vec4f,d:vec4f,atlas:texture_2d<f32>,filter_linear:sampler)->vec4f {
    return a; // FORGE_PIXEL
}
@fragment fn decal(input: Corner) -> @location(0) vec4f {
    let q=instances[input.index];
    let size=vec2f(textureDimensions(world_depth));
    let ratio=size/vec2f(textureDimensions(output_plane));
    let coord=clamp(vec2i(input.pos.xy*ratio+raster_shift.xy),vec2i(0),vec2i(size)-1);
    // Compare both depths on the same ray. A nearest depth lookup by
    // itself makes a slanted plane intersect the floor at fractional scales.
    let slope=vec2f(dpdx(input.pos.z),dpdy(input.pos.z));
    let sample_point=vec2f(coord)+.5;
    let plane_z=input.pos.z+dot(slope,(sample_point-raster_shift.xy)/ratio-input.pos.xy);
    if(q.centre.w<0.) {
        if(q.across.w>=0.) {
            let z=textureLoad(world_depth,coord,0);
            if(select(z<plane_z,z>plane_z,view.disk.z>0.)) {
                if(q.across.w==0.) {discard;}
                // A fixed tolerance in scene units works for both Z conventions
                // and stays constant when the lens or distance changes.
                let xy=sample_point/size*vec2f(2.,-2.)+vec2f(-1.,1.);
                let a=view.world*vec4f(xy,plane_z,1.);
                let b=a+view.world[2]*(z-plane_z);
                if(distance(a.xyz/a.w,b.xyz/b.w)>q.across.w*view.origin_scale.w) {discard;}
            }
        }
        return pixel(u32(-q.centre.w-1.),input.uv,q.a,q.b,q.c,q.d,sheet,linear_sampler);
    }
    let depth=textureLoad(world_color,coord,0).a;
    if (depth>input.limit) {discard;}
    return pixel(u32(q.centre.w),input.uv,q.a,q.b,q.c,q.d,sheet,linear_sampler);
}
