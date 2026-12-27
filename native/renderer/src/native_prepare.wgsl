// Declare the binding states at the handoff. Only a single pixel is
// rasterised. The recorder must replace the entire target on success.
@group(0) @binding(0) var colour: texture_2d<f32>;
@group(0) @binding(1) var depth: texture_depth_2d;
@group(0) @binding(2) var motion: texture_2d<f32>;
@group(0) @binding(3) var history: texture_2d<f32>;
@group(0) @binding(4) var prior_depth: texture_depth_2d;
@group(0) @binding(5) var diffuse: texture_2d<f32>;
@group(0) @binding(6) var specular: texture_2d<f32>;
@group(0) @binding(7) var normals: texture_2d<f32>;
@group(0) @binding(8) var distance_to_hit: texture_2d<f32>;
@group(0) @binding(9) var reactivity: texture_2d<f32>;
@vertex fn vertex(@builtin(vertex_index) ix: u32) -> @builtin(position) vec4f {
    return vec4f(vec2f(f32(ix & 2u), f32((ix << 1u) & 2u)) * 2. - 1., 0., 1.);
}
@fragment fn prepare() -> @location(0) vec4f {
    let p=vec2i(0);
    return textureLoad(colour,p,0)+textureLoad(motion,p,0)+vec4f(textureLoad(depth,p,0))
        +textureLoad(history,p,0)+vec4f(textureLoad(prior_depth,p,0))
        +textureLoad(diffuse,p,0)+textureLoad(specular,p,0)
        +textureLoad(normals,p,0)+textureLoad(distance_to_hit,p,0)+textureLoad(reactivity,p,0);
}
