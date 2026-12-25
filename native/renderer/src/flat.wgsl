// Flat artwork uses an orthographic XY camera and ordered layers. No light or shadow resources.
struct Camera { clip: mat4x4f };
@group(0) @binding(0) var<uniform> camera: Camera;
struct Varyings {
    @builtin(position) pos: vec4f,
    @location(0) rgb: vec3f,
    @location(1) @interpolate(flat) id: u32,
};
@vertex fn vertex(@location(0) pos: vec3f, @location(2) tint: vec3f, @location(3) id: u32) -> Varyings {
    var p: Varyings;
    p.pos = camera.clip * vec4f(pos,1.);
    let c = max(tint, vec3f(0.));
    p.rgb = select(pow((c + 0.055)/1.055,vec3f(2.4)),c/12.92,c<=vec3f(0.04045));
    p.id = id;
    return p;
}
struct Targets {
    @location(0) color: vec4f,
    @location(1) id: u32,
    @location(2) normal: vec4f,
};
@fragment fn paint(p: Varyings) -> Targets {
    return Targets(vec4f(p.rgb,1.),p.id,vec4f(.5,.5,1.,0.));
}
