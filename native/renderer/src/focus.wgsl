// The same uniform buffer as the composite pass, with two extra lens vectors.
struct Camera {
    clip: mat4x4f,
    light_clip: mat4x4f,
    world: mat4x4f,
    sun: vec4f,
    eye: vec4f,
    sun_rgb_intensity: vec4f,
    ambient_rgb_exposure: vec4f,
    origin_scale: vec4f,
    lamps: array<vec4f, 256>,
    options: vec4u,
    grade_parameters: vec4f,
    limits: vec4f,
    disk: vec4f,
};
@group(0) @binding(0) var<uniform> camera: Camera;
@group(0) @binding(1) var color: texture_2d<f32>;
@group(0) @binding(2) var depths: texture_depth_2d;
@group(0) @binding(3) var linear_filter: sampler;

@vertex fn vertex(@builtin(vertex_index) ix: u32) -> @builtin(position) vec4f {
    return vec4f(vec2f(f32(ix & 2u), f32((ix << 1u) & 2u)) * 2. - 1., 0., 1.);
}

@fragment fn focus(@builtin(position) p: vec4f) -> @location(0) vec4f {
    let q = vec2i(p.xy);
    let centre = textureLoad(color,q,0);
    let dims = vec2f(textureDimensions(color));
    let uv = p.xy / dims;
    let d = textureLoad(depths,q,0);
    let point = camera.world * vec4f(uv * vec2f(2.,-2.) + vec2f(-1.,1.),d,1.);
    let z = -dot(camera.eye.xyz,point.xyz) / (point.w * camera.origin_scale.w);
    let f = camera.limits;
    let near = select(0.,(f.x - z) / max(f.y,1.e-6),f.y > 0.);
    let far = select(0.,(z - f.z) / max(f.w,1.e-6),f.w > 0.);
    let r = camera.disk.x * clamp(max(near,far),0.,1.);
    if (r < .25) { return centre; }
    // A fixed spiral in linear light. Do not mix the application's alpha mask.
    let step = vec2f(r)/dims;
    var dir = vec2f(1.,0.);
    var sum = centre.rgb;
    let turn = mat2x2f(vec2f(-.7373689,.6754903),vec2f(-.6754903,-.7373689));
    for (var i=0; i<20; i++) {
        let offset = step * dir * sqrt((f32(i)+.5)/20.);
        sum += textureSampleLevel(color,linear_filter,uv+offset,0.).rgb;
        dir = turn * dir;
    }
    return vec4f(sum / 21.,centre.a);
}
