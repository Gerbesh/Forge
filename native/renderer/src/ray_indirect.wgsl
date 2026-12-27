// Cosine-weighted sampling cancels the Lambertian cosine / pi. Integrate
// incoming radiance in linear space before the receiver's albedo and exposure.
fn indirect_bounce(origin: vec3f, direction: vec3f, limit: f32) -> vec3f {
    var q: ray_query;
    // Mask 2 includes visible non-casters and excludes shadow-only proxies.
    rayQueryInitialize(&q,casters,RayDesc(0u,2u,0.,limit,origin,direction));
    while rayQueryProceed(&q) {}
    if (rayQueryGetCommittedIntersection(&q).kind == 0u) { return vec3f(0.); }
    let hit = rayQueryGetCommittedIntersection(&q);
    let material = hit_material(hit.instance_custom_index,hit.primitive_index,hit.barycentrics);
    let n = material.normal;
    if (dot(n,direction) >= 0.) { return vec3f(0.); }
    var color = material.tint;
    if (all(color <= vec3f(1.001))) {
        let point = origin + hit.t*direction;
        let p = Interpolated(vec4f(0.),point,n,color,0u);
        let ndl = max(dot(scene.sun.xyz,n),0.);
        var vis = 1.;
        // The secondary hit may be outside the camera and its shadow map.
        if (ndl > 0. && scene.sun_rgb_intensity.w > 0. && (scene.options.x & NO_DIRECTIONAL_SHADOWS)==0u) {
            let bias = max(.00006, length(point)*.000006);
            vis = sun_ray(point + bias*(n+scene.sun.xyz),scene.sun.xyz);
        }
        color *= irradiance(p,n,ndl,vis,true,1.);
    }
    let fraction = hit.t/limit;
    let falloff = 1. - fraction*fraction;
    return min(color,vec3f(64.)) * (falloff*falloff);
}

@fragment fn trace_indirect(@builtin(position) pos: vec4f) -> IndirectTargets {
    return trace_hemisphere(pos);
}
