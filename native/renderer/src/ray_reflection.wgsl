// Single-bounce dielectric and mirror reflections. Bound only for views with
// explicit reflection materials. No history or screen colour is read here.
@group(0) @binding(8) var object_ids: texture_2d<u32>;
@group(0) @binding(9) var<storage,read> fixed_hits: array<vec4u>;
@group(0) @binding(10) var<storage,read> moving_hits: array<vec4u>;

@group(0) @binding(13) var coating_map: texture_2d<f32>;
@group(0) @binding(14) var coating_sampler: sampler;

fn coverage(id: u32, world: vec3f, normal: vec3f, grade_texture: texture_2d<f32>, grade_sampler: sampler) -> f32 {
    return 1.; // FORGE_COVERAGE
}

fn coating(id: u32) -> vec3f {
    var lo = 0u;
    var hi = scene.filters.y;
    while lo < hi {
        let mid = (lo + hi) >> 1u;
        let item = scene.mirrors[mid];
        if (item.x == id) { return bitcast<vec3f>(item.yzw); }
        if (item.x < id) { lo = mid + 1u; } else { hi = mid; }
    }
    return vec3f(0.);
}

fn hit_vertex(index: u32, moving: bool) -> vec4u {
    if (moving) { return moving_hits[index]; }
    return fixed_hits[index];
}

struct MaterialHit { tint: vec3f, normal: vec3f }

fn hit_material(instance: u32, primitive: u32, uv: vec2f) -> MaterialHit {
    let moving = (instance & 1u) != 0u;
    // Visible casters start at zero. Non-caster bases are biased by two.
    let base = max(2u,instance >> 1u) - 2u;
    let first = (base + primitive) * 3u;
    let a = hit_vertex(first,moving);
    let b = hit_vertex(first+1u,moving);
    let c = hit_vertex(first+2u,moving);
    let weights = vec3f(1.-uv.x-uv.y,uv);
    let tint = linear_tint(bitcast<vec3f>(a.xyz)) * weights.x
             + linear_tint(bitcast<vec3f>(b.xyz)) * weights.y
             + linear_tint(bitcast<vec3f>(c.xyz)) * weights.z;
    let n = surface_normal(unpack4x8snorm(a.w).xyz*weights.x
                             + unpack4x8snorm(b.w).xyz*weights.y
                             + unpack4x8snorm(c.w).xyz*weights.z);
    return MaterialHit(tint,n);
}

fn bounce(origin: vec3f, direction: vec3f, limit: f32, sky: vec3f) -> vec3f {
    var q: ray_query;
    // Mask 2 includes visible non-casters. Need closest hit, not the first
    // candidate. Primary visibility and object picking stay in the G-buffer.
    rayQueryInitialize(&q,casters,RayDesc(0u,2u,0.,limit,origin,direction));
    while rayQueryProceed(&q) {}
    // Inspect only the tag on a miss. Keep the full intersection read inside
    // the hit path. Eager instance fetches can fault on llvmpipe 25.2.8
    // when neighbouring cone rays miss the geometry.
    if (rayQueryGetCommittedIntersection(&q).kind == 0u) { return sky; }
    let hit = rayQueryGetCommittedIntersection(&q);
    // FORGE_HIT_DISTANCE
    let material = hit_material(hit.instance_custom_index,hit.primitive_index,hit.barycentrics);
    let tint = material.tint;
    var color = tint;
    if (all(tint <= vec3f(1.001))) {
        let n = material.normal;
        let point = origin + hit.t * direction;
        let p = Interpolated(vec4f(0.),point,n,tint,0u);
        let ndl = max(dot(scene.sun.xyz,n),0.);
        let vis = light_visibility(point,n,ndl);
        let diffuse = irradiance(p,n,ndl,vis,true,1.);
        color = surface_lighting(tint,n,-direction,ndl,vis,diffuse);
    }
    return mix(color,sky,smoothstep(limit*.85,limit,hit.t));
}

fn reflect_surface(p: Interpolated, normal: vec3f, lit: vec3f) -> vec3f {
    let id = textureLoad(object_ids,vec2i(p.pos.xy),0).x;
    let material = coating(id);
    if (material.x == 0.) { return lit; }
    let world = p.world/scene.origin_scale.w + scene.origin_scale.xyz;
    let amount = clamp(coverage(id,world,normal,coating_map,coating_sampler),0.,1.);
    if (amount <= 0.) { return lit; }
    // Derivative of the inverse projection at this pixel. Works with off-axis
    // perspective, parallel rays, jittered matrices and inverted depth.
    let z = scene.world[2];
    let sign_z = select(1.,-1.,scene.lens[1].z > 0.);
    let incoming = normalize((z.xyz - p.world*z.w) * sign_z);
    let n = select(normal,-normal,dot(incoming,normal)>0.);
    let ray = reflect(incoming,n);
    let bias = max(.00006, length(p.world)*.000006);
    let limit = select(1.e20,material.z*scene.origin_scale.w,material.z>0.);
    if (limit <= bias) { return lit; }
    let start = p.world + bias * (n + ray);
    let sky = mix(vec3f(.28,.29,.32),vec3f(.48,.65,.87),clamp(ray.y,0.,1.))
            * scene.ambient_rgb_exposure.rgb * scene.ambient_rgb_exposure.w;
    let rough = material.y;
    var incoming_light = vec3f(0.);
    if (rough <= .001) {
        incoming_light = bounce(start,ray,limit,sky);
    } else {
        // Four stratified samples in a cone. Rotate the pattern per pixel
        // without using the frame number, so stationary views do not flicker.
        let axis = select(vec3f(0.,1.,0.),vec3f(1.,0.,0.),abs(ray.y)>.95);
        let u = normalize(cross(axis,ray));
        let v = cross(ray,u);
        let spin = fract(52.982 * fract(dot(floor(p.pos.xy),vec2f(.06711056,.00583715)))) * 6.2831853;
        for (var i=0u; i<4u; i++) {
            let angle = spin + f32(i)*2.399963;
            let radius = sqrt((f32(i)+.5)*.25)*rough*rough;
            let sample_dir = normalize(ray + radius*(cos(angle)*u+sin(angle)*v));
            let dir = select(ray,sample_dir,dot(n,sample_dir)>0.);
            incoming_light += .25*bounce(start,dir,limit,sky);
        }
    }
    let grazing = pow(clamp(1. + dot(incoming,n),0.,1.),5.);
    let fresnel = amount * mix(material.x, max(material.x,1.-rough),grazing);
    // FORGE_REFLECTANCE
    return mix(lit,incoming_light,fresnel);
}
