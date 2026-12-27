// The previous visible plane may already have moved off a background pixel.
// The current mask alone cannot mark that newly uncovered area.
Texture2D<float4> scene : register(t0);
Texture2D<float4> velocity : register(t1);
Texture2D<float> current : register(t2);
Texture2D<float> previous : register(t3);
RWTexture2D<unorm float4> outputImage : register(u0);
cbuffer Grid : register(b0) {
    uint2 size;
    uint2 outputSize;
    float2 jitter;
    uint2 priorSize;
}
[RootSignature("RootConstants(num32BitConstants=8,b0),DescriptorTable(SRV(t0,numDescriptors=4),UAV(u0))")]
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    if (any(id.xy>=outputSize)) return;
    float2 p=(float2(id.xy)+.5)*float2(size)/float2(outputSize)+jitter;
    int2 at=clamp(int2(p),0,int2(size)-1);
    if (current[at]>0.) return;
    float4 flow=velocity[at];
    float2 from=(p+(flow.w>.5 ? flow.xy : 0.))*float2(priorSize)/float2(size);
    if (any(from<0.) || any(from>=float2(priorSize)) || previous[int2(from)]<=0.) return;

    // Constrain the reconstructed value to the local unmasked colours.
    // Avoid sampling the moving foreground when reconstructing its wake.
    float3 lo=scene[at].rgb;
    float3 hi=lo;
    [unroll] for (int y=-1;y<=1;y++) {
        [unroll] for (int x=-1;x<=1;x++) {
            int2 q=clamp(at+int2(x,y),0,int2(size)-1);
            if (current[q]>0.) continue;
            float3 c=scene[q].rgb;
            lo=min(lo,c);
            hi=max(hi,c);
        }
    }
    float4 resolved=outputImage[id.xy];
    outputImage[id.xy]=float4(clamp(resolved.rgb,lo,hi),resolved.a);
}
