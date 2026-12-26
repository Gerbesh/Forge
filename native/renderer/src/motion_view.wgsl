@group(0) @binding(0) var vectors:texture_2d<f32>;
@vertex fn vertex(@builtin(vertex_index) i:u32)->@builtin(position) vec4f {
    return vec4f(vec2f(f32(i&2u),f32((i<<1u)&2u))*2.-1.,0.,1.);
}
@fragment fn display(@builtin(position) p:vec4f)->@location(0) vec4f {
    let v=textureLoad(vectors,vec2i(p.xy),0);
    if(v.w<.5) {return vec4f(0.,0.,0.,1.);}
    let speed=length(v.xy);
    let direction=v.xy/max(speed,.0001);
    let tint=vec3f(direction.x,-.5*direction.x+.866*direction.y,-.5*direction.x-.866*direction.y);
    let base=vec3f(.012,.024,.044);
    return vec4f(mix(base,.48+.47*tint,clamp(log2(1.+speed)*.24,0.,1.)),1.);
}
