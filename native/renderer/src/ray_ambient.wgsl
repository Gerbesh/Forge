// Opaque visibility in the diffuse hemisphere. The first pass traces only
// one receiver per 2x2 quad. RGB stores oct normal and occlusion, A validity.
@group(0) @binding(11) var ambient_hits: texture_2d<f32>;
@group(0) @binding(12) var indirect_light: texture_2d<f32>;

fn ao_normal(oct: vec2f) -> vec3f {
    let z = 1. - dot(abs(oct),vec2f(1.));
    return normalize(vec3f(oct - signs(oct)*max(-z,0.),z));
}

fn receiver(pixel: vec2i) -> vec3f {
    let uv = (vec2f(pixel)+.5) / vec2f(textureDimensions(surfaces));
    let p = scene.world * vec4f(uv*vec2f(2.,-2.)+vec2f(-1.,1.),textureLoad(surfaces,pixel,0),1.);
    return p.xyz / p.w;
}

fn ambient_blocker(origin: vec3f, direction: vec3f, radius: f32) -> f32 {
    var q: ray_query;
    // The nearest caster determines distance falloff, including off-screen
    // geometry. The sign selects all casters (1) or just the intersection
    // of visible and shadow-casting geometry (4). No TLAS rebuild on toggle.
    let mask = select(1u,4u,bitcast<f32>(scene.filters.w)<0.);
    rayQueryInitialize(&q,casters,RayDesc(0u,mask,0.,radius,origin,direction));
    while rayQueryProceed(&q) {}
    if (rayQueryGetCommittedIntersection(&q).kind == 0u) { return 0.; }
    return ambient_weight(rayQueryGetCommittedIntersection(&q).t,radius);
}

fn ambient_weight(distance_to_hit: f32, radius: f32) -> f32 {
    let fraction = distance_to_hit / radius;
    let falloff = 1. - fraction*fraction;
    return falloff*falloff;
}

fn hemisphere_sample(origin: vec3f, ray: vec3f, reach: f32, radius: f32) -> vec4f {
    // FORGE_GI_RAY
    return vec4f(vec3f(0.),ambient_blocker(origin,ray,radius));
}

struct IndirectTargets {
    @location(0) ao: vec4f,
    @location(1) radiance: vec4f,
}

fn trace_hemisphere(pos: vec4f) -> IndirectTargets {
    var result: IndirectTargets;
    let pixel = vec2i(pos.xy)*2;
    if (textureLoad(albedos,pixel,0).a != 1.) { return result; }
    let point = receiver(pixel);
    let radius = bitcast<f32>(scene.filters.z)*scene.origin_scale.w;
    let bias = max(.00006, length(point)*.000006);
    let reach = scene.indirect.x*scene.origin_scale.w;
    if (max(radius,reach) <= 2.*bias) { return result; }
    let oct = textureLoad(oct_normals,pixel,0).xy;
    let n = ao_normal(oct);
    let axis = select(vec3f(0.,1.,0.),vec3f(1.,0.,0.),abs(n.y)>.95);
    let u = normalize(cross(axis,n));
    let v = cross(n,u);
    // Stratify the unit disk and lift to a cosine-weighted hemisphere. Use
    // a fixed low-discrepancy rotation so held views never vary with time.
    let noise = fract(52.982 * fract(dot(floor(pos.xy),vec2f(.06711056,.00583715))));
    let angle = noise * 6.2831853;
    var disk = vec2f(cos(angle),sin(angle));
    var total = vec4f(0.);
    let gi = select(0.,reach,reach > 2.*bias);
    let ao = select(0.,radius,radius > 2.*bias);
    let start = point + n*bias;
    for (var i=0u;i<6u;i++) {
        let r2 = (f32(i)+.5)/6.;
        let ray = (u*disk.x + v*disk.y)*sqrt(r2) + n*sqrt(1.-r2);
        total += hemisphere_sample(start,ray,gi,ao);
        disk = mat2x2f(vec2f(-.7373689,.6754903),vec2f(-.6754903,-.7373689))*disk;
    }
    result.ao = vec4f(oct*.5+.5,total.w/6.,1.);
    result.radiance = vec4f(total.xyz/6.,1.);
    return result;
}

@fragment fn trace_ambient(@builtin(position) pos: vec4f) -> @location(0) vec4f {
    return trace_hemisphere(pos).ao;
}

fn ambient_visibility(p: Interpolated, n: vec3f) -> vec4f {
    let radius = bitcast<f32>(scene.filters.z)*scene.origin_scale.w;
    let reach = scene.indirect.x*scene.origin_scale.w;
    if (max(radius,reach) <= 0.) { return vec4f(0.,0.,0.,1.); }
    let pixel = vec2i(p.pos.xy);
    let center = pixel / 2;
    let end = vec2i(textureDimensions(ambient_hits))-1;
    // A tangent-plane test preserves floor/wall corners and prevents
    // transfer to a different layer with a parallel normal. Compare in
    // render space, keeping the threshold independent of depth convention.
    let tolerance = max(.00015,select(reach*.012,radius*.035,radius>0.));
    var indirect = vec3f(0.);
    var total = 0.;
    var weights = 0.;
    for (var y=-1;y<=1;y++) {
        for (var x=-1;x<=1;x++) {
            let at = clamp(center+vec2i(x,y),vec2i(0),end);
            let tap = textureLoad(ambient_hits,at,0);
            // An empty far-plane sample may unproject to infinity.
            if (tap.w == 0.) { continue; }
            let delta = receiver(at*2)-p.world;
            let plane = abs(dot(n,delta))/tolerance;
            let agreement = dot(n,ao_normal(tap.xy*2.-1.));
            let offset = vec2f(at*2-pixel);
            let weight = smoothstep(.72,.99,agreement)*max(0.,1.-plane)
                / (1. + dot(offset,offset)*.22);
            weights += weight;
            total += tap.z*weight;
            if (reach > 0.) { indirect += textureLoad(indirect_light,at,0).rgb*weight; }
        }
    }
    let visibility = 1. - abs(bitcast<f32>(scene.filters.w))*total/max(.0001,weights);
    return vec4f(indirect * (scene.indirect.y/max(.0001,weights)),visibility);
}
