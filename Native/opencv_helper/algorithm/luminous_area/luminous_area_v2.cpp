// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "luminous_area_v2.h"
#include "../area_resize.h"
#include <opencv2/geometry.hpp>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <iterator>
#include <limits>
#include <map>
#include <mutex>
#include <numeric>
#include <random>
#include <utility>

#include <opencv2/imgproc.hpp>

#if defined(_M_X64) || (defined(_M_IX86_FP) && _M_IX86_FP >= 2) || defined(__SSE2__)
#include <emmintrin.h>
#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <immintrin.h>
#endif
#endif

namespace cvnative::luminous
{
namespace
{

constexpr int kSideCount = 4;
constexpr int kCandidatesPerCaliper = 4;
constexpr double kEpsilon = 1e-9;
constexpr double kLowestCoarseThreshold = 0.05;

struct CoarseCandidate
{
    std::array<cv::Point2f, 4> quad{};
    double score = 0.0;
    double contrast = 0.0;
    double areaRatio = 0.0;
    bool touchesBorder = false;
    // Number of distinct (sigma, de-duplicated threshold) observations.
    int sourceVotes = 1;
    unsigned int sigmaMask = 0;
};

struct EdgeCandidate
{
    cv::Point2f point{};
    double strength = 0.0;
    double offset = 0.0;
    int caliper = 0;
};

struct LineModel
{
    cv::Vec3d equation{ 0.0, 0.0, 0.0 };
    bool valid = false;
};

struct SideFit
{
    LineModel line;
    LuminousSideQuality quality;
    bool accepted = false;
    bool usable = false;
    bool anchored = false;
};

struct SuccessfulCandidate
{
    FindLuminousAreaV2Result result;
    double rank = 0.0;
    double areaRatio = 0.0;
    int scaleVotes = 1;
};

double Clamp01(double value)
{
    return std::clamp(value, 0.0, 1.0);
}

int CountBits(unsigned int value)
{
    int count = 0;
    while (value != 0) {
        count += static_cast<int>(value & 1U);
        value >>= 1U;
    }
    return count;
}

double SignedArea(const std::array<cv::Point2f, 4>& points)
{
    double area = 0.0;
    for (int i = 0; i < kSideCount; ++i) {
        const cv::Point2f& a = points[i];
        const cv::Point2f& b = points[(i + 1) % kSideCount];
        area += static_cast<double>(a.x) * b.y - static_cast<double>(a.y) * b.x;
    }
    return 0.5 * area;
}

std::array<cv::Point2f, 4> OrderCorners(const std::array<cv::Point2f, 4>& input)
{
    cv::Point2f center{};
    for (const cv::Point2f& point : input) {
        center += point;
    }
    center *= 0.25f;

    std::array<cv::Point2f, 4> ordered = input;
    std::sort(ordered.begin(), ordered.end(), [&](const cv::Point2f& left, const cv::Point2f& right) {
        return std::atan2(left.y - center.y, left.x - center.x)
            < std::atan2(right.y - center.y, right.x - center.x);
    });

    if (SignedArea(ordered) < 0.0) {
        std::reverse(ordered.begin(), ordered.end());
    }

    auto first = std::min_element(ordered.begin(), ordered.end(), [](const cv::Point2f& left, const cv::Point2f& right) {
        const double leftScore = left.x + left.y;
        const double rightScore = right.x + right.y;
        return leftScore == rightScore ? left.y < right.y : leftScore < rightScore;
    });
    std::rotate(ordered.begin(), first, ordered.end());
    return ordered;
}

template<typename T>
double Quantile(std::vector<T> values, double quantile)
{
    if (values.empty()) {
        return 0.0;
    }
    const size_t index = static_cast<size_t>(std::clamp(quantile, 0.0, 1.0) * (values.size() - 1));
    std::nth_element(values.begin(), values.begin() + index, values.end());
    return values[index];
}

struct GrayLevels
{
    cv::Mat linear;
    double low = 0.0;
    double range = 0.0;
    double highlightRange = 0.0;
};

bool ToLinearGray(const cv::Mat& image, cv::Mat& linear)
{
    if (image.empty()) {
        return false;
    }

    cv::Mat gray;
    if (image.channels() == 1) {
        gray = image;
    }
    else if (image.channels() == 3) {
        cv::cvtColor(image, gray, cv::COLOR_BGR2GRAY);
    }
    else if (image.channels() == 4) {
        cv::cvtColor(image, gray, cv::COLOR_BGRA2GRAY);
    }
    else {
        return false;
    }

    gray.convertTo(linear, CV_32F);
    cv::patchNaNs(linear, 0.0);
    return true;
}

bool MeasureGrayLevels(GrayLevels& levels)
{
    const cv::Mat& linear = levels.linear;
    const double sampleScale = std::min(1.0, 512.0 / std::max(linear.cols, linear.rows));
    cv::Mat sampled;
    if (sampleScale < 1.0) {
        cv::resize(linear, sampled, cv::Size(), sampleScale, sampleScale, cv::INTER_AREA);
    }
    else {
        sampled = linear;
    }

    std::vector<float> values;
    values.reserve(sampled.total());
    for (int y = 0; y < sampled.rows; ++y) {
        const float* row = sampled.ptr<float>(y);
        for (int x = 0; x < sampled.cols; ++x) {
            if (std::isfinite(row[x])) {
                values.push_back(row[x]);
            }
        }
    }
    if (values.size() < 16) {
        return false;
    }

    // Preserve a thin dark surround when the panel fills almost the whole
    // frame, while excluding sub-percent saturated leaks from the main scale.
    // Partition once at the upper cutoff. The two remaining percentiles
    // lie on opposite sides, so neither needs a copy or a full extra scan.
    const auto position = [&](double q) {
        return values.begin() + static_cast<std::ptrdiff_t>(q * (values.size() - 1));
    };
    const auto high = position(0.99);
    const auto dark = position(0.001);
    const auto peak = position(0.9995);
    std::nth_element(values.begin(), high, values.end());
    std::nth_element(values.begin(), dark, high);
    if (peak != high) {
        std::nth_element(high + 1, peak, values.end());
    }
    const double low = *dark;
    levels.low = low;
    double sourceRange = *high - low;
    const double tail = *peak - low;
    if (tail > 2.0 * sourceRange) {
        levels.highlightRange = tail;
        // If the 99th percentile is still background, first look below
        // the lowest highlight threshold for a dim enclosing panel.
        if (sourceRange <= std::max(1.0, std::abs(low)) * 1e-6) {
            sourceRange = kLowestCoarseThreshold * tail;
        }
    }
    const double scaleReference = std::max({ std::abs(low), std::abs(low + sourceRange), 1.0 });
    if (std::isfinite(sourceRange) && sourceRange > scaleReference * 1e-6) {
        levels.range = sourceRange;
    }
    return true;
}

// Retry a missed interior target only if one plane explains the entire rim.
// Fitting the background through the panel itself would remove real edges.
bool RemoveBackgroundSlope(const cv::Mat& gray, cv::Mat& corrected)
{
    if (std::min(gray.rows, gray.cols) < 32) return false;
    const double top = cv::mean(gray.row(0))[0];
    const double bottom = cv::mean(gray.row(gray.rows - 1))[0];
    const double left = cv::mean(gray.col(0))[0];
    const double right = cv::mean(gray.col(gray.cols - 1))[0];
    const double span = std::hypot(right - left, bottom - top);
    if (!std::isfinite(span) || span <= kEpsilon) return false;

    const double dx = (right - left) / (gray.cols - 1);
    const double dy = (bottom - top) / (gray.rows - 1);
    const double origin = 0.5 * (top + left) - 0.25 * ((right - left) + (bottom - top));
    // Test the trend on short strip means so sensor noise alone does not
    // mask a coherent slope. No interior pixels contribute to this fit.
    double squaredError = 0.0;
    int stripCount = 0;
    const auto checkRim = [&](int length, int xStep, int yStep, int startX, int startY) {
        for (int i = 0; i < length; i += 8) {
            const int count = std::min(8, length - i);
            double error = 0.0;
            for (int j = i; j < i + count; ++j) {
                const int x = startX + j * xStep;
                const int y = startY + j * yStep;
                error += gray.at<float>(y, x) - (origin + dx * x + dy * y);
            }
            squaredError += (error / count) * (error / count);
            ++stripCount;
        }
    };
    checkRim(gray.cols, 1, 0, 0, 0);
    checkRim(gray.cols, 1, 0, 0, gray.rows - 1);
    checkRim(gray.rows, 0, 1, 0, 0);
    checkRim(gray.rows, 0, 1, gray.cols - 1, 0);
    const double rms = std::sqrt(squaredError / stripCount);
    if (!std::isfinite(rms) || span <= 8.0 * rms) return false;

    corrected.create(gray.size(), CV_32F);
    for (int y = 0; y < gray.rows; ++y) {
        const float* source = gray.ptr<float>(y);
        float* target = corrected.ptr<float>(y);
        for (int x = 0; x < gray.cols; ++x) {
            target[x] = static_cast<float>(source[x] - (origin + dx * x + dy * y));
        }
    }
    return true;
}

cv::Point2f BilinearPoint(const cv::Mat& image, const cv::Point2f& point, bool& valid)
{
    valid = point.x >= 0.0f && point.y >= 0.0f
        && point.x < image.cols - 1.0f && point.y < image.rows - 1.0f;
    return point;
}

float BilinearSample(const cv::Mat& image, const cv::Point2f& point, bool& valid)
{
    BilinearPoint(image, point, valid);
    if (!valid) {
        return 0.0f;
    }
    const int x = static_cast<int>(std::floor(point.x));
    const int y = static_cast<int>(std::floor(point.y));
    const float fx = point.x - x;
    const float fy = point.y - y;
    const float* row0 = image.ptr<float>(y);
    const float* row1 = image.ptr<float>(y + 1);
    return (1.0f - fy) * ((1.0f - fx) * row0[x] + fx * row0[x + 1])
        + fy * ((1.0f - fx) * row1[x] + fx * row1[x + 1]);
}

bool TouchesBorder(const std::vector<cv::Point>& contour, const cv::Size& size)
{
    const cv::Rect bounds = cv::boundingRect(contour);
    return bounds.x <= 1 || bounds.y <= 1
        || bounds.br().x >= size.width - 1 || bounds.br().y >= size.height - 1;
}

// The convex raster is eligible when each row has one span and adjacent spans
// form an eight-connected component. The centered ellipse only expands those
// spans, so its dilation has one span per row as well.
#if defined(_MSC_VER)
#pragma float_control(precise, on, push)
#endif
bool PolygonContrastFromSpans(const cv::Mat& gray, const cv::Mat& mask,
    const cv::Mat& kernel, double& contrast)
{
    std::vector<cv::Vec2i> spans(mask.rows, cv::Vec2i(-1, -1));
    int preceding = -1;
    for (int y = 0; y < mask.rows; ++y) {
        const uchar* row = mask.ptr<uchar>(y);
        const auto* first = static_cast<const uchar*>(std::memchr(row, 255, mask.cols));
        if (first == nullptr) continue;
        const int left = static_cast<int>(first - row);
        int right = mask.cols - 1;
        while (row[right] == 0) --right;
        if (std::memchr(first, 0, right - left + 1) != nullptr) return false;
        if (preceding >= 0 && (preceding != y - 1
            || left > spans[preceding][1] + 1 || right + 1 < spans[preceding][0])) return false;
        spans[y] = {left, right};
        preceding = y;
    }

    const int radius = kernel.cols / 2;
    std::vector<int> halfWidths(kernel.rows);
    for (int y = 0; y < kernel.rows; ++y) {
        const auto* row = kernel.ptr<uchar>(y);
        int halfWidth = radius;
        while (row[radius + halfWidth] == 0) --halfWidth;
        halfWidths[y] = halfWidth;
    }

    struct SpanMean
    {
        double sum = 0.0;
        int count = 0;

        void add(const float* row, int first, int last)
        {
            if (first > last) return;
            for (int x = first; x <= last; ++x) sum += row[x];
            count += last - first + 1;
        }

        double mean() const { return sum * (count ? 1.0 / count : 0.0); }
    };
    SpanMean inside;
    SpanMean outside;
    const int lastColumn = mask.cols - 1;
    for (int y = 0; y < mask.rows; ++y) {
        int innerLeft = 0, innerRight = lastColumn;
        int outerLeft = mask.cols, outerRight = -1;
        const int first = std::max(0, y - radius);
        const int last = std::min(mask.rows - 1, y + radius);
        for (int yy = first; yy <= last; ++yy) {
            const cv::Vec2i span = spans[yy];
            if (span[0] < 0) {
                innerRight = -1;
                continue;
            }
            const int halfWidth = halfWidths[yy - y + radius];
            // Outside the crop, erosion sees foreground and dilation sees background.
            if (span[0] > 0) innerLeft = std::max(innerLeft, span[0] + halfWidth);
            if (span[1] < lastColumn) innerRight = std::min(innerRight, span[1] - halfWidth);
            outerLeft = std::min(outerLeft, span[0] - halfWidth);
            outerRight = std::max(outerRight, span[1] + halfWidth);
        }
        // Keep the same row-major double accumulation and reciprocal as the masked mean.
        const float* row = gray.ptr<float>(y);
        inside.add(row, innerLeft, innerRight);
        outerLeft = std::max(0, outerLeft);
        outerRight = std::min(lastColumn, outerRight);
        const cv::Vec2i span = spans[y];
        if (span[0] < 0) {
            outside.add(row, outerLeft, outerRight);
        }
        else {
            outside.add(row, outerLeft, std::min(outerRight, span[0] - 1));
            outside.add(row, std::max(outerLeft, span[1] + 1), outerRight);
        }
    }
    const double insideMean = inside.mean();
    contrast = insideMean - (outside.count ? outside.mean() : insideMean);
    return true;
}

#if defined(_MSC_VER)
#pragma float_control(pop)
#endif
using RasterizedQuad = std::array<int, 2 * kSideCount>;

double PolygonContrast(const cv::Mat& gray, const RasterizedQuad& quad)
{
    std::array<cv::Point, kSideCount> polygon;
    for (int side = 0; side < kSideCount; ++side) {
        polygon[side] = {quad[2 * side], quad[2 * side + 1]};
    }

    const int radius = std::max(2, cvRound(std::min(gray.cols, gray.rows) * 0.006));
    const int padding = radius + 2;
    cv::Rect bounds = cv::boundingRect(polygon);
    bounds.x -= padding;
    bounds.y -= padding;
    bounds.width += 2 * padding;
    bounds.height += 2 * padding;
    bounds &= cv::Rect(0, 0, gray.cols, gray.rows);
    if (bounds.empty()) {
        return 0.0;
    }
    const cv::Mat localGray = gray(bounds);
    for (cv::Point& point : polygon) {
        point -= bounds.tl();
    }
    cv::Mat mask = cv::Mat::zeros(bounds.size(), CV_8U);
    cv::fillConvexPoly(mask, polygon.data(), static_cast<int>(polygon.size()), cv::Scalar(255));
    const cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(radius * 2 + 1, radius * 2 + 1));
    double contrast;
    if (PolygonContrastFromSpans(localGray, mask, kernel, contrast)) return contrast;
    cv::Mat inner;
    cv::Mat outer;
    cv::erode(mask, inner, kernel);
    cv::dilate(mask, outer, kernel);
    outer.setTo(0, mask);

    const double inside = cv::mean(localGray, inner.empty() ? mask : inner)[0];
    const double outside = cv::hasNonZero(outer) ? cv::mean(localGray, outer)[0] : inside;
    return inside - outside;
}

bool SimilarQuad(const CoarseCandidate& left, const CoarseCandidate& right)
{
    cv::Point2f leftCenter{};
    cv::Point2f rightCenter{};
    double leftLength = 0.0;
    for (int i = 0; i < kSideCount; ++i) {
        leftCenter += left.quad[i];
        rightCenter += right.quad[i];
        leftLength += cv::norm(left.quad[(i + 1) % kSideCount] - left.quad[i]);
    }
    leftCenter *= 0.25f;
    rightCenter *= 0.25f;
    const double scale = std::max(1.0, leftLength * 0.25);
    if (cv::norm(leftCenter - rightCenter) >= 0.05 * scale
        || std::abs(left.areaRatio - right.areaRatio) >= std::max(0.01, left.areaRatio * 0.15)) {
        return false;
    }
    // A hull on a long strip can have the same center and area as its
    // oriented box while tilting both short ends away from the real edge.
    // Retain distinct end geometries for the bounded fine fitting stage.
    const double thickness = std::abs(SignedArea(left.quad)) / (2.0 * scale);
    if (thickness < 0.20 * scale) {
        for (int i = 0; i < kSideCount; ++i) {
            if (cv::norm(left.quad[i] - right.quad[i]) > std::max(3.0, 0.5 * thickness)) {
                return false;
            }
        }
    }
    return true;
}

std::array<cv::Point2f, 4> QuadFromContour(const std::vector<cv::Point>& contour)
{
    std::vector<cv::Point> hull;
    cv::convexHull(contour, hull);
    std::vector<cv::Point> approximation;
    const double perimeter = cv::arcLength(hull, true);
    for (double epsilon : { 0.01, 0.015, 0.02, 0.03, 0.04, 0.06 }) {
        cv::approxPolyDP(hull, approximation, perimeter * epsilon, true);
        if (approximation.size() == 4 && cv::isContourConvex(approximation)) {
            std::array<cv::Point2f, 4> quad{};
            std::transform(approximation.begin(), approximation.end(), quad.begin(), [](const cv::Point& point) {
                return cv::Point2f(point);
            });
            return OrderCorners(quad);
        }
    }

    cv::Point2f vertices[4];
    cv::minAreaRect(hull).points(vertices);
    return OrderCorners({ vertices[0], vertices[1], vertices[2], vertices[3] });
}

std::array<cv::Point2f, 4> RobustBoxFromContour(const std::vector<cv::Point>& contour)
{
    cv::Point2f vertices[4];
    cv::minAreaRect(contour).points(vertices);
    const auto box = OrderCorners({ vertices[0], vertices[1], vertices[2], vertices[3] });
    cv::Point2f axisU = box[1] - box[0];
    cv::Point2f axisV = box[3] - box[0];
    const double lengthU = cv::norm(axisU);
    const double lengthV = cv::norm(axisV);
    axisU *= static_cast<float>(1.0 / std::max(1e-6, lengthU));
    axisV *= static_cast<float>(1.0 / std::max(1e-6, lengthV));

    std::vector<float> projectionsU;
    std::vector<float> projectionsV;
    projectionsU.reserve(contour.size());
    projectionsV.reserve(contour.size());
    for (const cv::Point& point : contour) {
        const cv::Point2f value(point);
        projectionsU.push_back(value.dot(axisU));
        projectionsV.push_back(value.dot(axisV));
    }
    // A fixed 8% trim can consume both short ends of a long panel. Cap each
    // tail at half an end's share of the box perimeter, independent of noise
    // and the sampling density of diagonal contours.
    const double perimeter = 2.0 * (lengthU + lengthV);
    const double trimU = std::min(0.08, 0.5 * lengthV / perimeter);
    const double trimV = std::min(0.08, 0.5 * lengthU / perimeter);
    const float lowU = static_cast<float>(Quantile(projectionsU, trimU));
    const float highU = static_cast<float>(Quantile(std::move(projectionsU), 1.0 - trimU));
    const float lowV = static_cast<float>(Quantile(projectionsV, trimV));
    const float highV = static_cast<float>(Quantile(std::move(projectionsV), 1.0 - trimV));
    return OrderCorners({
        axisU * lowU + axisV * lowV,
        axisU * highU + axisV * lowV,
        axisU * highU + axisV * highV,
        axisU * lowU + axisV * highV
    });
}

void ProjectThresholdMaxima(const cv::Mat& image, cv::Mat& columns, cv::Mat& rows)
{
#if (defined(_M_X64) && !defined(_M_ARM64EC)) || (defined(_M_IX86_FP) && _M_IX86_FP >= 2) || defined(__SSE2__)
    columns = cv::Mat::zeros(1, image.cols, CV_8U);
    rows.create(image.rows, 1, CV_8U);
    uchar* columnValues = columns.ptr<uchar>();
    uchar* rowValues = rows.ptr<uchar>();
    for (int y = 0; y < image.rows; ++y) {
        const uchar* input = image.ptr<uchar>(y);
        __m128i maximum = _mm_setzero_si128();
        int x = 0;
        for (; x <= image.cols - 16; x += 16) {
            const auto samples = _mm_loadu_si128(reinterpret_cast<const __m128i*>(input + x));
            auto* column = reinterpret_cast<__m128i*>(columnValues + x);
            _mm_storeu_si128(column, _mm_max_epu8(_mm_loadu_si128(column), samples));
            maximum = _mm_max_epu8(maximum, samples);
        }
        maximum = _mm_max_epu8(maximum, _mm_srli_si128(maximum, 8));
        maximum = _mm_max_epu8(maximum, _mm_srli_si128(maximum, 4));
        maximum = _mm_max_epu8(maximum, _mm_srli_si128(maximum, 2));
        maximum = _mm_max_epu8(maximum, _mm_srli_si128(maximum, 1));
        uchar rowMaximum = static_cast<uchar>(_mm_cvtsi128_si32(maximum));
        for (; x < image.cols; ++x) {
            columnValues[x] = std::max(columnValues[x], input[x]);
            rowMaximum = std::max(rowMaximum, input[x]);
        }
        rowValues[y] = rowMaximum;
    }
#else
    cv::reduce(image, columns, 0, cv::REDUCE_MAX);
    cv::reduce(image, rows, 1, cv::REDUCE_MAX);
#endif
}

cv::Rect FindThresholdSupport(const cv::Mat& columns, const cv::Mat& rows, double threshold, const cv::Mat& kernel)
{
    const int cutoff = cvFloor(threshold);
    const auto extent = [&](const cv::Mat& maxima) {
        const uchar* values = maxima.ptr<uchar>();
        const int size = static_cast<int>(maxima.total());
        const auto foreground = [=](uchar value) { return value > cutoff; };
        const int first = static_cast<int>(std::find_if(values, values + size, foreground) - values);
        if (first == size) return std::pair{size, size};
        int last = size;
        while (values[last - 1] <= cutoff) --last;
        return std::pair{first, last};
    };
    const auto [left, right] = extent(columns);
    if (left == right) return {};
    const auto [top, bottom] = extent(rows);
    cv::Rect bounds(left, top, right - left, bottom - top);
    // Opening has two passes; closing with two iterations has four.
    // Keep their entire dependency footprint, including image-edge clipping.
    const int padding = 6 * (kernel.cols / 2) + 2;
    bounds.x -= padding;
    bounds.y -= padding;
    bounds.width += padding * 2;
    bounds.height += padding * 2;
    bounds &= cv::Rect(0, 0, columns.cols, rows.rows);
    return bounds;
}

#if defined(_M_X64) || (defined(_M_IX86_FP) && _M_IX86_FP >= 2) || defined(__SSE2__)
template<bool useAvx2 = false>
void MorphPackedBinary(cv::Mat& mask, const cv::Mat& kernel)
{
    // Pad on both sides with a zero word. Erosion applies the same
    // dilation to the complement, including its complement border.
    const int words = (mask.cols + 63) / 64;
    const int stride = words + 2;
    const auto size = static_cast<std::size_t>(stride) * (mask.rows + 2);
    std::vector<std::uint64_t> front(size);
    std::vector<std::uint64_t> back(size);
    const auto row = [stride](std::vector<std::uint64_t>& values, int y) {
        return values.data() + static_cast<std::size_t>(y + 1) * stride + 1;
    };
    const int whole = mask.cols / 64;
    const int remainder = mask.cols % 64;
    const std::uint64_t edge = remainder == 0 ? ~std::uint64_t{0} : (std::uint64_t{1} << remainder) - 1;
    for (int y = 0; y < mask.rows; ++y) {
        const uchar* input = mask.ptr<uchar>(y);
        auto* output = row(front, y);
        for (int word = 0; word < whole; ++word) {
            const auto* bytes = reinterpret_cast<const __m128i*>(input + word * 64);
            output[word] = static_cast<std::uint64_t>(_mm_movemask_epi8(_mm_loadu_si128(bytes)))
                | (static_cast<std::uint64_t>(_mm_movemask_epi8(_mm_loadu_si128(bytes + 1))) << 16)
                | (static_cast<std::uint64_t>(_mm_movemask_epi8(_mm_loadu_si128(bytes + 2))) << 32)
                | (static_cast<std::uint64_t>(_mm_movemask_epi8(_mm_loadu_si128(bytes + 3))) << 48);
        }
        for (int index = 0; index < remainder; ++index) {
            output[whole] |= static_cast<std::uint64_t>(input[whole * 64 + index] != 0) << index;
        }
    }

    const int rx = kernel.cols / 2;
    const int ry = kernel.rows / 2;
    // Each row of the centered ellipse contains a solid symmetric run.
    std::vector<int> halfWidths(kernel.rows);
    for (int y = 0; y < kernel.rows; ++y) {
        const auto* support = kernel.ptr<uchar>(y);
        int radius = rx;
        while (support[rx + radius] == 0) --radius;
        halfWidths[y] = radius;
    }
    // Opening then closing with two iterations applies E D D D E E.
    for (const bool erode : {true, false, false, false, true, true}) {
        if (erode) {
            for (int y = 0; y < mask.rows; ++y) {
                auto* input = row(front, y);
                for (int word = 0; word < words; ++word) input[word] = ~input[word];
                input[words - 1] &= edge;
            }
        }
        for (int y = 0; y < mask.rows; ++y) {
            auto* output = row(back, y);
            std::fill_n(output, words, std::uint64_t{0});
            const int first = std::max(0, ry - y);
            const int last = std::min(kernel.rows, mask.rows + ry - y);
            for (int k = first; k < last; ++k) {
                const auto* input = row(front, y + k - ry);
                const int radius = halfWidths[k];
                int word = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
                if constexpr (useAvx2) {
                    for (; word + 4 <= words; word += 4) {
                        const auto center = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(input + word));
                        const auto left = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(input + word - 1));
                        const auto right = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(input + word + 1));
                        auto combined = center;
                        for (int shift = 1; shift <= radius; ++shift) {
                            const auto nearCount = _mm_cvtsi32_si128(shift);
                            const auto farCount = _mm_cvtsi32_si128(64 - shift);
                            const auto high = _mm256_or_si256(_mm256_sll_epi64(center, nearCount), _mm256_srl_epi64(left, farCount));
                            const auto low = _mm256_or_si256(_mm256_srl_epi64(center, nearCount), _mm256_sll_epi64(right, farCount));
                            combined = _mm256_or_si256(combined, _mm256_or_si256(high, low));
                        }
                        auto* target = reinterpret_cast<__m256i*>(output + word);
                        _mm256_storeu_si256(target, _mm256_or_si256(combined, _mm256_loadu_si256(target)));
                    }
                }
#endif
                for (; word < words; ++word) {
                    const auto center = input[word];
                    auto dilated = center;
                    for (int shift = 1; shift <= radius; ++shift) {
                        dilated |= (center << shift) | (input[word - 1] >> (64 - shift));
                        dilated |= (center >> shift) | (input[word + 1] << (64 - shift));
                    }
                    output[word] |= dilated;
                }
            }
            if (erode) {
                for (int word = 0; word < words; ++word) output[word] = ~output[word];
            }
            output[words - 1] &= edge;
        }
        front.swap(back);
    }

#if defined(_M_X64) && !defined(_M_ARM64EC)
    if constexpr (useAvx2) _mm256_zeroupper();
#endif
    const auto bitPositions = _mm_set_epi8(-128, 64, 32, 16, 8, 4, 2, 1, -128, 64, 32, 16, 8, 4, 2, 1);
    for (int y = 0; y < mask.rows; ++y) {
        auto* output = mask.ptr<uchar>(y);
        const auto* input = row(front, y);
        for (int word = 0; word < whole; ++word) {
            auto* bytes = reinterpret_cast<__m128i*>(output + word * 64);
            for (int section = 0; section < 4; ++section) {
                const auto pair = input[word] >> (section * 16);
                const auto repeated = _mm_unpacklo_epi64(
                    _mm_set1_epi8(static_cast<char>(pair)), _mm_set1_epi8(static_cast<char>(pair >> 8)));
                _mm_storeu_si128(bytes + section, _mm_cmpeq_epi8(_mm_and_si128(repeated, bitPositions), bitPositions));
            }
        }
        for (int index = 0; index < remainder; ++index) {
            output[whole * 64 + index] = static_cast<uchar>(255 * ((input[whole] >> index) & 1));
        }
    }
}

#endif

// Pack 64 binary pixels into each word for the large ellipse morphology passes.
bool TryMorphPackedBinary(cv::Mat& mask, const cv::Mat& kernel)
{
#if defined(_M_X64) || (defined(_M_IX86_FP) && _M_IX86_FP >= 2) || defined(__SSE2__)
    // The byte path avoids packing overhead on small supports.
    if (kernel.cols > 11) return false;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    const std::size_t vectorThreshold = kernel.cols >= 5 ? 500'000 : 1'250'000;
    if (mask.cols >= 256 && mask.total() >= vectorThreshold && cv::checkHardwareSupport(CV_CPU_AVX2)) {
        MorphPackedBinary<true>(mask, kernel);
        return true;
    }
#endif
    if (mask.total() < 3'000'000) return false;
    MorphPackedBinary(mask, kernel);
    return true;
#else
    return false;
#endif
}

std::vector<CoarseCandidate> FindCoarseCandidates(
    const cv::Mat& gray,
    const FindLuminousAreaV2Config& config)
{
    std::vector<CoarseCandidate> candidates;
    cv::Mat gray8;
    gray.convertTo(gray8, CV_8U, 255.0);

    struct Scale
    {
        cv::Mat blurred;
        cv::Mat kernel;
    };
    struct Observation
    {
        int sigmaIndex;
        double threshold;
        cv::Rect support;
    };
    static constexpr std::array<double, 3> sigmas{ 0.8, 1.6, 3.0 };
    std::array<Scale, sigmas.size()> scales;
    std::vector<Observation> tasks;
    for (int sigmaIndex = 0; sigmaIndex < static_cast<int>(sigmas.size()); ++sigmaIndex) {
        const double sigma = sigmas[sigmaIndex];
        Scale& scale = scales[sigmaIndex];
        cv::GaussianBlur(gray8, scale.blurred, cv::Size(), sigma, sigma, cv::BORDER_REPLICATE);
        const double otsu = cv::threshold(scale.blurred, cv::noArray(), 0, 255,
            cv::THRESH_BINARY | cv::THRESH_OTSU | cv::THRESH_DRYRUN) / 255.0;
        // Low thresholds keep a dark side of a strongly sloped display in the
        // same coarse component as its bright side. Later line evidence and
        // confidence checks, rather than this threshold, decide acceptance.
        std::vector<double> thresholds{ kLowestCoarseThreshold, 0.08, 0.10, 0.15, 0.28, 0.45, 0.65, otsu };
        for (double& threshold : thresholds) {
            threshold = std::clamp(threshold, 0.04, 0.90);
        }
        std::sort(thresholds.begin(), thresholds.end());
        thresholds.erase(
            std::unique(thresholds.begin(), thresholds.end(), [](double left, double right) {
                return std::abs(left - right) <= 0.01;
            }),
            thresholds.end());
        const int radius = std::max(1, cvRound(sigma * 1.5));
        scale.kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(radius * 2 + 1, radius * 2 + 1));
        // A row or column intersects a threshold mask exactly when its maximum
        // exceeds the threshold. Compute all observation crops without full masks.
        cv::Mat columns;
        cv::Mat rows;
        ProjectThresholdMaxima(scale.blurred, columns, rows);
        for (double threshold : thresholds) {
            tasks.push_back({sigmaIndex, threshold, FindThresholdSupport(columns, rows, threshold * 255.0, scale.kernel)});
        }
    }

    // Different blur and threshold observations can yield the same rasterized
    // polygon. They still vote independently, but its contrast only depends on
    // the integer vertices and the shared gray image.
    constexpr size_t maxCachedContrasts = 256;
    struct ContrastEntry
    {
        std::once_flag initialized;
        double contrast = 0.0;
    };
    std::map<RasterizedQuad, ContrastEntry> contrasts;
    std::mutex contrastMutex;
    const auto contrastOf = [&](const std::array<cv::Point2f, kSideCount>& quad) {
        RasterizedQuad key;
        for (int side = 0; side < kSideCount; ++side) {
            key[2 * side] = cvRound(quad[side].x);
            key[2 * side + 1] = cvRound(quad[side].y);
        }
        ContrastEntry* entry = nullptr;
        {
            const std::lock_guard lock(contrastMutex);
            const auto position = contrasts.lower_bound(key);
            if (position != contrasts.end() && position->first == key) {
                entry = &position->second;
            }
            else if (contrasts.size() < maxCachedContrasts) {
                entry = &contrasts.try_emplace(position, key)->second;
            }
        }
        if (entry == nullptr) return PolygonContrast(gray, key);
        std::call_once(entry->initialized, [&] { entry->contrast = PolygonContrast(gray, key); });
        return entry->contrast;
    };

    std::vector<std::vector<CoarseCandidate>> observations(tasks.size());
    const auto evaluate = [&](int taskIndex) {
        const Observation& task = tasks[taskIndex];
        const int sigmaIndex = task.sigmaIndex;
        Scale& scale = scales[sigmaIndex];
        const cv::Mat& kernel = scale.kernel;
        auto& candidates = observations[taskIndex];
        if (task.support.empty()) return;
        cv::Mat binary;
        const cv::Point binaryOffset = task.support.tl();
        cv::threshold(scale.blurred(task.support), binary, task.threshold * 255.0, 255, cv::THRESH_BINARY);
        // Treat the cropped view as an independent image at the morphology border.
        constexpr int borderType = cv::BORDER_CONSTANT | cv::BORDER_ISOLATED;
        if (!TryMorphPackedBinary(binary, kernel)) {
            cv::morphologyEx(binary, binary, cv::MORPH_OPEN, kernel, cv::Point(-1, -1), 1, borderType);
            cv::morphologyEx(binary, binary, cv::MORPH_CLOSE, kernel, cv::Point(-1, -1), 2, borderType);
        }

        std::vector<std::vector<cv::Point>> contours;
        cv::findContours(binary, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_NONE, binaryOffset);
        for (const auto& contour : contours) {
            const double contourArea = std::abs(cv::contourArea(contour));
            const double areaRatio = contourArea / static_cast<double>(gray.total());
            if (areaRatio < config.minAreaRatio || areaRatio > config.maxAreaRatio || contour.size() < 4) {
                continue;
            }
            const bool border = TouchesBorder(contour, gray.size());
            if (border && !config.allowBorder) {
                continue;
            }
            const auto appendCandidate = [&](const std::array<cv::Point2f, 4>& quad) {
                CoarseCandidate candidate;
                candidate.quad = quad;
                candidate.areaRatio = areaRatio;
                candidate.touchesBorder = border;
                candidate.sigmaMask = 1U << static_cast<unsigned int>(sigmaIndex);
                const double quadArea = std::abs(SignedArea(candidate.quad));
                if (quadArea < 25.0) {
                    return;
                }
                const double fill = Clamp01(contourArea / quadArea);
                candidate.contrast = contrastOf(candidate.quad);
                const double areaScore = Clamp01(std::log1p(areaRatio * 200.0) / std::log(21.0));
                candidate.score = 2.2 * Clamp01(candidate.contrast / 0.25)
                    + 0.9 * fill + 0.7 * areaScore - (border ? 0.35 : 0.0);
                if (candidate.contrast > 0.01) {
                    candidates.push_back(candidate);
                }
            };
            appendCandidate(QuadFromContour(contour));
            appendCandidate(RobustBoxFromContour(contour));
        }
    };
    // Preserve every observation and concatenate in the original sigma/threshold
    // order. Parallel completion order must not change ties, votes or fit seeds.
    cv::parallel_for_(cv::Range(0, static_cast<int>(tasks.size())), [&](const cv::Range& range) {
        for (int index = range.start; index < range.end; ++index) {
            evaluate(index);
        }
    }, static_cast<double>(tasks.size()));
    for (const auto& batch : observations) {
        candidates.insert(candidates.end(), batch.begin(), batch.end());
    }
    std::sort(candidates.begin(), candidates.end(), [](const CoarseCandidate& left, const CoarseCandidate& right) {
        return left.score > right.score;
    });
    constexpr size_t maximumRetainedCandidates = 10;
    constexpr size_t areaReservoirSize = 16;
    constexpr size_t stableAreaReservations = 2;
    std::vector<CoarseCandidate> highestScore;
    std::vector<CoarseCandidate> largestArea;
    const auto mergeObservation = [&](std::vector<CoarseCandidate>& grouped, const CoarseCandidate& candidate) {
        auto duplicate = std::find_if(grouped.begin(), grouped.end(), [&](const CoarseCandidate& existing) {
            return SimilarQuad(candidate, existing);
        });
        if (duplicate == grouped.end()) {
            return false;
        }
        ++duplicate->sourceVotes;
        duplicate->sigmaMask |= candidate.sigmaMask;
        return true;
    };
    for (const CoarseCandidate& candidate : candidates) {
        if (!mergeObservation(highestScore, candidate)
            && highestScore.size() < maximumRetainedCandidates) {
            highestScore.push_back(candidate);
        }
        if (!mergeObservation(largestArea, candidate)) {
            if (largestArea.size() < areaReservoirSize) {
                largestArea.push_back(candidate);
            }
            else {
                auto smallest = std::min_element(
                    largestArea.begin(),
                    largestArea.end(),
                    [](const CoarseCandidate& left, const CoarseCandidate& right) {
                        return left.areaRatio < right.areaRatio;
                    });
                if (candidate.areaRatio > smallest->areaRatio) {
                    *smallest = candidate;
                }
            }
        }
    }

    // Preserve the bounded fine-stage cost, but do not let numerous high-
    // contrast glyphs or highlights consume every slot before a weak outer
    // display boundary can accumulate its cross-scale evidence. Both coarse
    // reservoirs are bounded, avoiding quadratic growth on highly textured
    // frames while keeping two slots for stable large-area observations.
    std::vector<CoarseCandidate> stableByArea;
    std::copy_if(
        largestArea.begin(),
        largestArea.end(),
        std::back_inserter(stableByArea),
        [](const CoarseCandidate& candidate) { return CountBits(candidate.sigmaMask) >= 2; });
    std::sort(
        stableByArea.begin(),
        stableByArea.end(),
        [](const CoarseCandidate& left, const CoarseCandidate& right) {
            return left.areaRatio == right.areaRatio
                ? left.score > right.score
                : left.areaRatio > right.areaRatio;
        });

    std::vector<CoarseCandidate> retained;
    for (const CoarseCandidate& candidate : stableByArea) {
        if (retained.size() >= stableAreaReservations) {
            break;
        }
        const bool alreadyRetained = std::any_of(
            retained.begin(),
            retained.end(),
            [&](const CoarseCandidate& existing) { return SimilarQuad(candidate, existing); });
        if (!alreadyRetained) {
            retained.push_back(candidate);
        }
    }
    for (const CoarseCandidate& candidate : highestScore) {
        if (retained.size() >= maximumRetainedCandidates) {
            break;
        }
        const bool alreadyRetained = std::any_of(
            retained.begin(),
            retained.end(),
            [&](const CoarseCandidate& existing) { return SimilarQuad(candidate, existing); });
        if (!alreadyRetained) {
            retained.push_back(candidate);
        }
    }
    std::sort(retained.begin(), retained.end(), [](const CoarseCandidate& left, const CoarseCandidate& right) {
        return left.score > right.score;
    });
    return retained;
}

LineModel LineFromPoints(const cv::Point2f& first, const cv::Point2f& second)
{
    const cv::Point2f delta = second - first;
    const double length = cv::norm(delta);
    if (length <= 1e-5) {
        return {};
    }
    LineModel line;
    line.equation = cv::Vec3d(delta.y / length, -delta.x / length, 0.0);
    line.equation[2] = -line.equation[0] * first.x - line.equation[1] * first.y;
    line.valid = true;
    return line;
}

double PointLineDistance(const LineModel& line, const cv::Point2f& point)
{
    return std::abs(line.equation[0] * point.x + line.equation[1] * point.y + line.equation[2]);
}

double DirectionAgreement(const LineModel& line, const cv::Point2f& referenceDirection)
{
    const cv::Point2f direction(
        static_cast<float>(-line.equation[1]),
        static_cast<float>(line.equation[0]));
    const double denominator = std::max(kEpsilon, cv::norm(direction) * cv::norm(referenceDirection));
    return std::abs(direction.dot(referenceDirection) / denominator);
}

std::vector<std::vector<EdgeCandidate>> CollectCaliperCandidates(
    const cv::Mat& gray,
    const cv::Point2f& start,
    const cv::Point2f& end,
    int count,
    double searchHalfWidth,
    double minContrast)
{
    std::vector<std::vector<EdgeCandidate>> all(static_cast<size_t>(count));
    cv::Point2f direction = end - start;
    const double length = cv::norm(direction);
    if (length < 8.0) {
        return all;
    }
    direction *= static_cast<float>(1.0 / length);
    const cv::Point2f outward(direction.y, -direction.x);
    const double step = 0.75;
    const int sampleCount = std::max(9, cvRound(searchHalfWidth * 2.0 / step) + 1);
    const int band = 3;

    for (int caliper = 0; caliper < count; ++caliper) {
        const double fraction = 0.08 + 0.84 * (caliper + 0.5) / count;
        const cv::Point2f base = start + direction * static_cast<float>(length * fraction);
        std::vector<float> profile(static_cast<size_t>(sampleCount), 0.0f);
        std::vector<unsigned char> valid(static_cast<size_t>(sampleCount), 0);
        for (int sample = 0; sample < sampleCount; ++sample) {
            const double offset = -searchHalfWidth + sample * step;
            bool isValid = false;
            profile[sample] = BilinearSample(gray, base + outward * static_cast<float>(offset), isValid);
            valid[sample] = isValid ? 1 : 0;
        }

        const auto contrastAt = [&](int index, bool& hasContrast) {
            int availableBand = std::min({ band, index, sampleCount - 1 - index });
            while (availableBand > 0
                && (!valid[index - availableBand] || !valid[index + availableBand])) {
                --availableBand;
            }
            if (availableBand <= 0) {
                hasContrast = false;
                return 0.0;
            }
            double inside = 0.0;
            double outside = 0.0;
            for (int offset = 1; offset <= availableBand; ++offset) {
                inside += profile[index - offset];
                outside += profile[index + offset];
            }
            hasContrast = true;
            return (inside - outside) / availableBand;
        };

        std::vector<EdgeCandidate> local;
        for (int sample = 1; sample + 1 < sampleCount; ++sample) {
            bool hasContrast = false;
            const double strength = contrastAt(sample, hasContrast);
            if (!hasContrast) {
                continue;
            }
            if (strength < minContrast) {
                continue;
            }

            bool hasPreviousContrast = false;
            const double previousContrast = contrastAt(sample - 1, hasPreviousContrast);
            if (hasPreviousContrast && strength < previousContrast) {
                continue;
            }
            bool hasNextContrast = false;
            const double nextContrast = contrastAt(sample + 1, hasNextContrast);
            if (hasNextContrast && strength < nextContrast) {
                continue;
            }

            const double offset = -searchHalfWidth + sample * step;
            local.push_back({
                base + outward * static_cast<float>(offset),
                strength,
                offset,
                caliper
            });
        }

        std::sort(local.begin(), local.end(), [&](const EdgeCandidate& left, const EdgeCandidate& right) {
            const double leftPrior = left.strength * (1.0 - 0.18 * std::abs(left.offset) / searchHalfWidth);
            const double rightPrior = right.strength * (1.0 - 0.18 * std::abs(right.offset) / searchHalfWidth);
            return leftPrior > rightPrior;
        });
        if (local.size() > kCandidatesPerCaliper) {
            local.resize(kCandidatesPerCaliper);
        }
        all[caliper] = std::move(local);
    }
    return all;
}

const EdgeCandidate* FindCaliperInlier(
    const std::vector<EdgeCandidate>& caliper,
    const LineModel& line,
    double distanceThreshold,
    double& inlierDistance)
{
    const EdgeCandidate* best = nullptr;
    double bestCost = std::numeric_limits<double>::max();
    for (const EdgeCandidate& candidate : caliper) {
        const double distance = PointLineDistance(line, candidate.point);
        if (distance > distanceThreshold) {
            continue;
        }
        const double cost = distance - std::min(0.35, candidate.strength) * distanceThreshold * 0.30;
        if (cost < bestCost) {
            bestCost = cost;
            best = &candidate;
            inlierDistance = distance;
        }
    }
    return best;
}

std::vector<EdgeCandidate> SelectInliers(
    const std::vector<std::vector<EdgeCandidate>>& candidates,
    const LineModel& line,
    double distanceThreshold)
{
    std::vector<EdgeCandidate> selected;
    selected.reserve(candidates.size());
    for (const auto& caliper : candidates) {
        double distance = 0.0;
        const EdgeCandidate* best = FindCaliperInlier(caliper, line, distanceThreshold, distance);
        if (best != nullptr) {
            selected.push_back(*best);
        }
    }
    return selected;
}

LineModel WeightedLineFit(
    const std::vector<EdgeCandidate>& points,
    const std::vector<double>& robustWeights)
{
    if (points.size() < 2 || points.size() != robustWeights.size()) {
        return {};
    }
    double weightSum = 0.0;
    cv::Point2d center{};
    double maxStrength = 0.0;
    for (const EdgeCandidate& point : points) {
        maxStrength = std::max(maxStrength, point.strength);
    }
    for (size_t index = 0; index < points.size(); ++index) {
        const double strengthWeight = 0.25 + 0.75 * points[index].strength / std::max(kEpsilon, maxStrength);
        const double weight = robustWeights[index] * strengthWeight;
        weightSum += weight;
        center.x += weight * points[index].point.x;
        center.y += weight * points[index].point.y;
    }
    if (weightSum <= kEpsilon) {
        return {};
    }
    center *= 1.0 / weightSum;

    double xx = 0.0;
    double xy = 0.0;
    double yy = 0.0;
    for (size_t index = 0; index < points.size(); ++index) {
        const double strengthWeight = 0.25 + 0.75 * points[index].strength / std::max(kEpsilon, maxStrength);
        const double weight = robustWeights[index] * strengthWeight;
        const double x = points[index].point.x - center.x;
        const double y = points[index].point.y - center.y;
        xx += weight * x * x;
        xy += weight * x * y;
        yy += weight * y * y;
    }
    cv::Matx22d covariance(xx / weightSum, xy / weightSum, xy / weightSum, yy / weightSum);
    cv::Mat eigenValues;
    cv::Mat eigenVectors;
    if (!cv::eigen(cv::Mat(covariance), eigenValues, eigenVectors)) {
        return {};
    }
    const cv::Vec2d direction(eigenVectors.at<double>(0, 0), eigenVectors.at<double>(0, 1));
    LineModel line;
    line.equation = cv::Vec3d(direction[1], -direction[0], 0.0);
    line.equation[2] = -line.equation[0] * center.x - line.equation[1] * center.y;
    line.valid = true;
    return line;
}

LineModel RobustRefineLine(
    const std::vector<std::vector<EdgeCandidate>>& candidates,
    LineModel line,
    double distanceThreshold)
{
    for (int iteration = 0; iteration < 7 && line.valid; ++iteration) {
        std::vector<EdgeCandidate> selected = SelectInliers(candidates, line, distanceThreshold * 2.2);
        if (selected.size() < 2) {
            break;
        }
        std::vector<double> residuals;
        residuals.reserve(selected.size());
        for (const EdgeCandidate& candidate : selected) {
            residuals.push_back(PointLineDistance(line, candidate.point));
        }
        std::vector<double> residualCopy = residuals;
        const double median = Quantile(std::move(residualCopy), 0.5);
        const double scale = std::max(0.25, 1.4826 * median);
        std::vector<double> weights(residuals.size(), 0.0);
        for (size_t index = 0; index < residuals.size(); ++index) {
            const double u = residuals[index] / (4.685 * scale);
            if (u < 1.0) {
                const double oneMinus = 1.0 - u * u;
                weights[index] = oneMinus * oneMinus;
            }
        }
        LineModel refined = WeightedLineFit(selected, weights);
        if (!refined.valid) {
            break;
        }
        line = refined;
    }
    return line;
}

SideFit FitSide(
    const cv::Mat& gray,
    const cv::Point2f& start,
    const cv::Point2f& end,
    int caliperCount,
    double searchHalfWidth,
    double minContrast,
    int seed)
{
    SideFit fit;
    const cv::Point2f referenceDirection = end - start;
    const auto candidates = CollectCaliperCandidates(
        gray, start, end, caliperCount, searchHalfWidth, minContrast);
    std::vector<const EdgeCandidate*> flattened;
    flattened.reserve(candidates.size() * kCandidatesPerCaliper);
    for (const auto& caliper : candidates) {
        for (const EdgeCandidate& candidate : caliper) {
            flattened.push_back(&candidate);
        }
    }
    fit.quality.sampleCount = caliperCount;
    if (flattened.size() < 2) {
        return fit;
    }

    const double distanceThreshold = std::max(1.35, std::min(gray.cols, gray.rows) * 0.0016);
    const double strengthScale = std::max(minContrast, 0.04);
    LineModel best = LineFromPoints(start, end);
    double bestScore = -1.0;
    auto scoreLine = [&](const LineModel& line) {
        if (!line.valid || DirectionAgreement(line, referenceDirection) < std::cos(38.0 * CV_PI / 180.0)) {
            return -1.0;
        }
        int inlierCount = 0;
        double strength = 0.0;
        double residual = 0.0;
        for (const auto& caliper : candidates) {
            double distance = 0.0;
            const EdgeCandidate* inlier = FindCaliperInlier(caliper, line, distanceThreshold, distance);
            if (inlier != nullptr) {
                ++inlierCount;
                strength += std::min(1.0, inlier->strength / strengthScale);
                residual += distance / distanceThreshold;
            }
        }
        const double coarseDeviation = 0.5 * (
            PointLineDistance(line, start) + PointLineDistance(line, end));
        const double coarsePriorPenalty = caliperCount * 0.75
            * Clamp01(coarseDeviation / std::max(1.0, searchHalfWidth));
        return inlierCount * 2.0 + strength * 0.35
            - residual * 0.20 - coarsePriorPenalty;
    };
    bestScore = scoreLine(best);

    std::mt19937 generator(static_cast<unsigned int>(seed));
    std::uniform_int_distribution<size_t> distribution(0, flattened.size() - 1);
    for (int iteration = 0; iteration < 260; ++iteration) {
        const EdgeCandidate* first = flattened[distribution(generator)];
        const EdgeCandidate* second = flattened[distribution(generator)];
        if (first->caliper == second->caliper || std::abs(first->caliper - second->caliper) < caliperCount / 5) {
            continue;
        }
        const LineModel line = LineFromPoints(first->point, second->point);
        const double score = scoreLine(line);
        if (score > bestScore) {
            bestScore = score;
            best = line;
        }
    }
    if (!best.valid) {
        return fit;
    }

    best = RobustRefineLine(candidates, best, distanceThreshold);
    std::vector<EdgeCandidate> inliers = SelectInliers(candidates, best, distanceThreshold);
    if (inliers.size() < 2) {
        return fit;
    }

    // A central obstruction can win the inlier vote with a parallel line
    // inside the hull. Recover the outer edge only when both exposed ends
    // independently support the same line, closer to the coarse boundary.
    if (inliers.front().caliper > 0 && inliers.back().caliper < caliperCount - 1
        && !candidates.front().empty() && !candidates.back().empty()) {
        const auto& first = candidates.front().front();
        const auto& last = candidates.back().front();
        const auto outsideInset = [&](const EdgeCandidate& endPoint, const EdgeCandidate& middle) {
            return std::abs(endPoint.offset) + 2.0 * distanceThreshold < -middle.offset
                && std::abs(endPoint.offset) <= 0.35 * searchHalfWidth;
        };
        if (outsideInset(first, inliers.front()) && outsideInset(last, inliers.back())) {
            const auto outer = RobustRefineLine(candidates, LineFromPoints(first.point, last.point), distanceThreshold);
            auto exposed = SelectInliers(candidates, outer, distanceThreshold);
            if (exposed.size() >= 4 && exposed.size() * 5 >= candidates.size()
                && exposed[1].caliper < inliers.front().caliper
                && exposed[exposed.size() - 2].caliper > inliers.back().caliper) {
                best = outer;
                inliers = std::move(exposed);
            }
        }
    }

    double squaredResidual = 0.0;
    std::vector<float> strengths;
    strengths.reserve(inliers.size());
    int largestGap = inliers.front().caliper;
    for (size_t index = 0; index < inliers.size(); ++index) {
        const double residual = PointLineDistance(best, inliers[index].point);
        squaredResidual += residual * residual;
        strengths.push_back(static_cast<float>(inliers[index].strength));
        if (index > 0) {
            const int gap = inliers[index].caliper - inliers[index - 1].caliper - 1;
            largestGap = std::max(largestGap, gap);
        }
    }
    largestGap = std::max(largestGap, caliperCount - 1 - inliers.back().caliper);

    fit.line = best;
    fit.quality.inlierCount = static_cast<int>(inliers.size());
    fit.quality.inlierRatio = static_cast<double>(inliers.size()) / caliperCount;
    fit.quality.coverage = caliperCount > 1
        ? static_cast<double>(inliers.back().caliper - inliers.front().caliper) / (caliperCount - 1)
        : 0.0;
    fit.quality.contrastP10 = Quantile(std::move(strengths), 0.10);
    fit.quality.fitRms = std::sqrt(squaredResidual / inliers.size());
    fit.quality.maxGap = static_cast<double>(largestGap) / caliperCount;

    const double inlierScore = Clamp01((fit.quality.inlierRatio - 0.20) / 0.65);
    const double coverageScore = Clamp01((fit.quality.coverage - 0.40) / 0.55);
    const double contrastScore = Clamp01(fit.quality.contrastP10 / 0.12);
    const double rmsScore = std::exp(-fit.quality.fitRms / std::max(0.5, distanceThreshold * 0.75));
    const double gapScore = Clamp01((0.50 - fit.quality.maxGap) / 0.42);
    fit.quality.confidence = Clamp01(
        0.25 * inlierScore + 0.20 * coverageScore + 0.25 * contrastScore
        + 0.20 * rmsScore + 0.10 * gapScore);
    // A long opaque obstruction can create a very convincing parallel edge
    // inside the display. Every fit must therefore remain anchored to at least
    // one end of the coarse convex-hull side. This still permits a dark corner:
    // the visible end anchors the line while the missing end is extrapolated.
    const double coarseAnchorDeviation = std::min(
        PointLineDistance(best, start),
        PointLineDistance(best, end)) / std::max(1.0, searchHalfWidth);
    const int lastCaliper = std::max(1, caliperCount - 1);
    const bool strongEndpointSupport = inliers.front().caliper <= cvRound(lastCaliper * 0.22)
        || inliers.back().caliper >= cvRound(lastCaliper * 0.78);
    const bool usableEndpointSupport = inliers.front().caliper <= cvRound(lastCaliper * 0.28)
        || inliers.back().caliper >= cvRound(lastCaliper * 0.72);
    fit.anchored = coarseAnchorDeviation <= 0.35;
    fit.usable = inliers.size() >= static_cast<size_t>(std::max(4, caliperCount / 8))
        && fit.quality.coverage >= 0.08
        && coarseAnchorDeviation <= 0.55
        && usableEndpointSupport
        && fit.quality.contrastP10 >= minContrast * 0.55
        && fit.quality.fitRms <= distanceThreshold * 1.8;
    fit.accepted = inliers.size() >= static_cast<size_t>(std::max(7, caliperCount / 4))
        && fit.quality.coverage >= 0.22
        && fit.anchored
        && strongEndpointSupport
        && fit.quality.contrastP10 >= minContrast;
    return fit;
}

bool IntersectLines(const LineModel& first, const LineModel& second, cv::Point2f& intersection)
{
    const double determinant = first.equation[0] * second.equation[1]
        - second.equation[0] * first.equation[1];
    if (std::abs(determinant) < 1e-4) {
        return false;
    }
    intersection.x = static_cast<float>((first.equation[1] * second.equation[2]
        - second.equation[1] * first.equation[2]) / determinant);
    intersection.y = static_cast<float>((first.equation[2] * second.equation[0]
        - second.equation[2] * first.equation[0]) / determinant);
    return std::isfinite(intersection.x) && std::isfinite(intersection.y);
}

bool ValidGeometry(const std::array<cv::Point2f, 4>& corners, const cv::Size& size, const FindLuminousAreaV2Config& config)
{
    std::vector<cv::Point2f> contour(corners.begin(), corners.end());
    if (!cv::isContourConvex(contour)) {
        return false;
    }
    const double areaRatio = std::abs(SignedArea(corners)) / static_cast<double>(size.area());
    if (areaRatio < config.minAreaRatio * 0.65 || areaRatio > std::min(0.999, config.maxAreaRatio * 1.10)) {
        return false;
    }
    const double margin = std::min(size.width, size.height) * (config.allowBorder ? 0.12 : 0.08);
    for (int side = 0; side < kSideCount; ++side) {
        if (cv::norm(corners[(side + 1) % kSideCount] - corners[side]) < 7.0) {
            return false;
        }
        if (corners[side].x < -margin || corners[side].y < -margin
            || corners[side].x > size.width - 1 + margin || corners[side].y > size.height - 1 + margin) {
            return false;
        }
    }
    return true;
}

// A Gaussian spot has a line of maximum directional derivatives in every
// direction. Check the actual step at fixed positions, without searching
// for a nearby peak as the fitting calipers do.
bool HasLocalizedTransition(const GrayLevels& levels, const std::array<cv::Point2f, 4>& corners)
{
    const cv::Mat& gray = levels.linear;
    int observableSides = 0;
    int sharpSides = 0;
    int supportedSides = 0;
    for (int side = 0; side < kSideCount; ++side) {
        const auto& a = corners[side];
        const auto& b = corners[(side + 1) % kSideCount];
        const cv::Point2f edge = b - a;
        const cv::Point2f normal = cv::Point2f(edge.y, -edge.x) * static_cast<float>(1.0 / cv::norm(edge));
        const cv::Point2f opposite = corners[(side + 2) % kSideCount] + corners[(side + 3) % kSideCount];
        const float depth = (a + b - opposite).dot(normal) * 0.5f;
        const cv::Point2f offset = normal * std::clamp(0.18f * depth, 4.0f, 24.0f);
        constexpr int probes = 24;
        int observed = 0;
        int localized = 0;
        int sharp = 0;
        int closeSteps = 0;
        for (int i = 0; i < probes; ++i) {
            const cv::Point2f p = a + edge * (0.10f + 0.80f * (i + 0.5f) / probes);
            bool inside, outside;
            const float wide = BilinearSample(gray, p - offset, inside) - BilinearSample(gray, p + offset, outside);
            if (!inside || !outside) {
                continue;
            }
            ++observed;
            const float narrow = BilinearSample(gray, p - offset / 3.0f, inside)
                - BilinearSample(gray, p + offset / 3.0f, outside);
            // A smooth ramp puts only a third of its contrast in the central
            // third. A defocused step may put less than half there.
            if (wide > 0 && narrow > 0.40f * wide) {
                ++localized;
                sharp += narrow > 0.50f * wide;
            }
            if (levels.highlightRange > 0 && wide > 0 && narrow > 0) {
                // The far probe may have entered a much brighter internal
                // patch. Require a majority of the near contrast right at
                // the edge, with support at one consistent scale per side.
                const float center = BilinearSample(gray, p - offset / 9.0f, inside)
                    - BilinearSample(gray, p + offset / 9.0f, outside);
                closeSteps += center > 0.50f * narrow;
            }
        }
        if (observed >= probes / 2) {
            ++observableSides;
            // A diffuse spot can produce a steep tangent on one side.
            // Require a second sharp edge, or corroboration on a third
            // side for weaker transitions such as a defocused small panel.
            sharpSides += std::max(sharp, closeSteps) * 3 >= observed * 2;
            supportedSides += std::max(localized, closeSteps) * 3 >= observed * 2;
            if (sharpSides >= 2 || supportedSides >= 3) {
                return true;
            }
        }
    }
    // Do not penalize panels that fill the image or extend outside the ROI.
    return observableSides < 2;
}

// A few correlated noise peaks can support short lines. Sample the core
// independently of the calipers and require broad support across the grid.
bool HasBrightCore(const GrayLevels& levels, const std::array<cv::Point2f, 4>& corners, bool requirePeak)
{
    constexpr int grid = 5;
    // Below one percent, unstable candidates must stand out above the
    // background percentile itself. Larger panels affect that percentile,
    // so allow some variation across their interior.
    const double cutoff = levels.low + levels.range * (requirePeak ? 1.0 : 0.85);
    int bright = 0;
    for (int i = 1; i <= grid; ++i) {
        const float t = static_cast<float>(i) / (grid + 1);
        const cv::Point2f left = corners[0] + (corners[3] - corners[0]) * t;
        const cv::Point2f right = corners[1] + (corners[2] - corners[1]) * t;
        for (int j = 1; j <= grid; ++j) {
            bool valid;
            const float u = static_cast<float>(j) / (grid + 1);
            const float value = BilinearSample(levels.linear, left + (right - left) * u, valid);
            bright += valid && value >= cutoff;
        }
    }
    return bright * 3 >= grid * grid * 2;
}

bool SimilarDetection(
    const FindLuminousAreaV2Result& left,
    const FindLuminousAreaV2Result& right)
{
    if (!left.hasCorners || !right.hasCorners) {
        return false;
    }
    std::vector<cv::Point2f> leftContour(left.corners.begin(), left.corners.end());
    std::vector<cv::Point2f> rightContour(right.corners.begin(), right.corners.end());
    const double leftArea = std::abs(SignedArea(left.corners));
    const double rightArea = std::abs(SignedArea(right.corners));
    std::vector<cv::Point2f> intersection;
    const double intersectionArea = cv::intersectConvexConvex(
        leftContour, rightContour, intersection, true);
    const double unionArea = leftArea + rightArea - intersectionArea;
    const double smallerArea = std::min(leftArea, rightArea);
    if (smallerArea > kEpsilon && intersectionArea / smallerArea >= 0.90) {
        return true;
    }
    if (unionArea > kEpsilon && intersectionArea / unionArea >= 0.45) {
        return true;
    }

    double meanCornerDistance = 0.0;
    for (int corner = 0; corner < kSideCount; ++corner) {
        meanCornerDistance += cv::norm(left.corners[corner] - right.corners[corner]) * 0.25;
    }
    return meanCornerDistance <= std::sqrt(std::max(1.0, std::min(leftArea, rightArea))) * 0.10;
}

int InferredSideCount(const FindLuminousAreaV2Result& result)
{
    return static_cast<int>(std::count_if(
        result.warnings.begin(), result.warnings.end(),
        [](const std::string& warning) { return warning.rfind("Inferred", 0) == 0; }));
}

bool HasMeasuredSides(const FindLuminousAreaV2Result& result)
{
    int denseSides = 0;
    for (const auto& side : result.sideQuality) {
        if (side.inlierRatio >= 0.70 && side.coverage >= 0.45 && side.confidence >= 0.35) {
            ++denseSides;
        }
        else if (side.inlierRatio < 0.20 || side.coverage < 0.90 || side.confidence < 0.35) {
            return false;
        }
    }
    // A central obstruction can leave only the two ends of the fourth edge.
    return denseSides >= 3;
}

bool HasMeasuredBoundaryReplacement(
    const FindLuminousAreaV2Result& outer,
    const FindLuminousAreaV2Result& inner)
{
    if (InferredSideCount(inner) != 0 || !HasMeasuredSides(inner)) {
        return false;
    }
    const double tolerance = std::max(2.0, std::sqrt(std::abs(SignedArea(inner.corners))) * 0.015);
    int sharedSides = 0;
    static constexpr std::array<const char*, 4> sideNames{ "Top", "Right", "Bottom", "Left" };
    for (int side = 0; side < kSideCount; ++side) {
        if (std::find(outer.warnings.begin(), outer.warnings.end(),
            std::string("Inferred") + sideNames[side] + "Side") != outer.warnings.end()) {
            continue;
        }
        const LineModel boundary = LineFromPoints(outer.corners[side], outer.corners[(side + 1) % kSideCount]);
        for (int other = 0; other < kSideCount; ++other) {
            if (PointLineDistance(boundary, inner.corners[other]) <= tolerance
                && PointLineDistance(boundary, inner.corners[(other + 1) % kSideCount]) <= tolerance) {
                ++sharedSides;
                break;
            }
        }
    }
    // Three shared measured boundaries make the fourth measured edge a direct
    // replacement for the inferred edge, rather than a separate nested panel.
    return sharedSides == 3;
}

void RestoreInputScale(FindLuminousAreaV2Result& result, double processingScale)
{
    if (processingScale >= 1.0) {
        return;
    }
    if (result.hasCorners) {
        for (cv::Point2f& corner : result.corners) {
            corner *= static_cast<float>(1.0 / processingScale);
        }
    }
    for (LuminousSideQuality& side : result.sideQuality) {
        side.fitRms /= processingScale;
    }
}

bool CoincidesWithImageBorder(
    const cv::Point2f& start,
    const cv::Point2f& end,
    const cv::Size& size)
{
    constexpr float tolerance = 2.5f;
    const auto nearLeft = [&](const cv::Point2f& point) { return point.x <= tolerance; };
    const auto nearRight = [&](const cv::Point2f& point) { return point.x >= size.width - 1.0f - tolerance; };
    const auto nearTop = [&](const cv::Point2f& point) { return point.y <= tolerance; };
    const auto nearBottom = [&](const cv::Point2f& point) { return point.y >= size.height - 1.0f - tolerance; };
    return (nearLeft(start) && nearLeft(end))
        || (nearRight(start) && nearRight(end))
        || (nearTop(start) && nearTop(end))
        || (nearBottom(start) && nearBottom(end));
}

bool HasContinuousSupport(const LuminousSideQuality& side)
{
    return side.inlierRatio >= 0.90 && side.coverage >= 0.90 && side.confidence >= 0.85;
}

FindLuminousAreaV2Result EvaluateCandidate(
    const cv::Mat& gray,
    const GrayLevels& levels,
    const CoarseCandidate& coarse,
    const FindLuminousAreaV2Config& config,
    int candidateIndex)
{
    FindLuminousAreaV2Result result;
    const double height = 0.5 * (
        cv::norm(coarse.quad[3] - coarse.quad[0])
        + cv::norm(coarse.quad[2] - coarse.quad[1]));
    const double width = 0.5 * (
        cv::norm(coarse.quad[1] - coarse.quad[0])
        + cv::norm(coarse.quad[2] - coarse.quad[3]));
    // The hull simplification error grows with perimeter. A height-only
    // band misses the ends of wide strips even when both ends are visible.
    const double searchHalfWidth = std::min(std::min(gray.cols, gray.rows) * 0.30,
        std::max(6.0, std::max(height, width * 0.25) * config.searchWidthRatio));

    std::array<SideFit, 4> fits;
    std::array<LineModel, 4> selectedLines;
    int strongSideCount = 0;
    std::array<bool, 4> denseSides{};
    int denseSideCount = 0;
    int missingSideCount = 0;
    static constexpr std::array<const char*, 4> sideNames{ "Top", "Right", "Bottom", "Left" };
    for (int side = 0; side < kSideCount; ++side) {
        fits[side] = FitSide(
            gray,
            coarse.quad[side],
            coarse.quad[(side + 1) % kSideCount],
            config.caliperCount,
            searchHalfWidth,
            config.minEdgeContrast,
            0x51A7 + candidateIndex * 101 + side * 7919);
        result.sideQuality[side] = fits[side].quality;
        if (fits[side].accepted) {
            ++strongSideCount;
        }
        denseSides[side] = fits[side].line.valid
            && (fits[side].accepted || fits[side].usable)
            && fits[side].quality.inlierRatio >= 0.70
            && fits[side].quality.coverage >= 0.45
            && fits[side].quality.fitRms <= std::max(
                0.45,
                cv::norm(coarse.quad[(side + 1) % kSideCount] - coarse.quad[side]) * 0.015);
        denseSideCount += denseSides[side] ? 1 : 0;
        if (fits[side].line.valid && (fits[side].accepted || fits[side].usable)) {
            selectedLines[side] = fits[side].line;
            if (!fits[side].accepted) {
                result.warnings.push_back(std::string("Weak") + sideNames[side] + "Side");
            }
        }
        else {
            ++missingSideCount;
        }
    }

    bool hasAdjacentDenseSides = false;
    for (int side = 0; side < kSideCount; ++side) {
        hasAdjacentDenseSides = hasAdjacentDenseSides
            || (denseSides[side] && denseSides[(side + 1) % kSideCount]);
    }
    if (!hasAdjacentDenseSides) {
        result.failureReason = "InsufficientIndependentGeometry";
        result.warnings.push_back("SparseIndependentLineEvidence");
        return result;
    }

    // A threshold-stable coarse quadrilateral can complete one weak side, or
    // two adjacent weak sides when two non-parallel sides have dense measured
    // support. Two opposite measured sides alone remain under-constrained.
    // Never promote the image border itself to a display edge.
    const int coarseScaleVotes = CountBits(coarse.sigmaMask);
    const int maximumInferredSides = coarseScaleVotes >= 3 ? 2 : 1;
    int inferredSideCount = 0;
    const int initiallyMissingSideCount = missingSideCount;
    if (missingSideCount <= maximumInferredSides) {
        for (int side = 0; side < kSideCount; ++side) {
            if (selectedLines[side].valid) {
                continue;
            }
            // A halo can move one coarse boundary well beyond the anchor
            // tolerance. Prefer a continuous measured edge to extrapolating
            // the halo, but only with independent support on all other sides.
            if (denseSideCount == 3 && fits[side].line.valid && HasContinuousSupport(fits[side].quality)) {
                selectedLines[side] = fits[side].line;
                result.warnings.push_back(std::string("Weak") + sideNames[side] + "Side");
                --missingSideCount;
                continue;
            }
            const bool recoverableFineLine = fits[side].line.valid
                && fits[side].anchored
                && fits[side].quality.inlierCount >= 3
                && fits[side].quality.coverage >= 0.15
                && fits[side].quality.contrastP10 >= config.minEdgeContrast * 0.75;
            if (recoverableFineLine) {
                selectedLines[side] = fits[side].line;
                result.warnings.push_back(std::string("Inferred") + sideNames[side] + "Side");
                --missingSideCount;
                ++inferredSideCount;
                continue;
            }
            const bool coincidesWithBorder = CoincidesWithImageBorder(
                coarse.quad[side], coarse.quad[(side + 1) % kSideCount], gray.size());
            const bool supportedBorderInference = config.allowBorder
                && initiallyMissingSideCount == 1
                && denseSideCount >= 3
                && coarseScaleVotes >= 2;
            if (coincidesWithBorder && !supportedBorderInference) {
                continue;
            }
            selectedLines[side] = LineFromPoints(
                coarse.quad[side], coarse.quad[(side + 1) % kSideCount]);
            if (selectedLines[side].valid) {
                result.warnings.push_back(std::string("Inferred") + sideNames[side] + "Side");
                --missingSideCount;
                ++inferredSideCount;
            }
        }
    }
    if (missingSideCount != 0) {
        result.failureReason = "InsufficientSideSupport";
        for (int side = 0; side < kSideCount; ++side) {
            if (!selectedLines[side].valid) {
                result.warnings.push_back(std::string("Weak") + sideNames[side] + "Side");
            }
        }
        return result;
    }

    std::array<cv::Point2f, 4> corners{};
    if (!IntersectLines(selectedLines[3], selectedLines[0], corners[0])
        || !IntersectLines(selectedLines[0], selectedLines[1], corners[1])
        || !IntersectLines(selectedLines[1], selectedLines[2], corners[2])
        || !IntersectLines(selectedLines[2], selectedLines[3], corners[3])) {
        result.failureReason = "UnstableCorners";
        return result;
    }
    if (!ValidGeometry(corners, gray.size(), config)) {
        result.failureReason = "InvalidGeometry";
        return result;
    }
    // Quantile clipping can turn a smooth highlight into an apparent step.
    // A single apparent edge is particularly unreliable on a small spot.
    const double areaRatio = std::min(coarse.areaRatio, std::abs(SignedArea(corners)) / gray.total());
    const bool requirePeak = areaRatio < 0.01 && (coarseScaleVotes < 3 || coarse.sourceVotes < 2 * coarseScaleVotes);
    // A sloped background can be brighter than a small panel elsewhere in
    // the frame. Do not overrule four continuous, persistent measured edges
    // just because the core is dim relative to that background.
    const bool checkCore = requirePeak || (areaRatio < 0.02 && levels.highlightRange == 0
        && !std::all_of(result.sideQuality.begin(), result.sideQuality.end(), HasContinuousSupport));
    if (!HasLocalizedTransition(levels, corners)
        || (checkCore && !HasBrightCore(levels, corners, requirePeak))) {
        result.failureReason = "InsufficientSideSupport";
        return result;
    }

    // Fine line fitting can move a near-45-degree corner just across the
    // x+y tie used by the public LT contract. Canonicalize the refined result,
    // rotating side diagnostics with it so Corners and SideQuality remain in
    // the same LT/RT/RB/LB and top/right/bottom/left frame.
    const auto refinedLeftTop = std::min_element(
        corners.begin(),
        corners.end(),
        [](const cv::Point2f& left, const cv::Point2f& right) {
            const double leftScore = static_cast<double>(left.x) + left.y;
            const double rightScore = static_cast<double>(right.x) + right.y;
            return leftScore == rightScore ? left.y < right.y : leftScore < rightScore;
        });
    const int sideRotation = static_cast<int>(std::distance(corners.begin(), refinedLeftTop));
    if (sideRotation != 0) {
        std::rotate(corners.begin(), refinedLeftTop, corners.end());
        std::rotate(fits.begin(), fits.begin() + sideRotation, fits.end());
        std::rotate(
            result.sideQuality.begin(),
            result.sideQuality.begin() + sideRotation,
            result.sideQuality.end());
        for (std::string& warning : result.warnings) {
            bool renamed = false;
            for (int oldSide = 0; oldSide < kSideCount && !renamed; ++oldSide) {
                const int newSide = (oldSide - sideRotation + kSideCount) % kSideCount;
                for (const char* prefix : { "Weak", "Inferred" }) {
                    if (warning == std::string(prefix) + sideNames[oldSide] + "Side") {
                        warning = std::string(prefix) + sideNames[newSide] + "Side";
                        renamed = true;
                        break;
                    }
                }
            }
        }
    }

    double minimumSideConfidence = 1.0;
    double meanSideConfidence = 0.0;
    for (const SideFit& fit : fits) {
        minimumSideConfidence = std::min(minimumSideConfidence, fit.quality.confidence);
        meanSideConfidence += fit.quality.confidence * 0.25;
    }
    for (int side = 0; side < kSideCount; ++side) {
        if (fits[side].quality.coverage < 0.65 || fits[side].quality.maxGap > 0.35) {
            result.warnings.push_back(std::string("Partial") + sideNames[side] + "Support");
        }
    }
    const double coarseContrastScore = Clamp01(coarse.contrast / 0.15);
    const double strongSideScore = static_cast<double>(strongSideCount) / kSideCount;
    result.confidence = Clamp01(
        0.15 * minimumSideConfidence + 0.50 * meanSideConfidence
        + 0.20 * coarseContrastScore + 0.15 * strongSideScore);
    if (inferredSideCount == 1) {
        result.confidence *= 0.82;
    }
    else if (inferredSideCount == 2) {
        result.confidence *= 0.68;
    }
    result.corners = corners;
    result.hasCorners = true;
    if (coarse.touchesBorder) {
        result.warnings.push_back("CandidateTouchesImageBorder");
    }
    if (result.confidence < config.minConfidence) {
        result.failureReason = "LowConfidence";
        return result;
    }

    result.success = true;
    return result;
}

template<typename T>
bool ReadNumber(const nlohmann::json& json, const char* name, T minimum, T maximum, T& output, std::string& error)
{
    if (!json.contains(name)) {
        return true;
    }
    if (!json.at(name).is_number()) {
        error = std::string(name) + " must be numeric";
        return false;
    }
    const double value = json.at(name).get<double>();
    if (!std::isfinite(value) || value < static_cast<double>(minimum) || value > static_cast<double>(maximum)) {
        error = std::string(name) + " is outside its supported range";
        return false;
    }
    output = static_cast<T>(value);
    return true;
}

} // namespace

bool ParseFindLuminousAreaV2Config(
    const nlohmann::json& json,
    FindLuminousAreaV2Config& config,
    std::string& error)
{
    error.clear();
    if (!json.is_object()) {
        error = "configuration must be a JSON object";
        return false;
    }
    if (!ReadNumber(json, "MinConfidence", 0.0, 1.0, config.minConfidence, error)
        || !ReadNumber(json, "MinAreaRatio", 0.00005, 0.50, config.minAreaRatio, error)
        || !ReadNumber(json, "MaxAreaRatio", 0.01, 0.999, config.maxAreaRatio, error)
        || !ReadNumber(json, "SearchWidthRatio", 0.03, 0.35, config.searchWidthRatio, error)
        || !ReadNumber(json, "MinEdgeContrast", 0.005, 0.50, config.minEdgeContrast, error)
        || !ReadNumber(json, "CaliperCount", 12, 128, config.caliperCount, error)
        || !ReadNumber(json, "MaxProcessingSize", 320, 4096, config.maxProcessingSize, error)) {
        return false;
    }
    if (json.contains("AllowBorder")) {
        if (!json.at("AllowBorder").is_boolean()) {
            error = "AllowBorder must be boolean";
            return false;
        }
        config.allowBorder = json.at("AllowBorder").get<bool>();
    }
    if (config.minAreaRatio >= config.maxAreaRatio) {
        error = "MinAreaRatio must be smaller than MaxAreaRatio";
        return false;
    }
    return true;
}

static FindLuminousAreaV2Result DetectAtRange(
    const GrayLevels& levels, double range, const FindLuminousAreaV2Config& config);

static FindLuminousAreaV2Result DetectPrimary(const GrayLevels& levels, const FindLuminousAreaV2Config& config)
{
    auto result = DetectAtRange(levels, levels.range, config);
    // A sub-bin signal can be either a valid very dim panel or just the
    // tail of a blurred edge. Preserve any geometry at the original scale.
    if (!result.hasCorners && levels.range * 255.0 < levels.highlightRange) {
        return DetectAtRange(levels, kLowestCoarseThreshold * levels.highlightRange, config);
    }
    return result;
}

static bool IsSmallPanel(const FindLuminousAreaV2Result& result, const GrayLevels& levels)
{
    // Allow for the apparent expansion of a sub-percent target by blur.
    return result.hasCorners && std::abs(SignedArea(result.corners)) < 0.02 * levels.linear.total();
}

static bool HasSparseSide(const FindLuminousAreaV2Result& result)
{
    return std::any_of(result.sideQuality.begin(), result.sideQuality.end(),
        [](const LuminousSideQuality& side) { return side.inlierRatio < 0.70; });
}

static bool IsSamePanel(const FindLuminousAreaV2Result& original, const FindLuminousAreaV2Result& refined)
{
    // SimilarDetection intentionally groups nested objects for ranking.
    // Allow more shrinkage only when dense measurements replace a noisy
    // outer edge. A saturated patch alone cannot replace a supported panel.
    const bool improvedSupport = HasSparseSide(original) && refined.confidence > original.confidence
        && std::all_of(refined.sideQuality.begin(), refined.sideQuality.end(), HasContinuousSupport);
    const double minimumArea = std::abs(SignedArea(original.corners)) * (improvedSupport ? 0.50 : 0.60);
    return std::abs(SignedArea(refined.corners)) >= minimumArea
        && SimilarDetection(original, refined);
}

static FindLuminousAreaV2Result RefineSmallPanel(const GrayLevels& levels,
    const FindLuminousAreaV2Config& config, FindLuminousAreaV2Result result)
{
    // On a sloping background the 99th percentile can be background alone.
    // Keep large dim panels even when they contain a small saturated leak.
    if (levels.highlightRange > 0 && (!result.hasCorners || IsSmallPanel(result, levels))) {
        auto highlight = DetectAtRange(levels, levels.highlightRange, config);
        if (highlight.success && IsSmallPanel(highlight, levels)
            && (!result.success || InferredSideCount(highlight) <= InferredSideCount(result))
            && (!result.hasCorners || IsSamePanel(result, highlight))) {
            return highlight;
        }
    }
    return result;
}

static bool HasReliableInterior(const FindLuminousAreaV2Result& result, const GrayLevels& levels)
{
    // Absence of a gap warning does not imply dense support. A noisy fit
    // can have scattered inliers spanning both ends of the line.
    if (!result.success || HasSparseSide(result)) return false;
    if (result.warnings.empty()) return true;
    // On a very small panel, a few pixels of blur can move a measured
    // line away from the coarse anchor. Retain the warning, and require
    // strong independent measurements on all four sides in this case.
    return IsSmallPanel(result, levels)
        && std::all_of(result.warnings.begin(), result.warnings.end(),
            [](const std::string& warning) { return warning.rfind("Weak", 0) == 0; })
        && std::all_of(result.sideQuality.begin(), result.sideQuality.end(), HasContinuousSupport);
}

static bool TryRecoverInterior(const GrayLevels& levels, FindLuminousAreaV2Config config,
    FindLuminousAreaV2Result& result)
{
    if (result.hasCorners) {
        const bool touchesBorder = std::find(result.warnings.begin(), result.warnings.end(),
            "CandidateTouchesImageBorder") != result.warnings.end();
        const bool uncertain = HasSparseSide(result) || InferredSideCount(result) > 0;
        if (!result.success || !uncertain || (!touchesBorder && !IsSmallPanel(result, levels))) {
            return false;
        }
    }

    GrayLevels corrected;
    if (!RemoveBackgroundSlope(levels.linear, corrected.linear)
        || !MeasureGrayLevels(corrected) || corrected.range <= 0) {
        return false;
    }

    // Check for a dim enclosing panel before accepting a saturated patch.
    config.allowBorder = false;
    auto interior = RefineSmallPanel(corrected, config, DetectPrimary(corrected, config));
    if (!HasReliableInterior(interior, levels) || interior.confidence <= result.confidence) {
        return false;
    }

    // Sub-percent panels can still clip after slope correction. Prefer the
    // original highlight if it measures the same target with stronger support.
    if (IsSmallPanel(interior, levels) && levels.highlightRange > 0) {
        auto raw = DetectAtRange(levels, levels.highlightRange, config);
        if (HasReliableInterior(raw, levels) && raw.confidence > interior.confidence && IsSamePanel(interior, raw)) {
            interior = std::move(raw);
        }
    }
    result = std::move(interior);
    return true;
}

FindLuminousAreaV2Result FindLuminousAreaV2(
    const cv::Mat& image,
    const FindLuminousAreaV2Config& config)
{
    FindLuminousAreaV2Result result;
    const double processingScale = std::min(
        1.0,
        static_cast<double>(config.maxProcessingSize) / std::max(image.cols, image.rows));
    cv::Mat processingImage;
    if (processingScale < 1.0) {
        // Downsample before color conversion and CV_32F normalization. A typical
        // 61 MP, 16-bit RGB frame otherwise needs another ~244 MB just for the
        // temporary full-resolution float gray image.
#if defined(_M_X64) && !defined(_M_ARM64EC)
        if (!cvnative::area_resize::TryResizeIntegerArea(image, processingImage, processingScale))
#endif
            cv::resize(image, processingImage, cv::Size(), processingScale, processingScale, cv::INTER_AREA);
    }
    else {
        processingImage = image;
    }

    GrayLevels levels;
    if (!ToLinearGray(processingImage, levels.linear) || !MeasureGrayLevels(levels)) {
        result.failureReason = "UnsupportedImage";
        return result;
    }
    processingImage.release();
    if (levels.range <= 0.0) {
        result.failureReason = "NoSignal";
        return result;
    }

    result = DetectPrimary(levels, config);
    if (!TryRecoverInterior(levels, config, result)) {
        result = RefineSmallPanel(levels, config, std::move(result));
    }
    RestoreInputScale(result, processingScale);
    return result;
}

static FindLuminousAreaV2Result DetectAtRange(
    const GrayLevels& levels, double range, const FindLuminousAreaV2Config& config)
{
    cv::Mat normalized = (levels.linear - levels.low) / range;
    cv::max(normalized, 0.0, normalized);
    cv::min(normalized, 1.0, normalized);
    std::vector<CoarseCandidate> coarseCandidates = FindCoarseCandidates(normalized, config);
    if (coarseCandidates.empty()) {
        FindLuminousAreaV2Result result;
        result.failureReason = "NoCandidate";
        return result;
    }

    FindLuminousAreaV2Result bestRejected;
    bestRejected.failureReason = "InsufficientSideSupport";
    double bestRejectedScore = -1.0;
    std::vector<SuccessfulCandidate> successfulCandidates;
    // Each fit uses its original candidate-index seed. Gather in original
    // candidate order so parallel completion never changes tie resolution.
    std::vector<FindLuminousAreaV2Result> fittedCandidates(coarseCandidates.size());
    cv::parallel_for_(cv::Range(0, static_cast<int>(coarseCandidates.size())), [&](const cv::Range& range) {
        for (int index = range.start; index < range.end; ++index) {
            fittedCandidates[index] = EvaluateCandidate(normalized, levels, coarseCandidates[index], config, index);
        }
    }, static_cast<double>(coarseCandidates.size()));
    for (size_t index = 0; index < coarseCandidates.size(); ++index) {
        FindLuminousAreaV2Result candidate = std::move(fittedCandidates[index]);
        double candidateScore = candidate.confidence;
        if (!candidate.hasCorners) {
            candidateScore = 0.0;
            for (const LuminousSideQuality& side : candidate.sideQuality) {
                candidateScore += side.confidence * 0.25;
            }
        }
        if (candidate.success) {
            SuccessfulCandidate evaluated;
            const double areaScore = Clamp01(
                std::log1p(coarseCandidates[index].areaRatio * 200.0) / std::log(21.0));
            const int scaleVotes = CountBits(coarseCandidates[index].sigmaMask);
            const double scaleStability = static_cast<double>(scaleVotes) / 3.0;
            const double thresholdPersistence = Clamp01(
                static_cast<double>(coarseCandidates[index].sourceVotes - scaleVotes) / 6.0);
            const double stabilityScore = 0.85 * scaleStability + 0.15 * thresholdPersistence;
            // True outer boundaries tend to persist across blur/threshold
            // scales, whereas an iso-brightness slice through a display
            // gradient moves substantially. Stability and full-area support
            // therefore participate directly in final candidate selection.
            evaluated.rank = 0.50 * candidate.confidence
                + 0.23 * areaScore
                + 0.22 * stabilityScore
                + 0.05 * Clamp01(coarseCandidates[index].score / 4.0);
            evaluated.areaRatio = coarseCandidates[index].areaRatio;
            evaluated.scaleVotes = scaleVotes;
            evaluated.result = std::move(candidate);

            auto sameDetection = std::find_if(
                successfulCandidates.begin(),
                successfulCandidates.end(),
                [&](const SuccessfulCandidate& existing) {
                    return SimilarDetection(existing.result, evaluated.result);
                });
            if (sameDetection == successfulCandidates.end()) {
                successfulCandidates.push_back(std::move(evaluated));
            }
            else {
                const auto isTrustedStableOuter = [&](
                    const SuccessfulCandidate& outer,
                    const SuccessfulCandidate& inner) {
                    const int inferredSides = InferredSideCount(outer.result);
                    if (outer.result.confidence < inner.result.confidence - 0.45) {
                        return false;
                    }
                    if (inferredSides == 0) {
                        // Larger threshold masks can also be halos or noise.
                        // Only override the quality ranking if the fitted
                        // outer box is larger and has actual side support.
                        return outer.areaRatio >= inner.areaRatio * 1.12
                            && outer.scaleVotes >= 2
                            && HasMeasuredSides(outer.result)
                            && std::abs(SignedArea(outer.result.corners)) >= std::abs(SignedArea(inner.result.corners)) * 1.12;
                    }
                    if (inferredSides != 1
                        || outer.areaRatio < inner.areaRatio * 1.35
                        || outer.scaleVotes < 3
                        || HasMeasuredBoundaryReplacement(outer.result, inner.result)) {
                        return false;
                    }
                    const int measuredDenseSides = static_cast<int>(std::count_if(
                        outer.result.sideQuality.begin(),
                        outer.result.sideQuality.end(),
                        [](const LuminousSideQuality& side) {
                            return side.inlierRatio >= 0.70
                                && side.coverage >= 0.45
                                && side.confidence >= 0.35;
                        }));
                    return measuredDenseSides >= 3;
                };
                const bool evaluatedStableOuter = isTrustedStableOuter(evaluated, *sameDetection);
                const bool existingStableOuter = isTrustedStableOuter(*sameDetection, evaluated);
                if (evaluatedStableOuter || (!existingStableOuter && evaluated.rank > sameDetection->rank)) {
                    *sameDetection = std::move(evaluated);
                }
            }
            continue;
        }
        const bool preferGeometricResult = candidate.hasCorners && !bestRejected.hasCorners;
        const bool comparableResult = candidate.hasCorners == bestRejected.hasCorners;
        if (preferGeometricResult || (comparableResult && candidateScore > bestRejectedScore)) {
            bestRejectedScore = candidateScore;
            bestRejected = std::move(candidate);
        }
    }

    if (!successfulCandidates.empty()) {
        std::sort(
            successfulCandidates.begin(),
            successfulCandidates.end(),
            [](const SuccessfulCandidate& left, const SuccessfulCandidate& right) {
                return left.rank == right.rank
                    ? left.areaRatio > right.areaRatio
                    : left.rank > right.rank;
            });
        const SuccessfulCandidate& best = successfulCandidates.front();
        FindLuminousAreaV2Result selected = best.result;
        if (successfulCandidates.size() > 1) {
            const SuccessfulCandidate& second = successfulCandidates[1];
            const double relativeArea = std::min(best.areaRatio, second.areaRatio)
                / std::max(kEpsilon, std::max(best.areaRatio, second.areaRatio));
            if (relativeArea >= 0.50 && second.rank >= best.rank - 0.10) {
                selected.warnings.push_back("AmbiguousCandidates");
                selected.warnings.push_back("MultipleComparableCandidates");
                selected.warnings.push_back(
                    "ComparableCandidateCount=" + std::to_string(successfulCandidates.size()));
                selected.confidence *= 0.90;
            }
        }
        if (selected.confidence < config.minConfidence) {
            selected.success = false;
            selected.failureReason = "LowConfidence";
        }
        return selected;
    }

    return bestRejected;
}

} // namespace cvnative::luminous
