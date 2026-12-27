struct DiffuseHit {
    t: f32,
    instance: u32,
    primitive: u32,
    uv: vec2f,
}

fn diffuse_hit(origin: vec3f, direction: vec3f, limit: f32, mask: u32) -> DiffuseHit {
    var q: ray_query;
    rayQueryInitialize(&q,casters,RayDesc(0u,mask,0.,limit,origin,direction));
    while rayQueryProceed(&q) {}
    if (rayQueryGetCommittedIntersection(&q).kind == 0u) {
        return DiffuseHit(-1.,0u,0u,vec2f(0.));
    }
    let h = rayQueryGetCommittedIntersection(&q);
    return DiffuseHit(h.t,h.instance_custom_index,h.primitive_index,h.barycentrics);
}

// Cosine-weighted sampling cancels the Lambertian cosine / pi. Integrate
// incoming radiance in linear space before the receiver's albedo and exposure.
fn shade_indirect(origin: vec3f, direction: vec3f, limit: f32, hit: DiffuseHit) -> vec3f {
    let material = hit_material(hit.instance,hit.primitive,hit.uv);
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
    return min(color,vec3f(64.)) * ambient_weight(hit.t,limit);
}

// RGB is incoming diffuse radiance. Alpha holds ambient occlusion. Trace
// the union first and only retrace if the nearest hit serves one term alone.
fn indirect_bounce(origin: vec3f, direction: vec3f, limit: f32, radius: f32) -> vec4f {
    let proxies = radius > 0. && bitcast<f32>(scene.filters.w) >= 0.;
    var hit = diffuse_hit(origin,direction,max(radius,limit),select(2u,3u,proxies));
    if (hit.t < 0.) { return vec4f(0.); }
    let tag = hit.instance >> 1u;
    var ao = 0.;
    if (radius > 0. && hit.t <= radius) {
        if (tag >= 2u) {
            // A visible non-caster can hide a wall from the first query.
            ao = ambient_blocker(origin,direction,radius);
        } else {
            ao = ambient_weight(hit.t,radius);
        }
    }
    if (hit.t > limit) { return vec4f(vec3f(0.),ao); }
    if (tag == 1u) {
        // A shadow proxy cannot supply the visible material for the bounce.
        hit = diffuse_hit(origin,direction,limit,2u);
        if (hit.t < 0.) { return vec4f(vec3f(0.),ao); }
    }
    return vec4f(shade_indirect(origin,direction,limit,hit),ao);
}

@fragment fn trace_indirect(@builtin(position) pos: vec4f) -> IndirectTargets {
    return trace_hemisphere(pos);
}
