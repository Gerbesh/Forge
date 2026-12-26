// Compiled with scene.wgsl. Particle time is explicit, never read from a device clock.
struct Emitter {
    origin_age: vec4f,
    extent_life: vec4f,
    velocity_spread: vec4f,
    acceleration_radius: vec4f,
    start_color: vec4f,
    end_color: vec4f,
    shape: vec4f,
    count: u32,
    seed: u32,
    flags: u32,
    restitution: f32,
    first: vec4u,
};
struct Emitters {
    counts: vec4u,
    items: array<Emitter>,
};
struct Sprite {
    clip: vec4f,
    axes: vec4f,
    color: vec4f,
};
@group(0) @binding(4) var<storage, read> sources: Emitters;
@group(0) @binding(5) var<storage, read_write> sprites: array<Sprite>;

// PCG permutation for repeatable spawn offsets and velocities.
fn particle_rng(seed: u32) -> u32 {
    let v = seed * 747796405u + 2891336453u;
    let bits = ((v >> ((v >> 28u) + 4u)) ^ v) * 277803737u;
    return bits ^ (bits >> 22u);
}
fn particle_vector(seed: u32) -> vec3f {
    let bits = vec3u(particle_rng(seed), particle_rng(seed+1u), particle_rng(seed+2u));
    return vec3f(bits >> vec3u(8)) * (2. / 16777216.) - 1.;
}

fn evaluate_particle(e: Emitter, slot: u32) -> Sprite {
    let hidden = Sprite(vec4f(0.,0.,-1.,1.), vec4f(0.), vec4f(0.));
    let life = e.extent_life.w;
    let elapsed = e.origin_age.w - e.shape.y * (f32(slot) / f32(e.count));
    if (elapsed < 0. || (elapsed >= life && (e.flags & 1u) == 0u)) { return hidden; }
    let cycle = floor(elapsed / life);
    let age = max(elapsed - cycle * life, 0.);
    let seed = particle_rng(slot ^ e.seed) + particle_rng(u32(cycle));
    let start = e.origin_age.xyz + particle_vector(seed) * e.extent_life.xyz;
    let speed = e.velocity_spread.xyz + particle_vector(seed+3u) * e.velocity_spread.w;
    let accel = e.acceleration_radius.xyz;
    var point = start + age * (speed + 0.5 * accel * age);
    var velocity = speed + accel * age;
    // Solve the first time of impact in world Y. The horizontal motion continues.
    if ((e.flags & 4u) != 0u && point.y < e.shape.w) {
        if (e.restitution == 0.) { return hidden; }
        let height = max(0., start.y - e.shape.w);
        let impact_speed = sqrt(max(0., speed.y*speed.y - 2.*accel.y*height));
        var hit = 0.;
        if (speed.y > 0.) {
            hit = (speed.y + impact_speed) / max(-accel.y, 1.e-20);
        } else {
            hit = (2.*height) / max(impact_speed - speed.y, 1.e-20);
        }
        let after = max(0., age - hit);
        velocity.y = impact_speed * e.restitution + accel.y * after;
        point.y = e.shape.w + after * (velocity.y - .5 * accel.y * after);
        if (point.y < e.shape.w) { return hidden; }
    }
    let t = clamp(age / life, 0., 1.);
    let radius = mix(e.acceleration_radius.w, e.shape.x, t);
    let rgba = mix(e.start_color, e.end_color, t);
    if (radius <= 0. || rgba.a <= 0.) { return hidden; }
    let local = (point - scene.origin_scale.xyz) * scene.origin_scale.w;
    let clip = scene.clip * vec4f(local, 1.);
    if (clip.w <= 0. || clip.z < 0. || clip.z > clip.w) { return hidden; }

    // Work in camera-plane units before applying the non-square projection.
    let rows = transpose(scene.clip);
    let scale = max(vec2f(length(rows[0].xyz), length(rows[1].xyz)), vec2f(1.e-20));
    var across = vec2f(radius, 0.);
    var along = vec2f(0., radius);
    if (e.shape.z > 0.) {
        let v = scene.clip * vec4f(velocity, 0.);
        let tangent = (v.xy - clip.xy * (v.w / clip.w)) / scale;
        let speed2d = length(tangent);
        if (speed2d > 1.e-6) {
            let axis = tangent / speed2d;
            across = vec2f(axis.y, -axis.x) * radius;
            along = axis * (radius + 0.5 * speed2d * e.shape.z);
        }
    }
    let axes = vec4f(across * scale, along * scale) * scene.origin_scale.w;
    // Premultiplied blending with zero destination attenuation for additive light.
    let color = vec4f(rgba.rgb * rgba.a, select(rgba.a, 0., (e.flags & 2u) != 0u));
    return Sprite(clip, axes, color);
}

@compute @workgroup_size(64)
fn update_particles(@builtin(global_invocation_id) index: vec3u) {
    let i = index.x;
    if (i >= sources.counts.x) { return; }
    // Preserve emitter and particle order even when workgroups finish out of order.
    var lo = 0u;
    var hi = sources.counts.y;
    while (lo + 1u < hi) {
        let mid = (lo + hi) / 2u;
        if (sources.items[mid].first.x <= i) { lo = mid; }
        else { hi = mid; }
    }
    let e = sources.items[lo];
    sprites[i] = evaluate_particle(e, i - e.first.x);
}

struct ParticleVarying {
    @builtin(position) clip: vec4f,
    @location(0) uv: vec2f,
    @location(1) color: vec4f,
};
@vertex fn particle_vertex(@builtin(vertex_index) i: u32, @location(0) clip: vec4f,
        @location(1) axes: vec4f, @location(2) color: vec4f) -> ParticleVarying {
    let uv = 2.*vec2f(f32(i & 1u), f32(i >> 1u)) - 1.;
    let offset = uv.x * axes.xy + uv.y * axes.zw;
    return ParticleVarying(clip + vec4f(offset,0.,0.), uv, color);
}
@fragment fn particle_pixel(p: ParticleVarying) -> @location(0) vec4f {
    let r2 = dot(p.uv, p.uv);
    let edge = clamp(fwidth(r2), .04, 1.);
    let falloff = max(1. - r2, 0.) * (1. - smoothstep(1.-edge, 1., r2));
    return p.color * falloff;
}
