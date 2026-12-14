// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#pragma once

#include <cstddef>
#include <cstdint>

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <immintrin.h>
#include <cstring>
#include <type_traits>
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
bool tryStreamBgr24Matrix(const std::uint8_t* source, float* destination, std::size_t pixels, const double* factor);

bool tryStreamPlanar16Matrix(const std::uint16_t* source, float* destination, std::size_t pixels, const double* factor);

inline constexpr double BgrMatrixFactorLimit = (std::numeric_limits<double>::max)() / 262144.0;

inline bool defaultMatrixControls() noexcept
{
    constexpr unsigned controlBits = 0xffc0U, defaultControls = 0x1f80U;
    return (_mm_getcsr() & controlBits) == defaultControls;
}

template<bool Streaming, bool SinglePlane = false, bool SkipY = false, typename Source>
__declspec(noinline) void matrixBgrBlocks(
    const Source* source, float* outX, float* outY, float* outZ, std::size_t pixels,
    const double* factor)
{
    // Each group reads exactly four BGR pixels. BGR24 uses an 8-byte and a
    // 4-byte read, and BGR48 uses a 16-byte and an 8-byte read. Keep channel
    // lanes in pixel order so all planes match the scalar transform.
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
    if constexpr (!SinglePlane && !SkipY) {
        yr = _mm256_set1_pd(factor[3]);
        yg = _mm256_set1_pd(factor[4]);
        yb = _mm256_set1_pd(factor[5]);
    }
    if constexpr (!SinglePlane) {
        zr = _mm256_set1_pd(factor[6]);
        zg = _mm256_set1_pd(factor[7]);
        zb = _mm256_set1_pd(factor[8]);
    }
    const auto store = [](float* output, __m128 values) {
        if constexpr (Streaming) _mm_stream_ps(output, values);
        else _mm_storeu_ps(output, values);
    };
    for (std::size_t index = 0; index < pixels; index += 4, source += 12) {
        __m256d red, green, blue;
        if constexpr (std::is_same_v<Source, std::uint8_t>) {
            std::int32_t tail;
            std::memcpy(&tail, source + 8, sizeof(tail));
            const auto packed = _mm_or_si128(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(source)),
                _mm_slli_si128(_mm_cvtsi32_si128(tail), 8));
            const auto decode = [&](const __m128i channels) {
                return _mm256_cvtepi32_pd(_mm_cvtepu8_epi32(_mm_shuffle_epi8(packed, channels)));
            };
            red = decode(_mm_setr_epi8(2, 5, 8, 11, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1));
            green = decode(_mm_setr_epi8(1, 4, 7, 10, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1));
            blue = decode(_mm_setr_epi8(0, 3, 6, 9, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1));
        }
        else {
            const auto low = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source));
            const auto high = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(source + 8));
            const auto decode = [&](const __m128i lowMask, const __m128i highMask) {
                const auto samples = _mm_or_si128(_mm_shuffle_epi8(low, lowMask), _mm_shuffle_epi8(high, highMask));
                return _mm256_cvtepi32_pd(_mm_unpacklo_epi16(samples, zero));
            };
            red = decode(redLow, redHigh);
            green = decode(greenLow, greenHigh);
            blue = decode(blueLow, blueHigh);
        }
        const auto dotProduct = [=](__m256d r, __m256d g, __m256d b) {
            // Match the scalar double-precision multiply and left-to-right add order.
            const auto redGreen = _mm256_add_pd(_mm256_mul_pd(r, red), _mm256_mul_pd(g, green));
            return _mm256_cvtpd_ps(_mm256_add_pd(redGreen, _mm256_mul_pd(b, blue)));
        };
        store(outX + index, dotProduct(xr, xg, xb));
        if constexpr (!SinglePlane && !SkipY) {
            store(outY + index, dotProduct(yr, yg, yb));
        }
        if constexpr (!SinglePlane) {
            store(outZ + index, dotProduct(zr, zg, zb));
        }
    }
    if constexpr (Streaming) _mm_sfence();
    _mm256_zeroupper();
}
template<bool Streaming, bool SinglePlane = false, bool SkipY = false, typename Source>
__declspec(noinline) void matrixPlanarBlocks(
    const Source* source, float* outX, float* outY, float* outZ, std::size_t pixels,
    const double* factor, std::size_t planeSamples)
{
    const auto xr = _mm256_set1_pd(factor[0]);
    const auto xg = _mm256_set1_pd(factor[1]);
    const auto xb = _mm256_set1_pd(factor[2]);
    __m256d yr{}, yg{}, yb{}, zr{}, zg{}, zb{};
    if constexpr (!SinglePlane && !SkipY) {
        yr = _mm256_set1_pd(factor[3]);
        yg = _mm256_set1_pd(factor[4]);
        yb = _mm256_set1_pd(factor[5]);
    }
    if constexpr (!SinglePlane) {
        zr = _mm256_set1_pd(factor[6]);
        zg = _mm256_set1_pd(factor[7]);
        zb = _mm256_set1_pd(factor[8]);
    }
    const auto store = [](float* output, __m128 values) {
        if constexpr (Streaming) _mm_stream_ps(output, values);
        else _mm_storeu_ps(output, values);
    };
    for (std::size_t index = 0; index < pixels; index += 4, source += 4) {
        const auto decode = [](const Source* samples) {
            if constexpr (std::is_same_v<Source, std::uint8_t>) {
                std::int32_t bytes;
                std::memcpy(&bytes, samples, sizeof(bytes));
                return _mm256_cvtepi32_pd(_mm_cvtepu8_epi32(_mm_cvtsi32_si128(bytes)));
            }
            else {
                return _mm256_cvtepi32_pd(_mm_cvtepu16_epi32(_mm_loadl_epi64(
                    reinterpret_cast<const __m128i*>(samples))));
            }
        };
        const auto red = decode(source);
        const auto green = decode(source + planeSamples);
        const auto blue = decode(source + planeSamples * 2);
        const auto dotProduct = [=](__m256d r, __m256d g, __m256d b) {
            // Match the scalar double-precision multiply and left-to-right add order.
            const auto redGreen = _mm256_add_pd(_mm256_mul_pd(r, red), _mm256_mul_pd(g, green));
            return _mm256_cvtpd_ps(_mm256_add_pd(redGreen, _mm256_mul_pd(b, blue)));
        };
        store(outX + index, dotProduct(xr, xg, xb));
        if constexpr (!SinglePlane && !SkipY) {
            store(outY + index, dotProduct(yr, yg, yb));
        }
        if constexpr (!SinglePlane) {
            store(outZ + index, dotProduct(zr, zg, zb));
        }
    }
    if constexpr (Streaming) _mm_sfence();
    _mm256_zeroupper();
}
#endif

} // namespace cvcore::calibration::color
