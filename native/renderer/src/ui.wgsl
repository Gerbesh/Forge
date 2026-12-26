// Screen pixels, top left origin. Back-to-front source-over in display space.
struct Item {
    rect: vec4f,
    clip: vec4f,
    color: vec4f,
    detail: vec4f,
    style: vec4f,
}
@group(0) @binding(0) var<storage, read> elements: array<Item>;
@group(0) @binding(1) var<uniform> viewport: vec4f;
@group(0) @binding(2) var mask: texture_2d<f32>;

struct Corner {
    @builtin(position) pos: vec4f,
    @location(0) @interpolate(flat) item: u32,
}

@vertex fn vertex(@builtin(vertex_index) i: u32, @builtin(instance_index) index: u32) -> Corner {
    let q = elements[index];
    let uv = vec2f(f32(i&1u),f32(i>>1u));
    let p = q.rect.xy + uv*q.rect.zw;
    return Corner(vec4f(p*viewport.xy+vec2f(-1.,1.),0.,1.),index);
}

@fragment fn paint(input: Corner) -> @location(0) vec4f {
    let q = elements[input.item];
    let p = input.pos.xy;
    if any(p < q.clip.xy) || any(p >= q.clip.zw) { discard; }
    var alpha = 1.;
    if q.style.x == 1. {
        let local = (p-q.rect.xy)/q.rect.zw;
        let texel = vec2i(floor(q.detail.xy + local*q.detail.zw));
        alpha = textureLoad(mask,texel,0).r;
    } else if q.style.x == 2. {
        let a = p-q.detail.xy;
        let v = q.detail.zw-q.detail.xy;
        let t = clamp(dot(a,v)/max(dot(v,v),.00001),0.,1.);
        alpha = clamp(.5+q.style.z*.5-length(a-t*v),0.,1.);
    } else {
        let half_size = q.rect.zw*.5;
        let r = min(q.style.y,min(half_size.x,half_size.y));
        let v = abs(p-q.rect.xy-half_size)-half_size+r;
        let d = length(max(v,vec2f(0.)))+min(max(v.x,v.y),0.)-r;
        alpha = clamp(.5-d,0.,1.);
        if q.style.z > 0. {
            alpha -= clamp(.5-d-q.style.z,0.,1.);
        }
    }
    let opacity = alpha*q.color.a;
    return vec4f(q.color.rgb*opacity,opacity);
}
