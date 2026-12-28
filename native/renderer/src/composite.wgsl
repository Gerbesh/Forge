struct Scene {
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
    lens: vec4f,
    disk: vec4f,
    tile_masks: array<vec4u,512>,
    filters: vec4f,
};
@group(0) @binding(0) var<uniform> scene: Scene;
@group(0) @binding(1) var color: texture_2d<f32>;
@group(0) @binding(2) var depths: texture_depth_2d;
@group(0) @binding(3) var normals: texture_2d<f32>;
@group(0) @binding(4) var smooth_sampler: sampler;
@group(0) @binding(5) var lookup: texture_2d<f32>;
@group(0) @binding(6) var wrap_filter: sampler;
@group(0) @binding(7) var object_ids: texture_2d<u32>;
@group(0) @binding(8) var layers: texture_2d_array<f32>;
@group(0) @binding(9) var glow: texture_2d<f32>;

@vertex fn vertex(@builtin(vertex_index) ix: u32) -> @builtin(position) vec4f {
    return vec4f(vec2f(f32(ix & 2u), f32((ix << 1u) & 2u)) * 2. - 1., 0., 1.);
}
fn to_world(uv: vec2f, depth: f32) -> vec3f {
    let v = scene.world * vec4f(uv * vec2f(2.,-2.) + vec2f(-1.,1.), depth, 1.);
    return v.xyz / v.w;
}

// World-space footprint of one raster pixel on the local tangent plane.
// Works inside divergent material branches, including at a depth discontinuity.
// Columns are the world offsets for +X and +Y in the current raster.
fn surface_footprint(uv:vec2f, depth:f32, normal:vec3f) -> mat2x3f {
    let v = scene.world * vec4f(uv*vec2f(2.,-2.)+vec2f(-1.,1.),depth,1.);
    let p = v.xyz/v.w;
    let dx = scene.world[0].xyz-p*scene.world[0].w;
    let dy = scene.world[1].xyz-p*scene.world[1].w;
    let dz = scene.world[2].xyz-p*scene.world[2].w;
    let facing = dot(normal,dz);
    // Bound the footprint at a grazing angle or a zero normal.
    let safe = max(abs(facing),max(1e-12,length(dz)*1e-4));
    let ray = dz/select(-safe,safe,facing>=0.);
    let pixel = vec2f(2.,-2.)/(vec2f(textureDimensions(depths))*v.w*scene.origin_scale.w);
    return mat2x3f((dx-ray*dot(normal,dx))*pixel.x,(dy-ray*dot(normal,dy))*pixel.y);
}

fn contact(uv: vec2f, q: vec2i, dims: vec2f, normal: vec4f) -> f32 {
    if (normal.w < 0.5) {return 1.;}
    // The DXR/Vulkan ray pass has already attenuated the sky term before
    // direct lights and reflections. Do not apply a second screen-space mask.
    if (scene.filters.z > 0.) {
        if (scene.eye.w == 3.) { return textureLoad(color,q,0).r; }
        return 1.;
    }
    let depth = textureLoad(depths, q, 0);
    let p = to_world(uv, depth);
    let n = normal.xyz * 2. - 1.;
    let dx = length(to_world(uv + vec2f(1. / dims.x, 0.), depth) - p);
    let radius = clamp(0.26 / max(dx, 0.0001), 2., 38.);
    var sum = 0.;
    // Deterministic spiral prevents temporal noise in paused frames.
    var ray = vec2f(1.,0.);
    for (var i = 0; i < 12; i++) {
        let d = vec2i(round(ray * (0.9 + radius * (f32(i) / 12.))));
        let coord = clamp(q + d, vec2i(0), vec2i(dims) - 1);
        let point = to_world((vec2f(coord) + 0.5) / dims, textureLoad(depths,coord,0));
        let v = point - p;
        let dist = max(length(v), 0.001);
        let weight = max(0., 1. - dist * dist * 5.);
        sum += weight * max(0., dot(n,v) / dist - 0.085);
        ray = mat2x2f(vec2f(-0.73737,0.67549),vec2f(-0.67549,-0.73737)) * ray;
    }
    return max(0.52, 1. - sum * 0.16);
}

fn sample_rgb(uv: vec2f) -> vec3f {
    return textureSampleLevel(color, smooth_sampler, uv, 0.).rgb;
}
fn luma(c: vec3f) -> f32 {
    return sqrt(max(0., dot(c, vec3f(0.299,0.587,0.114))));
}
fn smooth_edges(uv: vec2f, texel: vec2f) -> vec3f {
    let c = sample_rgb(uv);
    if(scene.filters.x>0.){return c;}
    let nw = luma(sample_rgb(uv - texel));
    let ne = luma(sample_rgb(uv + texel * vec2f(1.,-1.)));
    let sw = luma(sample_rgb(uv + texel * vec2f(-1.,1.)));
    let se = luma(sample_rgb(uv + texel));
    let lo = min(luma(c),min(min(nw,ne),min(sw,se)));
    let hi = max(luma(c),max(max(nw,ne),max(sw,se)));
    if (hi-lo < max(0.052, hi*0.14)) {return c;}
    let dir = vec2f(sw+se-nw-ne, nw+sw-ne-se);
    let damp = max(0.01, (nw+ne+sw+se)*0.035);
    let stride = texel * clamp(dir / (min(abs(dir.x),abs(dir.y)) + damp), vec2f(-5.), vec2f(5.));
    let a = (sample_rgb(uv + stride/6.) + sample_rgb(uv - stride/6.)) * 0.5;
    let b = a * 0.5 + (sample_rgb(uv + stride*0.5) + sample_rgb(uv - stride*0.5)) * 0.25;
    let result = select(b,a,luma(b)<lo || luma(b)>hi);
    return mix(c,result,0.78);
}
// Optional per-fragment mask in the fourth byte of the color readback.
var<private> grade_alpha: f32 = 1.;
fn grade(rgb: vec3f, uv: vec2f, grade_texture: texture_2d<f32>, grade_sampler: sampler, grade_layers: texture_2d_array<f32>) -> vec3f {
    return rgb; // FORGE_GRADE
}
@fragment fn resolve(@builtin(position) p: vec4f) -> @location(0) vec4f {
    let dims = vec2f(textureDimensions(object_ids));
    let uv = p.xy / dims;
    let q = vec2i(p.xy);
    let normal = textureLoad(normals,q,0);
    let occlusion = contact(uv,q,dims,normal);
    let rgb = smooth_edges(uv,1. / dims);
    let mode = u32(scene.eye.w);
    if (mode == 1u) { return vec4f(normal.xyz, 1.); }
    if (mode == 2u) {
        let d = textureLoad(depths, q, 0);
        let v = clamp(1. - select(d,1.-d,scene.disk.z>0.) * 3.4, 0., 1.);
        return vec4f(vec3f(v), 1.);
    }
    if (mode == 3u) { return vec4f(vec3f(occlusion), 1.); }
    if (mode == 4u) { return vec4f(rgb, 1.); }
    let graded = grade(rgb * occlusion, uv, lookup, wrap_filter, layers);
    return vec4f(graded, grade_alpha);
}

// Separate entry point keeps the ordinary and diagnostic pipelines free of
// bloom reads. Blend into available channel headroom before the game's grade.
@fragment fn resolve_bloom(@builtin(position) p: vec4f) -> @location(0) vec4f {
    let dims = vec2f(textureDimensions(object_ids));
    let uv = p.xy / dims;
    let q = vec2i(p.xy);
    let occlusion = contact(uv,q,dims,textureLoad(normals,q,0));
    let base = smooth_edges(uv, 1. / dims) * occlusion;
    let bloom_uv = p.xy / (vec2f(textureDimensions(glow)) * 4.);
    let halo = textureSampleLevel(glow,smooth_sampler,bloom_uv,0.).rgb;
    let headroom = max(vec3f(1.) - base, vec3f(0.));
    let lit = base + headroom * (vec3f(1.) - exp(-0.16 * halo));
    let graded = grade(lit,uv,lookup,wrap_filter,layers);
    return vec4f(graded, grade_alpha);
}
