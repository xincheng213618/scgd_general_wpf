// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "surface_defect.h"

#include <algorithm>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <limits>
#include <new>
#include <numeric>
#include <optional>
#include <unordered_map>

#include <type_traits>

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <immintrin.h>
#endif

namespace cvcore {
namespace surface_defect {

namespace {

int normalizedOddKernel(int value)
{
    if (value <= 1) {
        return 0;
    }

    return (value % 2 == 0) ? value + 1 : value;
}

std::vector<int> normalizedScales(const std::vector<int>& scales)
{
    std::vector<int> output;
    output.reserve(scales.size());
    for (int scale : scales) {
        int normalized = normalizedOddKernel(scale);
        if (normalized > 1) {
            output.push_back(normalized);
        }
    }

    if (output.empty()) {
        output = { 31, 61, 121 };
    }

    std::sort(output.begin(), output.end());
    output.erase(std::unique(output.begin(), output.end()), output.end());
    return output;
}

cv::Mat selectAnalysisChannel(const cv::Mat& image, int channel)
{
    if (image.empty()) {
        return {};
    }

    cv::Mat gray;
    if (image.channels() == 1) {
        gray = image;
    }
    else if (channel >= 0 && channel < image.channels()) {
        cv::extractChannel(image, gray, channel);
    }
    else if (image.channels() == 3) {
        cv::cvtColor(image, gray, cv::COLOR_BGR2GRAY);
    }
    else if (image.channels() == 4) {
        cv::cvtColor(image, gray, cv::COLOR_BGRA2GRAY);
    }

    return gray;
}

bool convertToAnalysisFloat(const cv::Mat& image, int channel, cv::Mat& gray32)
{
    cv::Mat gray = selectAnalysisChannel(image, channel);
    if (gray.empty()) {
        return false;
    }

    double scale = 1.0;
    switch (gray.depth())
    {
    case CV_8U:
        scale = 1.0 / 255.0;
        break;
    case CV_16U:
        scale = 1.0 / 65535.0;
        break;
    case CV_32F:
    case CV_64F:
        scale = 1.0;
        break;
    default:
        return false;
    }

    gray.convertTo(gray32, CV_32F, scale);
    if (gray.depth() == CV_32F || gray.depth() == CV_64F) cv::patchNaNs(gray32, 0.0);
    return !gray32.empty();
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
#pragma float_control(precise, on, push)
__declspec(noinline) void computeIntegerResidual(const float* source, const float* background,
    float* delta, std::size_t count)
{
    const auto epsilon = _mm256_set1_ps(1e-6F);
    std::size_t i = 0;
    for (; count - i >= 8; i += 8) {
        const auto input = _mm256_loadu_ps(source + i);
        const auto local = _mm256_loadu_ps(background + i);
        const auto difference = _mm256_sub_ps(input, local);
        _mm256_storeu_ps(delta + i, _mm256_div_ps(difference, _mm256_max_ps(local, epsilon)));
    }
    for (; i < count; ++i) {
        delta[i] = (source[i] - background[i]) / (std::max)(background[i], 1e-6F);
    }
    _mm256_zeroupper();
}
#pragma float_control(pop)
#endif

void buildSignedRelativeDelta(const cv::Mat& source32, int scale, cv::Mat& delta, [[maybe_unused]] bool integerSource)
{
    // The residual can overwrite the local background after reading each pixel.
    cv::GaussianBlur(source32, delta, cv::Size(scale, scale), 0.0, 0.0, cv::BORDER_REPLICATE);

#if defined(_M_X64) && !defined(_M_ARM64EC)
    constexpr std::size_t minimumPixels = 256 * 1024;
    constexpr unsigned controlMask = 0xffc0U;
    constexpr unsigned defaultControls = 0x1f80U;
    // Integer input yields a finite, nonnegative Gaussian background. Keep the
    // same two Float32 rounding steps without materializing a denominator image.
    if (integerSource && source32.total() >= minimumPixels && source32.isContinuous() && delta.isContinuous()
        && cv::checkHardwareSupport(CV_CPU_AVX) && (_mm_getcsr() & controlMask) == defaultControls) {
        computeIntegerResidual(source32.ptr<float>(), delta.ptr<float>(), delta.ptr<float>(), source32.total());
        return;
    }
#endif

    cv::Mat denominator;
    cv::absdiff(delta, cv::Scalar::all(0.0), denominator);
    cv::max(denominator, cv::Scalar::all(1e-6), denominator);

    cv::subtract(source32, delta, delta);
    cv::divide(delta, denominator, delta);
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
template<bool Dilate, typename T>
__forceinline T mergeCrossPixels(T a, T b, T c, T d, T e) noexcept
{
    if constexpr (std::is_same_v<T, __m256i>) {
        if constexpr (Dilate) return _mm256_or_si256(_mm256_or_si256(a, b), _mm256_or_si256(c, _mm256_or_si256(d, e)));
        else return _mm256_and_si256(_mm256_and_si256(a, b), _mm256_and_si256(c, _mm256_and_si256(d, e)));
    }
    else {
        if constexpr (Dilate) return a | b | c | d | e;
        else return a & b & c & d & e;
    }
}

template<bool Dilate>
__forceinline void crossMorphologyRow(const unsigned char* above, const unsigned char* center,
    const unsigned char* below, unsigned char* output, int width) noexcept
{
    int x = 0;
    output[x] = mergeCrossPixels<Dilate>(above[x], below[x], center[x], center[x], center[x + 1]);
    for (++x; x < width - 32; x += 32) {
        const auto load = [](const unsigned char* p) { return _mm256_loadu_si256(reinterpret_cast<const __m256i*>(p)); };
        const auto value = mergeCrossPixels<Dilate>(load(above + x), load(below + x), load(center + x),
            load(center + x - 1), load(center + x + 1));
        _mm256_storeu_si256(reinterpret_cast<__m256i*>(output + x), value);
    }
    for (; x < width - 1; ++x)
        output[x] = mergeCrossPixels<Dilate>(above[x], below[x], center[x], center[x - 1], center[x + 1]);
    output[x] = mergeCrossPixels<Dilate>(above[x], below[x], center[x], center[x - 1], center[x]);
}

__declspec(noinline) void closeCrossMask(cv::Mat& mask)
{
    const int width = mask.cols;
    const int height = mask.rows;
    std::vector<unsigned char> rows(static_cast<std::size_t>(width) * 3);
    auto* previous = rows.data();
    auto* current = previous + width;
    auto* next = current + width;
    const auto* first = mask.ptr<unsigned char>();
    crossMorphologyRow<true>(first, first, mask.ptr<unsigned char>(1), current, width);
    for (int y = 0; y < height; ++y) {
        if (y + 1 < height) {
            crossMorphologyRow<true>(mask.ptr<unsigned char>(y), mask.ptr<unsigned char>(y + 1),
                mask.ptr<unsigned char>(std::min(y + 2, height - 1)), next, width);
        }
        // The cross includes its center. Reusing it outside the image has the
        // same effect as OpenCV's neutral border for both dilation and erosion.
        crossMorphologyRow<false>(y == 0 ? current : previous, current,
            y + 1 == height ? current : next, mask.ptr<unsigned char>(y), width);
        std::swap(previous, current);
        std::swap(current, next);
    }
    _mm256_zeroupper();
}
#endif

void thresholdResidual(const cv::Mat& residual, double threshold, int comparison, int openKernel, int closeKernel, cv::Mat& mask)
{
    cv::compare(residual, cv::Scalar::all(threshold), mask, comparison);

    int openSize = normalizedOddKernel(openKernel);
    if (openSize > 1) {
        cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(openSize, openSize));
        cv::morphologyEx(mask, mask, cv::MORPH_OPEN, kernel);
    }

    int closeSize = normalizedOddKernel(closeKernel);
    if (closeSize > 1) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
        if (closeSize == 3 && mask.cols >= 64 && mask.rows > 1 && mask.total() >= 512U * 1024U
            && cv::checkHardwareSupport(CV_CPU_AVX2)) {
            closeCrossMask(mask);
            return;
        }
#endif
        cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(closeSize, closeSize));
        cv::morphologyEx(mask, mask, cv::MORPH_CLOSE, kernel);
    }
}

double aspectRatio(const cv::Rect& rect)
{
    const int minSide = std::max(1, std::min(rect.width, rect.height));
    const int maxSide = std::max(rect.width, rect.height);
    return static_cast<double>(maxSide) / static_cast<double>(minSide);
}

std::string gradeForSeverity(double severity, const SurfaceDefectConfig& config)
{
    if (severity >= config.criticalSeverity) {
        return "critical";
    }
    if (severity >= config.majorSeverity) {
        return "major";
    }
    if (severity >= config.minorSeverity) {
        return "minor";
    }
    return severity > 0.0 ? "trace" : "ok";
}

std::string classifyDefect(const std::string& polarity, int area, double aspect, int scale, const SurfaceDefectConfig& config)
{
    if (config.enableLineDetect && aspect >= config.lineAspectRatio) {
        return polarity == "bright" ? "brightLine" : "darkLine";
    }

    if (area >= config.muraMinArea || scale >= 61) {
        return polarity == "bright" ? "brightMura" : "darkMura";
    }

    return polarity == "bright" ? "brightSpot" : "darkSpot";
}

bool rectsTouchOrOverlap(const cv::Rect& a, const cv::Rect& b, int distance)
{
    cv::Rect expanded(
        a.x - distance,
        a.y - distance,
        a.width + distance * 2,
        a.height + distance * 2);
    return (expanded & b).area() > 0;
}

bool isDuplicate(const SurfaceDefectItem& candidate, const SurfaceDefectItem& accepted, int distance)
{
    return candidate.polarity == accepted.polarity
        && rectsTouchOrOverlap(candidate.boundingRect, accepted.boundingRect, distance);
}

bool hasDuplicate(const SurfaceDefectItem& candidate, const std::vector<SurfaceDefectItem>& selected, int distance)
{
    return std::any_of(selected.begin(), selected.end(), [&](const auto& accepted) {
        return isDuplicate(candidate, accepted, distance);
    });
}

class DefectSpatialIndex
{
    struct CellRange
    {
        int left;
        int top;
        int right;
        int bottom;
    };

    struct CellEntry
    {
        std::size_t index;
        int firstColumn;
        int firstRow;
    };

public:
    static constexpr std::size_t initialSelection = 512;
    static constexpr int cellSize = 64;

    bool build(const std::vector<SurfaceDefectItem>& selected)
    {
        cells_.reserve(selected.size());
        for (std::size_t index = 0; index < selected.size(); ++index) {
            if (!add(index, selected[index].boundingRect)) return false;
        }
        // Concentrated selections already fit in a few cells and benefit little from indexing.
        return cells_.size() >= selected.size() / 16;
    }

    bool add(std::size_t index, const cv::Rect& rect)
    {
        const auto covered = cellRange(rect, 0);
        if (!covered) {
            // Avoid duplicating large rectangles across many cells.
            constexpr std::size_t maximumLargeRectangles = 32;
            if (large_.size() >= maximumLargeRectangles) return false;
            large_.push_back(index);
            return true;
        }
        for (int y = covered->top; y <= covered->bottom; ++y) {
            for (int x = covered->left; x <= covered->right; ++x) {
                cells_[key(x, y)].push_back({index, covered->left, covered->top});
            }
        }
        return true;
    }

    bool containsDuplicate(const SurfaceDefectItem& candidate, const std::vector<SurfaceDefectItem>& selected, int distance) const
    {
        const auto query = cellRange(candidate.boundingRect, distance);
        if (!query) return hasDuplicate(candidate, selected, distance);

        for (const auto index : large_) {
            if (isDuplicate(candidate, selected[index], distance)) return true;
        }

        for (int y = query->top; y <= query->bottom; ++y) {
            for (int x = query->left; x <= query->right; ++x) {
                const auto cell = cells_.find(key(x, y));
                if (cell == cells_.end()) continue;
                for (const auto& entry : cell->second) {
                    // Visit a rectangle only in the first cell shared with this query.
                    if (x == std::max(query->left, entry.firstColumn) && y == std::max(query->top, entry.firstRow)
                        && isDuplicate(candidate, selected[entry.index], distance)) {
                        return true;
                    }
                }
            }
        }
        return false;
    }

private:
    static int cellCoordinate(std::int64_t value)
    {
        return static_cast<int>((value < 0 ? value - cellSize + 1 : value) / cellSize);
    }

    static std::optional<CellRange> cellRange(const cv::Rect& rect, int padding)
    {
        constexpr int maximumCells = 64;
        constexpr auto minimumInt = (std::numeric_limits<int>::min)();
        constexpr auto maximumInt = (std::numeric_limits<int>::max)();
        const std::int64_t left = std::int64_t{rect.x} - padding;
        const std::int64_t top = std::int64_t{rect.y} - padding;
        const std::int64_t width = std::int64_t{rect.width} + 2 * padding;
        const std::int64_t height = std::int64_t{rect.height} + 2 * padding;
        const auto right = left + width;
        const auto bottom = top + height;
        if (rect.width <= 0 || rect.height <= 0 || left < minimumInt || top < minimumInt
            || width > maximumInt || height > maximumInt || right > maximumInt || bottom > maximumInt) {
            return std::nullopt;
        }

        const CellRange covered = {
            cellCoordinate(left), cellCoordinate(top), cellCoordinate(right - 1), cellCoordinate(bottom - 1)
        };
        const auto columns = std::int64_t{covered.right} - covered.left + 1;
        const auto rows = std::int64_t{covered.bottom} - covered.top + 1;
        if (columns * rows > maximumCells) return std::nullopt;
        return covered;
    }

    static std::uint64_t key(int column, int row)
    {
        return (std::uint64_t{static_cast<std::uint32_t>(column)} << 32) | static_cast<std::uint32_t>(row);
    }

    std::unordered_map<std::uint64_t, std::vector<CellEntry>> cells_;
    std::vector<std::size_t> large_;
};

struct ComponentAccumulator
{
    int pixelCount = 0;
    double sum = 0.0;
    double minDelta = std::numeric_limits<double>::infinity();
    double maxDelta = -std::numeric_limits<double>::infinity();
};

void appendComponentResult(
    const ComponentAccumulator& accumulator,
    int area,
    const cv::Rect& rect,
    const cv::Point2d& center,
    const std::string& polarity,
    int scale,
    const SurfaceDefectConfig& config,
    std::vector<SurfaceDefectItem>& defects)
{
    if (accumulator.pixelCount <= 0) {
        return;
    }

    const double meanDelta = accumulator.sum / static_cast<double>(area);
    const double minDelta = accumulator.minDelta;
    const double maxDelta = accumulator.maxDelta;
    const double maxDeltaAbs = std::max(std::abs(minDelta), std::abs(maxDelta));
    const double severity = maxDeltaAbs * std::sqrt(static_cast<double>(area));
    if (severity < config.minSeverity) {
        return;
    }

    const double aspect = aspectRatio(rect);
    SurfaceDefectItem item;
    item.scale = scale;
    item.polarity = polarity;
    item.boundingRect = rect;
    item.center = center;
    item.area = area;
    item.meanDelta = meanDelta;
    item.minDelta = minDelta;
    item.maxDelta = maxDelta;
    item.maxDeltaAbs = maxDeltaAbs;
    item.severity = severity;
    item.aspectRatio = aspect;
    item.fillRatio = static_cast<double>(area) / static_cast<double>(std::max(1, rect.area()));
    item.type = classifyDefect(polarity, area, aspect, scale, config);
    defects.push_back(std::move(item));
}

struct ComponentGeometry
{
    cv::Point first{std::numeric_limits<int>::max(), std::numeric_limits<int>::max()};
    cv::Point last{-1, -1};
    std::uint64_t sumX = 0;
    std::uint64_t sumY = 0;
    ComponentAccumulator accumulator;
};

#if defined(_M_X64) && !defined(_M_ARM64EC)
template<class Visitor>
__declspec(noinline) void visitForegroundAvx2(const int* row, int width, const Visitor& visit)
{
    int x = 0;
    for (; width - x >= 8; x += 8) {
        const __m256i labels = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(row + x));
        const __m256i zero = _mm256_cmpeq_epi32(labels, _mm256_setzero_si256());
        unsigned active = static_cast<unsigned>(_mm256_movemask_ps(_mm256_castsi256_ps(zero))) ^ 255U;
        if (active == 255U) {
            for (int lane = 0; lane < 8; ++lane) visit(x + lane, row[x + lane]);
        }
        else {
            for (; active != 0; active &= active - 1) {
                const int lane = std::countr_zero(active);
                visit(x + lane, row[x + lane]);
            }
        }
    }
    _mm256_zeroupper();
    for (; x < width; ++x) {
        if (row[x] != 0) visit(x, row[x]);
    }
}
#endif

template<class Visitor>
void visitForeground(const int* row, int width, [[maybe_unused]] bool vectorized, const Visitor& visit)
{
#if defined(_M_X64) && !defined(_M_ARM64EC)
    if (vectorized) {
        visitForegroundAvx2(row, width, visit);
        return;
    }
#endif
    for (int x = 0; x < width; ++x) {
        if (row[x] != 0) visit(x, row[x]);
    }
}

void appendSelectiveComponents(
    const cv::Mat& signedDelta,
    const cv::Mat& mask,
    const std::string& polarity,
    int scale,
    const SurfaceDefectConfig& config,
    std::vector<SurfaceDefectItem>& defects,
    bool vectorized, cv::Mat& labels)
{
    const int labelCount = cv::connectedComponents(mask, labels, 8, CV_32S);
    if (labelCount <= 1) return;

    std::vector<int> areas;
    std::vector<ComponentGeometry> components;
    constexpr int directGeometryLabelLimit = 4096;
    const bool filterByArea = labelCount > directGeometryLabelLimit
        && (config.minArea > 1 || config.maxArea > 0);
    if (filterByArea) {
        areas.resize(static_cast<size_t>(labelCount));
        for (int y = 0; y < labels.rows; ++y) {
            const int* row = labels.ptr<int>(y);
            visitForeground(row, labels.cols, vectorized, [&](int, int label) {
                ++areas[static_cast<size_t>(label)];
            });
        }

        // Reuse the area array as a lookup into the eligible components. The
        // ascending label order matches connectedComponentsWithStats.
        areas[0] = -1;
        int eligibleCount = 0;
        for (int label = 1; label < labelCount; ++label) {
            int& entry = areas[static_cast<size_t>(label)];
            if (entry >= config.minArea && (config.maxArea <= 0 || entry <= config.maxArea)) {
                entry = eligibleCount++;
            }
            else {
                entry = -1;
            }
        }
        if (eligibleCount == 0) return;
        components.resize(static_cast<size_t>(eligibleCount));
    }
    else {
        components.resize(static_cast<size_t>(labelCount - 1));
    }

    // This scan retains the previous summation order for each eligible label.
    for (int y = 0; y < labels.rows; ++y) {
        const int* labelRow = labels.ptr<int>(y);
        const float* deltaRow = signedDelta.ptr<float>(y);
        visitForeground(labelRow, labels.cols, vectorized, [&](int x, int label) {
            const int index = filterByArea ? areas[static_cast<size_t>(label)] : label - 1;
            if (index < 0) return;

            ComponentGeometry& component = components[static_cast<size_t>(index)];
            component.first.x = std::min(component.first.x, x);
            component.first.y = std::min(component.first.y, y);
            component.last.x = std::max(component.last.x, x);
            component.last.y = std::max(component.last.y, y);
            component.sumX += x;
            component.sumY += y;
            auto& accumulator = component.accumulator;
            const double value = static_cast<double>(deltaRow[x]);
            accumulator.sum += value;
            accumulator.minDelta = std::min(accumulator.minDelta, value);
            accumulator.maxDelta = std::max(accumulator.maxDelta, value);
            ++accumulator.pixelCount;
        });
    }

    for (const ComponentGeometry& component : components) {
        const int area = component.accumulator.pixelCount;
        if (area == 0 || area < config.minArea || (config.maxArea > 0 && area > config.maxArea)) {
            continue;
        }
        const cv::Rect rect(component.first, component.last + cv::Point(1, 1));
        const cv::Point2d center(static_cast<double>(component.sumX) / area,
            static_cast<double>(component.sumY) / area);
        appendComponentResult(component.accumulator, area, rect, center, polarity, scale, config, defects);
    }
}

void appendComponents(
    const cv::Mat& signedDelta,
    const cv::Mat& mask,
    const std::string& polarity,
    int scale,
    const SurfaceDefectConfig& config,
    std::vector<SurfaceDefectItem>& defects,
    cv::Mat& labels)
{
    if (!cv::hasNonZero(mask)) return;
    // Bound the serial statistics scans to ROI-sized images.
    constexpr size_t minimumSelectivePixels = 512 * 1024;
    constexpr size_t maximumSelectivePixels = 8 * 1024 * 1024;
    const size_t pixels = mask.total();
    bool vectorized = false;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    vectorized = pixels >= minimumSelectivePixels && mask.cols >= 64 && cv::checkHardwareSupport(CV_CPU_AVX2);
#endif
    if (pixels >= minimumSelectivePixels && pixels <= maximumSelectivePixels) {
        appendSelectiveComponents(signedDelta, mask, polarity, scale, config, defects, vectorized, labels);
        return;
    }

    cv::Mat stats;
    cv::Mat centroids;
    const int labelCount = cv::connectedComponentsWithStats(mask, labels, stats, centroids, 8, CV_32S);
    if (labelCount <= 1) {
        return;
    }

    std::vector<unsigned char> eligible(static_cast<size_t>(labelCount), 0);
    std::vector<ComponentAccumulator> accumulators(static_cast<size_t>(labelCount));
    bool hasEligibleComponent = false;

    for (int label = 1; label < labelCount; ++label) {
        const int area = stats.at<int>(label, cv::CC_STAT_AREA);
        if (area < config.minArea || (config.maxArea > 0 && area > config.maxArea)) {
            continue;
        }

        const cv::Rect rect(
            stats.at<int>(label, cv::CC_STAT_LEFT),
            stats.at<int>(label, cv::CC_STAT_TOP),
            stats.at<int>(label, cv::CC_STAT_WIDTH),
            stats.at<int>(label, cv::CC_STAT_HEIGHT));
        if (rect.width <= 0 || rect.height <= 0) {
            continue;
        }

        eligible[static_cast<size_t>(label)] = 1;
        hasEligibleComponent = true;
    }

    if (!hasEligibleComponent) {
        return;
    }

    for (int y = 0; y < labels.rows; ++y) {
        const int* labelRow = labels.ptr<int>(y);
        const float* deltaRow = signedDelta.ptr<float>(y);

        visitForeground(labelRow, labels.cols, vectorized, [&](int x, int label) {
            if (!eligible[static_cast<size_t>(label)]) return;

            ComponentAccumulator& accumulator = accumulators[static_cast<size_t>(label)];
            const double value = static_cast<double>(deltaRow[x]);
            accumulator.sum += value;
            accumulator.minDelta = std::min(accumulator.minDelta, value);
            accumulator.maxDelta = std::max(accumulator.maxDelta, value);
            ++accumulator.pixelCount;
        });
    }

    for (int label = 1; label < labelCount; ++label) {
        if (!eligible[static_cast<size_t>(label)]) {
            continue;
        }

        const int area = stats.at<int>(label, cv::CC_STAT_AREA);
        const cv::Rect rect(
            stats.at<int>(label, cv::CC_STAT_LEFT),
            stats.at<int>(label, cv::CC_STAT_TOP),
            stats.at<int>(label, cv::CC_STAT_WIDTH),
            stats.at<int>(label, cv::CC_STAT_HEIGHT));
        if (rect.width <= 0 || rect.height <= 0) {
            continue;
        }

        const ComponentAccumulator& accumulator = accumulators[static_cast<size_t>(label)];
        appendComponentResult(accumulator, area, rect,
            cv::Point2d(centroids.at<double>(label, 0), centroids.at<double>(label, 1)),
            polarity, scale, config, defects);
    }
}

std::vector<SurfaceDefectItem> mergeDefects(std::vector<SurfaceDefectItem> defects, const SurfaceDefectConfig& config)
{
    // Keep the same comparator and initial order for equal severities.
    // Large candidate sets sort indices instead of moving strings and geometry.
    constexpr std::size_t minimumIndexedCandidates = 32'768;
    std::vector<std::size_t> rank;
    if (defects.size() >= minimumIndexedCandidates) {
        rank.resize(defects.size());
        std::iota(rank.begin(), rank.end(), std::size_t{0});
        std::sort(rank.begin(), rank.end(), [&](std::size_t a, std::size_t b) {
            return defects[a].severity > defects[b].severity;
        });
    }
    else {
        std::sort(defects.begin(), defects.end(), [](const auto& a, const auto& b) {
            return a.severity > b.severity;
        });
    }

    std::vector<SurfaceDefectItem> selected;
    selected.reserve(config.maxDefects > 0
        ? std::min(defects.size(), static_cast<std::size_t>(config.maxDefects)) : defects.size());
    constexpr std::size_t minimumSpatialCandidates = 4096;
    constexpr int minimumSpatialCap = 2048;
    const int distance = config.mergeDistance;
    const bool allowSpatial = defects.size() >= minimumSpatialCandidates
        && (config.maxDefects <= 0 || config.maxDefects >= minimumSpatialCap)
        && distance >= 0 && distance <= DefectSpatialIndex::cellSize;
    std::optional<DefectSpatialIndex> spatial;
    for (std::size_t i = 0; i < defects.size(); ++i) {
        const auto& defect = defects[rank.empty() ? i : rank[i]];
        const bool duplicate = spatial
            ? spatial->containsDuplicate(defect, selected, distance) : hasDuplicate(defect, selected, distance);
        if (duplicate) continue;

        selected.push_back(defect);
        if (config.maxDefects > 0 && static_cast<int>(selected.size()) >= config.maxDefects) {
            break;
        }

        if (spatial || (allowSpatial && selected.size() == DefectSpatialIndex::initialSelection)) {
            try {
                if (!spatial) {
                    spatial.emplace();
                    if (!spatial->build(selected)) spatial.reset();
                }
                else if (!spatial->add(selected.size() - 1, defect.boundingRect)) {
                    spatial.reset();
                }
            }
            catch (const std::bad_alloc&) {
                // The original scan remains available if indexing runs out of memory.
                spatial.reset();
            }
        }
    }

    std::sort(selected.begin(), selected.end(), [](const auto& a, const auto& b) {
        if (a.boundingRect.y != b.boundingRect.y) {
            return a.boundingRect.y < b.boundingRect.y;
        }
        return a.boundingRect.x < b.boundingRect.x;
    });

    for (int i = 0; i < static_cast<int>(selected.size()); ++i) {
        selected[static_cast<size_t>(i)].id = i + 1;
    }

    return selected;
}

SurfaceDefectSummary summarize(const std::vector<SurfaceDefectItem>& defects, const SurfaceDefectConfig& config)
{
    SurfaceDefectSummary summary;
    summary.defectCount = static_cast<int>(defects.size());
    double totalSeverity = 0.0;
    for (const SurfaceDefectItem& defect : defects) {
        if (defect.polarity == "dark") {
            summary.darkCount++;
        }
        else if (defect.polarity == "bright") {
            summary.brightCount++;
        }

        summary.maxSeverity = std::max(summary.maxSeverity, defect.severity);
        totalSeverity += defect.severity;
    }

    summary.meanSeverity = defects.empty() ? 0.0 : totalSeverity / static_cast<double>(defects.size());
    summary.grade = gradeForSeverity(summary.maxSeverity, config);
    return summary;
}

} // namespace

SurfaceDefectResult detectSurfaceDefects(const cv::Mat& image, const SurfaceDefectConfig& config)
{
    SurfaceDefectResult result;
    result.imageSize = image.empty() ? cv::Size() : cv::Size(image.cols, image.rows);

    cv::Mat source32;
    if (!convertToAnalysisFloat(image, config.channel, source32)) {
        result.statusCode = "invalid_image";
        result.message = "Invalid image or unsupported channel count/depth.";
        return result;
    }

    std::vector<SurfaceDefectItem> defects;
    const std::vector<int> scales = normalizedScales(config.scales);
    const bool integerSource = image.depth() == CV_8U || image.depth() == CV_16U;
    // Successive masks have the same geometry, so their labels can reuse one buffer.
    cv::Mat delta, labels;
    for (int scale : scales) {
        buildSignedRelativeDelta(source32, scale, delta, integerSource);

        if (config.enableBright && config.brightThreshold > 0.0) {
            cv::Mat brightMask;
            thresholdResidual(delta, config.brightThreshold, cv::CMP_GT, config.openKernel, config.closeKernel, brightMask);
            appendComponents(delta, brightMask, "bright", scale, config, defects, labels);
        }

        if (config.enableDark && config.darkThreshold > 0.0) {
            cv::Mat darkMask;
            // The original CV_32F threshold rounded the positive cutoff before comparing negated pixels.
            const float darkCut = static_cast<float>(config.darkThreshold);
            thresholdResidual(delta, -darkCut, cv::CMP_LT, config.openKernel, config.closeKernel, darkMask);
            appendComponents(delta, darkMask, "dark", scale, config, defects, labels);
        }
    }

    result.defects = mergeDefects(std::move(defects), config);
    result.summary = summarize(result.defects, config);
    result.success = true;
    result.statusCode = "ok";
    result.message = result.defects.empty() ? "No surface defects detected." : "ok";
    return result;
}

} // namespace surface_defect
} // namespace cvcore
