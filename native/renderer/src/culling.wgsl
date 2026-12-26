// Compiled with scene.wgsl so the view, light and palette share the vertex shader ABI.
struct Cluster {
    lo: vec3f,
    first: u32,
    hi: vec3f,
    count: u32,
    model: u32,
    length: u32, // Active prefix length, read only from the first record.
};
@group(0) @binding(4) var<storage, read> clusters: array<Cluster>;
@group(0) @binding(5) var<storage, read_write> commands: array<vec4u>;

// Only reject when every corner lies beyond the same clip plane.
// WebGPU uses 0 <= z <= w, including for a reverse-Z camera.
fn outside(p: vec4f) -> u32 {
    let eps = 0.00002 * max(1., abs(p.w));
    let low = select(vec3u(0), vec3u(1,2,4), p.xyz < vec3f(-p.w,-p.w,0.) - eps);
    let high = select(vec3u(0), vec3u(8,16,32), p.xyz > vec3f(p.w + eps));
    return low.x | low.y | low.z | high.x | high.y | high.z;
}

@compute @workgroup_size(64)
fn cull(@builtin(global_invocation_id) index: vec3u) {
    let n = clusters[0].length;
    let i = index.x;
    if (i >= n) { return; }
    let b = clusters[i];
    let shadows_enabled = (scene.options.x & NO_DIRECTIONAL_SHADOWS) == 0u;
    var camera = 0u;
    var light = 0u;
    // Mixed transform spaces and invalid bounds always go to the vertex stage.
    if (b.model != 0xffffffffu) {
        camera = 63u;
        light = select(0u, 63u, shadows_enabled);
        for (var k = 0u; k < 8u; k++) {
            var point = select(b.lo, b.hi, (vec3u(k) & vec3u(1,2,4)) != vec3u(0));
            if (b.model < scene.options.w) {
                point = (transforms[b.model].model * vec4f(point,1.)).xyz;
            }
            let local = (point - scene.origin_scale.xyz) * scene.origin_scale.w;
            camera &= outside(scene.clip * vec4f(local, 1.));
            if (shadows_enabled) { light &= outside(scene.light_clip * vec4f(local, 1.)); }
            if ((camera | light) == 0u) { break; }
        }
    }
    // Preserve source order, first_vertex and instance 0 for ties, picks and motion.
    commands[i] = vec4u(select(0u, b.count, camera == 0u), 1u, b.first, 0u);
    commands[n+i] = vec4u(select(0u, b.count, shadows_enabled && light == 0u), 1u, b.first, 0u);
}
