// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "poi_batch.h"

#include <opencv2/core.hpp>
#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cfenv>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <functional>
#include <limits>
#include <utility>
#include <vector>

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <immintrin.h>
#endif

namespace cvcore::poi {
namespace {

constexpr double kReferenceX = 0.3333;
constexpr double kReferenceY = 0.3333;
constexpr int kWaveStep = 5;

constexpr std::array<double, 81> kWaveX{
    0.1741, 0.1740, 0.1738, 0.1736, 0.1733, 0.1730, 0.1726, 0.1721, 0.1714, 0.1703,
    0.1689, 0.1669, 0.1644, 0.1611, 0.1566, 0.1510, 0.1440, 0.1355, 0.1241, 0.1096,
    0.0913, 0.0687, 0.0454, 0.0235, 0.0082, 0.0039, 0.0139, 0.0389, 0.0743, 0.1142,
    0.1547, 0.1929, 0.2296, 0.2658, 0.3016, 0.3373, 0.3731, 0.4087, 0.4441, 0.4788,
    0.5125, 0.5448, 0.5752, 0.6029, 0.6270, 0.6482, 0.6658, 0.6801, 0.6915, 0.7006,
    0.7079, 0.7140, 0.7219, 0.7230, 0.7260, 0.7283, 0.7300, 0.7311, 0.7320, 0.7327,
    0.7334, 0.7340, 0.7344, 0.7346, 0.7347, 0.7347, 0.7347, 0.7347, 0.7347, 0.7347,
    0.7347, 0.7347, 0.7347, 0.7347, 0.7347, 0.7347, 0.7347, 0.7347, 0.7347, 0.7347,
    0.7347
};

constexpr std::array<double, 81> kWaveY{
    0.0050, 0.0050, 0.0049, 0.0049, 0.0048, 0.0048, 0.0048, 0.0048, 0.0051, 0.0058,
    0.0069, 0.0086, 0.0109, 0.0138, 0.0177, 0.0227, 0.0297, 0.0399, 0.0578, 0.0868,
    0.1327, 0.2007, 0.2950, 0.4127, 0.5384, 0.6548, 0.7502, 0.8120, 0.8338, 0.8262,
    0.8059, 0.7816, 0.7543, 0.7243, 0.6923, 0.6589, 0.6245, 0.5896, 0.5547, 0.5202,
    0.4866, 0.4544, 0.4242, 0.3965, 0.3725, 0.3514, 0.3340, 0.3197, 0.3083, 0.2993,
    0.2920, 0.2859, 0.2809, 0.2770, 0.2740, 0.2717, 0.2700, 0.2689, 0.2680, 0.2673,
    0.2666, 0.2660, 0.2656, 0.2654, 0.2653, 0.2653, 0.2653, 0.2653, 0.2653, 0.2653,
    0.2653, 0.2653, 0.2653, 0.2653, 0.2653, 0.2653, 0.2653, 0.2653, 0.2653, 0.2653,
    0.2653
};

struct ChannelAverage {
    double x = 0.0;
    double y = 0.0;
    double z = 0.0;
    std::int32_t count = 0;
};

float readCieSample(const float* plane, std::size_t index) noexcept
{
    // Embedded CVCIE planes can begin at an unaligned file offset.
    float value;
    std::memcpy(&value, reinterpret_cast<const std::byte*>(plane) + index * sizeof(value), sizeof(value));
    return value;
}

void addPixel(
    ChannelAverage& average,
    const float* channelX,
    const float* channelY,
    const float* channelZ,
    std::size_t index,
    std::int32_t channels) noexcept
{
    if (channels == 1) {
        average.y += readCieSample(channelX, index);
    }
    else {
        average.x += readCieSample(channelX, index);
        average.y += readCieSample(channelY, index);
        average.z += readCieSample(channelZ, index);
    }
    ++average.count;
}

template <typename Consumer>
void forEachCircleSpan(
    const RequestV1& request,
    std::int32_t imageWidth,
    std::int32_t imageHeight,
    bool includeBoundary,
    Consumer&& consume)
{
    const std::int32_t diameter = request.type == 0 ? 2 : request.width;
    if (diameter == 1 || (diameter == 2 && !includeBoundary)) {
        const auto center = static_cast<std::size_t>(request.y) * imageWidth + request.x;
        consume(center, center + 1);
        return;
    }

    const std::int32_t radiusFloor = diameter / 2;
    const detail::CircleBounds bounds{
        (std::max)(0, request.y - radiusFloor),
        request.y + (std::min)(imageHeight - 1 - request.y, radiusFloor),
        (std::max)(0, request.x - radiusFloor),
        request.x + (std::min)(imageWidth - 1 - request.x, radiusFloor)
    };
    detail::forEachCircleSpan(request.x, request.y, diameter, bounds, includeBoundary,
        [&](std::int32_t row, std::int32_t firstColumn, std::int32_t lastColumn) {
            const std::size_t rowStart = static_cast<std::size_t>(row) * imageWidth;
            consume(rowStart + firstColumn, rowStart + lastColumn + 1);
        });
}

template <typename Consumer>
void forEachCirclePixel(
    const RequestV1& request,
    std::int32_t imageWidth,
    std::int32_t imageHeight,
    bool includeBoundary,
    Consumer&& consume)
{
    forEachCircleSpan(request, imageWidth, imageHeight, includeBoundary, [&](std::size_t first, std::size_t end) {
        for (std::size_t index = first; index < end; ++index) consume(index);
    });
}

ChannelAverage calculateCircle(
    const float* channelX,
    const float* channelY,
    const float* channelZ,
    std::int32_t imageWidth,
    std::int32_t imageHeight,
    std::int32_t channels,
    const RequestV1& request) noexcept
{
    ChannelAverage average;
    forEachCirclePixel(request, imageWidth, imageHeight, false, [&](std::size_t index) {
        addPixel(average, channelX, channelY, channelZ, index, channels);
    });
    return average;
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
__declspec(noinline) bool tryAverageColorRectangle(const float* channelX, const float* channelY, const float* channelZ,
    std::int32_t imageWidth, std::int32_t firstRow, std::int32_t lastRow,
    std::int32_t firstColumn, std::int32_t lastColumn, ChannelAverage& output) noexcept
{
    const unsigned initialState = _mm_getcsr();
    const auto columns = static_cast<std::size_t>(lastColumn - firstColumn + 1);
    const auto pixels = columns * (lastRow - firstRow + 1);

    // Each Float64 lane accumulates one plane in the original raster order.
    __m256d sums = _mm256_setzero_pd();
    const __m128i magnitudes = _mm_set1_epi32(0x7fffffff);
    for (std::int32_t row = firstRow; row <= lastRow; ++row) {
        std::size_t pixel = static_cast<std::size_t>(row) * imageWidth + firstColumn;
        const std::size_t end = pixel + columns;
        for (; end - pixel >= 4; pixel += 4) {
            __m128 x = _mm_loadu_ps(channelX + pixel);
            __m128 y = _mm_loadu_ps(channelY + pixel);
            __m128 z = _mm_loadu_ps(channelZ + pixel);
            const auto bits = _mm_castps_si128(_mm_or_ps(x, _mm_or_ps(y, z)));
            if (_mm_testz_si128(bits, magnitudes)) continue;
            __m128 zero = _mm_setzero_ps();
            _MM_TRANSPOSE4_PS(x, y, z, zero);
            sums = _mm256_add_pd(sums, _mm256_cvtps_pd(x));
            sums = _mm256_add_pd(sums, _mm256_cvtps_pd(y));
            sums = _mm256_add_pd(sums, _mm256_cvtps_pd(z));
            sums = _mm256_add_pd(sums, _mm256_cvtps_pd(zero));
        }
        for (; pixel < end; ++pixel) {
            const __m128 xyz = _mm_setr_ps(readCieSample(channelX, pixel), readCieSample(channelY, pixel),
                readCieSample(channelZ, pixel), 0.0F);
            sums = _mm256_add_pd(sums, _mm256_cvtps_pd(xyz));
        }
    }
    double planes[4];
    _mm256_storeu_pd(planes, sums);
    if (!std::isfinite(planes[0]) || !std::isfinite(planes[1]) || !std::isfinite(planes[2])) {
        // The scalar loop carries forward the original NaN payload and sticky flags.
        _mm_setcsr(initialState);
        return false;
    }
    output = { planes[0], planes[1], planes[2], static_cast<std::int32_t>(pixels) };
    return true;
}

__declspec(noinline) bool tryAverageLuminanceRectangle(const float* channel, std::int32_t imageWidth,
    std::int32_t firstRow, std::int32_t lastRow, std::int32_t firstColumn, std::int32_t lastColumn,
    ChannelAverage& output) noexcept
{
    const unsigned initialState = _mm_getcsr();
    const auto columns = static_cast<std::size_t>(lastColumn - firstColumn + 1);
    const auto pixels = columns * (lastRow - firstRow + 1);
    // Convert four contiguous samples together and add them in raster order.
    __m128d sum = _mm_setzero_pd();
    const __m128i magnitudes = _mm_set1_epi32(0x7fffffff);
    for (std::int32_t row = firstRow; row <= lastRow; ++row) {
        std::size_t pixel = static_cast<std::size_t>(row) * imageWidth + firstColumn;
        const std::size_t end = pixel + columns;
        for (; end - pixel >= 4; pixel += 4) {
            const __m128 single = _mm_loadu_ps(channel + pixel);
            if (_mm_testz_si128(_mm_castps_si128(single), magnitudes)) continue;
            const __m256d doubles = _mm256_cvtps_pd(single);
            const __m128d first = _mm256_castpd256_pd128(doubles);
            const __m128d second = _mm256_extractf128_pd(doubles, 1);
            sum = _mm_add_sd(sum, first);
            sum = _mm_add_sd(sum, _mm_unpackhi_pd(first, first));
            sum = _mm_add_sd(sum, second);
            sum = _mm_add_sd(sum, _mm_unpackhi_pd(second, second));
        }
        for (; pixel < end; ++pixel)
            sum = _mm_add_sd(sum, _mm_set_sd(readCieSample(channel, pixel)));
    }
    const double y = _mm_cvtsd_f64(sum);
    if (!std::isfinite(y)) {
        // Preserve the scalar NaN payload and exception state.
        _mm_setcsr(initialState);
        return false;
    }
    output = { 0.0, y, 0.0, static_cast<std::int32_t>(pixels) };
    return true;
}
#endif

ChannelAverage calculateRectangle(
    const float* channelX,
    const float* channelY,
    const float* channelZ,
    std::int32_t imageWidth,
    std::int32_t imageHeight,
    std::int32_t channels,
    std::int32_t centerX,
    std::int32_t centerY,
    std::int32_t roiWidth,
    std::int32_t roiHeight) noexcept
{
    ChannelAverage average;
    if (roiWidth > 0 && roiHeight > 0) {
        const auto firstRow = static_cast<std::int32_t>(std::max(
            0.0, static_cast<double>(centerY) - roiHeight / 2 + 0.5));
        const auto lastRow = static_cast<std::int32_t>(std::min(
            static_cast<double>(imageHeight - 1), static_cast<double>(centerY) + roiHeight / 2));
        const auto firstColumn = static_cast<std::int32_t>(std::max(
            0.0, static_cast<double>(centerX) - roiWidth / 2 + 0.5));
        const auto lastColumn = static_cast<std::int32_t>(std::min(
            static_cast<double>(imageWidth - 1), static_cast<double>(centerX) + roiWidth / 2));
#if defined(_M_X64) && !defined(_M_ARM64EC)
        constexpr unsigned statusBits = 0x3fU;
        constexpr unsigned defaultControls = 0x1f80U;
        const auto columns = static_cast<std::size_t>(lastColumn - firstColumn + 1);
        const auto pixels = columns * (lastRow - firstRow + 1);
        if (columns >= 128 && pixels >= 512U * 1024U && pixels <= (std::numeric_limits<std::int32_t>::max)()
            && (_mm_getcsr() & ~statusBits) == defaultControls && cv::checkHardwareSupport(CV_CPU_AVX2)) {
            const bool computed = channels == 3
                ? tryAverageColorRectangle(channelX, channelY, channelZ, imageWidth,
                    firstRow, lastRow, firstColumn, lastColumn, average)
                : tryAverageLuminanceRectangle(channelX, imageWidth,
                    firstRow, lastRow, firstColumn, lastColumn, average);
            if (computed) return average;
        }
#endif
        for (std::int32_t row = firstRow; row <= lastRow; ++row) {
            for (std::int32_t column = firstColumn; column <= lastColumn; ++column) {
                addPixel(average, channelX, channelY, channelZ,
                    static_cast<std::size_t>(row) * imageWidth + column, channels);
            }
        }
    }
    if (average.count == 0) {
        addPixel(average, channelX, channelY, channelZ,
            static_cast<std::size_t>(centerY) * imageWidth + centerX, channels);
    }
    return average;
}

double calculateCct(double x, double y) noexcept
{
    const double n = (x - 0.3320) / (0.1858 - y);
    return 437 * std::pow(n, 3) + 3601 * std::pow(n, 2) + 6831 * n + 5517;
}

double calculateMainWave(double x, double y) noexcept
{
    constexpr double minWaveX = 0.1741;
    constexpr double minWaveY = 0.0050;
    constexpr double maxWaveX = 0.7347;
    constexpr double maxWaveY = 0.2653;
    if (y < kReferenceY
        && ((y - kReferenceY) / (x - kReferenceX) > (minWaveY - kReferenceY) / (minWaveX - kReferenceX)
            || (y - kReferenceY) / (x - kReferenceX) < (maxWaveY - kReferenceY) / (maxWaveX - kReferenceX))) {
        return -1;
    }

    const double A = (y - kReferenceY) / (x - kReferenceX);
    const double B = -1;
    const double C = y - x * (y - kReferenceY) / (x - kReferenceX);
    const double divisor = std::sqrt(A * A + B * B);
    const auto signedDistance = [&](std::size_t index) {
        return (A * kWaveX[index] + B * kWaveY[index] + C) / divisor;
    };
    std::array<double, 80> intersections{};
    std::size_t count = 0;
    double d1 = signedDistance(0);
    for (std::size_t index = 0; index + 1 < kWaveX.size(); ++index) {
        const double d2 = signedDistance(index + 1);
        if (d1 * d2 <= 0 && count < intersections.size()) {
            intersections[count++] = 380 + static_cast<double>(index * kWaveStep)
                + kWaveStep * std::fabs(d1) / (std::fabs(d1) + std::fabs(d2));
        }
        d1 = d2;
    }

    double mainWave = -99;
    if (count == 1) {
        mainWave = intersections[0];
    }
    else if (count == 2) {
        mainWave = x < kReferenceX ? intersections[0] : intersections[1];
    }
    return mainWave;
}

} // namespace

bool calculateBatchV1(
    std::int32_t width,
    std::int32_t height,
    std::int32_t bitsPerChannel,
    std::int32_t channels,
    const float* cieData,
    std::size_t cieFloatCount,
    const RequestV1* requests,
    std::uint32_t requestCount,
    ResultV1* results) noexcept
{
    if (width <= 0 || height <= 0 || bitsPerChannel != 32
        || (channels != 1 && channels != 3)
        || cieData == nullptr || requests == nullptr || requestCount == 0 || results == nullptr) {
        return false;
    }
    const auto widthSize = static_cast<std::size_t>(width);
    const auto heightSize = static_cast<std::size_t>(height);
    if (widthSize > (std::numeric_limits<std::size_t>::max)() / heightSize) return false;
    const std::size_t pixelCount = widthSize * heightSize;
    if (pixelCount > (std::numeric_limits<std::size_t>::max)() / static_cast<std::size_t>(channels)
        || cieFloatCount < pixelCount * static_cast<std::size_t>(channels)) {
        return false;
    }

    const float* channelX = cieData;
    const float* channelY = channels == 3 ? channelX + pixelCount : nullptr;
    const float* channelZ = channels == 3 ? channelY + pixelCount : nullptr;
    for (std::uint32_t index = 0; index < requestCount; ++index) {
        const RequestV1& request = requests[index];
        if (request.x < 0 || request.x >= width || request.y < 0 || request.y >= height
            || request.width <= 0 || request.height <= 0 || request.type < 0 || request.type > 2) {
            return false;
        }

        const ChannelAverage average = request.type == 2
            ? calculateRectangle(channelX, channelY, channelZ, width, height, channels,
                request.x, request.y, request.width, request.height)
            : calculateCircle(channelX, channelY, channelZ, width, height, channels, request);

        ResultV1 result{};
        if (channels == 1) {
            result.Y = static_cast<float>(average.y / average.count);
        }
        else {
            result.X = static_cast<float>(average.x / average.count);
            result.Y = static_cast<float>(average.y / average.count);
            result.Z = static_cast<float>(average.z / average.count);
            if (result.X <= 0.0F) result.X = 0.000001F;
            if (result.Y <= 0.0F) result.Y = 0.000001F;
            if (result.Z <= 0.0F) result.Z = 0.000001F;

            const float sum = result.X + result.Y + result.Z;
            result.x = result.X / sum;
            result.y = result.Y / sum;
            const float uvDenominator = result.X + result.Y * 15.0F + result.Z * 3.0F;
            if (uvDenominator != 0.0F) {
                result.u = 4.0F * result.X / uvDenominator;
                result.v = 9.0F * result.Y / uvDenominator;
            }
            result.cct = static_cast<float>(calculateCct(result.x, result.y));
            result.wave = static_cast<float>(calculateMainWave(result.x, result.y));
        }
        results[index] = result;
    }
    return true;
}

namespace {

constexpr std::uint32_t kKnownOptionsFlags = PercentThreshold | ApplyMnp | PreserveNonPositiveValues;
#if defined(_M_X64) && !defined(_M_ARM64EC)
constexpr unsigned kMxcsrExceptionMasks = 0x1f80U;
#endif

bool isValidRequest(const RequestV1& request, std::int32_t width, std::int32_t height) noexcept
{
    return request.x >= 0 && request.x < width && request.y >= 0 && request.y < height
        && request.width > 0 && request.height > 0 && request.type >= 0 && request.type <= 2;
}

bool validateOptions(const OptionsV2& options, std::int32_t channels) noexcept
{
    if (options.structSize != sizeof(OptionsV2)
        || (options.flags & ~kKnownOptionsFlags) != 0
        || options.filterMode < 0 || options.filterMode > 3
        || options.xyzChannel < 0 || options.xyzChannel > 2
        || !std::isfinite(options.threshold) || !std::isfinite(options.maxPercent)
        || !std::isfinite(options.scaleX) || !std::isfinite(options.scaleY) || !std::isfinite(options.scaleZ)
        || options.reserved[0] != 0 || options.reserved[1] != 0 || options.reserved[2] != 0) {
        return false;
    }
    if ((options.flags & PercentThreshold) != 0) {
        if (options.filterMode == 0 || options.maxPercent < 0.0F || options.maxPercent > 1.0F) return false;
    }
    return options.filterMode != 2 || options.xyzChannel < channels;
}

template <typename Consumer>
void forEachRectangleSpan(
    const RequestV1& request,
    std::int32_t imageWidth,
    std::int32_t imageHeight,
    Consumer&& consume)
{
    const double halfHeight = request.height / 2;
    const double halfWidth = request.width / 2;
    const double firstRowValue = std::max(0.0, static_cast<double>(request.y) - halfHeight + 0.5);
    const double lastRowValue = std::min(static_cast<double>(imageHeight - 1), static_cast<double>(request.y) + halfHeight);
    const double firstColumnValue = std::max(0.0, static_cast<double>(request.x) - halfWidth + 0.5);
    const double lastColumnValue = std::min(static_cast<double>(imageWidth - 1), static_cast<double>(request.x) + halfWidth);
    const auto firstRow = static_cast<std::int32_t>(firstRowValue);
    const auto lastRow = static_cast<std::int32_t>(lastRowValue);
    const auto firstColumn = static_cast<std::int32_t>(firstColumnValue);
    const auto lastColumn = static_cast<std::int32_t>(lastColumnValue);
    for (std::int32_t row = firstRow; row <= lastRow; ++row) {
        const auto rowStart = static_cast<std::size_t>(row) * imageWidth;
        consume(rowStart + firstColumn, rowStart + lastColumn + 1);
    }
}

template <typename Consumer>
void forEachFilterSpan(
    const RequestV1& request,
    std::int32_t imageWidth,
    std::int32_t imageHeight,
    Consumer&& consume)
{
    if (request.type == 2) {
        forEachRectangleSpan(request, imageWidth, imageHeight, std::forward<Consumer>(consume));
    }
    else {
        forEachCircleSpan(request, imageWidth, imageHeight, true, std::forward<Consumer>(consume));
    }
}

template <typename Consumer>
void forEachRectanglePixel(
    const RequestV1& request,
    std::int32_t imageWidth,
    std::int32_t imageHeight,
    Consumer&& consume)
{
    forEachRectangleSpan(request, imageWidth, imageHeight, [&](std::size_t first, std::size_t end) {
        for (std::size_t index = first; index < end; ++index) consume(index);
    });
}

template <typename Consumer>
void forEachTopPercentPixel(
    const RequestV1& request,
    std::int32_t imageWidth,
    std::int32_t imageHeight,
    Consumer&& consume)
{
    if (request.type == 2) {
        forEachRectanglePixel(request, imageWidth, imageHeight, std::forward<Consumer>(consume));
    }
    else {
        forEachCirclePixel(request, imageWidth, imageHeight, false, std::forward<Consumer>(consume));
    }
}

bool canSumTopValuesExactly(const float* values, std::size_t count) noexcept
{
    // Every selected value is an integer multiple of the smallest exponent's
    // ULP. Bound the width of their total so Float64 addition is exact in any
    // order, independently of the caller's rounding mode.
    constexpr std::size_t minimumConsideredCount = 64;
    if (count < minimumConsideredCount) return false;
    constexpr std::uint32_t minimumNormal = 0x00800000U;
    constexpr std::uint32_t maximumFinite = 0x7F7FFFFFU;
    std::uint32_t smallest = maximumFinite, largest = 0;
    for (std::size_t i = 0; i < count; ++i) {
        const auto bits = std::bit_cast<std::uint32_t>(values[i]);
        if (bits == 0) continue;
        if (bits < minimumNormal || bits > maximumFinite) return false;
        smallest = (std::min)(smallest, bits);
        largest = (std::max)(largest, bits);
    }
    if (largest == 0) return true;
    const auto exponentSpread = (largest >> 23) - (smallest >> 23);
    constexpr auto extraPrecision = std::numeric_limits<double>::digits - std::numeric_limits<float>::digits;
    return exponentSpread + std::bit_width(count - 1) <= extraPrecision;
}

std::uint64_t estimateRegionPixels(const RequestV1& request, int width, int height) noexcept
{
    if (request.type == 0) return 1;
    const auto regionWidth = (std::min<std::uint64_t>)(width, static_cast<std::uint64_t>(request.width) + 1);
    const auto regionHeight = (std::min<std::uint64_t>)(height,
        static_cast<std::uint64_t>(request.type == 2 ? request.height : request.width) + 1);
    return regionWidth * regionHeight;
}

struct TopMeanBin {
    std::uint64_t significands = 0;
    std::uint32_t count = 0;
};

struct TopMeanScratch {
    std::vector<float> values;
    std::vector<TopMeanBin> bins;
};

std::size_t topPercentCount(std::size_t count, float maxPercent) noexcept
{
    const auto selected = static_cast<std::size_t>(std::floor(static_cast<double>(count) * static_cast<double>(maxPercent)));
    return std::max<std::size_t>(1, std::min(selected, count));
}

bool tryHistogramTopMean(const float* plane, const RequestV1& request, int width, int height,
    float maxPercent, TopMeanScratch& scratch, float& result)
{
    constexpr int binShift = 17;
    constexpr int binCount = 1 << (31 - binShift);
    constexpr int mantissaBinBits = 23 - binShift;
    constexpr std::uint32_t magnitudeMask = 0x7FFFFFFFU;
    constexpr std::uint32_t minimumNormal = 0x00800000U;
    constexpr std::uint32_t infinity = 0x7F800000U;
    constexpr std::uint32_t fractionMask = 0x007FFFFFU;
    scratch.bins.resize(binCount);
    std::fill(scratch.bins.begin(), scratch.bins.end(), TopMeanBin{});

    bool valid = true;
    std::size_t count = 0, positive = 0;
    std::uint32_t smallest = infinity, largest = 0;
    forEachTopPercentPixel(request, width, height, [&](std::size_t index) {
        if (!valid) return;
        const auto bits = std::bit_cast<std::uint32_t>(readCieSample(plane, index));
        const auto magnitude = bits & magnitudeMask;
        if ((magnitude != 0 && magnitude < minimumNormal) || magnitude >= infinity) {
            // Keep the legacy ordering and floating-point status for these inputs.
            valid = false;
            return;
        }
        ++count;
        if (bits == 0 || bits > magnitudeMask) return;
        ++positive;
        smallest = (std::min)(smallest, bits);
        largest = (std::max)(largest, bits);
        auto& bin = scratch.bins[bits >> binShift];
        ++bin.count;
        bin.significands += (bits & fractionMask) | minimumNormal;
    });
    if (!valid || count == 0) return false;
    const std::size_t selected = topPercentCount(count, maxPercent);
    if (selected > positive) return false;

    const int maximumBin = static_cast<int>(largest >> binShift);
    int boundary = maximumBin;
    std::size_t needed = selected;
    for (; needed > scratch.bins[boundary].count; --boundary) {
        needed -= scratch.bins[boundary].count;
    }
    // Work in units of the boundary exponent. If the selected significands
    // fit in 53 bits, the original Float64 sum is exact in any order.
    constexpr int doubleDigits = std::numeric_limits<double>::digits;
    constexpr std::uint64_t exactLimit = std::uint64_t{1} << doubleDigits;
    const int exponent = boundary >> mantissaBinBits;
    std::uint64_t units = 0;
    for (int bin = maximumBin; bin > boundary; --bin) {
        const auto part = scratch.bins[bin].significands;
        if (part == 0) continue;
        const int shift = (bin >> mantissaBinBits) - exponent;
        if (shift >= doubleDigits || part > ((exactLimit - units) >> shift)) return false;
        units += part << shift;
    }
    const auto& pivot = scratch.bins[boundary];
    const auto largestSignificand = ((static_cast<std::uint32_t>(boundary) << binShift) & fractionMask)
        | minimumNormal | ((std::uint32_t{1} << binShift) - 1);
    const auto pivotUpperBound = (std::min)(pivot.significands, static_cast<std::uint64_t>(needed) * largestSignificand);
    if (pivotUpperBound > exactLimit - units) return false;
    if (smallest == largest) {
        result = std::bit_cast<float>(largest);
        return true;
    }
    if (needed == pivot.count) {
        units += pivot.significands;
    }
    else {
        auto& values = scratch.values;
        values.clear();
        values.reserve(pivot.count);
        forEachTopPercentPixel(request, width, height, [&](std::size_t index) {
            const float value = readCieSample(plane, index);
            if (std::bit_cast<std::uint32_t>(value) >> binShift == static_cast<std::uint32_t>(boundary)) {
                values.push_back(value);
            }
        });
        std::nth_element(values.begin(), values.begin() + needed, values.end(), std::greater<float>{});
        for (std::size_t i = 0; i < needed; ++i) {
            units += (std::bit_cast<std::uint32_t>(values[i]) & fractionMask) | minimumNormal;
        }
    }
    result = static_cast<float>(std::ldexp(static_cast<double>(units), exponent - 150) / static_cast<double>(selected));
    return true;
}

float calculateTopMean(
    const float* plane,
    const RequestV1& request,
    std::int32_t width,
    std::int32_t height,
    float maxPercent,
    TopMeanScratch& scratch)
{
    constexpr std::uint64_t minimumHistogramPixels = 262'144;
    const auto regionPixels = estimateRegionPixels(request, width, height);
    float histogramMean;
    if (regionPixels >= minimumHistogramPixels && regionPixels <= (std::numeric_limits<std::uint32_t>::max)()
        && tryHistogramTopMean(plane, request, width, height, maxPercent, scratch, histogramMean)) {
        return histogramMean;
    }
    auto& values = scratch.values;
    values.clear();
    forEachTopPercentPixel(request, width, height,
        [&](std::size_t pixelIndex) { values.push_back(plane[pixelIndex]); });
    if (values.empty()) return 0.0F;

    const std::size_t topCount = topPercentCount(values.size(), maxPercent);
    const std::greater<float> descending;
    if (topCount < values.size()) {
        std::nth_element(values.begin(), values.begin() + topCount, values.end(), descending);
    }
    if (!canSumTopValuesExactly(values.data(), topCount)) {
        std::sort(values.begin(), values.begin() + topCount, descending);
    }
    double sum = 0.0;
    for (std::size_t index = 0; index < topCount; ++index) sum += values[index];
    return static_cast<float>(sum / static_cast<double>(topCount));
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
template <int Channels>
__declspec(noinline) void sumSharedFilterVectors(const std::array<const float*, 3>& planes, const float* filter,
    float threshold, std::size_t& index, std::size_t end, double& x, double& y, double& z, std::size_t& count)
{
    constexpr std::size_t lanes = 8;
    const auto cutoff = _mm256_set1_ps(threshold);
    while (end - index >= lanes) {
        const __m256 values = _mm256_loadu_ps(filter + index);
        // The scalar skip condition is value < threshold, so unordered samples pass.
        auto accepted = static_cast<unsigned>(_mm256_movemask_ps(_mm256_cmp_ps(values, cutoff, _CMP_NLT_US)));
        // Apply the mask in source order to preserve Float64 raster-order rounding.
        if (accepted == 0xffU) {
            for (std::size_t lane = 0; lane < lanes; ++lane) {
                x += readCieSample(planes[0], index + lane);
                if constexpr (Channels == 3) {
                    y += readCieSample(planes[1], index + lane);
                    z += readCieSample(planes[2], index + lane);
                }
            }
            count += lanes;
        }
        else {
            while (accepted != 0) {
                const auto pixel = index + std::countr_zero(accepted);
                x += readCieSample(planes[0], pixel);
                if constexpr (Channels == 3) {
                    y += readCieSample(planes[1], pixel);
                    z += readCieSample(planes[2], pixel);
                }
                ++count;
                accepted &= accepted - 1;
            }
        }
        index += lanes;
    }
}
#endif

template <int Channels>
std::size_t sumSharedFilter(const std::array<const float*, 3>& planes, std::size_t selected, float threshold,
    const RequestV1& request, std::int32_t width, std::int32_t height, std::array<double, 3>& sums)
{
    const float* filter = planes[selected];
    double x = 0.0;
    double y = 0.0;
    double z = 0.0;
    std::size_t count = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    const bool canVectorize = request.type == 2 && request.width >= 256 && request.height > 1
        && (_mm_getcsr() & kMxcsrExceptionMasks) == kMxcsrExceptionMasks && cv::checkHardwareSupport(CV_CPU_AVX2);
#endif
    forEachFilterSpan(request, width, height, [&](std::size_t first, std::size_t end) {
        std::size_t index = first;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        if (canVectorize) sumSharedFilterVectors<Channels>(planes, filter, threshold, index, end, x, y, z, count);
#endif
        for (; index < end; ++index) {
            if (readCieSample(filter, index) < threshold) continue;
            x += readCieSample(planes[0], index);
            if constexpr (Channels == 3) {
                y += readCieSample(planes[1], index);
                z += readCieSample(planes[2], index);
            }
            ++count;
        }
    });
    sums = { x, y, z };
    return count;
}

std::array<float, 3> calculateFilteredAverages(
    const std::array<const float*, 3>& planes,
    std::int32_t channels,
    const RequestV1& request,
    std::int32_t width,
    std::int32_t height,
    const OptionsV2& options,
    TopMeanScratch& topValues)
{
    std::array<float, 3> thresholds{ options.threshold, options.threshold, options.threshold };
    if ((options.flags & PercentThreshold) != 0) {
        if (options.filterMode == 2) {
            const auto selected = static_cast<std::size_t>(options.xyzChannel);
            thresholds[selected] *= calculateTopMean(
                planes[selected], request, width, height, options.maxPercent, topValues);
        }
        else {
            for (std::int32_t channel = 0; channel < channels; ++channel) {
                thresholds[channel] *= calculateTopMean(
                    planes[channel], request, width, height, options.maxPercent, topValues);
            }
        }
    }

    std::array<double, 3> sums{};
    std::array<std::size_t, 3> acceptedCounts{};
    std::size_t geometricCount = 0;
    if (options.filterMode == 2) {
        const auto selected = static_cast<std::size_t>(options.xyzChannel);
        geometricCount = channels == 3
            ? sumSharedFilter<3>(planes, selected, thresholds[selected], request, width, height, sums)
            : sumSharedFilter<1>(planes, selected, thresholds[selected], request, width, height, sums);
        acceptedCounts.fill(geometricCount);
    }
#if defined(_M_X64) && !defined(_M_ARM64EC)
    // Process contiguous samples one channel at a time. Each sum keeps its raster order.
    else if ((_mm_getcsr() & kMxcsrExceptionMasks) == kMxcsrExceptionMasks) {
        forEachFilterSpan(request, width, height, [&](std::size_t first, std::size_t end) {
            geometricCount += end - first;
            for (std::int32_t channel = 0; channel < channels; ++channel) {
                const float* plane = planes[channel];
                const float threshold = thresholds[channel];
                double sum = sums[channel];
                std::size_t count = acceptedCounts[channel];
                for (std::size_t index = first; index < end; ++index) {
                    const float value = readCieSample(plane, index);
                    if (value >= threshold) {
                        sum += value;
                        ++count;
                    }
                }
                sums[channel] = sum;
                acceptedCounts[channel] = count;
            }
        });
    }
#endif
    else {
        // Preserve the ordering of potential traps with unmasked exceptions.
        forEachFilterSpan(request, width, height, [&](std::size_t first, std::size_t end) {
            for (std::size_t index = first; index < end; ++index) {
                ++geometricCount;
                for (std::int32_t channel = 0; channel < channels; ++channel) {
                    const float value = readCieSample(planes[channel], index);
                    if (value >= thresholds[channel]) {
                        sums[channel] += value;
                        ++acceptedCounts[channel];
                    }
                }
            }
        });
    }
    if (options.filterMode == 3) acceptedCounts.fill(geometricCount);

    std::array<float, 3> averages{};
    for (std::int32_t channel = 0; channel < channels; ++channel) {
        if (acceptedCounts[channel] != 0) {
            averages[channel] = static_cast<float>(sums[channel] / acceptedCounts[channel]);
        }
    }
    return averages;
}

std::array<float, 3> calculateUnfilteredAverages(
    const float* channelX,
    const float* channelY,
    const float* channelZ,
    std::int32_t width,
    std::int32_t height,
    std::int32_t channels,
    const RequestV1& request) noexcept
{
    const ChannelAverage average = request.type == 2
        ? calculateRectangle(channelX, channelY, channelZ, width, height, channels,
            request.x, request.y, request.width, request.height)
        : calculateCircle(channelX, channelY, channelZ, width, height, channels, request);
    if (channels == 1) return { 0.0F, static_cast<float>(average.y / average.count), 0.0F };
    return {
        static_cast<float>(average.x / average.count),
        static_cast<float>(average.y / average.count),
        static_cast<float>(average.z / average.count)
    };
}

ResultV1 makeResult(std::array<float, 3> averages, std::int32_t channels, const OptionsV2& options) noexcept
{
    ResultV1 result{};
    if (channels == 1) {
        result.Y = averages[1];
        return result;
    }

    result.X = averages[0];
    result.Y = averages[1];
    result.Z = averages[2];
    if ((options.flags & ApplyMnp) != 0) {
        result.X = static_cast<float>(result.X * options.scaleX);
        result.Y = static_cast<float>(result.Y * options.scaleY);
        result.Z = static_cast<float>(result.Z * options.scaleZ);
    }
    if ((options.flags & PreserveNonPositiveValues) == 0) {
        if (result.X <= 0.0F) result.X = 0.000001F;
        if (result.Y <= 0.0F) result.Y = 0.000001F;
        if (result.Z <= 0.0F) result.Z = 0.000001F;
    }

    const float sum = result.X + result.Y + result.Z;
    result.x = result.X / sum;
    result.y = result.Y / sum;
    const float uvDenominator = result.X + result.Y * 15.0F + result.Z * 3.0F;
    if (uvDenominator != 0.0F) {
        result.u = 4.0F * result.X / uvDenominator;
        result.v = 9.0F * result.Y / uvDenominator;
    }
    result.cct = static_cast<float>(calculateCct(result.x, result.y));
    result.wave = static_cast<float>(calculateMainWave(result.x, result.y));
    return result;
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
bool byteRangesOverlap(const void* first, std::uint64_t firstSize, const void* second, std::uint64_t secondSize) noexcept
{
    const auto a = reinterpret_cast<std::uintptr_t>(first);
    const auto b = reinterpret_cast<std::uintptr_t>(second);
    return a <= b ? b - a < firstSize : a - b < secondSize;
}


int unfilteredBatchWorkers(const RequestV1* requests, std::uint32_t count, int width, int height)
{
    constexpr std::uint64_t minimumPixelsPerWorker = 262'144;
    const int available = (std::min)(cv::getNumThreads(), 4);
    if (available < 2) return 1;
    const auto targetPixels = minimumPixelsPerWorker * available;
    std::uint64_t totalPixels = 0;
    for (std::uint32_t index = 0; index < count && totalPixels < targetPixels; ++index) {
        // A single large request can occupy only one worker.
        totalPixels += (std::min)(estimateRegionPixels(requests[index], width, height), minimumPixelsPerWorker);
    }
    return static_cast<int>((std::max<std::uint64_t>)(1,
        (std::min)(totalPixels, targetPixels) / minimumPixelsPerWorker));
}

int percentBatchWorkers(const RequestV1* requests, std::uint32_t count, int width, int height)
{
    constexpr std::uint64_t minimumPixels = 65'536;
    constexpr std::uint64_t scratchBytes = 64 * 1024 * 1024;
    const int available = (std::min)(cv::getNumThreads(), 8);
    if (available < 2) return 1;
    std::uint64_t totalPixels = 0;
    std::uint64_t largestRegion = 1;
    for (std::uint32_t i = 0; i < count; ++i) {
        const auto pixels = estimateRegionPixels(requests[i], width, height);
        totalPixels += (std::min)(pixels, minimumPixels);
        largestRegion = (std::max)(largestRegion, pixels);
    }
    if (totalPixels < minimumPixels) return 1;
    // Each worker reuses one vector. Allow space for capacity growth as well as samples.
    const auto scratchWorkers = scratchBytes / (2 * sizeof(float)) / largestRegion;
    return static_cast<int>((std::max<std::uint64_t>)(1, (std::min<std::uint64_t>)({scratchWorkers, count,
        static_cast<std::uint64_t>(available)})));
}
#endif

} // namespace

bool calculateBatchV2(
    std::int32_t width,
    std::int32_t height,
    std::int32_t bitsPerChannel,
    std::int32_t channels,
    const float* cieData,
    std::size_t cieFloatCount,
    const RequestV1* requests,
    std::uint32_t requestCount,
    const OptionsV2* options,
    ResultV1* results)
{
    if (width <= 0 || height <= 0 || bitsPerChannel != 32
        || (channels != 1 && channels != 3)
        || cieData == nullptr || requests == nullptr || requestCount == 0
        || options == nullptr || results == nullptr || !validateOptions(*options, channels)) {
        return false;
    }
    const auto widthSize = static_cast<std::size_t>(width);
    const auto heightSize = static_cast<std::size_t>(height);
    if (widthSize > (std::numeric_limits<std::size_t>::max)() / heightSize) return false;
    const std::size_t pixelCount = widthSize * heightSize;
    if (pixelCount > (std::numeric_limits<std::size_t>::max)() / static_cast<std::size_t>(channels)
        || cieFloatCount < pixelCount * static_cast<std::size_t>(channels)) {
        return false;
    }
    for (std::uint32_t index = 0; index < requestCount; ++index) {
        if (!isValidRequest(requests[index], width, height)) return false;
    }

    if (options->filterMode == 0 && options->flags == 0) {
        return calculateBatchV1(width, height, bitsPerChannel, channels, cieData, cieFloatCount,
            requests, requestCount, results);
    }

    const float* channelX = cieData;
    const float* channelY = channels == 3 ? channelX + pixelCount : nullptr;
    const float* channelZ = channels == 3 ? channelY + pixelCount : nullptr;
    const std::array<const float*, 3> planes = channels == 3
        ? std::array<const float*, 3>{ channelX, channelY, channelZ }
        : std::array<const float*, 3>{ channelX, nullptr, nullptr };
    const auto execute = [&](std::uint32_t first, std::uint32_t end) {
        TopMeanScratch topValues;
        for (std::uint32_t index = first; index < end; ++index) {
            std::array<float, 3> averages;
            if (options->filterMode == 0) {
                averages = calculateUnfilteredAverages(
                    channelX, channelY, channelZ, width, height, channels, requests[index]);
            }
            else {
                averages = calculateFilteredAverages(
                    planes, channels, requests[index], width, height, *options, topValues);
                if (channels == 1) averages[1] = averages[0];
            }
            results[index] = makeResult(averages, channels, *options);
        }
    };

#if defined(_M_X64) && !defined(_M_ARM64EC)
    constexpr unsigned statusBits = 0x3fU;
    constexpr unsigned defaultControls = kMxcsrExceptionMasks;
    const unsigned callerState = _mm_getcsr();
    int workers = 1;
    const bool percentThreshold = (options->flags & PercentThreshold) != 0;
    const bool preserveUnfiltered = options->filterMode == 0 && options->flags == PreserveNonPositiveValues;
    if ((percentThreshold || preserveUnfiltered) && requestCount >= 4
        && pixelCount * channels <= (std::numeric_limits<std::size_t>::max)() / sizeof(float)
        && (callerState & ~statusBits) == defaultControls && std::fegetround() == FE_TONEAREST) {
        const auto resultBytes = static_cast<std::uint64_t>(requestCount) * sizeof(*results);
        if (!byteRangesOverlap(results, resultBytes, cieData, pixelCount * channels * sizeof(float))
            && !byteRangesOverlap(results, resultBytes, requests, static_cast<std::uint64_t>(requestCount) * sizeof(*requests))
            && !byteRangesOverlap(results, resultBytes, options, sizeof(*options))) {
            workers = percentThreshold
                ? percentBatchWorkers(requests, requestCount, width, height)
                : unfilteredBatchWorkers(requests, requestCount, width, height);
        }
    }
    if (workers > 1) {
        // Keep each region's arithmetic in its original order under the same
        // controls, and return the same sticky exception bits to the caller.
        std::atomic<unsigned> exceptions{0};
        cv::parallel_for_(cv::Range(0, workers), [&](const cv::Range& range) {
            struct ScopedSimdControls {
                unsigned saved = _mm_getcsr();
                explicit ScopedSimdControls(unsigned controls) { _mm_setcsr(controls); }
                ~ScopedSimdControls() { _mm_setcsr(saved); }
            } environment(defaultControls);
            const auto begin = static_cast<std::uint32_t>(static_cast<std::uint64_t>(requestCount) * range.start / workers);
            const auto end = static_cast<std::uint32_t>(static_cast<std::uint64_t>(requestCount) * range.end / workers);
            execute(begin, end);
            exceptions.fetch_or(_mm_getcsr() & statusBits, std::memory_order_relaxed);
        });
        _mm_setcsr(callerState | exceptions.load(std::memory_order_relaxed));
        return true;
    }
#endif
    execute(0, requestCount);
    return true;
}

} // namespace cvcore::poi
