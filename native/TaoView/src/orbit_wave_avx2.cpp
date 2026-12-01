#include "orbit_wave_cpu.h"
#include <immintrin.h>
#include <cmath>
#include <cstring>

namespace tao::wallpaper::detail {

// Fast vector exp approximation matching scalar expf within ~1e-3
static inline __m256 FastExpAvx2(__m256 x) noexcept {
    // Clamp to avoid overflow/underflow
    const __m256 minX = _mm256_set1_ps(-20.0f);
    const __m256 maxX = _mm256_set1_ps(0.0f);
    x = _mm256_max_ps(_mm256_min_ps(x, maxX), minX);

    // exp(x) = 2^(x * log2(e))
    const __m256 log2e = _mm256_set1_ps(1.442695041f);
    const __m256 c1 = _mm256_set1_ps(0.693359375f);
    const __m256 c2 = _mm256_set1_ps(-2.12194440e-4f);

    __m256 fx = _mm256_mul_ps(x, log2e);
    __m256 z = _mm256_round_ps(fx, _MM_FROUND_TO_NEAREST_INT | _MM_FROUND_NO_EXC);
    x = _mm256_sub_ps(x, _mm256_mul_ps(z, c1));
    x = _mm256_sub_ps(x, _mm256_mul_ps(z, c2));

    // Degree-4 minimax polynomial on [-ln2/2, ln2/2]
    __m256 y = _mm256_set1_ps(0.04166667f);
    y = _mm256_add_ps(_mm256_mul_ps(y, x), _mm256_set1_ps(0.16666667f));
    y = _mm256_add_ps(_mm256_mul_ps(y, x), _mm256_set1_ps(0.50000000f));
    y = _mm256_add_ps(_mm256_mul_ps(y, x), _mm256_set1_ps(1.0f));
    y = _mm256_add_ps(_mm256_mul_ps(y, x), _mm256_set1_ps(1.0f));

    // Multiply by 2^z via IEEE-754 exponent bit manipulation
    __m256i emm0 = _mm256_cvtps_epi32(z);
    emm0 = _mm256_add_epi32(emm0, _mm256_set1_epi32(127));
    emm0 = _mm256_slli_epi32(emm0, 23);
    __m256 pow2n = _mm256_castsi256_ps(emm0);
    return _mm256_mul_ps(y, pow2n);
}

void FillVolumetricQuarterAvx2(
    float* qR, float* qG, float* qB,
    int qW, int qH,
    const float* pxArr, const float* px2Arr,
    const float* w1Arr, const float* w2Arr,
    const float* pyArr, const float* py2Arr,
    float brightness) noexcept {
    const __m256 vSignMask = _mm256_set1_ps(-0.0f);
    const __m256 vOff1 = _mm256_set1_ps(0.06f);
    const __m256 vOff2 = _mm256_set1_ps(-0.08f);
    const __m256 vK1 = _mm256_set1_ps(-3.6f);
    const __m256 vK2 = _mm256_set1_ps(-3.1f);
    const __m256 vRadK = _mm256_set1_ps(-0.52f);
    const __m256 vBright = _mm256_set1_ps(brightness);

    const __m256 vVoidR = _mm256_set1_ps(0.0196f);
    const __m256 vVoidG = _mm256_set1_ps(0.0275f);
    const __m256 vVoidB = _mm256_set1_ps(0.0706f);
    const __m256 vElecR = _mm256_set1_ps(0.2588f * 0.42f);
    const __m256 vElecG = _mm256_set1_ps(0.3490f * 0.42f);
    const __m256 vElecB = _mm256_set1_ps(0.9412f * 0.42f);
    const __m256 vViolR = _mm256_set1_ps(0.4902f * 0.38f);
    const __m256 vViolG = _mm256_set1_ps(0.2039f * 0.38f);
    const __m256 vViolB = _mm256_set1_ps(1.0000f * 0.38f);
    const __m256 vBaseRad = _mm256_set1_ps(0.65f);
    const __m256 vScaleRad = _mm256_set1_ps(0.35f);

    for (int y = 0; y < qH; ++y) {
        const __m256 vPy = _mm256_set1_ps(pyArr[y]);
        const __m256 vPy2 = _mm256_set1_ps(py2Arr[y]);
        float* rowR = qR + y * qW;
        float* rowG = qG + y * qW;
        float* rowB = qB + y * qW;

        int x = 0;
        for (; x + 8 <= qW; x += 8) {
            __m256 vPx2 = _mm256_loadu_ps(px2Arr + x);
            __m256 vW1 = _mm256_loadu_ps(w1Arr + x);
            __m256 vW2 = _mm256_loadu_ps(w2Arr + x);

            __m256 d1 = _mm256_andnot_ps(vSignMask, _mm256_add_ps(_mm256_sub_ps(vPy, vW1), vOff1));
            __m256 d2 = _mm256_andnot_ps(vSignMask, _mm256_add_ps(_mm256_sub_ps(vPy, vW2), vOff2));

            __m256 h1 = FastExpAvx2(_mm256_mul_ps(d1, vK1));
            __m256 h2 = FastExpAvx2(_mm256_mul_ps(d2, vK2));
            __m256 rad = FastExpAvx2(_mm256_mul_ps(_mm256_add_ps(vPx2, vPy2), vRadK));
            __m256 voidGain = _mm256_add_ps(vBaseRad, _mm256_mul_ps(vScaleRad, rad));

            __m256 r = _mm256_mul_ps(_mm256_add_ps(_mm256_mul_ps(vVoidR, voidGain),
                          _mm256_add_ps(_mm256_mul_ps(vElecR, h1), _mm256_mul_ps(vViolR, h2))), vBright);
            __m256 g = _mm256_mul_ps(_mm256_add_ps(_mm256_mul_ps(vVoidG, voidGain),
                          _mm256_add_ps(_mm256_mul_ps(vElecG, h1), _mm256_mul_ps(vViolG, h2))), vBright);
            __m256 b = _mm256_mul_ps(_mm256_add_ps(_mm256_mul_ps(vVoidB, voidGain),
                          _mm256_add_ps(_mm256_mul_ps(vElecB, h1), _mm256_mul_ps(vViolB, h2))), vBright);

            _mm256_storeu_ps(rowR + x, r);
            _mm256_storeu_ps(rowG + x, g);
            _mm256_storeu_ps(rowB + x, b);
        }
        for (; x < qW; ++x) {
            (void)pxArr;
            float d1 = std::fabs(pyArr[y] - w1Arr[x] + 0.06f);
            float d2 = std::fabs(pyArr[y] - w2Arr[x] - 0.08f);
            float h1 = std::exp(-d1 * 3.6f);
            float h2 = std::exp(-d2 * 3.1f);
            float rad = std::exp(-(px2Arr[x] + py2Arr[y]) * 0.52f);
            float vg = 0.65f + 0.35f * rad;
            rowR[x] = (0.0196f * vg + 0.2588f * 0.42f * h1 + 0.4902f * 0.38f * h2) * brightness;
            rowG[x] = (0.0275f * vg + 0.3490f * 0.42f * h1 + 0.2039f * 0.38f * h2) * brightness;
            rowB[x] = (0.0706f * vg + 0.9412f * 0.42f * h1 + 1.0000f * 0.38f * h2) * brightness;
        }
    }
}

} // namespace tao::wallpaper::detail
