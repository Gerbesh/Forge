// Reconstruct the scene in display space before the full-resolution overlays.
// The linear sampler clamps to the border texels, including at the four corners.
@group(0) @binding(0) var source: texture_2d<f32>;
@group(0) @binding(1) var linear_filter: sampler;
struct Corner { @builtin(position) pos:vec4f, @location(0) uv:vec2f }
@vertex fn vertex(@builtin(vertex_index) ix:u32)->Corner {
    let v=vec2f(f32(ix&2u),f32((ix<<1u)&2u));
    return Corner(vec4f(v*2.-1.,0.,1.),vec2f(v.x,1.-v.y));
}
fn tap(p:vec2f)->vec3f {
    return textureSampleLevel(source,linear_filter,p,0.).rgb;
}
@fragment fn upscale(pixel:Corner)->@location(0) vec4f {
    let size=vec2f(textureDimensions(source));
    let at=pixel.uv*size-.5;
    let base=floor(at)+.5;
    let f=fract(at);
    // Separable Catmull-Rom. Both inner weights are positive, so each
    // pair along the outer rows and columns needs one bilinear fetch.
    let lo=-.5*f*(1.-f)*(1.-f);
    let hi=-.5*f*f*(1.-f);
    let inner=1.-lo-hi;
    let blend=(.5*f+f*f*(2.-1.5*f))/inner;
    let a=(base-1.)/size;
    let b=(base+blend)/size;
    let c=(base+2.)/size;
    let top=tap(a)*lo.x+tap(vec2f(b.x,a.y))*inner.x+tap(vec2f(c.x,a.y))*hi.x;
    let bottom=tap(vec2f(a.x,c.y))*lo.x+tap(vec2f(b.x,c.y))*inner.x+tap(c)*hi.x;
    let p=base/size;
    let q=(base+1.)/size;
    let nw=tap(p);
    let ne=tap(vec2f(q.x,p.y));
    let sw=tap(vec2f(p.x,q.y));
    let se=tap(q);
    let centre=mix(mix(nw,ne,blend.x),mix(sw,se,blend.x),blend.y);
    let middle=tap(vec2f(a.x,b.y))*lo.x+centre*inner.x+tap(vec2f(c.x,b.y))*hi.x;
    let rgb=top*lo.y+middle*inner.y+bottom*hi.y;
    // Do not introduce bright or dark outlines beyond the four neighbours.
    return vec4f(clamp(rgb,min(min(nw,ne),min(sw,se)),max(max(nw,ne),max(sw,se))),1.);
}
