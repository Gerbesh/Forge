// A post-process between the scene HUD and a sharp foreground layer.
// Inputs and output use display-space values.
struct Params { a:vec4f, b:vec4f, c:vec4f, d:vec4f, separate:vec4u }
@group(0) @binding(0) var screen: texture_2d<f32>;
@group(0) @binding(1) var linear_filter: sampler;
@group(0) @binding(2) var foreground: texture_2d<f32>;
@group(0) @binding(3) var<uniform> params: Params;
@vertex fn vertex(@builtin(vertex_index) ix:u32)->@builtin(position) vec4f {
    return vec4f(vec2f(f32(ix&2u),f32((ix<<1u)&2u))*2.-1.,0.,1.);
}
fn filter_screen(pos:vec2f,uv:vec2f,base:vec3f,img:texture_2d<f32>,s:sampler,
                 a:vec4f,b:vec4f,c:vec4f,d:vec4f)->vec3f {
    return base; // FORGE_FILTER
}
@fragment fn resolve(@builtin(position) p:vec4f)->@location(0) vec4f {
    let uv=p.xy/vec2f(textureDimensions(screen));
    let bg=textureLoad(screen,vec2i(p.xy),0).rgb;
    let filtered=filter_screen(p.xy,uv,bg,screen,linear_filter,params.a,params.b,params.c,params.d);
    if (params.separate.x!=0u) { return vec4f(filtered,1.); }
    let front=textureLoad(foreground,vec2i(p.xy),0);
    return vec4f(filtered*(1.-front.a)+front.rgb,1.);
}
