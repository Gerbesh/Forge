Texture2D<float4> colour : register(t0);
RWTexture2D<float4> outputImage : register(u0);
SamplerState linearClamp : register(s0);

cbuffer Parameters : register(b0)
{
    uint2 outputSize;
    float2 inverseOutput;
    float strength;
};

static const float3 luma = float3(0.2126, 0.7152, 0.0722);

[RootSignature(
    "DescriptorTable(SRV(t0, numDescriptors=1), UAV(u0, numDescriptors=1)),"
    "RootConstants(num32BitConstants=5, b0),"
    "StaticSampler(s0, filter=FILTER_MIN_MAG_MIP_LINEAR,"
    " addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP,"
    " addressW=TEXTURE_ADDRESS_CLAMP)")]
[numthreads(8, 8, 1)]
void sharpen(uint3 thread : SV_DispatchThreadID)
{
    if (any(thread.xy >= outputSize)) return;

    // Normalized output pixel centres also cover fractional scale ratios.
    // SampleLevel offsets are in source texels, even when upscaling.
    float2 uv = (float2(thread.xy) + 0.5) * inverseOutput;
    float4 mid = colour.SampleLevel(linearClamp, uv, 0);
    float3 n = colour.SampleLevel(linearClamp, uv, 0, int2(0, -1)).rgb;
    float3 s = colour.SampleLevel(linearClamp, uv, 0, int2(0,  1)).rgb;
    float3 w = colour.SampleLevel(linearClamp, uv, 0, int2(-1, 0)).rgb;
    float3 e = colour.SampleLevel(linearClamp, uv, 0, int2( 1, 0)).rgb;

    // A soft range weight stops distant colours across a silhouette from
    // pulling the local average away from this side of the edge.
    float4 delta = dot(mid.rgb, luma) - float4(dot(n,luma), dot(s,luma), dot(w,luma), dot(e,luma));
    float4 weights = rcp(1.0 + 32.0 * delta * delta);
    float detail = dot(delta, weights) / (dot(weights, float4(1,1,1,1)) + 0.5);
    float3 low = min(mid.rgb, min(min(n,s), min(w,e)));
    float3 high = max(mid.rgb, max(max(n,s), max(w,e)));
    float range = dot(high - low, luma);
    float limit = min(0.045, 0.25 * range);
    float boost = strength * smoothstep(0.004, 0.035, range) * clamp(1.35 * detail, -limit, limit);
    // Keep channel extrema and the original alpha. Sampling a BGRA SRV
    // yields logical RGBA, so the RGBA UAV needs no channel swap.
    outputImage[thread.xy] = float4(clamp(mid.rgb + boost, low, high), mid.a);
}
