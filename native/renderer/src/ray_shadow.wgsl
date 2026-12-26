// The acceleration structure and deferred receiver both use render-local units.
@group(0) @binding(7) var casters: acceleration_structure;

fn shadow_ray(start: vec3f, direction: vec3f, limit: f32) -> f32 {
    var q: ray_query;
    // Terminate on the first hit. All submitted triangles are opaque.
    rayQueryInitialize(&q, casters, RayDesc(4u, 255u, 0., limit, start, direction));
    while rayQueryProceed(&q) {}
    return select(0., 1., rayQueryGetCommittedIntersection(&q).kind == 0u);
}

fn sun_ray(start: vec3f, direction: vec3f) -> f32 {
    return shadow_ray(start, direction, 1.e20);
}

fn point_visibility(pt: vec3f, normal: vec3f, delta: vec3f, d2: f32, power: f32) -> f32 {
    if ((scene.options.x & 2048u) == 0u || power <= 0.) { return 1.; }
    let bias = max(0.00006, length(pt) * 0.000006);
    if (d2 <= 9. * bias * bias) { return 1.; }
    let offset = bias * (normal + delta * inverseSqrt(d2));
    let segment = delta - offset;
    let distance = length(segment);
    // Stop before the light. The fixture behind it must not block this segment.
    return shadow_ray(pt + offset, segment / distance, distance - bias);
}

fn light_visibility(pt: vec3f, normal: vec3f, ndl: f32) -> f32 {
    if ((scene.options.x & NO_DIRECTIONAL_SHADOWS) != 0u) { return 1.; }
    if ((scene.options.x & 24u) == 0u) { return raster_visibility(pt, normal, ndl); }
    if (ndl <= 0.) { return 1.; }
    let sun = scene.sun.xyz;
    let bias = max(0.00006, length(pt) * 0.000006);
    let start = pt + bias * (normal + sun);
    if ((scene.options.x & 16u) == 0u) { return sun_ray(start, sun); }
    // Four stable samples in a disk perpendicular to the sun. Keep the basis
    // independent of the camera so the penumbra doesn't rotate as it moves.
    let axis = select(vec3f(0.,1.,0.), vec3f(1.,0.,0.), abs(sun.y) > 0.95);
    let u = normalize(cross(axis, sun)) * 0.008;
    let v = cross(sun, u);
    let a = u + v * 0.41;
    let b = v - u * 0.41;
    return (sun_ray(start, sun + a) + sun_ray(start, sun - a)
          + sun_ray(start, sun + b) + sun_ray(start, sun - b)) * 0.25;
}
