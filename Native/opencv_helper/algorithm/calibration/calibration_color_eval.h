#pragma once

#include <cstddef>
#include <cstdint>

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <immintrin.h>
#include <limits>
#endif

struct MRawColorTransformV1;

namespace cvcore::calibration::color {

bool frameValuesAreFinite(const void* raw, std::size_t pixels, std::uint32_t bitsPerChannel,
    const MRawColorTransformV1& transform, const float* cie);

// Keep the products and sums in double, round once to float, and preserve
// operand order across full frames, RAW replay, and POI accumulation.
inline float scale(double factor, double sample) noexcept
{
    return static_cast<float>(factor * sample);
}

bool tryScaleMono16(const std::uint16_t* source, float* destination, std::size_t pixels, double factor);

inline float oneColorX(const double* factors, double red, double blue) noexcept
{
    return static_cast<float>(factors[0] * red + factors[3] * blue);
}

inline float matrixPlane(
    double redFactor, double greenFactor, double blueFactor, double red, double green, double blue) noexcept
{
    return static_cast<float>(redFactor * red + greenFactor * green + blueFactor * blue);
}

inline float matrixPlane(const double* factors, double red, double green, double blue) noexcept
{
    return matrixPlane(factors[0], factors[1], factors[2], red, green, blue);
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
inline constexpr double Bgr48MatrixFactorLimit = (std::numeric_limits<double>::max)() / 262144.0;

template<bool Streaming, bool SinglePlane = false>
__declspec(noinline) void matrixBgr48Blocks(
    const std::uint16_t* source, float* outX, float* outY, float* outZ, std::size_t pixels,
    const double* factor)
{
    // Four BGR48 pixels occupy exactly 24 bytes. Shuffle their channels
    // into separate 16-bit lanes after a 16-byte and an 8-byte load.
    const auto blueLow = _mm_setr_epi8(0, 1, 6, 7, 12, 13, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1);
    const auto blueHigh = _mm_setr_epi8(-1, -1, -1, -1, -1, -1, 2, 3, -1, -1, -1, -1, -1, -1, -1, -1);
    const auto greenLow = _mm_setr_epi8(2, 3, 8, 9, 14, 15, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1);
    const auto greenHigh = _mm_setr_epi8(-1, -1, -1, -1, -1, -1, 4, 5, -1, -1, -1, -1, -1, -1, -1, -1);
    const auto redLow = _mm_setr_epi8(4, 5, 10, 11, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1);
    const auto redHigh = _mm_setr_epi8(-1, -1, -1, -1, 0, 1, 6, 7, -1, -1, -1, -1, -1, -1, -1, -1);
    const auto zero = _mm_setzero_si128();
    const auto xr = _mm256_set1_pd(factor[0]);
    const auto xg = _mm256_set1_pd(factor[1]);
    const auto xb = _mm256_set1_pd(factor[2]);
    __m256d yr{}, yg{}, yb{}, zr{}, zg{}, zb{};
    if constexpr (!SinglePlane) {
        yr = _mm256_set1_pd(factor[3]);
        yg = _mm256_set1_pd(factor[4]);
        yb = _mm256_set1_pd(factor[5]);
        zr = _mm256_set1_pd(factor[6]);
        zg = _mm256_set1_pd(factor[7]);
        zb = _mm256_set1_pd(factor[8]);
    }
    const auto store = [](float* output, __m128 values) {
        if constexpr (Streaming) _mm_stream_ps(output, values);
        else _mm_storeu_ps(output, values);
    };
    for (std::size_t index = 0; index < pixels; index += 4, source += 12) {
        const auto low = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source));
        const auto high = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(source + 8));
        const auto decode = [=](__m128i lowMask, __m128i highMask) {
            const auto samples = _mm_or_si128(_mm_shuffle_epi8(low, lowMask), _mm_shuffle_epi8(high, highMask));
            return _mm256_cvtepi32_pd(_mm_unpacklo_epi16(samples, zero));
        };
        const auto red = decode(redLow, redHigh);
        const auto green = decode(greenLow, greenHigh);
        const auto blue = decode(blueLow, blueHigh);
        const auto dotProduct = [=](__m256d r, __m256d g, __m256d b) {
            // Match the scalar double-precision multiply and left-to-right add order.
            const auto redGreen = _mm256_add_pd(_mm256_mul_pd(r, red), _mm256_mul_pd(g, green));
            return _mm256_cvtpd_ps(_mm256_add_pd(redGreen, _mm256_mul_pd(b, blue)));
        };
        store(outX + index, dotProduct(xr, xg, xb));
        if constexpr (!SinglePlane) {
            store(outY + index, dotProduct(yr, yg, yb));
            store(outZ + index, dotProduct(zr, zg, zb));
        }
    }
    if constexpr (Streaming) _mm_sfence();
    _mm256_zeroupper();
}
#endif

} // namespace cvcore::calibration::color
