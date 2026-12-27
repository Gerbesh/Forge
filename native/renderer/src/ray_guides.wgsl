// Export the same lobe that was actually integrated by the lighting pass.
// For a rough cone take the closest committed hit. A miss remains FP16_MAX.
var<private> distance_to_hit: f32 = 65504.;
var<private> reflectance: f32 = 0.;
var<private> linear_roughness: f32 = 1.;

struct GuidedLight {
    @location(0) color: vec4f,
    @location(1) normal: vec4f,
    @location(2) diffuse: vec4f,
    @location(3) specular: vec4f,
    @location(4) normal_roughness: vec4f,
    @location(5) hit_distance: f32,
};

@fragment fn resolve_guided(@builtin(position) pos: vec4f) -> GuidedLight {
    let lit = light_at(pos);
    let base = textureLoad(albedos,vec2i(pos.xy),0);
    let albedo = select(base.rgb,vec3f(0.),base.a == 2.);
    return GuidedLight(lit.color, lit.normal,
        vec4f(albedo * (1.-reflectance),1.), vec4f(vec3f(reflectance),1.),
        vec4f(lit.normal.xyz*2.-1.,linear_roughness),distance_to_hit);
}
