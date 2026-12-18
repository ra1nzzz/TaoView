// Native WPF ps_3_0 liquid-glass surface.
// Ported superellipse SDF + directional rim from GlisseLiquidGlass.cs, extended with
// backdrop refraction, per-channel dispersion and a spring-smoothed pointer light.

sampler2D BackdropSampler : register(s0);

float2 ElementSize   : register(c0); // width, height (DIP)
float4 ShapeParams   : register(c1); // radius, exponent, bevelWidth, refractStrength
float4 OpticalParams : register(c2); // dispersion, shine, edgeAlpha, domeSheen
float4 PointerState  : register(c3); // xy = light UV, z = pointer weight
float4 TintColor     : register(c4); // straight RGBA smoked-glass tint

float2 BoxNormal(float2 p)
{
    float2 s = float2(p.x < 0.0 ? -1.0 : 1.0, p.y < 0.0 ? -1.0 : 1.0);
    return s;
}

float3 EdgeOf(float2 p, float2 halfSize, float radius, float exponent)
{
    float2 hw = max(float2(0.5, 0.5), halfSize);
    float r = clamp(radius, 0.0, min(hw.x, hw.y));

    // Radius 0 is a plain rectangle (used by the full-width TopBar).
    if (r <= 0.01)
    {
        float2 q = abs(p) - hw;
        float2 n;
        if (q.x > 0.0 && q.y > 0.0)
        {
            n = normalize(max(q, float2(0.00001, 0.00001)));
        }
        else if (q.x > q.y)
        {
            n = float2(1.0, 0.0);
        }
        else
        {
            n = float2(0.0, 1.0);
        }
        float dist = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0);
        return float3(dist, n * BoxNormal(p));
    }

    float e = clamp(exponent, 2.0, 6.0);
    float2 q = abs(p) - hw + r;
    float dist;
    float2 n;

    if (q.x > 0.0 && q.y > 0.0)
    {
        if (abs(e - 2.0) < 1e-4)
        {
            float len = length(q);
            dist = len - r;
            n = len > 1e-5 ? (q / len) : float2(0.70710678, 0.70710678);
        }
        else
        {
            float most = max(q.x, q.y);
            float2 sc = q / most;
            float2 scPow = pow(max(sc, float2(0.00001, 0.00001)), e);
            float ratio = pow(scPow.x + scPow.y, 1.0 / e);
            float level = most * ratio;

            float2 gn = pow(max(sc, float2(0.00001, 0.00001)), e - 1.0);
            float len = max(0.00001, length(gn));
            float slope = len / max(0.00001, pow(ratio, e - 1.0));
            float depth = r - level;
            float eased = depth > 0.0 ? slope + ((1.0 - slope) * depth) / max(0.0001, r) : slope;
            dist = -min(r, depth / max(0.00001, eased));
            n = gn / len;
        }
    }
    else if (q.x > q.y)
    {
        dist = q.x - r;
        n = float2(1.0, 0.0);
    }
    else
    {
        dist = q.y - r;
        n = float2(0.0, 1.0);
    }

    return float3(dist, n * BoxNormal(p));
}

float4 main(float2 uv : TEXCOORD0) : COLOR
{
    float2 size = max(float2(4.0, 4.0), ElementSize);
    float2 halfSize = size * 0.5;
    float2 pos = (uv - 0.5) * size;

    float radius = ShapeParams.x;
    float exponent = ShapeParams.y;
    float bevelWidth = max(2.0, ShapeParams.z);
    float refractStrength = ShapeParams.w;
    float dispersion = OpticalParams.x;
    float shine = OpticalParams.y;
    float edgeAlpha = OpticalParams.z;
    float domeSheen = OpticalParams.w;

    float3 edge = EdgeOf(pos, halfSize, radius, exponent);
    float depth = -edge.x;
    float cover = saturate(0.5 + depth);
    if (cover <= 0.002)
        return float4(0.0, 0.0, 0.0, 0.0);

    float2 n = edge.yz;
    float bevelT = saturate(depth / bevelWidth);
    float bend = (depth <= bevelWidth ? pow(1.0 - bevelT, 2.2) : 0.0);

    // Refract by displacing into the backdrop along the inward normal. Only the bevel bends;
    // the flat centre stays crisp and requires no extra samples.
    float2 offsetUv = (-n * bend * refractStrength) / size;
    float disp = dispersion * 0.34 * bend;
    float2 uvR = clamp(uv + offsetUv * (1.0 - disp), float2(0.001, 0.001), float2(0.999, 0.999));
    float2 uvG = clamp(uv + offsetUv, float2(0.001, 0.001), float2(0.999, 0.999));
    float2 uvB = clamp(uv + offsetUv * (1.0 + disp), float2(0.001, 0.001), float2(0.999, 0.999));
    float3 refracted = float3(
        tex2D(BackdropSampler, uvR).r,
        tex2D(BackdropSampler, uvG).g,
        tex2D(BackdropSampler, uvB).b);

    // Rim light: static top-left / bottom-right reflection, blended toward the pointer when active.
    float staticFacing = saturate(abs(n.x + n.y));
    float2 pointerPos = (PointerState.xy - 0.5) * size;
    float2 toPointer = pointerPos - pos;
    float ptrDist = max(0.0001, length(toPointer));
    float2 lightDir = toPointer / ptrDist;
    float ptrFacing = saturate(dot(n, lightDir) * 0.85 + 0.30);
    float ptrFalloff = saturate(1.0 - ptrDist / max(96.0, max(size.x, size.y) * 0.95));
    float facing = lerp(staticFacing, lerp(staticFacing, ptrFacing, ptrFalloff), saturate(PointerState.z));
    float facingPow = pow(max(0.0001, facing), 1.5);

    float rimWidth = 1.25 * sqrt(max(1.0, facing));
    float along = max(0.0, depth) / max(0.5, rimWidth);
    float rimLight = along < 1.0 ? shine * facingPow * (1.0 - pow(along, 1.5)) : 0.0;

    float lined = saturate(1.0 - abs(depth - 0.35) / 0.55);
    float hairline = edgeAlpha * lined * (1.0 - rimLight);
    float bevelGlow = depth <= bevelWidth
        ? pow(1.0 - bevelT, 2.8) * pow(max(0.0001, facing), 1.25) * shine * 0.28
        : 0.0;

    float dome = saturate(1.0 - uv.y / 0.42) * domeSheen;
    float3 smoked = lerp(refracted, TintColor.rgb, saturate(TintColor.a));
    float light = rimLight + hairline + bevelGlow + dome;
    float3 rgb = saturate(smoked + light);

    // Match the legacy edge appearance at the outer hairline while adding true backdrop colour.
    float alpha = cover;
    return float4(rgb * alpha, alpha);
}
