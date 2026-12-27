// Forge lends a UNORM colour view, an RGBA velocity/validity buffer and
// depth in DEPTH_STENCIL_READ_ONLY. Convert into XeSS's input layouts.
struct Grid { uint2 size; float2 removeJitter; uint masked; };
[[vk::push_constant]] Grid grid;
[[vk::binding(0)]] Texture2D<float4> colour;
#ifdef INPUT_PASS
[[vk::binding(1)]] Texture2D<float4> velocity;
[[vk::binding(2)]] Texture2D<float> depth;
[[vk::binding(3)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> target;
[[vk::binding(4)]] [[vk::image_format("rg16f")]] RWTexture2D<float2> motion;
[[vk::binding(5)]] [[vk::image_format("r32f")]] RWTexture2D<float> deviceDepth;
[[vk::binding(6)]] Texture2D<float> sourceMask;
[[vk::binding(7)]] [[vk::image_format("r8")]] RWTexture2D<float> mask;
#else
[[vk::binding(3)]] [[vk::image_format("rgba8")]] RWTexture2D<float4> target;
#endif

[numthreads(8,8,1)]
void main(uint3 p : SV_DispatchThreadID)
{
    if (any(p.xy >= grid.size)) return;
    float3 c = saturate(colour[p.xy].rgb);
#ifdef INPUT_PASS
    float4 v = velocity[p.xy];
    motion[p.xy] = v.w > .5 ? v.xy + grid.removeJitter : 0.;
    deviceDepth[p.xy] = depth[p.xy];
    mask[p.xy] = grid.masked ? sourceMask[p.xy] : 0.;
    float3 rgb = lerp(pow((c+.055)/1.055, 2.4), c/12.92, step(c,.04045));
#else
    float3 rgb = lerp(1.055*pow(c,1./2.4)-.055, 12.92*c, step(c,.0031308));
#endif
    target[p.xy] = float4(rgb,1.);
}
