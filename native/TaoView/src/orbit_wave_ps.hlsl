cbuffer OrbitParams : register(b0) {
    float4 uParams; // x = time, y = speed, z = brightness, w = aspect
    float4 uMouse;  // x = mx, y = my, z = interactive, w = reserved
};

struct PSIn {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

float ign(float2 xy) {
    float3 m = float3(0.06711056f, 0.00583715f, 52.9829189f);
    return frac(m.z * frac(dot(xy, m.xy)));
}

float4 main(PSIn i) : SV_TARGET {
    float t = uParams.x * uParams.y;
    float2 aspect = float2(max(uParams.w, 0.5f), 1.0f);
    float2 p = (i.uv * 2.0f - 1.0f) * aspect;

    // Gentle cursor orbital attraction when interactive
    if (uMouse.z > 0.5f) {
        float2 m = (uMouse.xy * 2.0f - 1.0f) * aspect;
        p += (p - m) * (-0.06f * exp(-dot(p - m, p - m) * 2.5f));
    }

    // Two opposing OLED orbital wave ridges matching Tokyo-Night palette (#050712 -> #4259F0 / #7D34FF)
    float w1 = sin(p.x * 2.25f + t * 0.72f) * 0.24f + cos(p.x * 4.10f - t * 0.45f) * 0.09f;
    float w2 = cos(p.x * 1.85f - t * 0.58f) * 0.28f - sin(p.x * 3.30f + t * 0.37f) * 0.10f;

    float d1 = abs(p.y - w1 + 0.06f);
    float d2 = abs(p.y - w2 - 0.08f);

    float fil1 = exp(-d1 * 18.0f);
    float halo1 = exp(-d1 * 3.6f);
    float fil2 = exp(-d2 * 15.5f);
    float halo2 = exp(-d2 * 3.1f);

    float radial = exp(-dot(p, p) * 0.52f);

    float3 voidCol = float3(0.0196f, 0.0275f, 0.0706f); // #050712
    float3 electric = float3(0.2588f, 0.3490f, 0.9412f); // #4259F0
    float3 violet   = float3(0.4902f, 0.2039f, 1.0000f); // #7D34FF
    float3 cyan     = float3(0.1569f, 0.7098f, 0.9608f); // #28B5F5

    float3 col = voidCol * (0.65f + 0.35f * radial);
    col += electric * (halo1 * 0.42f + fil1 * 0.65f);
    col += violet   * (halo2 * 0.38f + fil2 * 0.52f);
    col += cyan     * (fil1 * fil2 * 0.70f);
    col *= clamp(uParams.z, 0.35f, 1.45f);

    // Interleaved Gradient Noise dither to eliminate 8-bit OLED banding
    float dither = (ign(i.pos.xy) - 0.5f) / 255.0f;
    col = saturate(col + dither);
    return float4(col, 1.0f);
}
