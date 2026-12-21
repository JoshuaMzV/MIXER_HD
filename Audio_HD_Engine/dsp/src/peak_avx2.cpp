#include "peak.hpp"

#include <immintrin.h>

namespace audiohd::detail {

float peakAvx2(const float* history, float attackSpan, float releaseRatio) noexcept {
    auto sum = _mm256_setzero_ps();
    const auto sign = _mm256_set1_ps(-0.0f);
    for (unsigned tap = 0; tap < 12; ++tap) {
        const auto coefficients = _mm256_broadcast_ps(reinterpret_cast<const __m128*>(peakTaps[tap]));
        const auto mixed = _mm256_mul_ps(coefficients, _mm256_set1_ps(history[tap]));
        sum = _mm256_add_ps(sum, _mm256_blend_ps(mixed, _mm256_andnot_ps(sign, mixed), 0xf0));
    }
    const auto actual = _mm_andnot_ps(_mm256_castps256_ps128(sign), _mm256_castps256_ps128(sum));
    const auto bound = boundedPhases(actual, _mm256_extractf128_ps(sum, 1), attackSpan, releaseRatio);
    const auto pair = _mm_max_ps(bound, _mm_movehl_ps(bound, bound));
    return _mm_cvtss_f32(_mm_max_ss(pair, _mm_shuffle_ps(pair, pair, 0x55)));
}

} // namespace audiohd::detail
