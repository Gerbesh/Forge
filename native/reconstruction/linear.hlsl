// Colour arrives through a BGRA sRGB view. The hardware decodes it to
// linear RGB on load. The final UAV is UNORM, so encode RGB explicitly.
#ifndef MOTION_ONLY
Texture2D<float4> colour : register(t0);
RWTexture2D<float4> target : register(u0);
#endif
cbuffer Grid : register(b0) { uint2 size; float2 removeJitter; float2 depthEnds; }

#ifdef INPUT_PASS
#ifdef MOTION_ONLY
Texture2D<float4> velocity : register(t0);
Texture2D<float> depth : register(t1);
RWTexture2D<float2> motion : register(u0);
RWTexture2D<float> deviceDepth : register(u1);
[RootSignature("RootConstants(num32BitConstants=6,b0),DescriptorTable(SRV(t0,numDescriptors=2),UAV(u0,numDescriptors=2))")]
#else
Texture2D<float4> velocity : register(t1);
RWTexture2D<float2> motion : register(u1);

#ifdef DEPTH_PASS
Texture2D<float> depth : register(t2);
RWTexture2D<float> deviceDepth : register(u2);
[RootSignature("RootConstants(num32BitConstants=6,b0),DescriptorTable(SRV(t0,numDescriptors=3),UAV(u0,numDescriptors=3))")]
#else
[RootSignature("RootConstants(num32BitConstants=6,b0),DescriptorTable(SRV(t0,numDescriptors=2),UAV(u0,numDescriptors=2))")]
#endif
#endif
[numthreads(8,8,1)]
void main(uint3 p : SV_DispatchThreadID)
{
    if (any(p.xy >= size)) return;
    float4 v = velocity[p.xy];
    motion[p.xy] = v.w > .5 ? v.xy + removeJitter : 0.;
#ifndef MOTION_ONLY
    target[p.xy] = float4(colour[p.xy].rgb, 1.);
#endif
#ifdef DEPTH_PASS
    // Re-encode linear orthographic depth so perspective reconstruction
    // yields the same view distance. Reversing the endpoints handles reverse Z.
    float d = depth[p.xy];
    float distanceZ = depthEnds.x * (1.-d) + depthEnds.y * d;
    deviceDepth[p.xy] = saturate(d * depthEnds.y / distanceZ);
#endif
}
#else
[RootSignature("RootConstants(num32BitConstants=6,b0),DescriptorTable(SRV(t0),UAV(u0))")]
[numthreads(8,8,1)]
void main(uint3 p : SV_DispatchThreadID)
{
    if (any(p.xy >= size)) return;
    float3 c = saturate(colour[p.xy].rgb);
    float3 rgb = lerp(1.055 * pow(c, 1./2.4) - .055, 12.92*c, c <= .0031308);
    target[p.xy] = float4(rgb,1.);
}
#endif
