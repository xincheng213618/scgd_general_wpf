// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "distortion_p9.h"
#include "grid_distortion_v2.h"

#include <opencv2/geometry.hpp>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <numeric>
#include <utility>

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <bit>
#include <immintrin.h>
#endif

namespace cvcore {
namespace distortion {

namespace {

constexpr double Epsilon = 1e-9;

const std::array<const char*, 9> PointNames = {
    "TL", "TC", "TR",
    "ML", "C", "MR",
    "BL", "BC", "BR"
};

int normalizedOddKernel(int value)
{
    if (value <= 1) {
        return 0;
    }

    return (value % 2 == 0) ? value + 1 : value;
}

cv::Mat toGrayPreserveDepth(const cv::Mat& img)
{
    if (img.empty()) {
        return {};
    }

    if (img.channels() == 1) {
        return img;
    }

    cv::Mat gray;
    if (img.channels() == 3) {
        cv::cvtColor(img, gray, cv::COLOR_BGR2GRAY);
    }
    else if (img.channels() == 4) {
        cv::cvtColor(img, gray, cv::COLOR_BGRA2GRAY);
    }

    return gray;
}

cv::Mat normalizeTo8U(const cv::Mat& gray)
{
    cv::Mat gray8;
    if (gray.depth() == CV_8U) {
        return gray.clone();
    }

    cv::normalize(gray, gray8, 0, 255, cv::NORM_MINMAX, CV_8U);
    return gray8;
}

constexpr int grayBandRows = 128;

template <typename Process>
void forGrayBands(const cv::Mat& image, int bandCount, const Process& process)
{
    const auto convert = [&](const cv::Range& bands, std::vector<unsigned char>* completed) {
        cv::Mat gray;
        for (int band = bands.start; band < bands.end; ++band) {
            const int top = band * grayBandRows;
            const int end = top + std::min(grayBandRows, image.rows - top);
            const cv::Range rows(top, end);
            cv::cvtColor(image.rowRange(rows), gray, cv::COLOR_BGR2GRAY);
            process(gray, rows, band);
            if (completed) (*completed)[band] = 1;
        }
    };
#if defined(_M_X64) && !defined(_M_ARM64EC)
    constexpr unsigned controlMask = 0xFFC0;
    constexpr unsigned defaultControls = 0x1F80;
    const int stripes = std::min({bandCount, cv::getNumThreads(), 8});
    // Preserve the grayscale conversion and threshold rounding on worker threads.
    if (stripes > 1 && (_mm_getcsr() & controlMask) == defaultControls) {
        std::vector<unsigned char> completed(bandCount);
        cv::parallel_for_(cv::Range(0, bandCount), [&](const cv::Range& bands) {
            if ((_mm_getcsr() & controlMask) == defaultControls) convert(bands, &completed);
        }, stripes);
        for (int band = 0; band < bandCount; ++band) {
            // Finish bands skipped by workers under the caller's controls.
            if (!completed[band]) convert(cv::Range(band, band + 1), nullptr);
        }
        return;
    }
#endif
    convert(cv::Range(0, bandCount), nullptr);
}

#ifdef _MSC_VER
#pragma float_control(precise, on, push)
#endif
std::pair<double, double> normalizationScale(double minimum, double maximum)
{
    // Match the reciprocal, scale and shift operations of OpenCV's CV_8U NORM_MINMAX.
    const double range = maximum - minimum;
    const double scale = 255.0 * (range > std::numeric_limits<double>::epsilon() ? 1.0 / range : 0.0);
    return {scale, 0.0 - minimum * scale};
}
#ifdef _MSC_VER
#pragma float_control(pop)
#endif

cv::Mat makeBandedPointMask(const cv::Mat& image, const DistortionP9Config& config, bool fixedThreshold)
{
    const int bandCount = 1 + (image.rows - 1) / grayBandRows;
    cv::Mat mask(image.size(), CV_8U);
    if (fixedThreshold) {
        forGrayBands(image, bandCount, [&](const cv::Mat& gray, const cv::Range& rows, int) {
            auto output = mask.rowRange(rows);
            cv::compare(gray, cv::Scalar(config.threshold), output,
                config.brightTarget ? cv::CMP_GE : cv::CMP_LE);
        });
        return mask;
    }
    std::vector<std::pair<double, double>> ranges(bandCount);
    forGrayBands(image, bandCount, [&](const cv::Mat& gray, const cv::Range&, int band) {
        cv::minMaxLoc(gray, &ranges[band].first, &ranges[band].second);
    });
    double minimum = ranges.front().first, maximum = ranges.front().second;
    for (const auto& range : ranges) {
        minimum = std::min(minimum, range.first);
        maximum = std::max(maximum, range.second);
    }
    const auto [scale, shift] = normalizationScale(minimum, maximum);
    forGrayBands(image, bandCount, [&](const cv::Mat& gray, const cv::Range& rows, int) {
        auto output = mask.rowRange(rows);
        gray.convertTo(output, CV_8U, scale, shift);
    });
    return mask;
}

cv::Mat makePointMask(const cv::Mat& image, const DistortionP9Config& config, bool deferOtsu)
{
    cv::Mat mask;
    const bool fixedThreshold = config.threshold >= 0.0;
    if (image.type() == CV_16UC3 && image.total() >= 4 * 1024 * 1024) {
        mask = makeBandedPointMask(image, config, fixedThreshold);
    }
    else {
        const cv::Mat gray = toGrayPreserveDepth(image);
        if (fixedThreshold) {
            cv::compare(gray, cv::Scalar(config.threshold), mask,
                config.brightTarget ? cv::CMP_GE : cv::CMP_LE);
        }
        else {
            mask = normalizeTo8U(gray);
        }
    }
    if (!fixedThreshold && !deferOtsu) {
        const int thresholdType = config.brightTarget
            ? (cv::THRESH_BINARY | cv::THRESH_OTSU)
            : (cv::THRESH_BINARY_INV | cv::THRESH_OTSU);
        cv::threshold(mask, mask, 0, 255, thresholdType);
    }

    int kernelSize = normalizedOddKernel(config.erodeKernel);
    if (kernelSize > 0) {
        cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(kernelSize, kernelSize));
        if (config.erodeIterations > 0) {
            cv::erode(mask, mask, kernel, cv::Point(-1, -1), config.erodeIterations);
        }
        if (config.dilateIterations > 0) {
            cv::dilate(mask, mask, kernel, cv::Point(-1, -1), config.dilateIterations);
        }
    }

    return mask;
}

bool isCandidateRect(const cv::Rect& rect, int area, const DistortionP9Config& config)
{
    if (rect.width <= 0 || rect.height <= 0 || area <= 0) {
        return false;
    }

    const int minSide = std::min(rect.width, rect.height);
    const int maxSide = std::max(rect.width, rect.height);
    if (config.minRectSize > 0 && minSide < config.minRectSize) {
        return false;
    }
    if (config.maxRectSize > 0 && maxSide > config.maxRectSize) {
        return false;
    }
    if (config.minArea > 0 && area < config.minArea) {
        return false;
    }
    if (config.maxArea > 0 && area > config.maxArea) {
        return false;
    }

    return true;
}

cv::Mat trimLabelMask(const cv::Mat& mask)
{
    const size_t pixels = mask.total();
    if (pixels < 1024 * 1024 || mask.ptr<uchar>(mask.rows - 1)[mask.cols - 1] != 0) return mask;

    // Foreground in both outer sixteenths already requires more than 7/8 of the mask.
    const int rightMargin = mask.cols / 16;
    const int bottomMargin = mask.rows / 16;
    if (rightMargin > 0 && bottomMargin > 0
        && cv::hasNonZero(mask.rowRange(mask.rows - bottomMargin, mask.rows))
        && cv::hasNonZero(mask.colRange(mask.cols - rightMargin, mask.cols))) {
        return mask;
    }
    const cv::Rect foreground = cv::boundingRect(mask);
    if (foreground.empty()) return {};

    // Keep the origin and trim only trailing background. Whole 2x2 blocks
    // keep the labeling traversal and foreground coordinates aligned.
    const cv::Point end = foreground.br();
    const int width = end.x + ((end.x < mask.cols) && (end.x & 1));
    const int height = end.y + ((end.y < mask.rows) && (end.y & 1));
    const size_t labelPixels = static_cast<size_t>(width) * height;
    return labelPixels <= pixels - pixels / 8 ? mask(cv::Rect(0, 0, width, height)) : mask;
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
template<bool Greater>
const uchar* findThresholdSample(const uchar* sample, const uchar* end, int threshold)
{
    const auto sign = _mm256_set1_epi8(static_cast<char>(0x80));
    const auto limit = _mm256_set1_epi8(static_cast<char>(threshold ^ 0x80));
    for (; end - sample >= 32; sample += 32) {
        const auto values = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(sample));
        const auto positive = _mm256_cmpgt_epi8(_mm256_xor_si256(values, sign), limit);
        const auto bits = static_cast<unsigned>(_mm256_movemask_epi8(positive));
        const auto selected = Greater ? bits : ~bits;
        if (selected != 0) return sample + std::countr_zero(selected);
    }
    while (sample != end && ((*sample > threshold) != Greater)) ++sample;
    return sample;
}
#endif

template<bool OnGray = false, bool Bright = true>
bool collectRunCandidates(const cv::Mat& mask, const DistortionP9Config& config,
    std::vector<DistortionP9Point>& candidates, int threshold = 0)
{
    constexpr std::size_t runLimit = 64 * 1024;
    if (mask.total() < 1024 * 1024 || mask.total() > static_cast<std::size_t>(std::numeric_limits<int>::max())) return false;

    struct Run {
        int start;
        int end;
        int row;
        std::size_t parent;
    };
    std::vector<Run> runs;
    runs.reserve(std::min(runLimit, static_cast<std::size_t>(mask.rows)));
    const auto rootOf = [&](std::size_t index) {
        while (runs[index].parent != index) {
            runs[index].parent = runs[runs[index].parent].parent;
            index = runs[index].parent;
        }
        return index;
    };
    std::size_t previousBegin = 0;
    int rightmost = 0;
    for (int row = 0; row < mask.rows; ++row) {
        const std::size_t currentBegin = runs.size();
        std::size_t previous = previousBegin;
        const auto* samples = mask.ptr<uchar>(row);
        const auto* end = samples + mask.cols;
        for (auto* cursor = samples; cursor < end;) {
            const uchar* first;
#if defined(_M_X64) && !defined(_M_ARM64EC)
            if constexpr (OnGray) {
                first = findThresholdSample<Bright>(cursor, end, threshold);
                if (first == end) break;
                cursor = findThresholdSample<!Bright>(first + 1, end, threshold);
            }
            else
#endif
            {
                // Thresholding and morphology produce a binary mask with values 0 and 255.
                first = static_cast<const uchar*>(std::memchr(cursor, 255, end - cursor));
                if (first == nullptr) break;
                const auto* hole = static_cast<const uchar*>(std::memchr(first, 0, end - first));
                cursor = hole != nullptr ? hole : end;
            }
            const int left = static_cast<int>(first - samples);
            const int right = static_cast<int>(cursor - samples);
            // The ends are exclusive, so equality covers diagonal contact on adjacent rows.
            while (previous < currentBegin && runs[previous].end < left) ++previous;
            if (runs.size() == runLimit) return false;
            std::size_t parent = runs.size();
            for (std::size_t neighbor = previous;
                neighbor < currentBegin && runs[neighbor].start <= right; ++neighbor) {
                const auto root = rootOf(neighbor);
                if (root < parent) {
                    if (parent < runs.size()) runs[parent].parent = root;
                    parent = root;
                }
                else if (root > parent) {
                    runs[root].parent = parent;
                }
            }
            runs.push_back({left, right, row, parent});
            if constexpr (OnGray) rightmost = std::max(rightmost, right);
        }
        previousBegin = currentBegin;
    }

    if constexpr (OnGray) {
        if (!runs.empty()) {
            const int bottom = runs.back().row + 1;
            const int width = rightmost + (rightmost < mask.cols && (rightmost & 1));
            const int height = bottom + (bottom < mask.rows && (bottom & 1));
            // Keep OpenCV labeling for the original small trimmed masks.
            const std::size_t pixels = static_cast<std::size_t>(width) * height;
            if (pixels < 1024 * 1024 && pixels <= mask.total() - mask.total() / 8) return false;
        }
    }

    struct Support {
        int left = std::numeric_limits<int>::max();
        int right = 0;
        int top = std::numeric_limits<int>::max();
        int bottom = 0;
        int area = 0;
        std::uint64_t sumX = 0;
        std::uint64_t sumY = 0;
        std::uint64_t firstBlock = std::numeric_limits<std::uint64_t>::max();
    };
    const std::uint64_t blocksPerRow = (static_cast<std::uint64_t>(mask.cols) + 1) / 2;
    std::vector<Support> components(runs.size());
    for (std::size_t i = 0; i < runs.size(); ++i) {
        const auto& run = runs[i];
        auto& component = components[rootOf(i)];
        const int count = run.end - run.start;
        component.left = std::min(component.left, run.start);
        component.right = std::max(component.right, run.end);
        component.top = std::min(component.top, run.row);
        component.bottom = std::max(component.bottom, run.row + 1);
        component.area += count;
        component.sumX += static_cast<std::uint64_t>(count) * (static_cast<std::uint64_t>(run.start) + run.end - 1) / 2;
        component.sumY += static_cast<std::uint64_t>(count) * run.row;
        component.firstBlock = std::min(component.firstBlock, blocksPerRow * (run.row / 2) + run.start / 2);
    }

    std::vector<const Support*> ordered;
    for (const auto& component : components) {
        if (component.area == 0) continue;
        const cv::Rect rect(component.left, component.top, component.right - component.left, component.bottom - component.top);
        if (isCandidateRect(rect, component.area, config)) ordered.push_back(&component);
    }
    // Match the first occupied 2x2 block order of OpenCV's 8-connected labels.
    std::sort(ordered.begin(), ordered.end(), [](const Support* a, const Support* b) {
        return a->firstBlock < b->firstBlock;
    });
    candidates.reserve(ordered.size());
    for (const auto* component : ordered) {
        DistortionP9Point point;
        point.id = static_cast<int>(candidates.size());
        point.boundingRect = cv::Rect(component->left, component->top,
            component->right - component->left, component->bottom - component->top);
        point.area = component->area;
        point.center = cv::Point2d(static_cast<double>(component->sumX) / component->area,
            static_cast<double>(component->sumY) / component->area);
        candidates.push_back(std::move(point));
    }
    return true;
}

std::vector<DistortionP9Point> collectLabelCandidates(const cv::Mat& labelMask, const DistortionP9Config& config)
{
    cv::Mat labels, stats, centroids;
    const int labelCount = cv::connectedComponentsWithStats(labelMask, labels, stats, centroids, 8, CV_32S);
    std::vector<DistortionP9Point> candidates;
    candidates.reserve(static_cast<size_t>(std::max(0, labelCount - 1)));
    for (int label = 1; label < labelCount; ++label) {
        cv::Rect rect(
            stats.at<int>(label, cv::CC_STAT_LEFT),
            stats.at<int>(label, cv::CC_STAT_TOP),
            stats.at<int>(label, cv::CC_STAT_WIDTH),
            stats.at<int>(label, cv::CC_STAT_HEIGHT));
        const int area = stats.at<int>(label, cv::CC_STAT_AREA);
        if (!isCandidateRect(rect, area, config)) {
            continue;
        }

        DistortionP9Point point;
        point.id = static_cast<int>(candidates.size());
        point.boundingRect = rect;
        point.area = area;
        point.center = cv::Point2d(centroids.at<double>(label, 0), centroids.at<double>(label, 1));
        candidates.push_back(std::move(point));
    }
    return candidates;
}

std::vector<DistortionP9Point> findCandidates(const cv::Mat& image, const DistortionP9Config& config)
{
    bool deferOtsu = false;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    deferOtsu = config.threshold < 0.0 && config.erodeIterations == 0 && config.dilateIterations == 0
        && image.total() >= 8 * 1024 * 1024
        && image.total() <= static_cast<std::size_t>(std::numeric_limits<int>::max())
        && cv::checkHardwareSupport(CV_CPU_AVX2);
#endif
    cv::Mat mask = makePointMask(image, config, deferOtsu);
    if (mask.empty()) return {};

    std::vector<DistortionP9Point> candidates;
    bool collected = false;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    if (deferOtsu) {
        const int kind = config.brightTarget ? cv::THRESH_BINARY : cv::THRESH_BINARY_INV;
        const double threshold = cv::threshold(mask, cv::noArray(), 0, 255,
            kind | cv::THRESH_OTSU | cv::THRESH_DRYRUN);
        collected = config.brightTarget
            ? collectRunCandidates<true, true>(mask, config, candidates, static_cast<int>(threshold))
            : collectRunCandidates<true, false>(mask, config, candidates, static_cast<int>(threshold));
        _mm256_zeroupper();
        if (!collected) {
            // Retain dense-mask fallback when the run budget is exhausted.
            cv::threshold(mask, mask, threshold, 255, kind);
        }
    }
#endif
    if (!collected) {
        const cv::Mat labelMask = trimLabelMask(mask);
        if (labelMask.empty()) return {};
        // Trimming trailing background cannot reduce the number of foreground runs.
        if (deferOtsu || !collectRunCandidates(labelMask, config, candidates)) {
            candidates = collectLabelCandidates(labelMask, config);
        }
    }
    if (config.maxCandidates > 0 && static_cast<int>(candidates.size()) > config.maxCandidates) {
        std::sort(candidates.begin(), candidates.end(), [](const auto& a, const auto& b) {
            return a.area > b.area;
        });
        candidates.resize(static_cast<size_t>(config.maxCandidates));
    }

    return candidates;
}

void assignCandidateNames(std::vector<DistortionP9Point>& candidates)
{
    std::sort(candidates.begin(), candidates.end(), [](const auto& a, const auto& b) {
        const double rowTolerance = std::max(a.boundingRect.height, b.boundingRect.height) * 0.8;
        if (std::abs(a.center.y - b.center.y) > rowTolerance) {
            return a.center.y < b.center.y;
        }
        return a.center.x < b.center.x;
    });

    for (int i = 0; i < static_cast<int>(candidates.size()); ++i) {
        candidates[static_cast<size_t>(i)].id = i;
        candidates[static_cast<size_t>(i)].name = "Candidate_" + std::to_string(i + 1);
    }
}

cv::Point2d normalizeAxis(cv::Point2d axis)
{
    const double length = std::hypot(axis.x, axis.y);
    if (length <= Epsilon) {
        return cv::Point2d(1.0, 0.0);
    }

    return axis * (1.0 / length);
}

std::pair<cv::Point2d, cv::Point2d> estimateSortAxes(const std::vector<DistortionP9Point>& candidates, bool usePca)
{
    if (!usePca || candidates.size() < 2) {
        return { cv::Point2d(1.0, 0.0), cv::Point2d(0.0, 1.0) };
    }

    cv::Mat data(static_cast<int>(candidates.size()), 2, CV_64F);
    for (int i = 0; i < static_cast<int>(candidates.size()); ++i) {
        data.at<double>(i, 0) = candidates[static_cast<size_t>(i)].center.x;
        data.at<double>(i, 1) = candidates[static_cast<size_t>(i)].center.y;
    }

    cv::PCA pca(data, cv::Mat(), cv::PCA::DATA_AS_ROW);
    if (pca.eigenvectors.rows < 2 || pca.eigenvectors.cols < 2) {
        return { cv::Point2d(1.0, 0.0), cv::Point2d(0.0, 1.0) };
    }

    cv::Point2d axis0(pca.eigenvectors.at<double>(0, 0), pca.eigenvectors.at<double>(0, 1));
    cv::Point2d axis1(pca.eigenvectors.at<double>(1, 0), pca.eigenvectors.at<double>(1, 1));

    cv::Point2d axisH = std::abs(axis0.x) >= std::abs(axis1.x) ? axis0 : axis1;
    cv::Point2d axisV = std::abs(axis0.x) >= std::abs(axis1.x) ? axis1 : axis0;

    axisH = normalizeAxis(axisH);
    axisV = normalizeAxis(axisV);
    if (axisH.x < 0.0) {
        axisH *= -1.0;
    }
    if (axisV.y < 0.0) {
        axisV *= -1.0;
    }

    return { axisH, axisV };
}

double projectPoint(const cv::Point2d& point, const cv::Point2d& axis)
{
    return point.x * axis.x + point.y * axis.y;
}

std::vector<DistortionP9Point> selectAndSortGrid(std::vector<DistortionP9Point> candidates, const DistortionP9Config& config)
{
    const int expectedCount = config.expectedRows * config.expectedCols;
    if (expectedCount <= 0 || static_cast<int>(candidates.size()) < expectedCount) {
        return {};
    }

    if (static_cast<int>(candidates.size()) > expectedCount) {
        std::sort(candidates.begin(), candidates.end(), [](const auto& a, const auto& b) {
            if (a.area != b.area) {
                return a.area > b.area;
            }
            return a.center.y < b.center.y;
        });
        candidates.resize(static_cast<size_t>(expectedCount));
    }

    const auto axes = estimateSortAxes(candidates, config.sortWithPca);
    const cv::Point2d axisH = axes.first;
    const cv::Point2d axisV = axes.second;

    std::sort(candidates.begin(), candidates.end(), [&](const auto& a, const auto& b) {
        return projectPoint(a.center, axisV) < projectPoint(b.center, axisV);
    });

    std::vector<DistortionP9Point> ordered;
    ordered.reserve(static_cast<size_t>(expectedCount));
    for (int row = 0; row < config.expectedRows; ++row) {
        const int start = row * config.expectedCols;
        const int end = start + config.expectedCols;
        std::vector<DistortionP9Point> rowPoints(candidates.begin() + start, candidates.begin() + end);
        std::sort(rowPoints.begin(), rowPoints.end(), [&](const auto& a, const auto& b) {
            return projectPoint(a.center, axisH) < projectPoint(b.center, axisH);
        });

        for (int col = 0; col < static_cast<int>(rowPoints.size()); ++col) {
            DistortionP9Point point = rowPoints[static_cast<size_t>(col)];
            const int id = row * config.expectedCols + col;
            point.id = id;
            point.row = row;
            point.col = col;
            point.name = id >= 0 && id < static_cast<int>(PointNames.size())
                ? PointNames[static_cast<size_t>(id)]
                : ("P" + std::to_string(id));
            ordered.push_back(std::move(point));
        }
    }

    return ordered;
}

double distance(const cv::Point2d& a, const cv::Point2d& b)
{
    return std::hypot(a.x - b.x, a.y - b.y);
}

double safePercent(double numerator, double denominator, double scale = 100.0)
{
    return std::abs(denominator) <= Epsilon ? 0.0 : numerator / denominator * scale;
}

double signedDistanceToLine(const cv::Point2d& point, const cv::Point2d& lineStart, const cv::Point2d& lineEnd)
{
    const cv::Point2d edge = lineEnd - lineStart;
    const double length = std::hypot(edge.x, edge.y);
    if (length <= Epsilon) {
        return 0.0;
    }

    const cv::Point2d delta = point - lineStart;
    return (edge.x * delta.y - edge.y * delta.x) / length;
}

DistortionP9Metric calculateMetrics(const std::vector<DistortionP9Point>& points, int tvCalcWay)
{
    DistortionP9Metric metrics;
    if (points.size() != 9) {
        return metrics;
    }

    std::array<std::array<cv::Point2d, 3>, 3> grid{};
    for (const DistortionP9Point& point : points) {
        if (point.row >= 0 && point.row < 3 && point.col >= 0 && point.col < 3) {
            grid[static_cast<size_t>(point.row)][static_cast<size_t>(point.col)] = point.center;
        }
    }

    metrics.topWidth = distance(grid[0][0], grid[0][2]);
    metrics.middleWidth = distance(grid[1][0], grid[1][2]);
    metrics.bottomWidth = distance(grid[2][0], grid[2][2]);
    metrics.leftHeight = distance(grid[0][0], grid[2][0]);
    metrics.centerHeight = distance(grid[0][1], grid[2][1]);
    metrics.rightHeight = distance(grid[0][2], grid[2][2]);
    metrics.gridWidth = (metrics.topWidth + metrics.middleWidth + metrics.bottomWidth) / 3.0;
    metrics.gridHeight = (metrics.leftHeight + metrics.centerHeight + metrics.rightHeight) / 3.0;

    const double tvScale = tvCalcWay == 1 ? 50.0 : 100.0;
    metrics.horizontalTvPercent = safePercent(((metrics.topWidth + metrics.bottomWidth) * 0.5) - metrics.middleWidth, metrics.middleWidth, tvScale);
    metrics.verticalTvPercent = safePercent(((metrics.leftHeight + metrics.rightHeight) * 0.5) - metrics.centerHeight, metrics.centerHeight, tvScale);

    metrics.topPercent = safePercent(signedDistanceToLine(grid[0][1], grid[0][0], grid[0][2]), metrics.gridHeight);
    metrics.bottomPercent = safePercent(-signedDistanceToLine(grid[2][1], grid[2][0], grid[2][2]), metrics.gridHeight);
    metrics.leftPercent = safePercent(-signedDistanceToLine(grid[1][0], grid[0][0], grid[2][0]), metrics.gridWidth);
    metrics.rightPercent = safePercent(signedDistanceToLine(grid[1][2], grid[0][2], grid[2][2]), metrics.gridWidth);

    metrics.keystoneHorizontalPercent = safePercent(metrics.topWidth - metrics.bottomWidth, metrics.gridWidth);
    metrics.keystoneVerticalPercent = safePercent(metrics.leftHeight - metrics.rightHeight, metrics.gridHeight);
    return metrics;
}

bool recoverAutoThresholdGrid(const cv::Mat& image, const DistortionP9Config& config, DistortionP9Result& result)
{
    if (config.threshold >= 0.0 || config.expectedRows != 3 || config.expectedCols != 3
        || config.minRectSize != 40 || config.maxRectSize != 400
        || config.minArea != 0 || config.maxArea != 0
        || config.erodeKernel != 3 || config.erodeIterations != 0
        || config.dilateIterations != 0 || config.maxCandidates != 64
        || !config.sortWithPca) {
        return false;
    }

    const nlohmann::json gridConfig = {
        { "expectedRows", 3 }, { "expectedCols", 3 }, { "brightTarget", config.brightTarget }
    };
    const nlohmann::json gridResult = calculateGridDistortionV2(image, gridConfig);
    if (!gridResult.value("success", false) || !gridResult.contains("points")
        || !gridResult["points"].is_array() || gridResult["points"].size() != 9) {
        return false;
    }

    std::vector<DistortionP9Point> recovered;
    recovered.reserve(9);
    for (const auto& measured : gridResult["points"]) {
        DistortionP9Point point;
        point.id = measured.value("id", -1);
        point.row = measured.value("row", -1);
        point.col = measured.value("col", -1);
        point.name = measured.value("name", "");
        point.center = cv::Point2d(measured.value("x", 0.0), measured.value("y", 0.0));
        point.area = cv::saturate_cast<int>(measured.value("area", 0.0));
        if (point.id != static_cast<int>(recovered.size()) || point.row != point.id / 3
            || point.col != point.id % 3 || !std::isfinite(point.center.x)
            || !std::isfinite(point.center.y)) {
            return false;
        }
        recovered.push_back(std::move(point));
    }

    result.points = std::move(recovered);
    result.candidatePoints.clear();
    result.candidateCount = gridResult.value("candidateCount", 9);
    result.metrics = calculateMetrics(result.points, config.tvCalcWay);
    result.success = true;
    result.statusCode = "ok_with_warnings";
    result.message = "ok";
    result.warnings.push_back("The complete 3x3 grid was recovered with adaptive localization.");
    for (const auto& warning : gridResult["warnings"]) {
        result.warnings.push_back(warning.get<std::string>());
    }
    return true;
}

} // namespace

DistortionP9Result calculateDistortionP9(const cv::Mat& img, const DistortionP9Config& config)
{
    DistortionP9Result result;
    result.imageSize = img.empty() ? cv::Size() : cv::Size(img.cols, img.rows);

    if (img.empty() || (img.channels() != 1 && img.channels() != 3 && img.channels() != 4)) {
        result.statusCode = "invalid_image";
        result.message = "Invalid image or unsupported channel count.";
        return result;
    }

    DistortionP9Config effectiveConfig = config;
    effectiveConfig.expectedRows = std::max(1, effectiveConfig.expectedRows);
    effectiveConfig.expectedCols = std::max(1, effectiveConfig.expectedCols);

    std::vector<DistortionP9Point> candidates = findCandidates(img, effectiveConfig);
    result.candidateCount = static_cast<int>(candidates.size());
    result.candidatePoints = candidates;
    assignCandidateNames(result.candidatePoints);

    const int expectedCount = effectiveConfig.expectedRows * effectiveConfig.expectedCols;
    if (expectedCount <= 0) {
        result.statusCode = "invalid_grid_size";
        result.message = "Invalid grid size.";
        return result;
    }

    if (result.candidateCount == 0) {
        if (recoverAutoThresholdGrid(img, effectiveConfig, result)) {
            return result;
        }
        result.statusCode = "no_candidates";
        result.message = "No valid point candidates were detected. Check ROI, threshold, target polarity, or point size limits.";
        return result;
    }

    if (result.candidateCount < expectedCount) {
        if (recoverAutoThresholdGrid(img, effectiveConfig, result)) {
            return result;
        }
        result.statusCode = "too_few_candidates";
        result.message = "Detected fewer candidates than the expected point grid. Some points may be too dim, missing, outside ROI, or filtered by size.";
        return result;
    }

    if (result.candidateCount > expectedCount) {
        result.warnings.push_back("Detected more candidates than expected. The algorithm selected the largest grid-sized set; check light leakage, reflections, or false bright regions.");
    }

    result.points = selectAndSortGrid(std::move(candidates), effectiveConfig);
    if (static_cast<int>(result.points.size()) != expectedCount) {
        result.statusCode = "grid_sort_failed";
        result.message = "Unable to sort candidates into the expected point grid. Check false positives, grid rotation, or ROI coverage.";
        return result;
    }

    result.metrics = calculateMetrics(result.points, effectiveConfig.tvCalcWay);
    result.success = true;
    result.statusCode = result.warnings.empty() ? "ok" : "ok_with_warnings";
    result.message = "ok";
    return result;
}

} // namespace distortion
} // namespace cvcore
