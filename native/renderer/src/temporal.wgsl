// Display-referred colour, before overlays. Offsets and velocity are measured
// in scene pixels (positive Y down). History lives on the centred output grid.
@group(0) @binding(0) var source: texture_2d<f32>;
@group(0) @binding(1) var linear_filter: sampler;
@group(0) @binding(2) var previous: texture_2d<f32>;
@group(0) @binding(3) var motion: texture_2d<f32>;
@group(0) @binding(4) var current_id: texture_2d<u32>;
@group(0) @binding(5) var last_id: texture_2d<u32>;
@group(0) @binding(6) var last_depth: texture_depth_2d;
struct Parameters {
    shift: vec2f,
    last_shift: vec2f,
    scale: vec2f,
    available: f32,
    masks: f32,
};
@group(0) @binding(7) var<uniform> params: Parameters;
@group(0) @binding(8) var reactive: texture_2d<f32>;
@group(0) @binding(9) var last_reactive: texture_2d<f32>;

@vertex fn vertex(@builtin(vertex_index) i:u32)->@builtin(position) vec4f {
    return vec4f(vec2f(f32(i&2u),f32((i<<1u)&2u))*2.-1.,0.,1.);
}

// Alpha carries the effective number of samples. Displaying acceptance does
// not overwrite the history with debug colours.
@fragment fn accepted(@builtin(position) pixel:vec4f)->@location(0) vec4f {
    let reused=textureLoad(source,vec2i(pixel.xy),0).a>.125;
    return select(vec4f(1.,0.,0.,1.),vec4f(0.,1.,0.,1.),reused);
}

fn visible(p:vec2i,id:u32,z:f32,tolerance:f32,limit:vec2i)->bool {
    if(any(p<vec2i(0)) || any(p>limit)) {return false;}
    return textureLoad(last_id,p,0).r==id && abs(textureLoad(last_depth,p,0)-z)<=tolerance;
}

@fragment fn reconstruct(@builtin(position) pixel:vec4f)->@location(0) vec4f {
    let size=vec2f(textureDimensions(source));
    let limit=vec2i(size)-1;
    let centre=pixel.xy*params.scale;
    let spot=centre+params.shift;
    let at=clamp(vec2i(spot),vec2i(0),limit);
    let v=textureLoad(motion,at,0);
    // Velocity includes jitter and is in current pixels. Previous jitter,
    // visibility and depth use the previous frame's independent raster.
    let last_size=vec2f(textureDimensions(last_depth));
    let prior_limit=vec2i(last_size)-1;
    let delta=v.xy+params.shift-params.last_shift*(size/last_size);
    let prev_uv=(centre+delta)/size;
    let tolerance=max(.000002,.00099*v.z)+min(.0006,.65*fwidth(v.z));
    let id=textureLoad(current_id,at,0).r;

    // Clip the reprojected colour to the range around this pixel. Include
    // diagonals so a narrow slanted edge does not collapse on alternate phases.
    let here=textureLoad(source,at,0).rgb;
    var low=here;
    var high=here;
    for(var y=-1;y<=1;y++) {
        for(var x=-1;x<=1;x++){
            let q=clamp(at+vec2i(x,y),vec2i(0),limit);
            let sample_rgb=textureLoad(source,q,0).rgb;
            low=min(low,sample_rgb);
            high=max(high,sample_rgb);
        }
    }
    let spatial=textureSampleLevel(source,linear_filter,spot/size,0.).rgb;
    if(params.available==0. || v.w<.5 || any(prev_uv<vec2f(0.)) || any(prev_uv>vec2f(1.))){
        return vec4f(spatial,.1);
    }
    // Depth and ID were saved in the jittered input grid. A second surface
    // with an identical picking ID must still fail the depth test.
    let old_sample=(vec2f(at)+.5+v.xy)*(last_size/size);
    var good=visible(vec2i(floor(old_sample)),id,v.z,tolerance,prior_limit);
    if(!good && dot(delta,delta)<.04) {
        // A static silhouette can alternate coverage as the sample moves.
        // Check the other bilinear taps, never an unrelated distant pixel.
        let b=vec2i(floor(old_sample-.5));
        good=visible(b,id,v.z,tolerance,prior_limit) || visible(b+vec2i(1,0),id,v.z,tolerance,prior_limit)
          || visible(b+vec2i(0,1),id,v.z,tolerance,prior_limit) || visible(b+vec2i(1),id,v.z,tolerance,prior_limit);
    }
    if(!good){return vec4f(spatial,.1);}

    // Reject history on both the current effect and the surface it just
    // uncovered. The prior mask is in the old jittered raster, not output UV.
    var response=0.;
    let masks=u32(params.masks);
    if((masks&1u)!=0u) {
        response=textureLoad(reactive,at,0).r;
    }
    if((masks&2u)!=0u) {
        let q=clamp(vec2i(floor(old_sample)),vec2i(0),prior_limit);
        response=max(response,textureLoad(last_reactive,q,0).r);
    }
    let hist=textureSampleLevel(previous,linear_filter,prev_uv,0.);
    let old=clamp(hist.rgb,low,high);
    let speed=clamp(length(delta)*.22,0.,1.);
    // Favour samples near the output centre when enlarging the input. During
    // a camera turn limit the lifetime of colours carried across the screen.
    let d=(vec2f(at)+.5-spot)/params.scale;
    let quality=exp2(-2.8*dot(d,d));
    let current=mix(spatial,here,.35+.65*quality);
    let count=min(1.+hist.a*10.,mix(8.,3.,speed));
    let weight=clamp((.55+.9*quality)/count,.07,.8);
    // Responsive pixels should not carry a long history count into later frames.
    return vec4f(mix(old,current,mix(weight,1.,response)),mix(count,1.,response)*.1);
}
