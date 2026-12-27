// Area filter for independent linear RGBA channels. Each view exposes one mip.
@group(0) @binding(0) var source: texture_2d<f32>;
@group(0) @binding(1) var linear_filter: sampler;

@vertex fn vertex(@builtin(vertex_index) ix:u32) -> @builtin(position) vec4f {
    return vec4f(vec2f(f32(ix&2u),f32((ix<<1u)&2u))*2.-1.,0.,1.);
}

@fragment fn reduce_level(@builtin(position) pixel:vec4f) -> @location(0) vec4f {
    let size = textureDimensions(source);
    let dst = max(size/2u,vec2u(1));
    if((size.x==1u || size.x%2u==0u) && (size.y==1u || size.y%2u==0u)) {
        return textureSampleLevel(source,linear_filter,pixel.xy/vec2f(dst),0.);
    }
    // A row of 2m+1 texels maps to m outputs. Pixel x covers three
    // texels with weights (m-x, m, x+1) / (2m+1). For 2m, omit the last.
    let at = vec2u(pixel.xy);
    let start = 2u*at;
    var result = vec4f(0.);
    let span = min(size, vec2u(2)+(size&vec2u(1)));
    for(var y=0u; y<span.y; y++) {
        for(var x=0u; x<span.x; x++) {
            let p = start+vec2u(x,y);
            let lo = max(at*size,p*dst);
            let hi = min((at+1u)*size,(p+1u)*dst);
            let weight = vec2f(hi-lo)/vec2f(size);
            result += textureLoad(source,vec2i(p),0)*weight.x*weight.y;
        }
    }
    return result;
}
