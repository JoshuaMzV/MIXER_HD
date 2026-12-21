#pragma once

#include <immintrin.h>

namespace audiohd::detail {

// FIR polifásico de 4 fases, ITU-R BS.1770, anexo 2.
alignas(16) inline constexpr float peakTaps[12][4]{
    { 0.001708984375f, -0.0291748046875f, -0.0189208984375f, -0.00830078125f},
    { 0.010986328125f,  0.029296875f,      0.0330810546875f,  0.014892578125f},
    {-0.0196533203125f,-0.0517578125f,    -0.0582275390625f, -0.026611328125f},
    { 0.033203125f,     0.089111328125f,   0.1015625f,        0.047607421875f},
    {-0.0594482421875f,-0.16650390625f,   -0.2003173828125f, -0.102294921875f},
    { 0.1373291015625f, 0.465087890625f,   0.77978515625f,    0.97216796875f},
    { 0.97216796875f,   0.77978515625f,    0.465087890625f,   0.1373291015625f},
    {-0.102294921875f, -0.2003173828125f, -0.16650390625f,  -0.0594482421875f},
    { 0.047607421875f,  0.1015625f,       0.089111328125f,   0.033203125f},
    {-0.026611328125f, -0.0582275390625f, -0.0517578125f,   -0.0196533203125f},
    { 0.014892578125f,  0.0330810546875f,  0.029296875f,     0.010986328125f},
    {-0.00830078125f,  -0.0189208984375f, -0.0291748046875f,  0.001708984375f},
};

constexpr float peakAbsoluteBound() noexcept {
    float maximum = 1;
    for (unsigned phase = 0; phase < 4; ++phase) {
        float sum = 0;
        for (const auto& tap : peakTaps)
            sum += tap[phase] < 0 ? -tap[phase] : tap[phase];
        if (sum > maximum) maximum = sum;
    }
    return maximum;
}

// En cada ventana el ataque limita la variación de ganancia en función de su
// cota; la release añade una variación absoluta pequeña. El límite independiente
// de modulación sigue disponible para señales extremas.
inline __m128 boundedPhases(__m128 actual, __m128 absolute, float attackSpan, float releaseRatio) noexcept {
    const auto minority = _mm_max_ps(_mm_setzero_ps(),
        _mm_mul_ps(_mm_set1_ps(0.5f), _mm_sub_ps(absolute, actual)));
    const auto worst = _mm_add_ps(actual, minority);
    const auto denominator = _mm_sub_ps(_mm_set1_ps(1), _mm_mul_ps(_mm_set1_ps(releaseRatio), minority));
    const auto safe = _mm_cmpgt_ps(denominator, _mm_setzero_ps());
    const auto refined = _mm_div_ps(_mm_add_ps(actual, _mm_mul_ps(_mm_set1_ps(attackSpan), minority)),
        _mm_max_ps(denominator, _mm_set1_ps(1e-12f)));
    return _mm_min_ps(worst, _mm_or_ps(_mm_and_ps(safe, refined), _mm_andnot_ps(safe, worst)));
}

float peakSse2(const float* history, float attackSpan, float releaseRatio) noexcept;
float peakAvx2(const float* history, float attackSpan, float releaseRatio) noexcept;

} // namespace audiohd::detail
