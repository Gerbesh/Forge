// Colour arrives through a BGRA sRGB view. The hardware decodes it to
// linear RGB on load. The final UAV is UNORM, so encode RGB explicitly.
Texture2D<float4> colour : register(t0);
RWTexture2D<float4> target : register(u0);
cbuffer Grid : register(b0) { uint2 size; float2 removeJitter; }

#ifdef INPUT_PASS
Texture2D<float4> velocity : register(t1);
RWTexture2D<float2> motion : register(u1);

[RootSignature("RootConstants(num32BitConstants=4,b0),DescriptorTable(SRV(t0,numDescriptors=2),UAV(u0,numDescriptors=2))")]
[numthreads(8,8,1)]
void main(uint3 p : SV_DispatchThreadID)
{
    if (any(p.xy >= size)) return;
    float4 v = velocity[p.xy];
    motion[p.xy] = v.w > .5 ? v.xy + removeJitter : 0.;
    target[p.xy] = float4(colour[p.xy].rgb, 1.);
}
#else
[RootSignature("RootConstants(num32BitConstants=4,b0),DescriptorTable(SRV(t0),UAV(u0))")]
[numthreads(8,8,1)]
void main(uint3 p : SV_DispatchThreadID)
{
    if (any(p.xy >= size)) return;
    float3 c = saturate(colour[p.xy].rgb);
    float3 rgb = lerp(1.055 * pow(c, 1./2.4) - .055, 12.92*c, c <= .0031308);
    target[p.xy] = float4(rgb,1.);
}
#endif
