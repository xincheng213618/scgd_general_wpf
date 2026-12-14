// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "ghost_detection.h"

#include <nlohmann/json.hpp>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <exception>
#include <limits>
#include <numeric>
#include <utility>

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <immintrin.h>
#endif

namespace cvcore {
namespace ghost {

namespace {

constexpr double Epsilon = 1e-9;
constexpr int MaximumGridSources = 100000;
constexpr int MaximumMorphologyKernel = 4095;
constexpr int MaximumSourcePadding = (MaximumMorphologyKernel - 1) / 2;
constexpr int MaximumBackgroundKernel = 511;
constexpr int MaximumScaleLevels = 8;
static_assert(MaximumScaleLevels <= std::numeric_limits<unsigned char>::digits);
constexpr int ExposureHistogramBins = 4096;
constexpr double Pi = 3.14159265358979323846;

struct Component
{
    int label = 0;
    cv::Rect boundingRectInRoi;
    cv::Point2d centerInRoi;
    int area = 0;
    double meanIntensity = 0.0;
    double peakIntensity = 0.0;
};

struct ComponentLimits
{
    int minArea = 0;
    int maxArea = 0;
    int minSize = 0;
    int maxSize = 0;
};

bool isNormalizedThreshold(double value)
{
    return std::isfinite(value) && value >= 0.0 && value <= 1.0;
}

bool validateConfig(const GhostDetectionConfig& config, std::string& message)
{
    if (config.brightGridRows <= 0 || config.brightGridCols <= 0) {
        message = "Bright grid rows and columns must be positive.";
        return false;
    }
    if (config.brightGridRows > MaximumGridSources || config.brightGridCols > MaximumGridSources ||
        static_cast<std::int64_t>(config.brightGridRows) * config.brightGridCols > MaximumGridSources) {
        message = "Configured bright-source grid is too large.";
        return false;
    }
    if (config.brightThresholdMode == ThresholdMode::Fixed && !isNormalizedThreshold(config.brightThreshold)) {
        message = "Fixed bright threshold must be in the normalized range [0, 1].";
        return false;
    }
    if (config.ghostThresholdMode == ThresholdMode::Fixed && !isNormalizedThreshold(config.ghostThreshold)) {
        message = "Fixed ghost threshold must be in the normalized range [0, 1].";
        return false;
    }
    if (config.brightMinArea < 0 || config.brightMaxArea < 0 || config.ghostMinArea < 0 || config.ghostMaxArea < 0 ||
        config.brightMinSize < 0 || config.brightMaxSize < 0 || config.ghostMinSize < 0 || config.ghostMaxSize < 0) {
        message = "Component area and size limits cannot be negative.";
        return false;
    }
    if ((config.brightMaxArea > 0 && config.brightMaxArea < config.brightMinArea) ||
        (config.ghostMaxArea > 0 && config.ghostMaxArea < config.ghostMinArea) ||
        (config.brightMaxSize > 0 && config.brightMaxSize < config.brightMinSize) ||
        (config.ghostMaxSize > 0 && config.ghostMaxSize < config.ghostMinSize)) {
        message = "Maximum component limits must be zero (unbounded) or greater than or equal to minimum limits.";
        return false;
    }
    if (config.brightOpenKernel < 0 || config.brightCloseKernel < 0 ||
        config.ghostOpenKernel < 0 || config.ghostCloseKernel < 0 ||
        config.brightOpenKernel > MaximumMorphologyKernel || config.brightCloseKernel > MaximumMorphologyKernel ||
        config.ghostOpenKernel > MaximumMorphologyKernel || config.ghostCloseKernel > MaximumMorphologyKernel ||
        config.sourceMaskPadding < 0 || config.sourceMaskPadding > MaximumSourcePadding ||
        !std::isfinite(config.minDistanceFromBright) || config.minDistanceFromBright < 0.0 ||
        !std::isfinite(config.minRelativeIntensity) || config.minRelativeIntensity < 0.0 || config.maxCandidates < 0) {
        message = "Morphology, padding, distance, relative intensity, or candidate limits are invalid.";
        return false;
    }
    if (!std::isfinite(config.exposureLowPercentile) || !std::isfinite(config.exposureHighPercentile) ||
        config.exposureLowPercentile < 0.0 || config.exposureHighPercentile > 1.0 ||
        config.exposureLowPercentile >= config.exposureHighPercentile) {
        message = "Exposure percentiles must be finite, ordered, and within [0, 1].";
        return false;
    }
    if (config.backgroundKernel < 0 || config.backgroundKernel > MaximumBackgroundKernel ||
        !std::isfinite(config.backgroundSigma) || config.backgroundSigma < 0.0) {
        message = "Background kernel and sigma are invalid.";
        return false;
    }
    if (config.multiScaleLevels < 1 || config.multiScaleLevels > MaximumScaleLevels ||
        !std::isfinite(config.multiScaleFactor) || config.multiScaleFactor <= 1.0 || config.multiScaleFactor > 4.0 ||
        !std::isfinite(config.multiScaleThresholdFactor) ||
        config.multiScaleThresholdFactor < 0.5 || config.multiScaleThresholdFactor > 1.0) {
        message = "Multi-scale levels, scale factor, or threshold factor are invalid.";
        return false;
    }
    const bool automaticOpticalCenter = config.opticalCenter.x < 0.0 && config.opticalCenter.y < 0.0;
    const bool explicitOpticalCenter = config.opticalCenter.x >= 0.0 && config.opticalCenter.y >= 0.0;
    if (!std::isfinite(config.opticalCenter.x) || !std::isfinite(config.opticalCenter.y) ||
        (!automaticOpticalCenter && !explicitOpticalCenter) || !std::isfinite(config.minDirectionConfidence) ||
        config.minDirectionConfidence < 0.0 || config.minDirectionConfidence > 1.0) {
        message = "Optical center or directional confidence threshold is invalid.";
        return false;
    }
    if (!std::isfinite(config.minorSeverity) || !std::isfinite(config.majorSeverity) || !std::isfinite(config.criticalSeverity) ||
        config.minorSeverity < 0.0 || config.majorSeverity < config.minorSeverity || config.criticalSeverity < config.majorSeverity) {
        message = "Severity thresholds must be finite, non-negative, and ordered minor <= major <= critical.";
        return false;
    }
    return true;
}

bool resolveRoi(const cv::Mat& image, const cv::Rect& requested, cv::Rect& roi)
{
    if (requested.width == 0 && requested.height == 0) {
        roi = cv::Rect(0, 0, image.cols, image.rows);
        return true;
    }

    if (requested.x < 0 || requested.y < 0 || requested.width <= 0 || requested.height <= 0 ||
        requested.x > image.cols - requested.width || requested.y > image.rows - requested.height) {
        return false;
    }

    roi = requested;
    return true;
}

bool isSupportedGrayInput(const cv::Mat& image, int channel)
{
    return !image.empty() && (image.depth() == CV_8U || image.depth() == CV_16U)
        && (image.channels() == 1 || image.channels() == 3) && channel < image.channels();
}

void convertToNormalizedGray(const cv::Mat& image, int channel, cv::Mat& gray32)
{
    cv::Mat gray;
    if (image.channels() == 1) {
        gray = image;
    }
    else if (channel >= 0) {
        cv::extractChannel(image, gray, channel);
    }
    else {
        cv::cvtColor(image, gray, cv::COLOR_BGR2GRAY);
    }

    const double scale = gray.depth() == CV_8U ? (1.0 / 255.0) : (1.0 / 65535.0);
    gray.convertTo(gray32, CV_32F, scale);
}

double clamp01(double value)
{
    return std::max(0.0, std::min(1.0, value));
}

template <std::size_t Bins, bool Masked>
void addHistogramRows(const cv::Mat& gray, const cv::Mat& mask, const cv::Range& rows,
    std::array<std::uint64_t, Bins>& histogram)
{
    for (int y = rows.start; y < rows.end; ++y) {
        const float* grayRow = gray.ptr<float>(y);
        const uchar* maskRow = Masked ? mask.ptr<uchar>(y) : nullptr;
        for (int x = 0; x < gray.cols; ++x) {
            if constexpr (Masked) {
                if (maskRow[x] == 0) continue;
            }
            const int bin = cvRound(clamp01(grayRow[x]) * static_cast<double>(Bins - 1));
            ++histogram[static_cast<std::size_t>(std::max(0, std::min(static_cast<int>(Bins) - 1, bin)))];
        }
    }
}

template <std::size_t Bins>
std::array<std::uint64_t, Bins> makeHistogram(const cv::Mat& gray, const cv::Mat& mask)
{
    using Histogram = std::array<std::uint64_t, Bins>;
    const auto addRows = [&](const cv::Range& rows, Histogram& histogram) {
        if (mask.empty()) addHistogramRows<Bins, false>(gray, mask, rows, histogram);
        else addHistogramRows<Bins, true>(gray, mask, rows, histogram);
    };
    Histogram histogram{};
#if defined(_M_X64) && !defined(_M_ARM64EC)
    constexpr unsigned controlMask = 0xFFC0;
    constexpr unsigned defaultControls = 0x1F80;
    constexpr int maxStripes = 8;
    const unsigned controls = _mm_getcsr() & controlMask;
    const int stripes = std::min({gray.rows, cv::getNumThreads(), maxStripes});
    // cvRound observes each thread's floating-point rounding controls.
    if (controls == defaultControls && stripes > 1 && gray.total() >= 512 * 1024) {
        std::vector<Histogram> blocks(static_cast<std::size_t>(stripes));
        std::array<bool, maxStripes> filled{};
        const auto fill = [&](int stripe) {
            const int start = static_cast<int>(static_cast<std::int64_t>(stripe) * gray.rows / stripes);
            const int end = static_cast<int>(static_cast<std::int64_t>(stripe + 1) * gray.rows / stripes);
            addRows(cv::Range(start, end), blocks[stripe]);
            filled[stripe] = true;
        };
        cv::parallel_for_(cv::Range(0, stripes), [&](const cv::Range& jobs) {
            if ((_mm_getcsr() & controlMask) != controls) return;
            for (int stripe = jobs.start; stripe < jobs.end; ++stripe) fill(stripe);
        }, stripes);
        for (int stripe = 0; stripe < stripes; ++stripe) {
            // Finish stripes skipped by workers under the caller's controls.
            if (!filled[stripe]) fill(stripe);
            for (std::size_t i = 0; i < Bins; ++i) histogram[i] += blocks[stripe][i];
        }
        return histogram;
    }
#endif
    addRows(cv::Range(0, gray.rows), histogram);
    return histogram;
}

double histogramPercentile(const std::array<std::uint64_t, ExposureHistogramBins>& histogram, std::uint64_t total, double percentile)
{
    if (total == 0) {
        return 0.0;
    }

    const std::uint64_t rank = static_cast<std::uint64_t>(std::floor(percentile * static_cast<double>(total - 1)));
    std::uint64_t cumulative = 0;
    for (int bin = 0; bin < ExposureHistogramBins; ++bin) {
        cumulative += histogram[static_cast<size_t>(bin)];
        if (cumulative > rank) {
            return static_cast<double>(bin) / static_cast<double>(ExposureHistogramBins - 1);
        }
    }
    return 1.0;
}

bool normalizeExposureByPercentile(
    cv::Mat& gray32,
    double lowPercentile,
    double highPercentile,
    double& lowUsed,
    double& highUsed)
{
    const auto histogram = makeHistogram<ExposureHistogramBins>(gray32, {});
    const auto total = static_cast<std::uint64_t>(gray32.total());
    lowUsed = histogramPercentile(histogram, total, lowPercentile);
    highUsed = histogramPercentile(histogram, total, highPercentile);
    if (highUsed - lowUsed <= Epsilon) {
        return false;
    }

    gray32.convertTo(gray32, CV_32F, 1.0 / (highUsed - lowUsed), -lowUsed / (highUsed - lowUsed));
    cv::max(gray32, 0.0, gray32);
    cv::min(gray32, 1.0, gray32);
    return true;
}

int scaledOddKernel(int baseKernel, double scale)
{
    int kernel = std::max(3, cvRound(static_cast<double>(baseKernel) * scale));
    if (kernel % 2 == 0) {
        ++kernel;
    }
    return std::min(MaximumBackgroundKernel, kernel);
}

struct ResponseFilter
{
    int kernel = 0;
    double sigma = 0.0;
};

ResponseFilter responseFilter(const GhostDetectionConfig& config, int level)
{
    const double levelScale = std::pow(config.multiScaleFactor, level);
    if (config.backgroundKernel > 1) {
        return {
            scaledOddKernel(config.backgroundKernel, levelScale),
            config.backgroundSigma > 0.0 ? config.backgroundSigma * levelScale : 0.0
        };
    }
    return { level == 0 ? 0 : scaledOddKernel(3, levelScale), 0.0 };
}

cv::Mat makeAnalysisResponse(const cv::Mat& gray32, const ResponseFilter& filter, bool subtractBackground)
{
    if (filter.kernel == 0) {
        return gray32;
    }

    cv::Mat response;
    cv::GaussianBlur(gray32, response, cv::Size(filter.kernel, filter.kernel),
        filter.sigma, filter.sigma, cv::BORDER_REPLICATE);
    if (subtractBackground) {
        cv::subtract(gray32, response, response);
        cv::max(response, 0.0, response);
    }
    return response;
}

bool hasManyScaleResponses(const GhostDetectionConfig& config, std::size_t pixels)
{
    constexpr int minimumDistinctResponses = 5;
    if (config.multiScaleLevels < minimumDistinctResponses || pixels < 1024 * 1024) {
        return false;
    }

    ResponseFilter previousFilter;
    int distinct = 0;
    for (int level = 0; level < config.multiScaleLevels; ++level) {
        const ResponseFilter filter = responseFilter(config, level);
        if (level == 0 || filter.kernel != previousFilter.kernel || filter.sigma != previousFilter.sigma) {
            if (++distinct == minimumDistinctResponses) return true;
        }
        previousFilter = filter;
    }
    return false;
}

int normalizedOddKernel(int value)
{
    if (value <= 1) {
        return 0;
    }
    return value % 2 == 0 ? value + 1 : value;
}

void applyMorphology(cv::Mat& mask, int openKernel, int closeKernel)
{
    const int openSize = normalizedOddKernel(openKernel);
    if (openSize > 1) {
        const cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(openSize, openSize));
        cv::morphologyEx(mask, mask, cv::MORPH_OPEN, kernel);
    }

    const int closeSize = normalizedOddKernel(closeKernel);
    if (closeSize > 1) {
        const cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(closeSize, closeSize));
        cv::morphologyEx(mask, mask, cv::MORPH_CLOSE, kernel);
    }
}

using OtsuHistogram = std::array<std::uint64_t, 256>;
constexpr std::uint64_t MaximumExactOtsuPixels = (std::uint64_t{1} << 53) / 255;

double otsuThreshold(const OtsuHistogram& histogram, std::uint64_t total, double weightedSum)
{
    if (total == 0) {
        return 1.0;
    }

    std::uint64_t backgroundWeight = 0;
    double backgroundSum = 0.0;
    double bestVariance = -1.0;
    int bestThreshold = 0;
    for (int threshold = 0; threshold < 256; ++threshold) {
        const std::uint64_t count = histogram[static_cast<size_t>(threshold)];
        backgroundWeight += count;
        backgroundSum += static_cast<double>(threshold) * static_cast<double>(count);
        if (backgroundWeight == 0) {
            continue;
        }

        const std::uint64_t foregroundWeight = total - backgroundWeight;
        if (foregroundWeight == 0) {
            break;
        }

        const double backgroundMean = backgroundSum / static_cast<double>(backgroundWeight);
        const double foregroundMean = (weightedSum - backgroundSum) / static_cast<double>(foregroundWeight);
        const double meanDelta = backgroundMean - foregroundMean;
        const double variance = static_cast<double>(backgroundWeight) * static_cast<double>(foregroundWeight) * meanDelta * meanDelta;
        if (variance > bestVariance) {
            bestVariance = variance;
            bestThreshold = threshold;
        }
    }

    return static_cast<double>(bestThreshold) / 255.0;
}

double otsuThreshold(const OtsuHistogram& histogram)
{
    std::uint64_t total = 0;
    double weightedSum = 0.0;
    // All integer contributions and intermediate sums fit exactly in double.
    for (int bin = 0; bin < 256; ++bin) {
        const auto count = histogram[static_cast<std::size_t>(bin)];
        total += count;
        weightedSum += static_cast<double>(count) * bin;
    }
    return otsuThreshold(histogram, total, weightedSum);
}

double automaticOtsuThreshold(const cv::Mat& gray32, const cv::Mat& validMask)
{
    if (gray32.total() <= MaximumExactOtsuPixels) {
        return otsuThreshold(makeHistogram<256>(gray32, validMask));
    }
    OtsuHistogram histogram{};
    std::uint64_t total = 0;
    double weightedSum = 0.0;
    for (int y = 0; y < gray32.rows; ++y) {
        const float* grayRow = gray32.ptr<float>(y);
        const uchar* maskRow = validMask.empty() ? nullptr : validMask.ptr<uchar>(y);
        for (int x = 0; x < gray32.cols; ++x) {
            if (maskRow != nullptr && maskRow[x] == 0) {
                continue;
            }

            const double value = std::max(0.0, std::min(1.0, static_cast<double>(grayRow[x])));
            const int bin = std::max(0, std::min(255, cvRound(value * 255.0)));
            histogram[static_cast<size_t>(bin)]++;
            total++;
            weightedSum += static_cast<double>(bin);
        }
    }
    return otsuThreshold(histogram, total, weightedSum);
}

cv::Mat thresholdMask(const cv::Mat& gray32, double threshold, int openKernel, int closeKernel)
{
    cv::Mat mask;
    cv::compare(gray32, cv::Scalar::all(threshold), mask, cv::CMP_GT);
    applyMorphology(mask, openKernel, closeKernel);
    return mask;
}

bool isWithinLimits(const cv::Rect& rect, int area, const ComponentLimits& limits)
{
    if (rect.width <= 0 || rect.height <= 0 || area <= 0 || area < limits.minArea) {
        return false;
    }
    if (limits.maxArea > 0 && area > limits.maxArea) {
        return false;
    }

    const int minSide = std::min(rect.width, rect.height);
    const int maxSide = std::max(rect.width, rect.height);
    if (minSide < limits.minSize) {
        return false;
    }
    return limits.maxSize <= 0 || maxSide <= limits.maxSize;
}

std::vector<Component> findComponents(
    const cv::Mat& gray32,
    const cv::Mat& mask,
    const ComponentLimits& limits,
    cv::Mat& labels)
{
    cv::Mat stats;
    cv::Mat centroids;
    const int labelCount = cv::connectedComponentsWithStats(mask, labels, stats, centroids, 8, CV_32S);

    std::vector<Component> components;
    components.reserve(static_cast<size_t>(std::max(0, labelCount - 1)));
    for (int label = 1; label < labelCount; ++label) {
        const cv::Rect rect(
            stats.at<int>(label, cv::CC_STAT_LEFT),
            stats.at<int>(label, cv::CC_STAT_TOP),
            stats.at<int>(label, cv::CC_STAT_WIDTH),
            stats.at<int>(label, cv::CC_STAT_HEIGHT));
        const int area = stats.at<int>(label, cv::CC_STAT_AREA);
        if (!isWithinLimits(rect, area, limits)) {
            continue;
        }

        const cv::Mat labelRoi = labels(rect);
        const cv::Mat grayRoi = gray32(rect);
        cv::Mat componentMask;
        cv::compare(labelRoi, cv::Scalar(label), componentMask, cv::CMP_EQ);
        double peak = 0.0;
        cv::minMaxLoc(grayRoi, nullptr, &peak, nullptr, nullptr, componentMask);

        Component component;
        component.label = label;
        component.boundingRectInRoi = rect;
        component.centerInRoi = cv::Point2d(centroids.at<double>(label, 0), centroids.at<double>(label, 1));
        component.area = area;
        component.meanIntensity = cv::mean(grayRoi, componentMask)[0];
        component.peakIntensity = peak;
        components.push_back(std::move(component));
    }
    return components;
}

void selectAndOrderBrightComponents(std::vector<Component>& components, int rows, int cols, std::vector<std::string>& warnings)
{
    const int expectedCount = rows * cols;
    if (static_cast<int>(components.size()) > expectedCount) {
        std::sort(components.begin(), components.end(), [](const Component& a, const Component& b) {
            if (a.meanIntensity != b.meanIntensity) {
                return a.meanIntensity > b.meanIntensity;
            }
            if (a.peakIntensity != b.peakIntensity) {
                return a.peakIntensity > b.peakIntensity;
            }
            return a.area > b.area;
        });
        components.resize(static_cast<size_t>(expectedCount));
        warnings.push_back("More bright-source components than expected were detected; the strongest grid-sized set was selected.");
    }
    else if (static_cast<int>(components.size()) < expectedCount) {
        warnings.push_back("Fewer bright-source components than the configured grid were detected.");
    }

    std::sort(components.begin(), components.end(), [](const Component& a, const Component& b) {
        if (a.centerInRoi.y != b.centerInRoi.y) {
            return a.centerInRoi.y < b.centerInRoi.y;
        }
        return a.centerInRoi.x < b.centerInRoi.x;
    });

    if (static_cast<int>(components.size()) == expectedCount) {
        for (int row = 0; row < rows; ++row) {
            const auto first = components.begin() + static_cast<std::ptrdiff_t>(row * cols);
            const auto last = first + cols;
            std::sort(first, last, [](const Component& a, const Component& b) {
                return a.centerInRoi.x < b.centerInRoi.x;
            });
        }
    }
}

cv::Rect offsetRect(const cv::Rect& rect, const cv::Point& offset)
{
    return cv::Rect(rect.x + offset.x, rect.y + offset.y, rect.width, rect.height);
}

std::vector<BrightSource> makeBrightSources(const std::vector<Component>& components, const cv::Rect& roi, int gridCols)
{
    std::vector<BrightSource> sources;
    sources.reserve(components.size());
    for (int i = 0; i < static_cast<int>(components.size()); ++i) {
        const Component& component = components[static_cast<size_t>(i)];
        BrightSource source;
        source.id = i + 1;
        source.gridRow = i / gridCols;
        source.gridCol = i % gridCols;
        source.centerInRoi = component.centerInRoi;
        source.center = component.centerInRoi + cv::Point2d(roi.x, roi.y);
        source.boundingRectInRoi = component.boundingRectInRoi;
        source.boundingRect = offsetRect(component.boundingRectInRoi, roi.tl());
        source.area = component.area;
        source.meanIntensity = component.meanIntensity;
        source.peakIntensity = component.peakIntensity;
        sources.push_back(std::move(source));
    }
    return sources;
}

struct GhostValidity
{
    cv::Mat valid;
    cv::Mat excluded;
    cv::Rect excludedBounds;
};

GhostValidity makeValidGhostMask(const cv::Mat& labels, const std::vector<Component>& sources,
    int padding, bool retainExcluded)
{
    const cv::Size roiSize = labels.size();
    const cv::Rect full(0, 0, roiSize.width, roiSize.height);

    cv::Rect sourceBounds;
    for (const auto& source : sources) sourceBounds |= source.boundingRectInRoi;
    const int x = sourceBounds.x - std::min(sourceBounds.x, padding);
    const int y = sourceBounds.y - std::min(sourceBounds.y, padding);
    const auto end = sourceBounds.br();
    const int right = end.x + std::min(roiSize.width - end.x, padding);
    const int bottom = end.y + std::min(roiSize.height - end.y, padding);
    cv::Rect exclusionBounds(x, y, right - x, bottom - y);
    const auto fullPixels = labels.total();
    const auto exclusionPixels = static_cast<std::size_t>(exclusionBounds.width) * exclusionBounds.height;
    if (!retainExcluded || exclusionPixels > fullPixels / 2) exclusionBounds = full;

    // The dilation radius cannot reach beyond these expanded source bounds.
    cv::Mat exclusion = cv::Mat::zeros(exclusionBounds.size(), CV_8U);
    for (const Component& source : sources) {
        const cv::Rect& rect = source.boundingRectInRoi;
        const cv::Mat labelRoi = labels(rect);
        cv::Mat exclusionRoi = exclusion(rect - exclusionBounds.tl());
        for (int row = 0; row < rect.height; ++row) {
            const int* labelRow = labelRoi.ptr<int>(row);
            uchar* exclusionRow = exclusionRoi.ptr<uchar>(row);
            for (int col = 0; col < rect.width; ++col) {
                if (labelRow[col] == source.label) exclusionRow[col] = 255;
            }
        }
    }

    if (padding > 0) {
        const int kernelSize = padding * 2 + 1;
        const cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(kernelSize, kernelSize));
        cv::dilate(exclusion, exclusion, kernel);
    }
    if (exclusionBounds == full) {
        cv::bitwise_not(exclusion, exclusion);
        return {std::move(exclusion), {}, {}};
    }
    cv::Mat valid(roiSize, CV_8U, cv::Scalar(255));
    cv::Mat output = valid(exclusionBounds);
    cv::bitwise_not(exclusion, output);
    return {std::move(valid), std::move(exclusion), exclusionBounds};
}

cv::Mat prepareGhostThreshold(const cv::Mat& analysisGray, const GhostDetectionConfig& config,
    GhostDetectionResult& result)
{
    const bool reuseHistogram = config.brightThresholdMode == ThresholdMode::Automatic
        && config.ghostThresholdMode == ThresholdMode::Automatic
        && analysisGray.total() >= 1024 * 1024 && analysisGray.total() <= MaximumExactOtsuPixels;
    OtsuHistogram histogram{};
    if (reuseHistogram) {
        histogram = makeHistogram<256>(analysisGray, {});
        result.brightThresholdUsed = otsuThreshold(histogram);
    }
    else {
        result.brightThresholdUsed = config.brightThresholdMode == ThresholdMode::Fixed
            ? config.brightThreshold
            : automaticOtsuThreshold(analysisGray, {});
    }
    cv::Mat brightMask = thresholdMask(analysisGray, result.brightThresholdUsed, config.brightOpenKernel, config.brightCloseKernel);

    const ComponentLimits brightLimits = {
        config.brightMinArea,
        config.brightMaxArea,
        config.brightMinSize,
        config.brightMaxSize
    };
    cv::Mat brightLabels;
    const std::vector<Component> allBrightComponents = findComponents(analysisGray, brightMask, brightLimits, brightLabels);
    brightMask.release();
    if (allBrightComponents.empty()) {
        result.statusCode = "no_bright_sources";
        result.message = "No bright source matched the configured threshold and size limits.";
        return {};
    }

    std::vector<Component> brightComponents = allBrightComponents;
    selectAndOrderBrightComponents(brightComponents, config.brightGridRows, config.brightGridCols, result.warnings);
    result.brightSources = makeBrightSources(brightComponents, result.roi, config.brightGridCols);
    result.referenceBrightMeanIntensity = std::accumulate(
        result.brightSources.begin(), result.brightSources.end(), 0.0,
        [](double total, const BrightSource& source) { return total + source.meanIntensity; }) /
        static_cast<double>(result.brightSources.size());

    auto masks = makeValidGhostMask(brightLabels, allBrightComponents, config.sourceMaskPadding, reuseHistogram);
    brightLabels.release();
    cv::Mat validGhostMask = std::move(masks.valid);
    result.backgroundMeanIntensity = cv::mean(analysisGray, validGhostMask)[0];
    if (!masks.excluded.empty()) {
        // The ghost threshold uses the same response with source pixels omitted.
        const auto excluded = makeHistogram<256>(analysisGray(masks.excludedBounds), masks.excluded);
        for (std::size_t bin = 0; bin < histogram.size(); ++bin) histogram[bin] -= excluded[bin];
        result.ghostThresholdUsed = otsuThreshold(histogram);
        masks.excluded.release();
    }
    else {
        result.ghostThresholdUsed = config.ghostThresholdMode == ThresholdMode::Fixed
            ? config.ghostThreshold
            : automaticOtsuThreshold(analysisGray, validGhostMask);
    }
    return validGhostMask;
}

struct GhostScaleMasks
{
    cv::Mat combined;
    std::vector<cv::Mat> individual;
    std::array<int, MaximumScaleLevels> votesPerBit{};
    int unique = 0;
    bool packed = false;

    void reserve(std::size_t levels)
    {
        if (!packed) individual.reserve(levels);
    }

    void clear()
    {
        combined.release();
        individual.clear();
        unique = 0;
    }
};

#if defined(_M_X64) && !defined(_M_ARM64EC)
// Each CV_8U pixel is a set of voting scales. Nonzero pixels form the union.
template<bool Initialize>
__declspec(noinline) void mergeScaleVotes(cv::Mat& combined, const cv::Mat& thresholdMask,
    const cv::Mat& validity, unsigned char bit)
{
    const auto vote = _mm256_set1_epi8(static_cast<char>(bit));
    for (int y = 0; y < combined.rows; ++y) {
        auto* result = combined.ptr<unsigned char>(y);
        const auto* selected = thresholdMask.ptr<unsigned char>(y);
        const auto* valid = validity.ptr<unsigned char>(y);
        int x = 0;
        for (; x <= combined.cols - 32; x += 32) {
            const auto chosen = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(selected + x));
            const auto allowed = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(valid + x));
            auto flags = _mm256_and_si256(_mm256_and_si256(chosen, allowed), vote);
            if constexpr (!Initialize) {
                const auto previous = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(result + x));
                flags = _mm256_or_si256(flags, previous);
            }
            _mm256_storeu_si256(reinterpret_cast<__m256i*>(result + x), flags);
        }
        for (; x < combined.cols; ++x) {
            const auto flags = static_cast<unsigned char>(selected[x] & valid[x] & bit);
            if constexpr (Initialize) result[x] = flags;
            else result[x] |= flags;
        }
    }
    _mm256_zeroupper();
}
#endif

void appendGhostScale(cv::Mat& response, const cv::Mat& validGhostMask, const GhostDetectionConfig& config,
    int level, double threshold, bool repeated, bool isPredicate, double& previousThreshold, GhostScaleMasks& masks)
{
    if (repeated && threshold == previousThreshold) {
        // Equal masks still contribute one vote per level.
        if (masks.packed) ++masks.votesPerBit[masks.unique - 1];
        else masks.individual.push_back(masks.individual.back());
        response.release();
        return;
    }
    previousThreshold = threshold;
    cv::Mat scaleMask;
    if (isPredicate) {
        scaleMask = std::move(response);
        applyMorphology(scaleMask, config.ghostOpenKernel, config.ghostCloseKernel);
    }
    else {
        scaleMask = thresholdMask(response, threshold, config.ghostOpenKernel, config.ghostCloseKernel);
        response.release();
    }
#if defined(_M_X64) && !defined(_M_ARM64EC)
    if (masks.packed) {
        const auto bit = static_cast<unsigned char>(1u << masks.unique);
        if (masks.unique == 0) {
            masks.combined.create(scaleMask.size(), CV_8U);
            mergeScaleVotes<true>(masks.combined, scaleMask, validGhostMask, bit);
        }
        else {
            mergeScaleVotes<false>(masks.combined, scaleMask, validGhostMask, bit);
        }
        masks.votesPerBit[masks.unique++] = 1;
        return;
    }
#endif
    cv::bitwise_and(scaleMask, validGhostMask, scaleMask);
    if (config.multiScaleLevels == 1) {
        masks.combined = scaleMask;
    }
    else if (level == 0) {
        scaleMask.copyTo(masks.combined);
    }
    else {
        cv::bitwise_or(masks.combined, scaleMask, masks.combined);
    }
    masks.individual.push_back(std::move(scaleMask));
}

std::string gradeForSeverity(double severity, const GhostDetectionConfig& config)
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
    return "trace";
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
constexpr auto voteByteMasks = [] {
    std::array<std::uint64_t, 256> masks{};
    for (unsigned selected = 0; selected < masks.size(); ++selected) {
        for (unsigned pixel = 0; pixel < 8; ++pixel) {
            if (selected & (1u << pixel)) masks[selected] |= std::uint64_t{0xff} << (8 * pixel);
        }
    }
    return masks;
}();

__declspec(noinline) int countSupportedScales(const Component& component, const cv::Mat& labels,
    const GhostScaleMasks& masks)
{
    constexpr std::uint64_t lowBitInEachByte = 0x0101010101010101;
    const cv::Rect& rect = component.boundingRectInRoi;
    const auto target = _mm256_set1_epi32(component.label);
    std::array<int, MaximumScaleLevels> counts{};
    for (int y = rect.y; y < rect.y + rect.height; ++y) {
        const int* labelRow = labels.ptr<int>(y) + rect.x;
        const auto* voteRow = masks.combined.ptr<unsigned char>(y) + rect.x;
        int x = 0;
        for (; x <= rect.width - 8; x += 8) {
            const auto labelGroup = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(labelRow + x));
            const unsigned matches = _mm256_movemask_ps(_mm256_castsi256_ps(_mm256_cmpeq_epi32(labelGroup, target)));
            if (matches == 0) continue;
            std::uint64_t votes = 0;
            std::memcpy(&votes, voteRow + x, sizeof(votes));
            votes &= voteByteMasks[matches];
            for (int bit = 0; bit < masks.unique; ++bit)
                counts[bit] += static_cast<int>(__popcnt64(votes & (lowBitInEachByte << bit)));
        }
        for (; x < rect.width; ++x) {
            if (labelRow[x] != component.label) continue;
            for (int bit = 0; bit < masks.unique; ++bit)
                counts[bit] += (voteRow[x] >> bit) & 1;
        }
    }
    _mm256_zeroupper();

    const int minimumOverlap = std::max(1, component.area / 10);
    int supportedScales = 0;
    for (int bit = 0; bit < masks.unique; ++bit) {
        if (counts[bit] >= minimumOverlap) supportedScales += masks.votesPerBit[bit];
    }
    return supportedScales;
}
#endif

double componentScaleSupport(
    const Component& component,
    const cv::Mat& labels,
    const GhostScaleMasks& masks,
    int levelCount)
{
#if defined(_M_X64) && !defined(_M_ARM64EC)
    if (masks.packed)
        return static_cast<double>(countSupportedScales(component, labels, masks)) / static_cast<double>(levelCount);
#endif
    const auto& scaleMasks = masks.individual;
    // A single level contains every pixel of each union component.
    if (scaleMasks.size() <= 1) {
        return 1.0;
    }

    const cv::Rect& rect = component.boundingRectInRoi;
    cv::Mat componentMask;
    cv::compare(labels(rect), cv::Scalar(component.label), componentMask, cv::CMP_EQ);
    const int minimumOverlap = std::max(1, component.area / 10);
    int supportedScales = 0;
    for (const cv::Mat& scaleMask : scaleMasks) {
        cv::Mat overlap;
        cv::bitwise_and(scaleMask(rect), componentMask, overlap);
        if (cv::countNonZero(overlap) >= minimumOverlap) {
            supportedScales++;
        }
    }
    return static_cast<double>(supportedScales) / static_cast<double>(scaleMasks.size());
}

std::vector<GhostCandidate> makeGhostCandidates(
    const std::vector<Component>& components,
    const std::vector<BrightSource>& brightSources,
    const cv::Rect& roi,
    double backgroundMean,
    double referenceBrightMean,
    const cv::Mat& labels,
    const GhostScaleMasks& scaleMasks,
    const GhostDetectionConfig& config,
    bool& truncated)
{
    const double referenceDelta = std::max(Epsilon, referenceBrightMean - backgroundMean);
    std::vector<GhostCandidate> candidates;
    candidates.reserve(components.size());
    for (const Component& component : components) {
        double nearestDistance = std::numeric_limits<double>::infinity();
        const BrightSource* nearestSource = nullptr;
        for (const BrightSource& source : brightSources) {
            const double distance = cv::norm(component.centerInRoi - source.centerInRoi);
            if (distance < nearestDistance) {
                nearestDistance = distance;
                nearestSource = &source;
            }
        }

        if (nearestDistance < config.minDistanceFromBright) {
            continue;
        }

        const double relativeIntensity = std::max(0.0, (component.meanIntensity - backgroundMean) / referenceDelta);
        if (relativeIntensity < config.minRelativeIntensity) {
            continue;
        }

        const cv::Point2d center = component.centerInRoi + cv::Point2d(roi.x, roi.y);
        const cv::Point2d opticalCenter = config.opticalCenter.x >= 0.0
            ? config.opticalCenter
            : cv::Point2d(roi.x + (roi.width - 1) * 0.5, roi.y + (roi.height - 1) * 0.5);
        const cv::Point2d candidateDirection = nearestSource == nullptr ? cv::Point2d() : center - nearestSource->center;
        const cv::Point2d opticalDirection = nearestSource == nullptr ? cv::Point2d() : opticalCenter - nearestSource->center;
        const double candidateNorm = cv::norm(candidateDirection);
        const double opticalNorm = cv::norm(opticalDirection);
        double directionAngleDegrees = 90.0;
        double directionConfidence = 0.0;
        if (candidateNorm > Epsilon && opticalNorm > Epsilon) {
            const double cosine = std::max(-1.0, std::min(1.0,
                candidateDirection.dot(opticalDirection) / (candidateNorm * opticalNorm)));
            directionAngleDegrees = std::acos(cosine) * 180.0 / Pi;
            directionConfidence = clamp01(cosine);
        }
        if (config.useDirectionalConfidence && directionConfidence < config.minDirectionConfidence) {
            continue;
        }

        GhostCandidate candidate;
        candidate.centerInRoi = component.centerInRoi;
        candidate.center = center;
        candidate.boundingRectInRoi = component.boundingRectInRoi;
        candidate.boundingRect = offsetRect(component.boundingRectInRoi, roi.tl());
        candidate.area = component.area;
        candidate.meanIntensity = component.meanIntensity;
        candidate.peakIntensity = component.peakIntensity;
        candidate.relativeIntensity = relativeIntensity;
        candidate.peakRelativeIntensity = std::max(0.0, (component.peakIntensity - backgroundMean) / referenceDelta);
        candidate.nearestBrightSourceId = nearestSource == nullptr ? 0 : nearestSource->id;
        candidate.distanceToNearestBright = nearestDistance;
        candidate.directionAngleDegrees = directionAngleDegrees;
        candidate.directionConfidence = directionConfidence;
        candidate.scaleSupport = componentScaleSupport(component, labels, scaleMasks, config.multiScaleLevels);
        const double signalConfidence = clamp01(relativeIntensity / 0.25);
        const double peakConfidence = clamp01(candidate.peakRelativeIntensity / 0.40);
        const double baseConfidence = 0.45 * signalConfidence + 0.25 * peakConfidence + 0.30 * candidate.scaleSupport;
        candidate.confidence = config.useDirectionalConfidence
            ? clamp01(0.75 * baseConfidence + 0.25 * directionConfidence)
            : clamp01(baseConfidence);
        candidate.severity = relativeIntensity * std::sqrt(static_cast<double>(component.area));
        candidate.severityGrade = gradeForSeverity(candidate.severity, config);
        candidates.push_back(std::move(candidate));
    }

    std::sort(candidates.begin(), candidates.end(), [](const GhostCandidate& a, const GhostCandidate& b) {
        return a.severity > b.severity;
    });
    if (config.maxCandidates > 0 && static_cast<int>(candidates.size()) > config.maxCandidates) {
        candidates.resize(static_cast<size_t>(config.maxCandidates));
        truncated = true;
    }

    std::sort(candidates.begin(), candidates.end(), [](const GhostCandidate& a, const GhostCandidate& b) {
        if (a.centerInRoi.y != b.centerInRoi.y) {
            return a.centerInRoi.y < b.centerInRoi.y;
        }
        return a.centerInRoi.x < b.centerInRoi.x;
    });
    for (int i = 0; i < static_cast<int>(candidates.size()); ++i) {
        candidates[static_cast<size_t>(i)].id = i + 1;
    }
    return candidates;
}

GhostDetectionSummary summarize(const std::vector<BrightSource>& sources, const std::vector<GhostCandidate>& candidates)
{
    GhostDetectionSummary summary;
    summary.brightSourceCount = static_cast<int>(sources.size());
    summary.candidateCount = static_cast<int>(candidates.size());
    double totalSeverity = 0.0;
    double totalConfidence = 0.0;
    for (const GhostCandidate& candidate : candidates) {
        summary.maxSeverity = std::max(summary.maxSeverity, candidate.severity);
        summary.maxConfidence = std::max(summary.maxConfidence, candidate.confidence);
        totalSeverity += candidate.severity;
        totalConfidence += candidate.confidence;
    }
    summary.meanSeverity = candidates.empty() ? 0.0 : totalSeverity / static_cast<double>(candidates.size());
    summary.meanConfidence = candidates.empty() ? 0.0 : totalConfidence / static_cast<double>(candidates.size());
    summary.grade = candidates.empty() ? "ok" : candidates.front().severityGrade;
    if (!candidates.empty()) {
        summary.grade = std::max_element(candidates.begin(), candidates.end(), [](const GhostCandidate& a, const GhostCandidate& b) {
            return a.severity < b.severity;
        })->severityGrade;
    }
    return summary;
}

nlohmann::json pointToJson(const cv::Point2d& point)
{
    return {
        { "x", point.x },
        { "y", point.y }
    };
}

nlohmann::json rectToJson(const cv::Rect& rect)
{
    return {
        { "x", rect.x },
        { "y", rect.y },
        { "width", rect.width },
        { "height", rect.height }
    };
}

nlohmann::json sizeToJson(const cv::Size& size)
{
    return {
        { "width", size.width },
        { "height", size.height }
    };
}

} // namespace

nlohmann::json ToJson(const BrightSource& source)
{
    return {
        { "id", source.id },
        { "gridRow", source.gridRow },
        { "gridCol", source.gridCol },
        { "center", pointToJson(source.center) },
        { "centerInRoi", pointToJson(source.centerInRoi) },
        { "boundingRect", rectToJson(source.boundingRect) },
        { "boundingRectInRoi", rectToJson(source.boundingRectInRoi) },
        { "area", source.area },
        { "meanIntensity", source.meanIntensity },
        { "peakIntensity", source.peakIntensity }
    };
}

nlohmann::json ToJson(const GhostCandidate& candidate)
{
    return {
        { "id", candidate.id },
        { "center", pointToJson(candidate.center) },
        { "centerInRoi", pointToJson(candidate.centerInRoi) },
        { "boundingRect", rectToJson(candidate.boundingRect) },
        { "boundingRectInRoi", rectToJson(candidate.boundingRectInRoi) },
        { "area", candidate.area },
        { "meanIntensity", candidate.meanIntensity },
        { "peakIntensity", candidate.peakIntensity },
        { "relativeIntensity", candidate.relativeIntensity },
        { "peakRelativeIntensity", candidate.peakRelativeIntensity },
        { "nearestBrightSourceId", candidate.nearestBrightSourceId },
        { "distanceToNearestBright", candidate.distanceToNearestBright },
        { "directionAngleDegrees", candidate.directionAngleDegrees },
        { "directionConfidence", candidate.directionConfidence },
        { "scaleSupport", candidate.scaleSupport },
        { "confidence", candidate.confidence },
        { "severity", candidate.severity },
        { "severityGrade", candidate.severityGrade }
    };
}

nlohmann::json ToJson(const GhostDetectionResult& result)
{
    nlohmann::json output = {
        { "success", result.success },
        { "statusCode", result.statusCode },
        { "message", result.message },
        { "warnings", result.warnings },
        { "imageSize", sizeToJson(result.imageSize) },
        { "roi", rectToJson(result.roi) },
        { "brightThresholdUsed", result.brightThresholdUsed },
        { "ghostThresholdUsed", result.ghostThresholdUsed },
        { "exposureNormalized", result.exposureNormalized },
        { "exposureLowUsed", result.exposureLowUsed },
        { "exposureHighUsed", result.exposureHighUsed },
        { "backgroundModelUsed", result.backgroundModelUsed },
        { "analyzedScaleLevels", result.analyzedScaleLevels },
        { "backgroundMeanIntensity", result.backgroundMeanIntensity },
        { "referenceBrightMeanIntensity", result.referenceBrightMeanIntensity },
        { "summary", {
            { "brightSourceCount", result.summary.brightSourceCount },
            { "candidateCount", result.summary.candidateCount },
            { "maxSeverity", result.summary.maxSeverity },
            { "meanSeverity", result.summary.meanSeverity },
            { "maxConfidence", result.summary.maxConfidence },
            { "meanConfidence", result.summary.meanConfidence },
            { "grade", result.summary.grade }
        } },
        { "brightSources", nlohmann::json::array() },
        { "candidates", nlohmann::json::array() }
    };

    for (const BrightSource& source : result.brightSources) {
        output["brightSources"].push_back(ToJson(source));
    }
    for (const GhostCandidate& candidate : result.candidates) {
        output["candidates"].push_back(ToJson(candidate));
    }
    return output;
}

GhostDetectionResult detectGhosts(const cv::Mat& image, const GhostDetectionConfig& config) noexcept
{
    GhostDetectionResult result;
    result.imageSize = image.empty() ? cv::Size() : image.size();

    try {
        std::string validationMessage;
        if (!validateConfig(config, validationMessage)) {
            result.statusCode = "invalid_config";
            result.message = validationMessage;
            return result;
        }

        if (!isSupportedGrayInput(image, config.channel)) {
            result.statusCode = "invalid_image";
            result.message = "Input must be a non-empty 8-bit or 16-bit image with one or three channels; the selected channel must exist.";
            return result;
        }

        if (!resolveRoi(image, config.roi, result.roi)) {
            result.statusCode = "invalid_roi";
            result.message = "ROI must be empty (whole image) or fully contained in the input image.";
            return result;
        }

        // Convert only the selected pixels. The float output owns its storage even for a source submatrix.
        cv::Mat grayRoi;
        convertToNormalizedGray(image(result.roi), config.channel, grayRoi);
        if (config.normalizeExposure) {
            result.exposureNormalized = normalizeExposureByPercentile(
                grayRoi,
                config.exposureLowPercentile,
                config.exposureHighPercentile,
                result.exposureLowUsed,
                result.exposureHighUsed);
            if (!result.exposureNormalized) {
                result.warnings.push_back("Exposure normalization was skipped because the selected percentile range has no contrast.");
            }
        }

        std::vector<cv::Mat> scaleResponses;
        scaleResponses.reserve(static_cast<size_t>(config.multiScaleLevels));
        const bool subtractBackground = config.backgroundKernel > 1;
        ResponseFilter previousFilter;
        std::array<bool, MaximumScaleLevels> repeatedFilters{};
        const bool compactFixed = config.ghostThresholdMode == ThresholdMode::Fixed
            && hasManyScaleResponses(config, grayRoi.total());
        bool streamAutomatic = false;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        constexpr unsigned controlMask = 0xFFC0;
        constexpr unsigned defaultControls = 0x1F80;
        // Keep background analysis and directed rounding in the eager order. The reordered calls
        // can be assigned to different OpenCV workers with different floating-point controls.
        streamAutomatic = !subtractBackground && config.ghostThresholdMode == ThresholdMode::Automatic
            && (_mm_getcsr() & controlMask) == defaultControls && hasManyScaleResponses(config, grayRoi.total());
#endif

        cv::Mat analysisGray;
        cv::Mat validGhostMask;
        GhostScaleMasks scaleMasks;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        scaleMasks.packed = streamAutomatic && cv::checkHardwareSupport(CV_CPU_AVX2)
            && cv::checkHardwareSupport(CV_CPU_POPCNT);
#endif
        double previousThreshold = 0.0;
        GhostDetectionResult staged;
        std::exception_ptr deferredError;

        cv::Mat previousResponse;
        double previousFixedThreshold = 0.0;
        for (int level = 0; level < config.multiScaleLevels; ++level) {
            const auto filter = responseFilter(config, level);
            const bool repeated = level > 0 && filter.kernel == previousFilter.kernel
                && filter.sigma == previousFilter.sigma;
            repeatedFilters[static_cast<size_t>(level)] = repeated;
            if (!repeated) {
                previousResponse.release();
                previousResponse = makeAnalysisResponse(grayRoi, filter, subtractBackground);
            }
            if (streamAutomatic) {
                // Keep source/mask failures deferred until the original sequence of Gaussian filters completes.
                if (!deferredError) {
                    try {
                        if (level == 0) {
                            analysisGray = previousResponse;
                            staged = result;
                            staged.backgroundModelUsed = subtractBackground;
                            staged.analyzedScaleLevels = config.multiScaleLevels;
                            validGhostMask = prepareGhostThreshold(analysisGray, config, staged);
                            if (validGhostMask.empty()) {
                                analysisGray.release();
                            }
                            else {
                                scaleMasks.reserve(static_cast<size_t>(config.multiScaleLevels));
                            }
                        }
                        if (!validGhostMask.empty()) {
                            const double threshold = staged.ghostThresholdUsed *
                                std::pow(config.multiScaleThresholdFactor, level);
                            cv::Mat currentResponse = previousResponse;
                            appendGhostScale(currentResponse, validGhostMask, config, level, threshold, repeated, false,
                                previousThreshold, scaleMasks);
                        }
                    }
                    catch (...) {
                        deferredError = std::current_exception();
                        analysisGray.release();
                        validGhostMask.release();
                        scaleMasks.clear();
                    }
                }
            }
            else if (compactFixed && level > 0) {
                // The known threshold lets us retain a byte predicate in place of a float response.
                // Keep the initial response for intensity measurements and apply morphology later.
                const double threshold = config.ghostThreshold *
                    std::pow(config.multiScaleThresholdFactor, level);
                if (repeated && level > 1 && threshold == previousFixedThreshold) {
                    scaleResponses.push_back(scaleResponses.back());
                }
                else {
                    cv::Mat predicate;
                    cv::compare(previousResponse, cv::Scalar::all(threshold), predicate, cv::CMP_GT);
                    scaleResponses.push_back(std::move(predicate));
                }
                previousFixedThreshold = threshold;
            }
            else {
                scaleResponses.push_back(previousResponse);
            }
            previousFilter = filter;
        }
        previousResponse.release();
        grayRoi.release();

        if (streamAutomatic) {
            result = std::move(staged);
            if (deferredError) std::rethrow_exception(deferredError);
            if (validGhostMask.empty()) return result;
        }
        else {
            analysisGray = scaleResponses.front();
            result.backgroundModelUsed = subtractBackground;
            result.analyzedScaleLevels = static_cast<int>(scaleResponses.size());
            validGhostMask = prepareGhostThreshold(analysisGray, config, result);
            if (validGhostMask.empty()) return result;

            scaleMasks.reserve(scaleResponses.size());
            for (int level = 0; level < static_cast<int>(scaleResponses.size()); ++level) {
                const auto index = static_cast<size_t>(level);
                const double threshold = result.ghostThresholdUsed * std::pow(config.multiScaleThresholdFactor, level);
                appendGhostScale(scaleResponses[index], validGhostMask, config, level, threshold, repeatedFilters[index],
                    compactFixed && level > 0, previousThreshold, scaleMasks);
            }
        }
        validGhostMask.release();

        const ComponentLimits ghostLimits = {
            config.ghostMinArea,
            config.ghostMaxArea,
            config.ghostMinSize,
            config.ghostMaxSize
        };
        cv::Mat ghostLabels;
        const std::vector<Component> ghostComponents = findComponents(analysisGray, scaleMasks.combined, ghostLimits, ghostLabels);
        bool truncated = false;
        result.candidates = makeGhostCandidates(
            ghostComponents,
            result.brightSources,
            result.roi,
            result.backgroundMeanIntensity,
            result.referenceBrightMeanIntensity,
            ghostLabels,
            scaleMasks,
            config,
            truncated);
        if (truncated) {
            result.warnings.push_back("Ghost candidates were limited to maxCandidates after severity ranking.");
        }

        result.summary = summarize(result.brightSources, result.candidates);
        result.success = true;
        result.statusCode = result.warnings.empty() ? "ok" : "ok_with_warnings";
        result.message = result.candidates.empty() ? "No ghost candidates detected." : "ok";
        return result;
    }
    catch (const cv::Exception& error) {
        result.statusCode = "opencv_error";
        result.message = error.what();
    }
    catch (const std::exception& error) {
        result.statusCode = "runtime_error";
        result.message = error.what();
    }
    catch (...) {
        result.statusCode = "unknown_error";
        result.message = "Unexpected error while detecting ghost candidates.";
    }
    return result;
}

} // namespace ghost
} // namespace cvcore
