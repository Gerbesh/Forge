// Linear RGBA16F ping-pong. Each invocation writes one quarter-resolution pixel.
@group(0) @binding(0) var source: texture_2d<f32>;
@group(0) @binding(1) var destination: texture_storage_2d<rgba16float, write>;

@compute @workgroup_size(8, 8)
fn extract(@builtin(global_invocation_id) id: vec3u) {
    if (any(id.xy >= textureDimensions(destination))) { return; }
    let dims = textureDimensions(source);
    let origin = 4u * id.xy;
    var sum = vec3f(0.);
    // Apply the knee before averaging, preserving fine bright edges and small markers.
    // Clamp the last partial tile to extend edge values instead of reading outside it.
    for (var y = 0u; y < 4u; y++) {
        for (var x = 0u; x < 4u; x++) {
            let at = min(origin + vec2u(x,y), dims - 1u);
            let rgb = clamp(textureLoad(source, at, 0).rgb, vec3f(0.), vec3f(4.));
            let peak = max(max(rgb.r,rgb.g),rgb.b);
            let luminance = dot(rgb, vec3f(0.2126,0.7152,0.0722));
            let knee = smoothstep(0.70,1.0,peak);
            sum += rgb * knee * (0.25 + 0.75 * smoothstep(0.28,0.9,luminance));
        }
    }
    textureStore(destination, id.xy, vec4f(sum / 16., 1.));
}

// Separable, normalized 17-tap Gaussian (sigma 2.9, or 11.6 display pixels).
const weights = array<f32,9>(0.13801118, 0.13004515, 0.10880122, 0.08082266,
    0.05330799, 0.03121844, 0.01623266, 0.00749425, 0.00307204);

fn blur(at: vec2u, axis: vec2i) {
    if (any(at >= textureDimensions(destination))) { return; }
    let here = vec2i(at);
    let limit = vec2i(textureDimensions(source)) - 1;
    var sum = textureLoad(source,here,0).rgb * weights[0];
    for (var i = 1; i <= 8; i++) {
        let delta = axis * i;
        let a = textureLoad(source, max(here - delta, vec2i(0)), 0).rgb;
        let b = textureLoad(source, min(here + delta, limit), 0).rgb;
        sum += (a + b) * weights[i];
    }
    textureStore(destination, at, vec4f(sum, 1.));
}

@compute @workgroup_size(8, 8)
fn horizontal(@builtin(global_invocation_id) id: vec3u) {
    blur(id.xy, vec2i(1,0));
}
@compute @workgroup_size(8, 8)
fn vertical(@builtin(global_invocation_id) id: vec3u) {
    blur(id.xy, vec2i(0,1));
}
