// ps_3_0 gooey indicator pill: two rounded capsules merged with a polynomial smooth-min.
// Drive CapsuleA (leading) and CapsuleB (trailing) through springs to get a liquid neck.

sampler2D PillInputSampler : register(s0);

float2 ElementSize : register(c0); // width, height (DIP)
float4 CapsuleA    : register(c1); // xy = centre DIP, z = halfWidth, w = radius
float4 CapsuleB    : register(c2); // xy = centre DIP, z = halfWidth, w = radius
float4 BlendParams : register(c3); // smoothK, rimStrength, unused, unused
float4 FillColor   : register(c4); // straight RGBA

float SdCapsule(float2 p, float4 c)
{
    float2 halfSize = float2(max(0.01, c.z), max(0.01, c.w));
    float r = min(c.w, min(halfSize.x, halfSize.y));
    float2 q = abs(p - c.xy) - halfSize + r;
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
}

float Smin(float a, float b, float k)
{
    float h = saturate(0.5 + 0.5 * (b - a) / max(0.001, k));
    return lerp(b, a, h) - k * h * (1.0 - h);
}

float4 main(float2 uv : TEXCOORD0) : COLOR
{
    float2 size = max(float2(1.0, 1.0), ElementSize);
    float2 p = uv * size;
    float dA = SdCapsule(p, CapsuleA);
    float dB = SdCapsule(p, CapsuleB);
    float d = Smin(dA, dB, max(0.001, BlendParams.x));
    float cover = saturate(0.5 - d);
    if (cover <= 0.002)
        return float4(0.0, 0.0, 0.0, 0.0);

    float rim = saturate(1.0 - abs(d + 0.55) / 1.15) * BlendParams.y;
    float3 baseRgb = FillColor.rgb * FillColor.a;
    // Touch the element input so the WPF shader pipeline always binds a sampler on every
    // hardware/software tier. The supplied white surface contributes only a tiny sheen.
    float4 surface = tex2D(PillInputSampler, uv);
    float3 rgb = saturate(baseRgb + rim + surface.rgb * 0.002);
    float alpha = saturate(FillColor.a * cover + rim * cover * 0.78 + surface.a * cover * 0.001);
    return float4(rgb * cover, alpha);
}
