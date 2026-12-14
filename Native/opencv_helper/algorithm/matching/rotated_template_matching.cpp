// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "rotated_template_matching.h"
#include <opencv2/geometry.hpp>

#include <algorithm>
#include <cmath>
#include <exception>
#include <iterator>
#include <limits>
#include <utility>

namespace cvcore {
namespace matching {

namespace {

constexpr double Epsilon = 1e-9;
constexpr int MaxAngleCount = 10000;
constexpr int MaxModelCount = 10000;
constexpr double MaxNmsRadius = 1000000.0;
constexpr double MinimumRelativeDynamicRange = 1e-3;
constexpr double MinimumNormalizedRoiDynamicRange = 1e-2;
constexpr size_t GrayBandPixelBudget = 512 * 1024;

enum class GrayConversionStatus
{
    Ok,
    Invalid,
    LowDynamicRange
};

struct RotatedTemplateModel
{
    cv::Mat image;
    cv::Mat mask;
    cv::Point2d centerOffset;
    std::array<cv::Point2d, 4> corners{};

    bool valid() const
    {
        return !image.empty() && !mask.empty();
    }
};

struct ResponsePeak
{
    cv::Point2d location;
    double score = 0.0;
};

bool isFinite(double value)
{
    return std::isfinite(value) != 0;
}

bool isFullImageRoi(const cv::Rect& roi)
{
    return roi.x == 0 && roi.y == 0 && roi.width == 0 && roi.height == 0;
}

bool prepareRoi(const cv::Size& imageSize, const cv::Rect& requested, cv::Rect& effective, bool& clipped)
{
    clipped = false;
    if (isFullImageRoi(requested)) {
        effective = cv::Rect(0, 0, imageSize.width, imageSize.height);
        return true;
    }

    if (requested.width <= 0 || requested.height <= 0) {
        return false;
    }

    const cv::Rect imageBounds(0, 0, imageSize.width, imageSize.height);
    effective = requested & imageBounds;
    clipped = effective != requested;
    return effective.width > 0 && effective.height > 0;
}

double minimumDynamicRange(int depth, double minimum, double maximum)
{
    double referenceRange = std::max({ 1.0, std::abs(minimum), std::abs(maximum) });
    switch (depth) {
    case CV_8U:
    case CV_8S:
        referenceRange = 255.0;
        break;
    case CV_16U:
    case CV_16S:
        referenceRange = 65535.0;
        break;
    default:
        break;
    }

    const double relativeMinimum = referenceRange * MinimumRelativeDynamicRange;
    return depth <= CV_32S ? std::max(2.0, relativeMinimum) : relativeMinimum;
}

bool useBandedUnsignedGray(const cv::Mat& input)
{
    return (input.depth() == CV_8U || input.depth() == CV_16U) && input.total() > GrayBandPixelBudget;
}

cv::Range grayRowsForSearch(const cv::Mat& source, const cv::Rect& roi)
{
    if (roi.empty() || !useBandedUnsignedGray(source)) {
        return cv::Range(0, source.rows);
    }

    // The Sobel operator reads one parent row beyond the search ROI. Keep
    // full-width, aligned rows to preserve the normalization SIMD grouping.
    constexpr int alignment = 64;
    const int first = std::max(0, roi.y - 1);
    const int end = roi.y + roi.height;
    const int last = end + (end < source.rows ? 1 : 0);
    const int tail = (alignment - last % alignment) % alignment;
    return cv::Range(first - first % alignment, last + std::min(tail, source.rows - last));
}

GrayConversionStatus toNormalizedGray32(const cv::Mat& input, const cv::Range& retained, cv::Mat& output)
{
    if (input.empty() || (input.channels() != 1 && input.channels() != 3 && input.channels() != 4)) {
        return GrayConversionStatus::Invalid;
    }

    cv::Mat gray;
    double minValue = std::numeric_limits<double>::infinity();
    double maxValue = -std::numeric_limits<double>::infinity();
    const bool ownsBandedGray = useBandedUnsignedGray(input);
    if (ownsBandedGray) {
        const int conversion = input.channels() == 3 ? cv::COLOR_BGR2GRAY : cv::COLOR_BGRA2GRAY;
        const int rowsPerBand = std::max(1, static_cast<int>(GrayBandPixelBudget / input.cols));
        gray.create(retained.size(), input.cols, CV_32F);
        cv::Mat floatBand;
        cv::Mat grayScratch;
        for (int top = 0; top < input.rows;) {
            const int bottom = top + std::min(rowsPerBand, input.rows - top);
            const cv::Range rows(top, bottom);
            const cv::Range overlap = rows & retained;
            const bool keepWholeBand = rows == overlap;
            cv::Mat grayBand;
            if (keepWholeBand) {
                grayBand = gray.rowRange(top - retained.start, bottom - retained.start);
            }
            else {
                grayScratch.create(rows.size(), input.cols, CV_32F);
                grayBand = grayScratch;
            }
            if (input.channels() == 1) {
                input.rowRange(rows).convertTo(grayBand, CV_32F);
            }
            else {
                input.rowRange(rows).convertTo(floatBand, CV_32F);
                cv::cvtColor(floatBand, grayBand, conversion);
            }

            // Unsigned integer samples and their floating grayscale are finite.
            double bandMin = 0.0;
            double bandMax = 0.0;
            cv::minMaxLoc(grayBand, &bandMin, &bandMax);
            minValue = std::min(minValue, bandMin);
            maxValue = std::max(maxValue, bandMax);
            if (!keepWholeBand && !overlap.empty()) {
                grayBand.rowRange(overlap.start - top, overlap.end - top)
                    .copyTo(gray.rowRange(overlap.start - retained.start, overlap.end - retained.start));
            }
            top = bottom;
        }
    }
    else {
        cv::Mat floatImage;
        input.convertTo(floatImage, CV_MAKETYPE(CV_32F, input.channels()));

        if (floatImage.channels() == 1) {
            gray = floatImage;
        }
        else if (floatImage.channels() == 3) {
            cv::cvtColor(floatImage, gray, cv::COLOR_BGR2GRAY);
        }
        else {
            cv::cvtColor(floatImage, gray, cv::COLOR_BGRA2GRAY);
        }
        if (!cv::checkRange(gray, true, nullptr)) {
            return GrayConversionStatus::Invalid;
        }
        cv::minMaxLoc(gray, &minValue, &maxValue);
    }

    const double dynamicRange = maxValue - minValue;
    if (dynamicRange <= minimumDynamicRange(input.depth(), minValue, maxValue)) {
        return GrayConversionStatus::LowDynamicRange;
    }

    if (ownsBandedGray) {
        gray.convertTo(gray, CV_32F, 1.0 / dynamicRange, -minValue / dynamicRange);
        output = std::move(gray);
    }
    else {
        gray.convertTo(output, CV_32F, 1.0 / dynamicRange, -minValue / dynamicRange);
    }
    return GrayConversionStatus::Ok;
}

bool hasUsefulNormalizedDynamicRange(const cv::Mat& image)
{
    double minimum = 0.0;
    double maximum = 0.0;
    cv::minMaxLoc(image, &minimum, &maximum);
    return maximum - minimum > MinimumNormalizedRoiDynamicRange;
}

bool makeFeatureImage(const cv::Mat& gray, TemplateFeatureMode mode, cv::Mat& feature)
{
    if (mode == TemplateFeatureMode::Intensity) {
        // Keep the crop isolated from parent pixels when later building pyramids.
        feature = gray.isSubmatrix() || !gray.isContinuous() ? gray.clone() : gray;
        return !feature.empty();
    }
    if (mode != TemplateFeatureMode::Gradient) {
        return false;
    }

    cv::Mat gradientX;
    cv::Mat gradientY;
    cv::Sobel(gray, gradientX, CV_32F, 1, 0, 3);
    cv::Sobel(gray, gradientY, CV_32F, 0, 1, 3);
    cv::magnitude(gradientX, gradientY, feature);
    double maximum = 0.0;
    cv::minMaxLoc(feature, nullptr, &maximum);
    if (!isFinite(maximum) || maximum <= Epsilon) {
        feature.release();
        return false;
    }
    feature *= 1.0 / maximum;
    return true;
}

bool makeScaledTemplate(
    const cv::Mat& templateGray,
    double scale,
    TemplateFeatureMode mode,
    cv::Mat& feature)
{
    const int width = std::max(2, cvRound(templateGray.cols * scale));
    const int height = std::max(2, cvRound(templateGray.rows * scale));
    cv::Mat scaled;
    cv::resize(templateGray, scaled, cv::Size(width, height), 0.0, 0.0,
        scale < 1.0 ? cv::INTER_AREA : cv::INTER_LINEAR);
    return makeFeatureImage(scaled, mode, feature);
}

cv::Point2d transformPoint(const cv::Mat& matrix, const cv::Point2d& point)
{
    return cv::Point2d(
        matrix.at<double>(0, 0) * point.x + matrix.at<double>(0, 1) * point.y + matrix.at<double>(0, 2),
        matrix.at<double>(1, 0) * point.x + matrix.at<double>(1, 1) * point.y + matrix.at<double>(1, 2));
}

RotatedTemplateModel rotateTemplate(const cv::Mat& templ, double angle)
{
    RotatedTemplateModel model;
    if (templ.empty()) {
        return model;
    }

    const cv::Point2d rotationCenter(templ.cols * 0.5, templ.rows * 0.5);
    cv::Mat matrix = cv::getRotationMatrix2D(rotationCenter, angle, 1.0);

    const std::array<cv::Point2d, 4> sourceCorners = {
        cv::Point2d(0.0, 0.0),
        cv::Point2d(static_cast<double>(templ.cols), 0.0),
        cv::Point2d(static_cast<double>(templ.cols), static_cast<double>(templ.rows)),
        cv::Point2d(0.0, static_cast<double>(templ.rows))
    };

    std::array<cv::Point2d, 4> transformedCorners{};
    double minX = std::numeric_limits<double>::max();
    double minY = std::numeric_limits<double>::max();
    double maxX = std::numeric_limits<double>::lowest();
    double maxY = std::numeric_limits<double>::lowest();
    for (size_t i = 0; i < sourceCorners.size(); ++i) {
        transformedCorners[i] = transformPoint(matrix, sourceCorners[i]);
        minX = std::min(minX, transformedCorners[i].x);
        minY = std::min(minY, transformedCorners[i].y);
        maxX = std::max(maxX, transformedCorners[i].x);
        maxY = std::max(maxY, transformedCorners[i].y);
    }

    matrix.at<double>(0, 2) -= minX;
    matrix.at<double>(1, 2) -= minY;
    const cv::Size canvasSize(
        std::max(1, static_cast<int>(std::ceil(maxX - minX))),
        std::max(1, static_cast<int>(std::ceil(maxY - minY))));

    cv::Mat rotatedImage;
    cv::warpAffine(templ, rotatedImage, matrix, canvasSize, cv::INTER_LINEAR, cv::BORDER_CONSTANT, cv::Scalar(0));

    cv::Mat sourceMask(templ.size(), CV_8U, cv::Scalar(255));
    cv::Mat rotatedMask;
    cv::warpAffine(sourceMask, rotatedMask, matrix, canvasSize, cv::INTER_NEAREST, cv::BORDER_CONSTANT, cv::Scalar(0));

    const cv::Rect contentBounds = cv::boundingRect(rotatedMask);
    if (contentBounds.empty()) {
        return model;
    }

    model.image = rotatedImage(contentBounds).clone();
    model.mask = rotatedMask(contentBounds).clone();
    for (size_t i = 0; i < sourceCorners.size(); ++i) {
        model.corners[i] = transformPoint(matrix, sourceCorners[i]) - cv::Point2d(contentBounds.x, contentBounds.y);
    }
    model.centerOffset = transformPoint(matrix, rotationCenter) - cv::Point2d(contentBounds.x, contentBounds.y);
    return model;
}

void sanitizeResponse(cv::Mat& response)
{
    for (int row = 0; row < response.rows; ++row) {
        float* values = response.ptr<float>(row);
        for (int col = 0; col < response.cols; ++col) {
            if (!std::isfinite(values[col])) {
                values[col] = -1.0f;
            }
        }
    }
}

bool calculateResponse(const cv::Mat& searchImage, const RotatedTemplateModel& model, cv::Mat& response)
{
    if (!model.valid() || searchImage.cols < model.image.cols || searchImage.rows < model.image.rows) {
        return false;
    }

    cv::matchTemplate(searchImage, model.image, response, cv::TM_CCORR_NORMED, model.mask);
    sanitizeResponse(response);
    return !response.empty();
}

double quadraticPeakOffset(double before, double center, double after)
{
    const double denominator = before - 2.0 * center + after;
    if (std::abs(denominator) <= Epsilon) {
        return 0.0;
    }

    const double offset = 0.5 * (before - after) / denominator;
    return std::abs(offset) <= 1.0 && isFinite(offset) ? offset : 0.0;
}

cv::Point2d refinePeak(const cv::Mat& response, const cv::Point& peak)
{
    cv::Point2d refined(peak.x, peak.y);
    if (peak.x > 0 && peak.x + 1 < response.cols) {
        refined.x += quadraticPeakOffset(
            response.at<float>(peak.y, peak.x - 1),
            response.at<float>(peak.y, peak.x),
            response.at<float>(peak.y, peak.x + 1));
    }
    if (peak.y > 0 && peak.y + 1 < response.rows) {
        refined.y += quadraticPeakOffset(
            response.at<float>(peak.y - 1, peak.x),
            response.at<float>(peak.y, peak.x),
            response.at<float>(peak.y + 1, peak.x));
    }
    return refined;
}

std::vector<ResponsePeak> extractPeaks(
    cv::Mat& response,
    double minimumScore,
    int maximumCount,
    double suppressionRadius,
    bool subpixel)
{
    std::vector<ResponsePeak> peaks;
    if (response.empty() || maximumCount <= 0) {
        return peaks;
    }

    struct BandMaximum
    {
        double score;
        cv::Point location;
    };

    constexpr int samplesPerBand = 64 * 1024;
    const int bandHeight = response.total() >= 4 * samplesPerBand && maximumCount > 1
        ? std::max(1, samplesPerBand / response.cols)
        : response.rows;
    const int bandCount = (response.rows - 1) / bandHeight + 1;
    std::vector<BandMaximum> maxima(static_cast<size_t>(bandCount));
    const auto refreshBand = [&](const cv::Mat& values, int band) {
        const int firstRow = band * bandHeight;
        const int endRow = firstRow + std::min(bandHeight, values.rows - firstRow);
        BandMaximum& maximum = maxima[static_cast<size_t>(band)];
        cv::minMaxLoc(values.rowRange(firstRow, endRow), nullptr, &maximum.score, nullptr, &maximum.location);
        maximum.location.y += firstRow;
    };
    for (int band = 0; band < bandCount; ++band) {
        refreshBand(response, band);
    }

    cv::Mat remaining;
    const int radius = std::max(1, static_cast<int>(std::ceil(suppressionRadius)));
    for (int i = 0; i < maximumCount; ++i) {
        // Ordered bands and first-maximum selection retain OpenCV's row-major tie order.
        const BandMaximum maximum = *std::max_element(maxima.begin(), maxima.end(),
            [](const BandMaximum& lhs, const BandMaximum& rhs) { return lhs.score < rhs.score; });
        if (!isFinite(maximum.score) || maximum.score < minimumScore) {
            break;
        }

        const cv::Point maxLocation = maximum.location;
        ResponsePeak peak;
        peak.location = subpixel ? refinePeak(response, maxLocation) : cv::Point2d(maxLocation.x, maxLocation.y);
        peak.score = maximum.score;
        peaks.push_back(peak);
        if (i + 1 == maximumCount) {
            break;
        }

        if (remaining.empty()) {
            // Only subpixel refinement needs the original samples after suppressing earlier peaks.
            remaining = subpixel ? response.clone() : response;
        }
        const cv::Rect suppression(
            std::max(0, maxLocation.x - radius),
            std::max(0, maxLocation.y - radius),
            std::min(remaining.cols, maxLocation.x + radius + 1) - std::max(0, maxLocation.x - radius),
            std::min(remaining.rows, maxLocation.y + radius + 1) - std::max(0, maxLocation.y - radius));
        remaining(suppression).setTo(cv::Scalar(-1.0));
        const int lastBand = (suppression.y + suppression.height - 1) / bandHeight;
        for (int band = suppression.y / bandHeight; band <= lastBand; ++band) {
            refreshBand(remaining, band);
        }
    }

    return peaks;
}

class RefinementCorrelator
{
public:
    bool calculate(const cv::Mat& patch, const RotatedTemplateModel& model, cv::Mat& result)
    {
        // OpenCV 5.0 uses a single double-precision DFT tile for these local
        // response sizes. Match its padding and float normalization exactly.
        static const bool supportedOpenCv = cv::getVersionString() == "5.0.0";
        constexpr int maxResponseSide = 64;
        constexpr size_t maxSpectrumPixels = 128 * 1024;
        if (!supportedOpenCv || model.image.total() < 2048) return false;
        const cv::Size responseSize(patch.cols - model.image.cols + 1, patch.rows - model.image.rows + 1);
        if (responseSize.width < 1 || responseSize.height < 1 ||
            responseSize.width > maxResponseSide || responseSize.height > maxResponseSide) {
            return false;
        }
        const cv::Size padded(cv::getOptimalDFTSize(patch.cols), cv::getOptimalDFTSize(patch.rows));
        if (padded.width < 2 || padded.height < 1 || static_cast<size_t>(padded.width) * padded.height > maxSpectrumPixels) {
            return false;
        }

        const Kernels* entry = nullptr;
        for (const auto& cached : kernels_) {
            if (cached.mask.empty()) break;
            if (cached.mask.size() == padded) {
                entry = &cached;
                break;
            }
        }
        if (entry == nullptr) {
            for (auto& slot : kernels_) {
                if (!slot.mask.empty()) continue;
                if (mask_.empty()) {
                    cv::Mat binary;
                    cv::threshold(model.mask, binary, 0.0, 1.0, cv::THRESH_BINARY);
                    binary.convertTo(mask_, CV_32F);
                    weighted_ = model.image.mul(mask_);
                    energy_ = cv::norm(weighted_, cv::NORM_L2SQR);
                }
                transform(weighted_, padded, slot.model);
                transform(mask_, padded, slot.mask);
                entry = &slot;
                break;
            }
            if (entry == nullptr) return false;
        }

        correlate(patch, entry->model, responseSize, result);
        cv::multiply(patch, patch, squared_);
        correlate(squared_, entry->mask, responseSize, denominator_);
        cv::sqrt(energy_ * denominator_, denominator_);
        result /= denominator_;
        sanitizeResponse(result);
        return true;
    }

private:
    struct Kernels
    {
        cv::Mat model;
        cv::Mat mask;
    };

    static void transform(const cv::Mat& values, cv::Size padded, cv::Mat& workspace)
    {
        workspace.create(padded, CV_64F);
        workspace.setTo(0.0);
        cv::Mat active = workspace(cv::Rect(cv::Point(), values.size()));
        values.convertTo(active, CV_64F);
        cv::dft(workspace, workspace, 0, values.rows);
    }

    void correlate(const cv::Mat& patch, const cv::Mat& kernel, cv::Size output, cv::Mat& response)
    {
        transform(patch, kernel.size(), spectrum_);
        cv::mulSpectrums(spectrum_, kernel, spectrum_, 0, true);
        cv::dft(spectrum_, spectrum_, cv::DFT_INVERSE | cv::DFT_SCALE, output.height);
        spectrum_(cv::Rect(cv::Point(), output)).convertTo(response, CV_32F);
    }

    // Interior windows typically share a size, clipped windows may need another.
    std::array<Kernels, 2> kernels_;
    cv::Mat mask_;
    cv::Mat weighted_;
    cv::Mat spectrum_;
    cv::Mat squared_;
    cv::Mat denominator_;
    double energy_ = 0.0;
};

bool refineAtFullResolution(
    const cv::Mat& searchImage,
    const RotatedTemplateModel& model,
    const cv::Point2d& predictedTopLeft,
    int radius,
    bool subpixel,
    RefinementCorrelator& correlator,
    ResponsePeak& refined)
{
    const int maxTopLeftX = searchImage.cols - model.image.cols;
    const int maxTopLeftY = searchImage.rows - model.image.rows;
    if (maxTopLeftX < 0 || maxTopLeftY < 0) {
        return false;
    }

    const int x0 = std::clamp(static_cast<int>(std::floor(predictedTopLeft.x)) - radius, 0, maxTopLeftX);
    const int y0 = std::clamp(static_cast<int>(std::floor(predictedTopLeft.y)) - radius, 0, maxTopLeftY);
    const int x1 = std::clamp(static_cast<int>(std::ceil(predictedTopLeft.x)) + radius, 0, maxTopLeftX);
    const int y1 = std::clamp(static_cast<int>(std::ceil(predictedTopLeft.y)) + radius, 0, maxTopLeftY);
    if (x1 < x0 || y1 < y0) {
        return false;
    }

    const cv::Rect localSearchRoi(x0, y0, x1 - x0 + model.image.cols, y1 - y0 + model.image.rows);
    cv::Mat response;
    const cv::Mat patch = searchImage(localSearchRoi);
    if (!correlator.calculate(patch, model, response) && !calculateResponse(patch, model, response)) {
        return false;
    }

    double maxValue = -1.0;
    cv::Point maxLocation;
    cv::minMaxLoc(response, nullptr, &maxValue, nullptr, &maxLocation);
    if (!isFinite(maxValue)) {
        return false;
    }

    cv::Point2d localPeak = subpixel ? refinePeak(response, maxLocation) : cv::Point2d(maxLocation.x, maxLocation.y);
    refined.location.x = std::clamp(x0 + localPeak.x, 0.0, static_cast<double>(maxTopLeftX));
    refined.location.y = std::clamp(y0 + localPeak.y, 0.0, static_cast<double>(maxTopLeftY));
    refined.score = maxValue;
    return true;
}

bool robustCandidateScore(
    const cv::Mat& searchImage,
    const RotatedTemplateModel& model,
    const ResponsePeak& peak,
    double occlusionTolerance,
    double& score,
    double& visibleFraction)
{
    score = peak.score;
    visibleFraction = 1.0;
    if (occlusionTolerance <= Epsilon) {
        return isFinite(score);
    }

    const int x = std::clamp(cvRound(peak.location.x), 0, searchImage.cols - model.image.cols);
    const int y = std::clamp(cvRound(peak.location.y), 0, searchImage.rows - model.image.rows);
    const cv::Mat sourcePatch = searchImage(cv::Rect(x, y, model.image.cols, model.image.rows));

    struct Sample
    {
        float residual = 0.0f;
        float source = 0.0f;
        float templ = 0.0f;
    };
    std::vector<Sample> samples;
    samples.reserve(static_cast<size_t>(cv::countNonZero(model.mask)));
    for (int row = 0; row < model.image.rows; ++row) {
        const float* sourceRow = sourcePatch.ptr<float>(row);
        const float* templateRow = model.image.ptr<float>(row);
        const uchar* maskRow = model.mask.ptr<uchar>(row);
        for (int col = 0; col < model.image.cols; ++col) {
            if (maskRow[col] == 0 || std::abs(templateRow[col]) <= 0.05f) {
                continue;
            }
            samples.push_back({
                std::abs(sourceRow[col] - templateRow[col]), sourceRow[col], templateRow[col]
            });
        }
    }
    if (samples.size() < 16) {
        return false;
    }

    const size_t keepCount = std::max<size_t>(16,
        static_cast<size_t>(std::ceil(samples.size() * (1.0 - occlusionTolerance))));
    if (keepCount < samples.size()) {
        std::nth_element(samples.begin(), samples.begin() + static_cast<std::ptrdiff_t>(keepCount), samples.end(),
            [](const Sample& first, const Sample& second) { return first.residual < second.residual; });
    }

    double dotProduct = 0.0;
    double sourceEnergy = 0.0;
    double templateEnergy = 0.0;
    for (size_t index = 0; index < keepCount; ++index) {
        dotProduct += static_cast<double>(samples[index].source) * samples[index].templ;
        sourceEnergy += static_cast<double>(samples[index].source) * samples[index].source;
        templateEnergy += static_cast<double>(samples[index].templ) * samples[index].templ;
    }
    const double denominator = std::sqrt(sourceEnergy * templateEnergy);
    if (!isFinite(denominator) || denominator <= Epsilon) {
        return false;
    }

    score = std::clamp(dotProduct / denominator, 0.0, 1.0);
    visibleFraction = static_cast<double>(keepCount) / samples.size();
    return isFinite(score);
}

RotatedTemplateMatch buildMatch(
    const ResponsePeak& peak,
    const RotatedTemplateModel& model,
    double angle,
    double scale,
    double score,
    double visibleFraction,
    const cv::Point& roiOffset)
{
    RotatedTemplateMatch match;
    match.angle = angle;
    match.scale = scale;
    match.score = score;
    match.rawScore = peak.score;
    match.visibleFraction = visibleFraction;
    const cv::Point2d origin(peak.location.x + roiOffset.x, peak.location.y + roiOffset.y);
    match.center = origin + model.centerOffset;

    double minX = std::numeric_limits<double>::max();
    double minY = std::numeric_limits<double>::max();
    double maxX = std::numeric_limits<double>::lowest();
    double maxY = std::numeric_limits<double>::lowest();
    for (size_t i = 0; i < model.corners.size(); ++i) {
        match.corners[i] = origin + model.corners[i];
        minX = std::min(minX, match.corners[i].x);
        minY = std::min(minY, match.corners[i].y);
        maxX = std::max(maxX, match.corners[i].x);
        maxY = std::max(maxY, match.corners[i].y);
    }
    match.boundingBox = cv::Rect2d(minX, minY, maxX - minX, maxY - minY);
    return match;
}

std::vector<double> makeAngles(const RotatedTemplateMatchingConfig& config)
{
    const double range = config.angleMax - config.angleMin;
    const int count = static_cast<int>(std::floor(range / config.angleStep + Epsilon)) + 1;
    std::vector<double> angles;
    angles.reserve(static_cast<size_t>(std::max(0, count)));
    for (int i = 0; i < count; ++i) {
        angles.push_back(config.angleMin + i * config.angleStep);
    }
    return angles;
}

std::vector<double> makeScales(const RotatedTemplateMatchingConfig& config)
{
    const double range = config.scaleMax - config.scaleMin;
    const int count = static_cast<int>(std::floor(range / config.scaleStep + Epsilon)) + 1;
    std::vector<double> scales;
    scales.reserve(static_cast<size_t>(std::max(0, count)));
    for (int index = 0; index < count; ++index) {
        scales.push_back(config.scaleMin + index * config.scaleStep);
    }
    return scales;
}

int buildPyramids(
    const cv::Mat& searchImage,
    const cv::Mat& templ,
    int requestedLevels,
    std::vector<cv::Mat>& searchPyramid,
    std::vector<cv::Mat>& templatePyramid)
{
    searchPyramid = { searchImage };
    templatePyramid = { templ };
    for (int level = 1; level < requestedLevels; ++level) {
        cv::Mat nextSearch;
        cv::Mat nextTemplate;
        cv::pyrDown(searchPyramid.back(), nextSearch);
        cv::pyrDown(templatePyramid.back(), nextTemplate);
        if (nextTemplate.cols < 8 || nextTemplate.rows < 8 ||
            nextSearch.cols < nextTemplate.cols || nextSearch.rows < nextTemplate.rows) {
            break;
        }
        searchPyramid.push_back(std::move(nextSearch));
        templatePyramid.push_back(std::move(nextTemplate));
    }
    return static_cast<int>(searchPyramid.size());
}

bool validateConfig(const RotatedTemplateMatchingConfig& config, std::string& message)
{
    if (!isFinite(config.angleMin) || !isFinite(config.angleMax) || !isFinite(config.angleStep) ||
        config.angleMin > config.angleMax || config.angleStep <= 0.0) {
        message = "angleMin/angleMax/angleStep must define a finite ascending range with a positive step.";
        return false;
    }
    if (!isFinite(config.scoreThreshold) || config.scoreThreshold < 0.0 || config.scoreThreshold > 1.0) {
        message = "scoreThreshold must be within [0, 1].";
        return false;
    }
    if (config.maxMatches <= 0 || config.maxMatches > 10000) {
        message = "maxMatches must be within [1, 10000].";
        return false;
    }
    if (!isFinite(config.nmsRadius) || config.nmsRadius < 0.0 || config.nmsRadius > MaxNmsRadius) {
        message = "nmsRadius must be finite and within [0, 1000000].";
        return false;
    }
    if (config.pyramidLevels <= 0 || config.pyramidLevels > 8) {
        message = "pyramidLevels must be within [1, 8].";
        return false;
    }
    if (!isFinite(config.scaleMin) || !isFinite(config.scaleMax) || !isFinite(config.scaleStep) ||
        config.scaleMin <= 0.0 || config.scaleMax < config.scaleMin || config.scaleMax > 20.0 ||
        config.scaleStep <= 0.0) {
        message = "scaleMin/scaleMax/scaleStep must define a positive ascending range no greater than 20x.";
        return false;
    }
    if (config.featureMode != TemplateFeatureMode::Intensity &&
        config.featureMode != TemplateFeatureMode::Gradient) {
        message = "featureMode is invalid.";
        return false;
    }
    if (!isFinite(config.occlusionTolerance) || config.occlusionTolerance < 0.0 ||
        config.occlusionTolerance > 0.75) {
        message = "occlusionTolerance must be within [0, 0.75].";
        return false;
    }

    const double angleCount = std::floor((config.angleMax - config.angleMin) / config.angleStep + Epsilon) + 1.0;
    if (!isFinite(angleCount) || angleCount <= 0.0 || angleCount > MaxAngleCount) {
        message = "The configured angle range contains too many samples.";
        return false;
    }
    const double scaleCount = std::floor((config.scaleMax - config.scaleMin) / config.scaleStep + Epsilon) + 1.0;
    if (!isFinite(scaleCount) || scaleCount <= 0.0 || scaleCount > MaxModelCount ||
        angleCount * scaleCount > MaxModelCount) {
        message = "The configured angle/scale search contains too many model samples.";
        return false;
    }
    return true;
}

double centerDistance(const RotatedTemplateMatch& lhs, const RotatedTemplateMatch& rhs)
{
    return std::hypot(lhs.center.x - rhs.center.x, lhs.center.y - rhs.center.y);
}

nlohmann::json pointJson(const cv::Point2d& point)
{
    return { { "x", point.x }, { "y", point.y } };
}

nlohmann::json rectJson(const cv::Rect& rect)
{
    return { { "x", rect.x }, { "y", rect.y }, { "width", rect.width }, { "height", rect.height } };
}

nlohmann::json rectJson(const cv::Rect2d& rect)
{
    return { { "x", rect.x }, { "y", rect.y }, { "width", rect.width }, { "height", rect.height } };
}

} // namespace

RotatedTemplateMatchingResult matchRotatedTemplate(
    const cv::Mat& source,
    const cv::Mat& templ,
    const cv::Rect& roi,
    const RotatedTemplateMatchingConfig& config)
{
    RotatedTemplateMatchingResult result;
    result.sourceSize = source.empty() ? cv::Size() : source.size();
    result.templateSize = templ.empty() ? cv::Size() : templ.size();

    std::string validationMessage;
    if (!validateConfig(config, validationMessage)) {
        result.statusCode = "invalid_config";
        result.message = validationMessage;
        return result;
    }

    cv::Mat sourceGray;
    cv::Mat templateGray;
    cv::Rect searchRoi;
    bool roiClipped = false;
    const bool validRoi = prepareRoi(result.sourceSize, roi, searchRoi, roiClipped);
    const cv::Range retainedRows = grayRowsForSearch(source, searchRoi);
    const GrayConversionStatus sourceStatus = toNormalizedGray32(source, retainedRows, sourceGray);
    if (sourceStatus != GrayConversionStatus::Ok) {
        result.statusCode = "invalid_source";
        result.message = sourceStatus == GrayConversionStatus::LowDynamicRange
            ? "Source image has insufficient dynamic range for normalized correlation."
            : "Source image is empty, contains non-finite data, or has an unsupported channel count.";
        return result;
    }
    const GrayConversionStatus templateStatus = toNormalizedGray32(templ, cv::Range(0, templ.rows), templateGray);
    if (templateStatus != GrayConversionStatus::Ok) {
        result.statusCode = "invalid_template";
        result.message = templateStatus == GrayConversionStatus::LowDynamicRange
            ? "Template image has insufficient dynamic range for normalized correlation."
            : "Template image is empty, contains non-finite data, or has an unsupported channel count.";
        return result;
    }

    if (!validRoi) {
        result.statusCode = "invalid_roi";
        result.message = "ROI must have a positive intersection with the source image.";
        return result;
    }
    result.searchRoi = searchRoi;
    if (roiClipped) {
        result.warnings.push_back("ROI extended outside the source image and was clipped to the valid image bounds.");
    }
    cv::Mat grayRoi = sourceGray(searchRoi - cv::Point(0, retainedRows.start));
    if (!hasUsefulNormalizedDynamicRange(grayRoi)) {
        result.statusCode = "invalid_source";
        result.message = "The effective search ROI has insufficient dynamic range for normalized correlation.";
        return result;
    }
    const int minimumTemplateWidth = std::max(2, cvRound(templateGray.cols * config.scaleMin));
    const int minimumTemplateHeight = std::max(2, cvRound(templateGray.rows * config.scaleMin));
    if (result.searchRoi.width < minimumTemplateWidth || result.searchRoi.height < minimumTemplateHeight) {
        result.statusCode = "template_larger_than_roi";
        result.message = "The minimum configured template scale is larger than the effective search ROI.";
        return result;
    }

    try {
        cv::Mat searchImage;
        if (!makeFeatureImage(grayRoi, config.featureMode, searchImage)) {
            result.statusCode = "invalid_source";
            result.message = "The selected source feature representation has insufficient dynamic range.";
            return result;
        }
        grayRoi.release();
        sourceGray.release();
        const std::vector<double> angles = makeAngles(config);
        const std::vector<double> scales = makeScales(config);
        const long long requestedCandidates = static_cast<long long>(config.maxMatches) * 8LL;
        const int candidateLimit = static_cast<int>(std::clamp(requestedCandidates, 32LL, 512LL));
        const double preliminaryThreshold = std::max(
            0.0, config.scoreThreshold - 0.75 * config.occlusionTolerance);
        std::vector<RotatedTemplateMatch> candidates;
        bool pyramidReduced = false;
        // Each pose uses private correlation scratch. Bound their combined
        // search area to limit the additional working set.
        constexpr size_t concurrentSearchPixels = 2 * 1024 * 1024;
        constexpr int maxPoseWorkers = 8;
        const size_t searchPixels = searchImage.total();
        const int poseWorkers = searchPixels >= 64 * 1024 && angles.size() >= 5
            ? std::max(1, std::min({maxPoseWorkers, cv::getNumThreads(), static_cast<int>(angles.size()),
                static_cast<int>(concurrentSearchPixels / searchPixels)}))
            : 1;
        struct AngleStatus
        {
            bool evaluated = false;
            std::exception_ptr error;
        };
        struct AngleMatches
        {
            std::vector<RotatedTemplateMatch> matches;
            AngleStatus status;
        };
        std::vector<AngleMatches> staged(static_cast<size_t>(poseWorkers > 1 ? poseWorkers : 0));

        for (double templateScale : scales) {
            cv::Mat templateFeature;
            if (!makeScaledTemplate(templateGray, templateScale, config.featureMode, templateFeature)) {
                result.skippedAngles += static_cast<int>(angles.size());
                continue;
            }
            if (templateFeature.cols > searchImage.cols || templateFeature.rows > searchImage.rows) {
                result.skippedAngles += static_cast<int>(angles.size());
                continue;
            }
            ++result.evaluatedScales;

            std::vector<cv::Mat> searchPyramid;
            std::vector<cv::Mat> templatePyramid;
            const int effectiveLevels = buildPyramids(
                searchImage, templateFeature, config.pyramidLevels, searchPyramid, templatePyramid);
            pyramidReduced = pyramidReduced || effectiveLevels < config.pyramidLevels;

            const auto evaluateAngle = [&](double angle, std::vector<RotatedTemplateMatch>& matches, bool& evaluated) {
                const RotatedTemplateModel fullModel = rotateTemplate(templatePyramid.front(), angle);
                if (!fullModel.valid() || fullModel.image.cols > searchImage.cols || fullModel.image.rows > searchImage.rows) {
                    return;
                }
                evaluated = true;

                const auto addCandidate = [&](const ResponsePeak& peak) {
                    double score = 0.0;
                    double visibleFraction = 1.0;
                    if (robustCandidateScore(
                        searchImage, fullModel, peak, config.occlusionTolerance, score, visibleFraction) &&
                        score >= config.scoreThreshold) {
                        matches.push_back(buildMatch(
                            peak, fullModel, angle, templateScale, score, visibleFraction, result.searchRoi.tl()));
                    }
                };

                int level = effectiveLevels - 1;
                RotatedTemplateModel coarseModel;
                while (level > 0) {
                    coarseModel = rotateTemplate(templatePyramid[static_cast<size_t>(level)], angle);
                    if (coarseModel.valid() &&
                        coarseModel.image.cols <= searchPyramid[static_cast<size_t>(level)].cols &&
                        coarseModel.image.rows <= searchPyramid[static_cast<size_t>(level)].rows) {
                        break;
                    }
                    --level;
                }

                if (level == 0) {
                    cv::Mat response;
                    if (!calculateResponse(searchImage, fullModel, response)) {
                        return;
                    }
                    const std::vector<ResponsePeak> peaks = extractPeaks(
                        response, preliminaryThreshold, candidateLimit,
                        std::max(1.0, config.nmsRadius), config.subpixel);
                    for (const ResponsePeak& peak : peaks) {
                        addCandidate(peak);
                    }
                    return;
                }

                cv::Mat coarseResponse;
                if (!calculateResponse(searchPyramid[static_cast<size_t>(level)], coarseModel, coarseResponse)) {
                    return;
                }

                const double pyramidScale = static_cast<double>(1 << level);
                const std::vector<ResponsePeak> coarsePeaks = extractPeaks(
                    coarseResponse, 0.0, candidateLimit,
                    std::max(1.0, config.nmsRadius / pyramidScale), false);
                const int refinementRadius = std::max(4, static_cast<int>(std::ceil(pyramidScale * 2.0)));
                RefinementCorrelator correlator;
                for (const ResponsePeak& coarsePeak : coarsePeaks) {
                    const cv::Point2d predictedCenter =
                        (coarsePeak.location + coarseModel.centerOffset) * pyramidScale;
                    const cv::Point2d predictedTopLeft = predictedCenter - fullModel.centerOffset;
                    ResponsePeak refined;
                    if (refineAtFullResolution(
                        searchImage, fullModel, predictedTopLeft, refinementRadius, config.subpixel, correlator, refined) &&
                        refined.score >= preliminaryThreshold) {
                        addCandidate(refined);
                    }
                }
            };
            const auto runAngle = [&](double angle, std::vector<RotatedTemplateMatch>& matches) {
                AngleStatus status;
                try {
                    evaluateAngle(angle, matches, status.evaluated);
                }
                catch (...) {
                    status.error = std::current_exception();
                }
                return status;
            };
            const auto countAngle = [&](const AngleStatus& status) {
                if (status.evaluated) {
                    ++result.evaluatedAngles;
                    ++result.evaluatedModels;
                }
                else if (!status.error) {
                    ++result.skippedAngles;
                }
                if (status.error) std::rethrow_exception(status.error);
            };
            if (poseWorkers == 1) {
                for (double angle : angles) countAngle(runAngle(angle, candidates));
                continue;
            }

            const int count = static_cast<int>(angles.size());
            for (int first = 0; first < count; first += poseWorkers) {
                const int batch = std::min(poseWorkers, count - first);
                cv::parallel_for_(cv::Range(0, batch), [&](const cv::Range& range) {
                    for (int index = range.start; index < range.end; ++index) {
                        auto& angle = staged[static_cast<size_t>(index)];
                        angle.matches.clear();
                        angle.status = runAngle(angles[static_cast<size_t>(first + index)], angle.matches);
                    }
                }, batch);
                // Fold back in the configured angle order, including candidates
                // with equal scores, before the existing global ranking.
                for (int index = 0; index < batch; ++index) {
                    auto& angle = staged[static_cast<size_t>(index)];
                    countAngle(angle.status);
                    candidates.insert(candidates.end(),
                        std::make_move_iterator(angle.matches.begin()), std::make_move_iterator(angle.matches.end()));
                }
            }
        }

        if (pyramidReduced) {
            result.warnings.push_back(
                "pyramidLevels was reduced for one or more template scales because the model became too small or no longer fit.");
        }

        result.candidateCount = static_cast<int>(candidates.size());
        if (result.skippedAngles > 0) {
            result.warnings.push_back(std::to_string(result.skippedAngles) +
                " angle/scale model sample(s) were skipped because the transformed template did not fit.");
        }
        if (result.evaluatedModels == 0) {
            result.statusCode = "template_larger_than_roi";
            result.message = "The template did not fit the effective search ROI at any configured angle and scale.";
            return result;
        }

        std::stable_sort(candidates.begin(), candidates.end(), [](const auto& lhs, const auto& rhs) {
            if (lhs.score != rhs.score) {
                return lhs.score > rhs.score;
            }
            if (lhs.angle != rhs.angle) {
                return lhs.angle < rhs.angle;
            }
            if (lhs.scale != rhs.scale) {
                return lhs.scale < rhs.scale;
            }
            if (lhs.center.y != rhs.center.y) {
                return lhs.center.y < rhs.center.y;
            }
            return lhs.center.x < rhs.center.x;
        });

        result.matches.reserve(static_cast<size_t>(config.maxMatches));
        for (const RotatedTemplateMatch& candidate : candidates) {
            bool suppressed = false;
            for (const RotatedTemplateMatch& accepted : result.matches) {
                if (centerDistance(candidate, accepted) <= config.nmsRadius) {
                    suppressed = true;
                    break;
                }
            }
            if (!suppressed) {
                result.matches.push_back(candidate);
                if (static_cast<int>(result.matches.size()) >= config.maxMatches) {
                    break;
                }
            }
        }
    }
    catch (const cv::Exception& exception) {
        result.statusCode = "opencv_error";
        result.message = exception.what();
        return result;
    }

    if (result.matches.empty()) {
        result.statusCode = "no_matches";
        result.message = "No match reached scoreThreshold after angle search and non-maximum suppression.";
        return result;
    }

    result.success = true;
    result.statusCode = result.warnings.empty() ? "ok" : "ok_with_warnings";
    result.message = "ok";
    return result;
}

nlohmann::json ToJson(const RotatedTemplateMatch& match)
{
    nlohmann::json corners = nlohmann::json::array();
    for (const cv::Point2d& corner : match.corners) {
        corners.push_back(pointJson(corner));
    }
    return {
        { "center", pointJson(match.center) },
        { "angleDegrees", match.angle },
        { "scale", match.scale },
        { "score", match.score },
        { "rawScore", match.rawScore },
        { "visibleFraction", match.visibleFraction },
        { "boundingBox", rectJson(match.boundingBox) },
        { "corners", std::move(corners) }
    };
}

nlohmann::json ToJson(const RotatedTemplateMatchingResult& result)
{
    nlohmann::json matches = nlohmann::json::array();
    for (const RotatedTemplateMatch& match : result.matches) {
        matches.push_back(ToJson(match));
    }
    return {
        { "success", result.success },
        { "statusCode", result.statusCode },
        { "message", result.message },
        { "sourceSize", { { "width", result.sourceSize.width }, { "height", result.sourceSize.height } } },
        { "templateSize", { { "width", result.templateSize.width }, { "height", result.templateSize.height } } },
        { "searchRoi", rectJson(result.searchRoi) },
        { "evaluatedAngles", result.evaluatedAngles },
        { "evaluatedScales", result.evaluatedScales },
        { "evaluatedModels", result.evaluatedModels },
        { "skippedAngles", result.skippedAngles },
        { "candidateCount", result.candidateCount },
        { "warnings", result.warnings },
        { "matches", std::move(matches) }
    };
}

} // namespace matching
} // namespace cvcore
