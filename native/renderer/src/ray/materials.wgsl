// The camera and the ray geometry share the original 40-byte vertices and
// transform palette. Two windows per source cover 6M vertices even when a
// storage binding is limited to 128 MiB. A window ends on a vertex boundary.
@group(0) @binding(8) var<storage,read> fixed_lo: array<u32>;
@group(0) @binding(9) var<storage,read> fixed_hi: array<u32>;
@group(0) @binding(10) var<storage,read> stream_lo: array<u32>;
@group(0) @binding(11) var<storage,read> stream_hi: array<u32>;
@group(0) @binding(12) var<storage,read> jobs: array<u32>;
@group(0) @binding(13) var<storage,read_write> positions: array<f32>;
@group(0) @binding(14) var<storage,read_write> materials: array<vec4u>;

fn word(page: u32, at: u32) -> u32 {
    switch page {
        case 0u: { return fixed_lo[at]; }
        case 1u: { return fixed_hi[at]; }
        case 2u: { return stream_lo[at]; }
        default: { return stream_hi[at]; }
    }
}

fn triple(page: u32, at: u32) -> vec3f {
    return bitcast<vec3f>(vec3u(word(page,at),word(page,at+1u),word(page,at+2u)));
}

@compute @workgroup_size(128)
fn expand_materials(@builtin(global_invocation_id) id: vec3u) {
    let dst = id.x;
    if (dst >= arrayLength(&positions)/3u) { return; }
    let job = jobs[1u+dst/3u];
    let index = (job & 0x7fffffffu) + dst%3u;
    let per_page = 3200000u;
    let page = ((job >> 31u) << 1u) + index/per_page;
    let at = (index%per_page)*10u;
    let v = apply_transform(Vertex(triple(page,at),triple(page,at+3u),triple(page,at+6u),word(page,at+9u)));
    positions[dst*3u] = v.point.x;
    positions[dst*3u+1u] = v.point.y;
    positions[dst*3u+2u] = v.point.z;
    let normal = v.normal * inverseSqrt(max(1.e-30,dot(v.normal,v.normal)));
    materials[jobs[0]+dst] = vec4u(bitcast<vec3u>(v.tint),pack4x8snorm(vec4f(normal,0.)));
}
