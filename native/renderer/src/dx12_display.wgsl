// Resolve all inputs to the display grid in one pass. Motion is in
// jittered source pixels. The two offsets use their own raster extents.
struct Resolve { viewport: vec4f, delta: vec2f, has_ui: f32, has_view_ui: f32 }
@group(0) @binding(0) var scene: texture_2d<f32>;
@group(0) @binding(1) var depth: texture_depth_2d;
@group(0) @binding(2) var motion: texture_2d<f32>;
@group(0) @binding(3) var overlay: texture_2d<f32>;
@group(0) @binding(4) var<uniform> params: Resolve;
@group(0) @binding(5) var view_ui: texture_2d<f32>;

@vertex fn vertex(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
    return vec4f(vec2f(f32(i & 2u), f32((i << 1u) & 2u)) * 2. - 1., 0., 1.);
}
struct Outputs {
    @location(0) color: vec4f,
    @location(1) hudless: vec4f,
    @location(2) z: f32,
    @location(3) flow: vec2f,
    @location(4) ui: vec4f,
}
@fragment fn resolve(@builtin(position) p: vec4f) -> Outputs {
    let dst = vec2i(p.xy);
    let uv = (p.xy - params.viewport.xy) / params.viewport.zw;
    let size = vec2f(textureDimensions(motion));
    let src = vec2i(clamp(uv * size, vec2f(0.), size - 1.));
    let v = textureLoad(motion, src, 0);
    let flow = select(vec2f(0.), v.xy / size + params.delta, v.w > .5);
    let world = vec4f(textureLoad(scene, dst, 0).rgb, 1.);
    var hud = vec4f(0.);
    if params.has_view_ui > 0. && all(uv>=vec2f(0.)) && all(uv<vec2f(1.)) {
        hud = textureLoad(view_ui, dst-vec2i(params.viewport.xy), 0);
    }
    if params.has_ui > 0. {
        let front = textureLoad(overlay, dst, 0);
        hud = front + hud * (1. - front.a);
    }
    return Outputs(hud + world * (1. - hud.a), world, textureLoad(depth, src, 0), flow, hud);
}
