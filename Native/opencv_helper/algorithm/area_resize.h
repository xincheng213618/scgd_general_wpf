// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#pragma once

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <algorithm>
#include <atomic>
#include <cfloat>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <immintrin.h>
#include <opencv2/core.hpp>
#include <vector>

namespace cvnative::area_resize {

#pragma float_control(precise, on, push)
struct AreaSpan {
    int first;
    int last;
    float left;
    float middle;
    float right;

    float weight(int index) const
    {
        return index == first ? left : (index == last ? right : middle);
    }
};

inline std::vector<AreaSpan> BuildAreaSpans(int sourceSize, int outputSize, double cellSize)
{
    std::vector<AreaSpan> spans;
    spans.reserve(outputSize);
    for (int position = 0; position < outputSize; ++position) {
        const double lower = position * cellSize;
        const double upper = lower + cellSize;
        const auto normalization = std::min(cellSize, sourceSize - lower);
        const int interiorEnd = std::min(cvFloor(upper), sourceSize - 1);
        const int interiorStart = std::min(cvCeil(lower), interiorEnd);
        const double leftOverlap = interiorStart - lower;
        const double rightOverlap = upper - interiorEnd;
        // The area filter ignores sub-millipixel edge fragments.
        const bool hasLeft = leftOverlap > 0.001;
        const bool hasRight = rightOverlap > 0.001;
        const float middle = static_cast<float>(1.0 / normalization);
        const float left = hasLeft ? static_cast<float>(leftOverlap / normalization) : middle;
        const float right = hasRight ? static_cast<float>(std::min({rightOverlap, 1.0, normalization}) / normalization) : middle;
        const int first = interiorStart - hasLeft;
        const int last = interiorEnd - !hasRight;
        spans.push_back({first, last, first == last && !hasLeft ? right : left, middle, right});
    }
    return spans;
}

template<typename Sample, int channels>
__m128 ReadColor(const Sample* row, int pixel, int limit)
{
    const Sample* source = row + pixel * channels;
    if constexpr (sizeof(Sample) == 1) {
        std::uint32_t packed = 0;
        std::memcpy(&packed, source, channels == 4 || pixel + 1 < limit ? 4 : 3);
        return _mm_cvtepi32_ps(_mm_cvtepu8_epi32(_mm_cvtsi32_si128(static_cast<int>(packed))));
    }
    else {
        if (pixel + 1 < limit) {
            return _mm_cvtepi32_ps(_mm_cvtepu16_epi32(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(source))));
        }
        std::uint64_t packed = 0;
        std::memcpy(&packed, source, channels * sizeof(Sample));
        return _mm_cvtepi32_ps(_mm_cvtepu16_epi32(_mm_cvtsi64_si128(static_cast<std::int64_t>(packed))));
    }
}

template<typename Sample, int channels>
void FilterAreaRow(const Sample* row, int width, const std::vector<AreaSpan>& spans, float* destination)
{
    for (int x = 0; x < static_cast<int>(spans.size()); ++x) {
        const auto& span = spans[x];
        auto value = _mm_mul_ps(ReadColor<Sample, channels>(row, span.first, width), _mm_set1_ps(span.left));
        const auto centerWeight = _mm_set1_ps(span.middle);
        for (int sx = span.first + 1; sx < span.last; ++sx) {
            value = _mm_add_ps(value, _mm_mul_ps(ReadColor<Sample, channels>(row, sx, width), centerWeight));
        }
        if (span.first != span.last) {
            value = _mm_add_ps(value, _mm_mul_ps(ReadColor<Sample, channels>(row, span.last, width), _mm_set1_ps(span.right)));
        }
        _mm_storeu_ps(destination + x * channels, value);
    }
}

template<typename Sample>
void FilterMonoAreaRow(const Sample* row, const std::vector<AreaSpan>& spans, float* destination)
{
    for (int x = 0; x < static_cast<int>(spans.size()); ++x) {
        const auto& span = spans[x];
        float value = row[span.first] * span.left;
        for (int sx = span.first + 1; sx < span.last; ++sx) value += row[sx] * span.middle;
        if (span.first != span.last) value += row[span.last] * span.right;
        destination[x] = value;
    }
}

template<typename Sample, int channels>
bool ResizeIntegerArea(const cv::Mat& input, cv::Mat& output, const std::vector<AreaSpan>& columns,
    const std::vector<AreaSpan>& rows)
{
    const int count = output.cols * channels;
    // A four-lane write for the last BGR pixel needs one spare float.
    std::atomic<bool> compatibleRounding{true};
    cv::parallel_for_(cv::Range(0, output.rows), [&](const cv::Range& work) {
        if ((_mm_getcsr() & _MM_ROUND_MASK) != _MM_ROUND_NEAREST) {
            compatibleRounding.store(false, std::memory_order_relaxed);
            return;
        }
        // A source row shared by consecutive destination rows is filtered once.
        cv::AutoBuffer<float> scratch(static_cast<std::size_t>(count + 1) * 2);
        float* filtered = scratch.data();
        float* sum = filtered + count + 1;
        int cachedRow = -1;
        for (int y = work.start; y < work.end; ++y) {
            const auto& span = rows[y];
            for (int sy = span.first; sy <= span.last; ++sy) {
                if (cachedRow != sy) {
                    if constexpr (channels == 1) {
                        FilterMonoAreaRow(input.ptr<Sample>(sy), columns, filtered);
                    }
                    else {
                        FilterAreaRow<Sample, channels>(input.ptr<Sample>(sy), input.cols, columns, filtered);
                    }
                    cachedRow = sy;
                }
                const float weight = span.weight(sy);
                const auto factors = _mm256_set1_ps(weight);
                int x = 0;
                for (; x + 8 <= count; x += 8) {
                    auto weighted = _mm256_mul_ps(_mm256_loadu_ps(filtered + x), factors);
                    if (sy != span.first) weighted = _mm256_add_ps(weighted, _mm256_loadu_ps(sum + x));
                    _mm256_storeu_ps(sum + x, weighted);
                }
                for (; x < count; ++x) {
                    const float weighted = filtered[x] * weight;
                    sum[x] = sy == span.first ? weighted : sum[x] + weighted;
                }
            }
            auto* result = output.ptr<Sample>(y);
            int x = 0;
            for (; x + 8 <= count; x += 8) {
                const auto ints = _mm256_cvtps_epi32(_mm256_loadu_ps(sum + x));
                const auto words = _mm_packus_epi32(_mm256_castsi256_si128(ints), _mm256_extracti128_si256(ints, 1));
                if constexpr (sizeof(Sample) == 2) _mm_storeu_si128(reinterpret_cast<__m128i*>(result + x), words);
                else _mm_storel_epi64(reinterpret_cast<__m128i*>(result + x), _mm_packus_epi16(words, words));
            }
            for (; x < count; ++x) result[x] = cv::saturate_cast<Sample>(sum[x]);
        }
        _mm256_zeroupper();
    }, output.total() / static_cast<double>(1 << 16));
    return compatibleRounding.load(std::memory_order_relaxed);
}

inline bool TryResizeIntegerAreaWithScales(const cv::Mat& input, cv::Mat& output, cv::Size destination,
    double scaleX, double scaleY)
{
    const double cellX = 1.0 / scaleX;
    const double cellY = 1.0 / scaleY;
    if (input.total() < 8'000'000 || input.cols > 32768 || input.rows > 32768
        || (_mm_getcsr() & _MM_ROUND_MASK) != _MM_ROUND_NEAREST
        || !(cellX >= 1.5 && cellX <= 16 && cellY >= 1.5 && cellY <= 16)
        || (std::abs(cellX - std::round(cellX)) < DBL_EPSILON && std::abs(cellY - std::round(cellY)) < DBL_EPSILON)
        || !cv::checkHardwareSupport(CV_CPU_AVX2) || (cv::ipp::useIPP() && cv::ipp::useIPP_NotExact())
        || (input.type() != CV_8UC4 && input.type() != CV_8UC3 && input.type() != CV_16UC3
            && input.type() != CV_8UC1 && input.type() != CV_16UC1)) return false;
    if (destination.width < 8 || destination.height < 8) return false;
    const auto columns = BuildAreaSpans(input.cols, destination.width, cellX);
    const auto rows = BuildAreaSpans(input.rows, destination.height, cellY);
    const auto valid = [](const std::vector<AreaSpan>& spans) {
        return std::all_of(spans.begin(), spans.end(), [](const auto& span) { return span.first <= span.last; });
    };
    if (!valid(columns) || !valid(rows)) return false;
    output.create(destination, input.type());
    if (input.type() == CV_16UC1) return ResizeIntegerArea<std::uint16_t, 1>(input, output, columns, rows);
    if (input.type() == CV_8UC1) return ResizeIntegerArea<uchar, 1>(input, output, columns, rows);
    if (input.type() == CV_16UC3) return ResizeIntegerArea<std::uint16_t, 3>(input, output, columns, rows);
    if (input.type() == CV_8UC3) return ResizeIntegerArea<uchar, 3>(input, output, columns, rows);
    return ResizeIntegerArea<uchar, 4>(input, output, columns, rows);
}

// With an explicit output size OpenCV derives each scale from the rounded dimension.
inline bool TryResizeIntegerArea(const cv::Mat& input, cv::Mat& output, cv::Size destination)
{
    if (input.empty() || destination.empty()) return false;
    return TryResizeIntegerAreaWithScales(input, output, destination,
        static_cast<double>(destination.width) / input.cols,
        static_cast<double>(destination.height) / input.rows);
}

inline bool TryResizeIntegerArea(const cv::Mat& input, cv::Mat& output, double ratio)
{
    const cv::Size destination(cvRound(input.cols * ratio), cvRound(input.rows * ratio));
    return TryResizeIntegerAreaWithScales(input, output, destination, ratio, ratio);
}

#pragma float_control(pop)

}  // namespace cvnative::area_resize
#endif
