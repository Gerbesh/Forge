Texture2D<float4> colour : register(t0);
Texture2D<float4> velocity : register(t1);
Texture2D<float4> history : register(t2);
Texture2D<float> previousDepth : register(t3);
Texture2D<float> reactive : register(t4);
#if defined(__spirv__) || defined(FORGE_SPIRV)
[[vk::image_format("rgba8")]]
#endif
RWTexture2D<float4> outputImage : register(u0);
SamplerState linearClamp : register(s0);

struct Parameters
{
    uint2 outputSize;
    float2 inverseOutput;
    float strength;
    uint mode; // 0 post-pass, 1 new temporal sequence, 2 continuous
    float2 shift;
    float2 priorShift;
    uint hasMask;
};
#if defined(__spirv__) || defined(FORGE_SPIRV)
[[vk::push_constant]] ConstantBuffer<Parameters> params;
#else
ConstantBuffer<Parameters> params : register(b0);
#endif

static const float3 luma = float3(0.2126, 0.7152, 0.0722);

bool matchesDepth(int2 p, int2 maxXY, float z)
{
    return all(p >= 0) && all(p <= maxXY) &&
           abs(previousDepth.Load(int3(clamp(p, int2(0,0), maxXY), 0)) - z) <= max(0.000002, 0.001 * z);
}

#if !defined(__spirv__) && !defined(FORGE_SPIRV)
[RootSignature(
    "DescriptorTable(SRV(t0, numDescriptors=5), UAV(u0, numDescriptors=1)),"
    "RootConstants(num32BitConstants=11, b0),"
    "StaticSampler(s0, filter=FILTER_MIN_MAG_MIP_LINEAR,"
    " addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP,"
    " addressW=TEXTURE_ADDRESS_CLAMP)")]
#endif
[numthreads(8, 8, 1)]
void sharpen(uint3 thread : SV_DispatchThreadID)
{
    if (any(thread.xy >= params.outputSize)) return;

    // Normalized output pixel centres also cover fractional scale ratios.
    // SampleLevel offsets are in source texels, even when upscaling.
    float2 uv = (float2(thread.xy) + 0.5) * params.inverseOutput;
    uint width, height;
    colour.GetDimensions(width, height);
    float2 extent = float2(width, height);
    if (params.mode != 0) uv += params.shift / extent;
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
    float boost = params.strength * smoothstep(0.004, 0.035, range) * clamp(1.35 * detail, -limit, limit);
    // Keep channel extrema and the original alpha. Sampling a BGRA SRV
    // yields logical RGBA, so the RGBA UAV needs no channel swap.
    float3 result = clamp(mid.rgb + boost, low, high);
    if (params.mode == 2) {
        int2 limitXY = int2(width, height) - 1;
        int2 at = clamp(int2(uv * extent), int2(0,0), limitXY);
        float4 v = velocity.Load(int3(at, 0));
        // XY points back into the jittered depth grid. History is centred.
        float2 prior = float2(at) + 0.5 + v.xy;
        float2 oldUV = uv + (v.xy - params.priorShift) / extent;
        if (v.w > 0.5 && all(prior >= 0.0) && all(prior < extent) &&
            all(oldUV >= 0.0) && all(oldUV <= 1.0)) {
            float2 movement = v.xy + params.shift - params.priorShift;
            bool visible = matchesDepth(int2(prior), limitXY, v.z);
            // Jitter can alternate coverage of a static silhouette. Only
            // try the other bilinear taps if the centred surface is still.
            if (!visible && dot(movement, movement) < 0.04) {
                int2 b = int2(floor(prior - 0.5));
                visible = matchesDepth(b, limitXY, v.z) || matchesDepth(b+int2(1,0), limitXY, v.z)
                    || matchesDepth(b+int2(0,1), limitXY, v.z) || matchesDepth(b+int2(1,1), limitXY, v.z);
            }
            if (visible) {
                float3 old = history.SampleLevel(linearClamp, oldUV, 0).rgb;
                float3 here = colour.Load(int3(at,0)).rgb;
                [unroll] for (int y=-1; y<=1; ++y)
                [unroll] for (int x=-1; x<=1; ++x) {
                    int2 q = clamp(at+int2(x,y), int2(0,0), limitXY);
                    float3 rgb = colour.Load(int3(q,0)).rgb;
                    low = min(low, rgb);
                    high = max(high, rgb);
                }
                float2 d = (float2(at) + 0.5 - uv * extent) * float2(params.outputSize) / extent;
                float quality = exp2(-2.8 * dot(d,d));
                float weight = (0.55 + 0.9 * quality) / lerp(8.0,3.0,saturate(length(movement)*0.22));
                if (params.hasMask != 0)
                    weight = lerp(weight, 1.0, reactive.Load(int3(at, 0)));
                float3 current = lerp(mid.rgb, here, 0.35 + 0.65 * quality) + boost;
                result = lerp(clamp(old, low, high), clamp(current,low,high), weight);
            }
        }
    }
    outputImage[thread.xy] = float4(result, mid.a);
}
