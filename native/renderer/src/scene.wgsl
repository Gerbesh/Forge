const SHADOW_ID_FLAGS = 1024u;
const NO_DIRECTIONAL_SHADOWS = 32u;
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
    lens: array<vec4f, 2>,
    columns: array<vec4u, 256>,
    rows: array<vec4u, 256>,
    filters: vec4u,
    mirrors: array<vec4u, 64>,
    indirect: vec4f,
};
@group(0) @binding(0) var<uniform> scene: Scene;
struct RigidTransform {
    model: mat4x4f,
    tint: vec3f,
    id: u32,
};
@group(0) @binding(1) var<storage, read> transforms: array<RigidTransform>;
@group(0) @binding(2) var shadow_map: texture_depth_2d;
@group(0) @binding(3) var shadow_sampler: sampler_comparison;

struct Vertex {
    @location(0) point: vec3f,
    @location(1) normal: vec3f,
    @location(2) tint: vec3f,
    @location(3) id: u32,
};
struct Interpolated {
    @builtin(position) pos: vec4f,
    @location(0) world: vec3f,
    @location(1) normal: vec3f,
    @location(2) color: vec3f,
    @location(3) @interpolate(flat) id: u32,
};

fn apply_transform(input: Vertex) -> Vertex {
    var v = input;
    let ix = input.id - 0x20000000u;
    if (ix < scene.options.w) {
        let t = transforms[ix];
        v.point = (t.model * vec4f(input.point,1.)).xyz;
        v.normal = (t.model * vec4f(input.normal,0.)).xyz;
        v.tint = select(input.tint, t.tint, t.tint.x >= 0.);
        v.id = t.id;
    }
    return v;
}

@vertex fn shadow(input: Vertex) -> @builtin(position) vec4f {
    let v = apply_transform(input);
    if ((scene.options.x & SHADOW_ID_FLAGS) != 0u && (v.id & 0x40000000u) != 0u) {
        return vec4f(0.,0.,-1.,1.);
    }
    let local = (v.point - scene.origin_scale.xyz) * scene.origin_scale.w;
    return scene.light_clip * vec4f(local, 1.);
}

@vertex fn vertex(input: Vertex) -> Interpolated {
    return project_vertex(input);
}
fn linear_tint(tint: vec3f) -> vec3f {
    let c = max(tint, vec3f(0.));
    return select(pow((c + 0.055) / 1.055, vec3f(2.4)), c / 12.92, c <= vec3f(0.04045));
}

fn project_vertex(input: Vertex) -> Interpolated {
    let v = apply_transform(input);
    var p: Interpolated;
    p.world = (v.point - scene.origin_scale.xyz) * scene.origin_scale.w;
    p.pos = scene.clip * vec4f(p.world, 1.);
    p.normal = v.normal;
    p.color = linear_tint(v.tint);
    p.id = v.id;
    if ((scene.options.x & SHADOW_ID_FLAGS) != 0u) {
        p.id &= 0x3fffffffu;
        if ((v.id & 0x80000000u) != 0u) { p.pos = vec4f(0.,0.,-1.,1.); }
    }
    return p;
}

fn light_visibility(pt: vec3f, normal: vec3f, ndl: f32) -> f32 {
    // The light may be active without a shadow pass. Ignore prior frames.
    if ((scene.options.x & NO_DIRECTIONAL_SHADOWS) != 0u) { return 1.; }
    // Bias measured in world units. Move grazing receivers farther off the plane.
    let p = scene.light_clip * vec4f(pt + normal * (0.008 + 0.018 * (1. - ndl)), 1.);
    let uv = p.xy * vec2f(0.5,-0.5) + 0.5;
    if (p.z <= 0. || p.z >= 1. || any(uv <= vec2f(0.)) || any(uv >= vec2f(1.))) {
        return 1.;
    }
    // Five weights [1,3,4,3,1] per axis. Interpolate between adjacent
    // kernels, then combine pairs of texels into a single bilinear lookup.
    // The footprint moves continuously and still costs nine comparisons.
    let size = f32(textureDimensions(shadow_map).x);
    let st = uv * size - .5;
    let f = fract(st);
    let base = floor(st) + .5;
    let lo = 4. - 3.*f;
    let hi = 1. + 3.*f;
    let left = base - 2. + (3. - 2.*f) / lo;
    let mid = base + (3. + f) / 7.;
    let right = base + 2. + f / hi;
    let xs = vec3f(left.x, mid.x, right.x) / size;
    let ys = vec3f(left.y, mid.y, right.y) / size;
    let wx = vec3f(lo.x, 7., hi.x);
    let wy = vec3f(lo.y, 7., hi.y);
    var amount = 0.;
    for (var y = 0; y < 3; y++) {
        for (var x = 0; x < 3; x++) {
            amount += wx[x]*wy[y]*textureSampleCompareLevel(shadow_map, shadow_sampler,
                vec2f(xs[x], ys[y]), p.z - 0.00023);
        }
    }
    return amount / 144.;
}

struct Targets {
    @location(0) color: vec4f,
    @location(1) id: u32,
    @location(2) normal: vec4f,
};
struct Captured {
    @location(0) color: vec4f,
    @location(1) id: u32,
    @location(2) normal: vec4f,
    @location(3) light: vec4f,
};
fn surface_normal(raw: vec3f) -> vec3f {
    var n = raw * inverseSqrt(max(1.e-10, dot(raw, raw)));
    if (dot(n,n) < 0.01) { n = vec3f(0.,1.,0.); }
    return n;
}

// Secondary hits can lie outside the camera, so the primary pixel's light
// tile cannot reject any lights for them. The sphere test still applies.
fn irradiance(p: Interpolated, n: vec3f, ndl: f32, vis: f32, secondary: bool, ambient_visibility_factor: f32) -> vec3f {
    let sun = scene.sun.xyz;
    let hemi = mix(vec3f(0.325,0.28,0.24), vec3f(0.51,0.565,0.66), n.y * 0.5 + 0.5);
    // Cool reflected sky on the far side of the silhouette, warm key light.
    let sky = hemi + vec3f(0.09,0.115,0.15) * max(dot(n,-sun),0.);
    // Multipliers affect radiance only. A light switched off keeps its direction.
    let direct = scene.sun_rgb_intensity.rgb * scene.sun_rgb_intensity.w;
    let ambient = scene.ambient_rgb_exposure.rgb;
    var diffuse = sky * ambient * ambient_visibility_factor + vec3f(0.82,0.745,0.61) * ndl * vis * direct;
    let tile = vec2u(p.pos.xy) >> vec2u(5u);
    let active_lights = scene.columns[tile.x] & scene.rows[tile.y];
    for (var group = 0u; group*32u < u32(scene.sun.w); group++) {
        var bits = active_lights[group];
        if (secondary) { bits=0xffffffffu; }
        while (bits != 0u) {
            let i = group*32u + firstTrailingBit(bits);
            if (i>=u32(scene.sun.w)) { break; }
            bits &= bits-1u;
            let light = scene.lamps[2u*i];
            let delta = light.xyz - p.world;
            let d2 = dot(delta, delta);
            let r2 = light.w * light.w;
            if (d2 < r2) {
                let radiance = scene.lamps[2u*i + 1u];
                let cosine = max(0., dot(n,delta) * inverseSqrt(max(1.e-10,d2)));
                let fade = 1. - d2/r2;
                var weight = fade * fade;
                if (scene.lens[1].y > 0.) {
                    // Softened inverse-square in world units. The fourth-power
                    // range window reaches zero with a continuous first derivative.
                    let edge_light = 1. - (d2/r2)*(d2/r2);
                    let scale2 = scene.origin_scale.w * scene.origin_scale.w;
                    // A finite emitter removes the bright singularity near walls.
                    // Match both value and slope of the old falloff past sqrt(2)*radius.
                    let source2 = scene.lens[1].w * scale2;
                    let t = max(0., 1. - .5*d2 / max(1.e-16, source2));
                    let distance2 = d2 + .09 * scale2 + source2 * t * t;
                    weight = edge_light * edge_light * scale2 / max(1.e-16, distance2);
                }
                // FORGE_POINT_SHADOW
                diffuse += radiance.rgb * (cosine * radiance.w * weight);
            }
        }
    }
    return diffuse;
}

fn surface_lighting(base: vec3f, n: vec3f, eye: vec3f, ndl: f32, vis: f32, diffuse: vec3f) -> vec3f {
    let direct = scene.sun_rgb_intensity.rgb * scene.sun_rgb_intensity.w;
    let ambient = scene.ambient_rgb_exposure.rgb;
    let sun = scene.sun.xyz;
    let edge = pow(clamp(1. - abs(dot(n, eye)),0.,1.), 4.);
    let half_vec = normalize(sun + eye + vec3f(0.,1.e-6,0.));
    let spec = pow(max(dot(n,half_vec),0.), 18.) * vis * ndl;
    return (base * diffuse + vec3f(0.025 * spec) * direct
        + edge * vec3f(0.011,0.015,0.02) * ambient) * scene.ambient_rgb_exposure.w;
}

// The ordinary entry points do not export light, so they need no fourth attachment.
fn illuminate(p: Interpolated, n: vec3f, unlit: bool) -> Captured {
    let base = p.color;
    var out: Captured;
    out.id = p.id;
    out.normal = vec4f(n * 0.5 + 0.5, 1.);
    if (unlit) {
        out.color = vec4f(base, 1.);
        out.normal.a = 0.;
        out.light = vec4f(0., 0., 0., max(base.x,max(base.y,base.z)));
        return out;
    }
    let sun = scene.sun.xyz;
    let ndl = max(dot(sun,n), 0.);
    let vis = light_visibility(p.world, n, ndl);
    // The lower half is reserved for unlit pixels (see contact in composite).
    out.normal.a = 0.5 + 0.5 * vis;
    var local_ambient = 1.;
    var indirect = vec3f(0.);
    // FORGE_RAY_AMBIENT
    let diffuse = irradiance(p,n,ndl,vis,false,local_ambient) + indirect;
    if (scene.eye.w == 4.) {
        out.color = vec4f(diffuse * scene.ambient_rgb_exposure.w, 1.);
        return out;
    }
    var lit = surface_lighting(base,n,scene.eye.xyz,ndl,vis,diffuse);
    // FORGE_REFLECTIONS
    out.light = vec4f(diffuse * scene.ambient_rgb_exposure.w, max(lit.x,max(lit.y,lit.z)));
    // A soft shoulder preserves detail in bright painted surfaces.
    let rolled = vec3f(1.) - 0.25 * exp(-4. * max(lit - 0.75, vec3f(0.)));
    out.color = vec4f(select(lit, rolled, lit > vec3f(0.75)), 1.);
    return out;
}

@fragment fn shade(p: Interpolated) -> Targets {
    let c = illuminate(p, surface_normal(p.normal), any(p.color > vec3f(1.001)));
    return Targets(c.color, c.id, c.normal);
}
@fragment fn capture_surface(p: Interpolated) -> Captured {
    return illuminate(p, surface_normal(p.normal), any(p.color > vec3f(1.001)));
}

// The G-buffer stores an octahedral unit normal and a linear HDR albedo.
// Classify emissive pixels before conversion to half floats. ID zero is legal.
struct Material {
    @location(0) base: vec4f,
    @location(1) id: u32,
    @location(2) oct: vec2f,
};
fn signs(v: vec2f) -> vec2f {
    return select(vec2f(-1.), vec2f(1.), v >= vec2f(0.));
}
@fragment fn material(p: Interpolated) -> Material {
    return write_material(p);
}
fn write_material(p: Interpolated) -> Material {
    let n = surface_normal(p.normal);
    let xy = n.xy / max(dot(abs(n), vec3f(1.)), 1.e-8);
    let oct = select(xy, (1. - abs(xy.yx)) * signs(xy), n.z < 0.);
    let kind = select(1., 2., any(p.color > vec3f(1.001)));
    return Material(vec4f(p.color, kind), p.id, oct);
}

@group(0) @binding(4) var albedos: texture_2d<f32>;
@group(0) @binding(5) var oct_normals: texture_2d<f32>;
@group(0) @binding(6) var surfaces: texture_depth_2d;

@vertex fn screen(@builtin(vertex_index) ix: u32) -> @builtin(position) vec4f {
    return vec4f(vec2f(f32(ix & 2u), f32((ix << 1u) & 2u)) * 2. - 1., 0., 1.);
}
struct LitSurface {
    @location(0) color: vec4f,
    @location(1) normal: vec4f,
};
struct CapturedLight {
    @location(0) color: vec4f,
    @location(1) normal: vec4f,
    @location(2) light: vec4f,
};
fn light_at(pos: vec4f) -> Captured {
    let q = vec2i(pos.xy);
    let base = textureLoad(albedos, q, 0);
    if (base.a == 0.) { discard; }
    let xy = textureLoad(oct_normals, q, 0).xy;
    let z = 1. - dot(abs(xy), vec2f(1.));
    let n = normalize(vec3f(xy - signs(xy) * max(-z, 0.), z));
    // The inverse camera handles perspective, orthographic and reverse Z.
    let uv = pos.xy / vec2f(textureDimensions(surfaces));
    let clip = vec4f(uv * vec2f(2.,-2.) + vec2f(-1.,1.), textureLoad(surfaces, q, 0), 1.);
    let world = scene.world * clip;
    let p = Interpolated(pos, world.xyz / world.w, n, base.rgb, 0u);
    return illuminate(p, n, base.a == 2.);
}
@fragment fn resolve_light(@builtin(position) pos: vec4f) -> LitSurface {
    let lit = light_at(pos);
    return LitSurface(lit.color, lit.normal);
}
@fragment fn capture_light(@builtin(position) pos: vec4f) -> CapturedLight {
    let lit = light_at(pos);
    return CapturedLight(lit.color, lit.normal, lit.light);
}
