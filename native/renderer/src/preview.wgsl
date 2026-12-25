@group(0) @binding(0) var source: texture_2d<f32>;
@group(0) @binding(1) var linear_filter: sampler;
struct Corner { @builtin(position) pos:vec4f, @location(0) uv:vec2f }
@vertex fn vertex(@builtin(vertex_index) ix:u32)->Corner {
    let v=vec2f(f32(ix&2u),f32((ix<<1u)&2u));
    return Corner(vec4f(v*2.-1.,0.,1.),vec2f(v.x,1.-v.y));
}
@fragment fn preview(p:Corner)->@location(0) vec4f {
    // Stratify the footprint of a destination pixel across the source.
    let d=max(vec2f(0.),fwidth(p.uv)-1./vec2f(textureDimensions(source)))*.25;
    let e=d*vec2f(1.,-1.);
    let rgb=textureSampleLevel(source,linear_filter,p.uv+d,0.).rgb+
            textureSampleLevel(source,linear_filter,p.uv-d,0.).rgb+
            textureSampleLevel(source,linear_filter,p.uv+e,0.).rgb+
            textureSampleLevel(source,linear_filter,p.uv-e,0.).rgb;
    return vec4f(rgb*.25,1.);
}
