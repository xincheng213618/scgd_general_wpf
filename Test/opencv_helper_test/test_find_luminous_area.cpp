// Test for M_FindLuminousArea with self-adaptive thresholding
// Test M_FindLuminousArea adaptive threshold function

#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <iostream>
#include <opencv2/opencv.hpp>
#include <opencv2/geometry.hpp>
#include <nlohmann/json.hpp>
#include "../../Native/include/opencv_media_export.h"
#include "../../Native/opencv_helper/algorithm/area_resize.h"
#include <array>
#include <chrono>
#include <cmath>
#include <combaseapi.h>
#include <cstddef>
#include <cstdio>
#include <cstdint>
#include <cstdlib>
#include <filesystem>
#include <future>
#include <iomanip>
#include <limits>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

#include "test_cuda_fusion.h"
#include "CVCIEFile.hpp"

using json = nlohmann::json;

#include "../../Native/opencv_helper/algorithm/surface_defect/surface_defect.h"

bool RunCalibrationApiSmokeTests();
bool RunCalibrationCacheSmallBudgetTests();
bool RunCalibrationRealDataTests(const std::filesystem::path& testRoot);
bool RunP2AlgorithmTests();
bool RunNativeLoggingTests();
bool RunPseudoColorTests();
bool RunFindCrossLocalSyntheticTests();
bool RunGridDistortionV2Tests();
int RunFindCrossLocalCvRawCommand(int argc, char* argv[]);
bool ReadCIEFile(const std::string& filePath, CVCIEFile& fileInfo);

std::filesystem::path findTestDataFile(const std::filesystem::path& relativePath)
{
    namespace fs = std::filesystem;
    std::vector<fs::path> roots;

    fs::path cursor = fs::current_path();
    for (int i = 0; i < 8 && !cursor.empty(); ++i) {
        roots.push_back(cursor);
        roots.push_back(cursor / "Test" / "opencv_helper_test");

        fs::path parent = cursor.parent_path();
        if (parent == cursor) {
            break;
        }
        cursor = parent;
    }

    for (const fs::path& root : roots) {
        fs::path candidate = root / relativePath;
        if (fs::exists(candidate)) {
            return candidate;
        }
    }

    return {};
}

bool nearlyEqual(double actual, double expected, double tolerance)
{
    return std::isfinite(actual)
        && std::isfinite(expected)
        && std::abs(actual - expected) <= tolerance;
}

bool smokeHImageHelpersValidateLayoutAndOwnership()
{
    std::cout << "HImage helper validation smoke..." << std::endl;

    const int width = 3;
    const int height = 2;
    const int channels = 3;
    const int stride = 16;
    std::vector<unsigned char> padded(static_cast<size_t>(height) * stride, 0);
    for (int y = 0; y < height; ++y) {
        unsigned char* row = padded.data() + static_cast<size_t>(y) * stride;
        for (int x = 0; x < width; ++x) {
            row[x * channels + 0] = static_cast<unsigned char>(10 + x);
            row[x * channels + 1] = static_cast<unsigned char>(20 + y);
            row[x * channels + 2] = static_cast<unsigned char>(30 + x + y);
        }
    }

    HImage valid{};
    valid.rows = height;
    valid.cols = width;
    valid.channels = channels;
    valid.depth = 8;
    valid.stride = stride;
    valid.pData = padded.data();

    cv::Mat view = HImageToMatView(valid);
    const bool validView = !view.empty()
        && view.rows == height
        && view.cols == width
        && view.step == stride
        && view.at<cv::Vec3b>(1, 2)[2] == padded[static_cast<size_t>(1) * stride + 2 * channels + 2];

    HImage invalidChannels = valid;
    invalidChannels.channels = CV_CN_MAX + 1;
    HImage invalidStride = valid;
    invalidStride.stride = width * channels - 1;
    HImage negativeStride = valid;
    negativeStride.stride = -1;

    cv::Mat backing(5, 6, CV_8UC3);
    cv::randu(backing, cv::Scalar::all(0), cv::Scalar::all(255));
    cv::Mat roi = backing(cv::Rect(1, 1, 3, 2));
    HImage owned{};
    const int roiRet = MatToHImage(roi, &owned);

    bool roiCopied = roiRet == 0
        && owned.pData != nullptr
        && owned.rows == roi.rows
        && owned.cols == roi.cols
        && owned.channels == roi.channels()
        && owned.depth == 8
        && owned.stride == owned.cols * owned.channels;
    if (roiCopied) {
        for (int y = 0; y < roi.rows && roiCopied; ++y) {
            for (int x = 0; x < roi.cols; ++x) {
                const cv::Vec3b expected = roi.at<cv::Vec3b>(y, x);
                const unsigned char* pixel = owned.pData + static_cast<size_t>(y) * owned.stride + x * owned.channels;
                if (pixel[0] != expected[0] || pixel[1] != expected[1] || pixel[2] != expected[2]) {
                    roiCopied = false;
                    break;
                }
            }
        }
    }
    CoTaskMemFree(owned.pData);

    HImage unsupported{};
    unsupported.rows = 123;
    unsupported.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    cv::Mat signedMat(2, 2, CV_8SC1);
    const int unsupportedRet = MatToHImage(signedMat, &unsupported);

    return validView
        && HImageToMatView(invalidChannels).empty()
        && HImageToMatView(invalidStride).empty()
        && HImageToMatView(negativeStride).empty()
        && valid.elemSize() == 3
        && invalidChannels.elemSize() == 0
        && roiCopied
        && unsupportedRet == -4
        && unsupported.rows == 0
        && unsupported.pData == nullptr;
}

// Helper function: create test image (bright area in center)
cv::Mat createTestImage(int width, int height, int brightWidth, int brightHeight)
{
    cv::Mat image = cv::Mat::zeros(height, width, CV_8UC1);

    // Create bright area in center
    int startX = (width - brightWidth) / 2;
    int startY = (height - brightHeight) / 2;
    cv::Rect brightArea(startX, startY, brightWidth, brightHeight);
    image(brightArea) = 200; // Set bright area pixel value

    // Add some noise to make it more realistic
    cv::Mat noise(height, width, CV_8UC1);
    cv::randn(noise, 0, 10);
    image += noise;

    return image;
}

cv::Mat createSlantedEdgeImage(int width, int height)
{
    cv::Mat image(height, width, CV_8UC1);
    const double center = width * 0.5;
    for (int y = 0; y < height; ++y) {
        const double edgeX = center + 0.18 * (y - height * 0.5);
        for (int x = 0; x < width; ++x) {
            image.at<unsigned char>(y, x) = x >= edgeX ? 230 : 20;
        }
    }

    cv::GaussianBlur(image, image, cv::Size(3, 3), 0.8);
    return image;
}

// Helper function: create HImage from cv::Mat
HImage createHImageFromMat(const cv::Mat& mat)
{
    HImage himg;
    himg.rows = mat.rows;
    himg.cols = mat.cols;
    himg.channels = mat.channels();
    himg.depth = static_cast<int>(mat.elemSize1() * 8);
    himg.stride = static_cast<int>(mat.step);
    himg.isDispose = true;
    himg.pData = const_cast<unsigned char*>(mat.data);
    return himg;
}

bool smokeFindLuminousArea()
{
    cv::Mat image = createTestImage(320, 240, 80, 60);
    HImage himg = createHImageFromMat(image);
    RoiRect roi = {0, 0, 0, 0};

    json config;
    config["Threshold"] = 100;
    config["UseRotatedRect"] = false;
    std::string configStr = config.dump();

    char* result = nullptr;
    const int ret = M_FindLuminousArea(himg, roi, configStr.c_str(), &result);
    if (ret <= 0 || result == nullptr) {
        return false;
    }

    json resultJson = json::parse(result, nullptr, false);
    FreeResult(result);
    return !resultJson.is_discarded()
        && resultJson.contains("X")
        && resultJson.contains("Y")
        && resultJson.contains("Width")
        && resultJson.contains("Height");
}

bool smokeInvalidJsonDoesNotThrow()
{
    cv::Mat image = createTestImage(320, 240, 80, 60);
    HImage himg = createHImageFromMat(image);
    RoiRect roi = {0, 0, 0, 0};

    char* result = nullptr;
    const int ret = M_FindLuminousArea(himg, roi, "{", &result);
    if (result != nullptr) {
        FreeResult(result);
        return false;
    }

    return ret < 0;
}

static cv::Mat createRobustLuminousFixture(
    int width,
    int height,
    const std::array<cv::Point2f, 4>& corners,
    bool severeArtifacts)
{
    cv::Mat mask = cv::Mat::zeros(height, width, CV_8U);
    std::vector<cv::Point> polygon;
    for (const cv::Point2f& corner : corners) {
        polygon.emplace_back(cvRound(corner.x), cvRound(corner.y));
    }
    cv::fillConvexPoly(mask, polygon, cv::Scalar(255), cv::LINE_AA);

    cv::Mat image(height, width, CV_32F, cv::Scalar(900.0f));
    const cv::Point2f darkCorner = corners[0];
    const double diagonal = std::hypot(static_cast<double>(width), static_cast<double>(height));
    for (int y = 0; y < height; ++y) {
        float* imageRow = image.ptr<float>(y);
        const unsigned char* maskRow = mask.ptr<unsigned char>(y);
        for (int x = 0; x < width; ++x) {
            imageRow[x] += static_cast<float>(0.18 * x + 0.11 * y);
            if (maskRow[x] == 0) {
                continue;
            }
            const double cornerDistance = std::hypot(x - darkCorner.x, y - darkCorner.y) / diagonal;
            const double vignette = severeArtifacts
                ? 0.20 + 0.80 * std::clamp(cornerDistance / 0.38, 0.0, 1.0)
                : 0.62 + 0.38 * std::clamp(cornerDistance / 0.28, 0.0, 1.0);
            const double vertical = 0.90 + 0.10 * std::cos((y - height * 0.5) / height * CV_PI);
            imageRow[x] = static_cast<float>(900.0 + 44000.0 * vignette * vertical);
        }
    }

    if (severeArtifacts) {
        // A local light leak creates a second, stronger edge outside the right
        // side. It covers too little of the side to win the four-line consensus.
        cv::Mat leakMask = cv::Mat::zeros(height, width, CV_8U);
        const cv::Point center(
            cvRound((corners[1].x + corners[2].x) * 0.5 + 26.0),
            cvRound((corners[1].y + corners[2].y) * 0.5));
        cv::ellipse(leakMask, center, cv::Size(72, 68), 7.0, 0.0, 360.0, cv::Scalar(255), cv::FILLED, cv::LINE_AA);
        image.setTo(18500.0f, leakMask);

        // A saturated inner patch exercises the fact that the nominal edge is
        // found from side support rather than an intensity iso-contour.
        cv::ellipse(image, cv::Point(width / 2, height / 2), cv::Size(95, 70), 0.0, 0.0, 360.0, cv::Scalar(65000.0f), cv::FILLED);
    }

    cv::GaussianBlur(image, image, cv::Size(), severeArtifacts ? 2.2 : 1.3);
    cv::Mat noise(image.size(), CV_32F);
    cv::RNG rng(severeArtifacts ? 0xA771 : 0x517);
    rng.fill(noise, cv::RNG::NORMAL, 0.0, severeArtifacts ? 850.0 : 260.0);
    image += noise;
    cv::max(image, 0.0, image);
    cv::min(image, 65535.0, image);
    cv::Mat image16;
    image.convertTo(image16, CV_16U);
    return image16;
}

static cv::Mat createHaloLuminousFixture()
{
    cv::Mat image(1067, 1600, CV_32F);
    for (int y = 0; y < image.rows; ++y) {
        float* row = image.ptr<float>(y);
        for (int x = 0; x < image.cols; ++x) {
            const double haloX = (x - 810.0) / 145.0;
            const double haloY = (y - 420.0) / 100.0;
            double value = 100.0 + 6000.0 * std::exp(-0.5 * (haloX * haloX + haloY * haloY));
            if (x >= 651 && x <= 930 && y >= 402 && y <= 668) {
                const double horizontal = 0.10 + 0.90 * (x - 651.0) / 279.0;
                const double vertical = 0.30 + 0.70 * (668.0 - y) / 266.0;
                value += 40000.0 * horizontal * vertical;
            }
            row[x] = static_cast<float>(value);
        }
    }
    cv::GaussianBlur(image, image, cv::Size(), 0.8);
    cv::Mat image16;
    image.convertTo(image16, CV_16U);
    return image16;
}

static double signedFixtureArea(const std::array<cv::Point2f, 4>& corners)
{
    double area = 0.0;
    for (size_t index = 0; index < corners.size(); ++index) {
        const cv::Point2f& current = corners[index];
        const cv::Point2f& next = corners[(index + 1) % corners.size()];
        area += static_cast<double>(current.x) * next.y - static_cast<double>(current.y) * next.x;
    }
    return area * 0.5;
}

static std::array<cv::Point2f, 4> orderFixtureCorners(std::array<cv::Point2f, 4> corners)
{
    cv::Point2f center{};
    for (const cv::Point2f& corner : corners) {
        center += corner;
    }
    center *= 0.25f;
    std::sort(corners.begin(), corners.end(), [&](const cv::Point2f& left, const cv::Point2f& right) {
        return std::atan2(left.y - center.y, left.x - center.x)
            < std::atan2(right.y - center.y, right.x - center.x);
    });
    if (signedFixtureArea(corners) < 0.0) {
        std::reverse(corners.begin(), corners.end());
    }
    auto first = std::min_element(corners.begin(), corners.end(), [](const cv::Point2f& left, const cv::Point2f& right) {
        const double leftScore = left.x + left.y;
        const double rightScore = right.x + right.y;
        return leftScore == rightScore ? left.y < right.y : leftScore < rightScore;
    });
    std::rotate(corners.begin(), first, corners.end());
    return corners;
}

static cv::Mat addSideEdgeOcclusion(
    const cv::Mat& source,
    const std::array<cv::Point2f, 4>& corners,
    int side,
    double startFraction,
    double endFraction)
{
    cv::Mat occluded = source.clone();
    cv::Point2f center{};
    for (const cv::Point2f& corner : corners) {
        center += corner;
    }
    center *= 0.25f;
    const cv::Point2f start = corners[side];
    const cv::Point2f end = corners[(side + 1) % corners.size()];
    cv::Point2f inward = center - (start + end) * 0.5f;
    inward *= static_cast<float>(1.0 / cv::norm(inward));
    const cv::Point2f from = start + (end - start) * static_cast<float>(startFraction);
    const cv::Point2f to = start + (end - start) * static_cast<float>(endFraction);
    const std::vector<cv::Point> cover{
        cv::Point(from - inward * 28.0f),
        cv::Point(to - inward * 28.0f),
        cv::Point(to + inward * 58.0f),
        cv::Point(from + inward * 58.0f)
    };
    cv::fillConvexPoly(occluded, cover, cv::Scalar(950), cv::LINE_AA);
    cv::GaussianBlur(occluded, occluded, cv::Size(), 1.1);
    return occluded;
}

static cv::Mat addTopEdgeOcclusion(
    const cv::Mat& source,
    const std::array<cv::Point2f, 4>& corners,
    double startFraction,
    double endFraction)
{
    return addSideEdgeOcclusion(source, corners, 0, startFraction, endFraction);
}

static cv::Mat createNestedLuminousFixture(
    int width,
    int height,
    const std::array<cv::Point2f, 4>& outerCorners,
    const std::array<cv::Point2f, 4>& innerCorners)
{
    cv::Mat image(height, width, CV_32F, cv::Scalar(1800.0f));
    cv::Mat outerMask = cv::Mat::zeros(height, width, CV_8U);
    cv::Mat innerMask = cv::Mat::zeros(height, width, CV_8U);
    std::vector<cv::Point> outer;
    std::vector<cv::Point> inner;
    for (const cv::Point2f& point : outerCorners) {
        outer.emplace_back(cvRound(point.x), cvRound(point.y));
    }
    for (const cv::Point2f& point : innerCorners) {
        inner.emplace_back(cvRound(point.x), cvRound(point.y));
    }
    cv::fillConvexPoly(outerMask, outer, cv::Scalar(255), cv::LINE_AA);
    cv::fillConvexPoly(innerMask, inner, cv::Scalar(255), cv::LINE_AA);
    // With the saturated inner rectangle setting the global high tail, the
    // outer display normalizes to roughly 0.05--0.06 and appears only in the
    // lowest threshold bucket across all three blur scales.
    image.setTo(5000.0f, outerMask);
    image.setTo(61000.0f, innerMask);
    cv::GaussianBlur(image, image, cv::Size(), 1.5);
    cv::Mat noise(image.size(), CV_32F);
    cv::RNG rng(0x0A71E2);
    rng.fill(noise, cv::RNG::NORMAL, 0.0, 180.0);
    image += noise;
    cv::max(image, 0.0, image);
    cv::min(image, 65535.0, image);
    cv::Mat image16;
    image.convertTo(image16, CV_16U);
    return image16;
}

static cv::Mat createManyNestedLuminousFixture(
    int width,
    int height,
    const std::array<cv::Point2f, 4>& outerCorners)
{
    cv::Mat image(height, width, CV_32F, cv::Scalar(1800.0f));
    std::vector<cv::Point> outer;
    for (const cv::Point2f& point : outerCorners) {
        outer.emplace_back(cvRound(point.x), cvRound(point.y));
    }
    cv::fillConvexPoly(image, outer, cv::Scalar(5000.0f), cv::LINE_AA);
    for (int row = 0; row < 3; ++row) {
        for (int column = 0; column < 5; ++column) {
            cv::rectangle(
                image,
                cv::Rect(205 + column * 110, 178 + row * 132, 32, 26),
                cv::Scalar(61000.0f),
                cv::FILLED,
                cv::LINE_AA);
        }
    }
    cv::GaussianBlur(image, image, cv::Size(), 1.25);
    cv::Mat noise(image.size(), CV_32F);
    cv::RNG rng(0x0B10C5);
    rng.fill(noise, cv::RNG::NORMAL, 0.0, 120.0);
    image += noise;
    cv::max(image, 0.0, image);
    cv::min(image, 65535.0, image);
    cv::Mat image16;
    image.convertTo(image16, CV_16U);
    return image16;
}

static cv::Mat createUniformLuminousFixture(
    int width,
    int height,
    const std::array<cv::Point2f, 4>& corners,
    uint16_t panelValue,
    bool addTinySaturatedLeak)
{
    cv::Mat image(height, width, CV_16UC1, cv::Scalar(1200));
    std::vector<cv::Point> polygon;
    for (const cv::Point2f& point : corners) {
        polygon.emplace_back(cvRound(point.x), cvRound(point.y));
    }
    cv::fillConvexPoly(image, polygon, cv::Scalar(panelValue), cv::LINE_AA);
    if (addTinySaturatedLeak) {
        // 48x44 is about 0.36% of this fixture: bright enough to dominate
        // max-based normalization, but intentionally below the robust high tail.
        cv::rectangle(
            image,
            cv::Rect(width / 2 - 24, height / 2 - 22, 48, 44),
            cv::Scalar(65535),
            cv::FILLED);
    }
    return image;
}

static cv::Mat createTwoWeakAdjacentSidesFixture(
    int width,
    int height,
    const std::array<cv::Point2f, 4>& corners)
{
    cv::Mat sharp(height, width, CV_32F, cv::Scalar(1200.0f));
    cv::rectangle(
        sharp,
        cv::Rect(
            cvRound(corners[0].x),
            cvRound(corners[0].y),
            cvRound(corners[1].x - corners[0].x),
            cvRound(corners[3].y - corners[0].y)),
        cv::Scalar(48000.0f),
        cv::FILLED);

    cv::Mat softlyBounded;
    cv::GaussianBlur(sharp, softlyBounded, cv::Size(), 70.0, 70.0, cv::BORDER_REPLICATE);
    cv::Mat weakSideMask = cv::Mat::zeros(height, width, CV_8U);
    cv::rectangle(
        weakSideMask,
        cv::Rect(0, 0, width, cvRound(corners[0].y + 110.0f)),
        cv::Scalar(255),
        cv::FILLED);
    cv::rectangle(
        weakSideMask,
        cv::Rect(cvRound(corners[1].x - 220.0f), 0,
            width - cvRound(corners[1].x - 220.0f), height),
        cv::Scalar(255),
        cv::FILLED);
    softlyBounded.copyTo(sharp, weakSideMask);

    cv::Mat noise(sharp.size(), CV_32F);
    cv::RNG rng(0x2A6E5);
    rng.fill(noise, cv::RNG::NORMAL, 0.0, 100.0);
    sharp += noise;
    cv::max(sharp, 0.0, sharp);
    cv::min(sharp, 65535.0, sharp);
    cv::Mat image16;
    sharp.convertTo(image16, CV_16U);
    return image16;
}

static bool validateLuminousV2Rejection(const json& output, const std::string& expectedReason = {})
{
    if (output.value("Success", true)
        || output.value("Algorithm", std::string()) != "RobustV2"
        || output.value("FailureReason", std::string()).empty()) {
        std::cerr << "Expected V2 rejection: " << output.dump() << std::endl;
        return false;
    }
    if (!expectedReason.empty() && output.value("FailureReason", std::string()) != expectedReason) {
        std::cerr << "Unexpected V2 rejection reason: " << output.dump() << std::endl;
        return false;
    }
    return true;
}

static bool callLuminousV2(const cv::Mat& image, RoiRect roi, const json& config, json& output, int& returnCode)
{
    HImage hImage = createHImageFromMat(image);
    char* result = nullptr;
    const std::string configText = config.dump();
    returnCode = M_FindLuminousAreaV2(hImage, roi, configText.c_str(), &result);
    if (returnCode <= 0 || result == nullptr) {
        if (result != nullptr) {
            FreeResult(result);
        }
        return false;
    }
    output = json::parse(result, nullptr, false);
    FreeResult(result);
    return !output.is_discarded();
}

static bool validateLuminousV2Success(
    const json& output,
    const std::array<cv::Point2f, 4>& expected,
    double tolerance)
{
    if (!output.value("Success", false)
        || output.value("Algorithm", std::string()) != "RobustV2"
        || !output.contains("Corners") || output["Corners"].size() != 4
        || !output.contains("SideQuality") || output["SideQuality"].size() != 4
        || !output.contains("Warnings") || !output["Warnings"].is_array()) {
        std::cerr << "Unexpected V2 JSON: " << output.dump() << std::endl;
        return false;
    }

    for (size_t index = 0; index < expected.size(); ++index) {
        const double x = output["Corners"][index].value("X", -1e9);
        const double y = output["Corners"][index].value("Y", -1e9);
        if (std::hypot(x - expected[index].x, y - expected[index].y) > tolerance) {
            std::cerr << "Corner " << index << " outside tolerance: " << x << ", " << y
                << " expected " << expected[index].x << ", " << expected[index].y
                << " JSON=" << output.dump() << std::endl;
            return false;
        }
    }

    const double confidence = output.value("Confidence", -1.0);
    return confidence >= 0.0 && confidence <= 1.0
        && output.value("FailureReason", std::string("missing")).empty();
}

static bool validateLuminousV2CanonicalCornerSet(
    const json& output,
    const std::array<cv::Point2f, 4>& expected,
    double tolerance)
{
    if (!output.value("Success", false)
        || !output.contains("Corners") || output["Corners"].size() != 4
        || !output.contains("SideQuality") || output["SideQuality"].size() != 4) {
        return false;
    }
    std::array<cv::Point2f, 4> actual{};
    for (size_t index = 0; index < actual.size(); ++index) {
        actual[index] = cv::Point2f(
            output["Corners"][index].value("X", -1e9f),
            output["Corners"][index].value("Y", -1e9f));
    }
    const auto leftTop = std::min_element(actual.begin(), actual.end(), [](const cv::Point2f& left, const cv::Point2f& right) {
        const double leftScore = static_cast<double>(left.x) + left.y;
        const double rightScore = static_cast<double>(right.x) + right.y;
        return leftScore == rightScore ? left.y < right.y : leftScore < rightScore;
    });
    if (leftTop != actual.begin() || signedFixtureArea(actual) <= 0.0) {
        return false;
    }

    std::array<bool, 4> matched{};
    for (const cv::Point2f& point : actual) {
        double bestDistance = std::numeric_limits<double>::max();
        size_t bestIndex = expected.size();
        for (size_t index = 0; index < expected.size(); ++index) {
            if (!matched[index]) {
                const double distance = cv::norm(point - expected[index]);
                if (distance < bestDistance) {
                    bestDistance = distance;
                    bestIndex = index;
                }
            }
        }
        if (bestIndex == expected.size() || bestDistance > tolerance) {
            return false;
        }
        matched[bestIndex] = true;
    }

    static constexpr std::array<const char*, 4> sideNames{ "Top", "Right", "Bottom", "Left" };
    for (size_t index = 0; index < sideNames.size(); ++index) {
        if (output["SideQuality"][index].value("Name", std::string()) != sideNames[index]) {
            return false;
        }
    }
    return true;
}

static bool hasLuminousV2Warning(const json& output, const std::string& warning)
{
    if (!output.contains("Warnings") || !output["Warnings"].is_array()) {
        return false;
    }
    return std::any_of(output["Warnings"].begin(), output["Warnings"].end(), [&](const json& value) {
        return value.is_string() && value.get<std::string>() == warning;
    });
}

static bool validateLuminousV2DegradedSuccess(
    const json& output,
    const std::array<cv::Point2f, 4>& expected,
    double tolerance,
    double cleanConfidence,
    const std::string& requiredWarning = {})
{
    if (!validateLuminousV2Success(output, expected, tolerance)
        || output["Warnings"].empty()) {
        std::cerr << "Expected recoverable V2 result with diagnostics: " << output.dump() << std::endl;
        return false;
    }

    const double confidence = output.value("Confidence", -1.0);
    if (confidence >= cleanConfidence) {
        std::cerr << "Recoverable degradation did not reduce confidence below " << cleanConfidence
            << ": " << output.dump() << std::endl;
        return false;
    }
    if (!requiredWarning.empty() && !hasLuminousV2Warning(output, requiredWarning)) {
        std::cerr << "Missing V2 warning " << requiredWarning << ": " << output.dump() << std::endl;
        return false;
    }
    return true;
}

static bool VerifyIntegerAreaResize()
{
#if defined(_M_X64) && !defined(_M_ARM64EC)
    if (!cv::checkHardwareSupport(CV_CPU_AVX2) || (cv::ipp::useIPP() && cv::ipp::useIPP_NotExact())) return true;
    constexpr int width = 3457;
    constexpr int height = 2317;
    constexpr double scale = 1600.0 / width;
    cv::RNG rng(0x51A8E5);
    for (const int type : {CV_8UC1, CV_16UC1, CV_8UC3, CV_8UC4, CV_16UC3}) {
        cv::Mat backing(height + 4, width + 7, type);
        cv::Mat input = backing(cv::Rect(3, 2, width, height));
        rng.fill(input, cv::RNG::UNIFORM, 0.0, CV_MAT_DEPTH(type) == CV_16U ? 65536.0 : 256.0);
        cv::Mat reference, actual;
        cv::resize(input, reference, cv::Size(), scale, scale, cv::INTER_AREA);
        if (!cvnative::area_resize::TryResizeIntegerArea(input, actual, scale)
            || reference.size() != actual.size() || cv::norm(reference, actual, cv::NORM_INF) != 0.0) {
            std::cerr << "V2 area resize changed pixels for OpenCV type " << type << std::endl;
            return false;
        }
        for (const auto destination : {cv::Size(1600, 1072), cv::Size(583, height / 7)}) {
            cv::resize(input, reference, destination, 0, 0, cv::INTER_AREA);
            if (!cvnative::area_resize::TryResizeIntegerArea(input, actual, destination)
                || reference.size() != actual.size() || cv::norm(reference, actual, cv::NORM_INF) != 0.0) {
                std::cerr << "Explicit area resize changed pixels for OpenCV type " << type << std::endl;
                return false;
            }
        }

        const unsigned int previousControl = _mm_getcsr();
        _mm_setcsr((previousControl & ~_MM_ROUND_MASK) | _MM_ROUND_DOWN);
        const bool accepted = cvnative::area_resize::TryResizeIntegerArea(input, actual, scale);
        const bool acceptedExplicit = cvnative::area_resize::TryResizeIntegerArea(input, actual, cv::Size(1600, 1072));
        _mm_setcsr(previousControl);
        if (accepted || acceptedExplicit) {
            std::cerr << "V2 area resize must defer directed rounding to OpenCV" << std::endl;
            return false;
        }
    }
#endif
    return true;
}

static bool VerifyLuminousBoundaryEvidence()
{
    bool passed = true;

    // Trimming a fixed fraction of the perimeter can move both short ends of
    // an elongated target outside the caliper search band.
    for (float angle : { 0.0f, 15.0f, 67.0f, 90.0f }) {
        cv::Point2f vertices[4];
        cv::RotatedRect({ 400.0f, 300.0f }, { 480.0f, 40.0f }, angle).points(vertices);
        const auto strip = orderFixtureCorners({ vertices[0], vertices[1], vertices[2], vertices[3] });
        const cv::Mat image = createUniformLuminousFixture(800, 600, strip, 42000, false);
        json output;
        int code = 0;
        if (!callLuminousV2(image, RoiRect{}, json::object(), output, code)
            || !validateLuminousV2Success(output, strip, 3.0)) {
            std::cerr << "V2 elongated panel failed at " << angle << std::endl;
            passed = false;
        }
    }

    // A smooth radial falloff has strong directional derivatives but no
    // straight edges, even if all of the calipers agree on a tangent.
    cv::Mat spot(600, 800, CV_16UC1);
    for (int y = 0; y < spot.rows; ++y) {
        auto* row = spot.ptr<uint16_t>(y);
        for (int x = 0; x < spot.cols; ++x) {
            const int radiusSquared = (x - 400) * (x - 400) + (y - 300) * (y - 300);
            row[x] = static_cast<uint16_t>(1200 + 40000 * std::exp(-radiusSquared / (2.0 * 45 * 45)));
        }
    }
    json spotOutput;
    int spotCode = 0;
    if (!callLuminousV2(spot, RoiRect{}, json::object(), spotOutput, spotCode)
        || !validateLuminousV2Rejection(spotOutput)) {
        std::cerr << "V2 smooth spot was accepted as a panel" << std::endl;
        passed = false;
    }

    cv::RNG rng(0x51CB);
    for (int i = 0; i < 6; ++i) {
        cv::Mat noise(360, 480, CV_16UC1);
        rng.fill(noise, cv::RNG::NORMAL, 4800., 600.);
        cv::GaussianBlur(noise, noise, cv::Size(), 1.4);
        json output;
        int code = 0;
        if (!callLuminousV2(noise, RoiRect{}, json::object(), output, code)
            || !validateLuminousV2Rejection(output)) {
            std::cerr << "V2 correlated noise was accepted as a panel at " << i << std::endl;
            passed = false;
        }
    }

    // A narrow light spot can produce one apparent sharp edge even when
    // three smoothing scales agree on a diamond-shaped contour.
    for (int variant = 0; variant < 2; ++variant) {
        cv::Mat diffuse(1024, 1500, CV_16UC1);
        cv::RNG noise = variant == 0 ? rng : cv::RNG(1);
        noise.fill(diffuse, cv::RNG::NORMAL, 4800., 680.);
        const double sigmaX = variant == 0 ? 27.0 : 17.0;
        const double sigmaY = variant == 0 ? 78.0 : 110.0;
        for (int y = 0; y < diffuse.rows; ++y) {
            auto* row = diffuse.ptr<uint16_t>(y);
            const double dy = (y - 512) / sigmaY;
            for (int x = 0; x < diffuse.cols; ++x) {
                const double dx = (x - 750) / sigmaX;
                row[x] += static_cast<uint16_t>(22000 * std::exp(-0.5 * (dx * dx + dy * dy)));
            }
        }
        if (!callLuminousV2(diffuse, RoiRect{}, json::object(), spotOutput, spotCode)
            || !validateLuminousV2Rejection(spotOutput)) {
            std::cerr << "V2 noisy diffuse highlight was accepted as a panel at " << variant << std::endl;
            passed = false;
        }
    }

    // A low threshold can connect background noise to one side of the
    // panel. A larger contour with a sparse edge must not win on area alone.
    const std::array<cv::Point2f, 4> noisyExpected{
        cv::Point2f(142, 163), cv::Point2f(653, 175), cv::Point2f(654, 423), cv::Point2f(159, 410)
    };
    cv::Mat noisy(550, 800, CV_32F, cv::Scalar(1500));
    cv::fillConvexPoly(noisy, std::vector<cv::Point>(noisyExpected.begin(), noisyExpected.end()), cv::Scalar(38000));
    cv::GaussianBlur(noisy, noisy, cv::Size(), 1.4);
    cv::Mat grain(noisy.size(), CV_32F);
    cv::RNG(210).fill(grain, cv::RNG::NORMAL, 0., 2500.);
    noisy += grain;
    noisy.convertTo(noisy, CV_16U);
    json noisyOutput;
    int noisyCode = 0;
    if (!callLuminousV2(noisy, RoiRect{}, json::object(), noisyOutput, noisyCode)
        || !validateLuminousV2Success(noisyOutput, noisyExpected, 3.0)) {
        std::cerr << "V2 preferred a noisy outer contour to the measured panel" << std::endl;
        passed = false;
    }

    // The panel occupies less than 1% of the frame. A shallow background
    // gradient must not turn the tails of the blur into the measured edge.
    const std::array<cv::Point2f, 4> smallExpected{
        cv::Point2f(360, 270), cv::Point2f(410, 270), cv::Point2f(410, 305), cv::Point2f(360, 305)
    };
    cv::Mat smallPanel = createUniformLuminousFixture(800, 600, smallExpected, 29200, false);
    cv::GaussianBlur(smallPanel, smallPanel, cv::Size(), 2.0);
    for (int y = 0; y < smallPanel.rows; ++y) {
        auto* row = smallPanel.ptr<uint16_t>(y);
        for (int x = 0; x < smallPanel.cols; ++x) {
            row[x] += static_cast<uint16_t>(x);
        }
    }
    json smallOutput;
    int smallCode = 0;
    if (!callLuminousV2(smallPanel, RoiRect{}, json::object(), smallOutput, smallCode)
        || !validateLuminousV2Success(smallOutput, smallExpected, 2.0)) {
        std::cerr << "V2 small panel on a sloped background failed" << std::endl;
        passed = false;
    }

    // Both the target and a saturated defect can fit in the upper tail.
    // The defect must not replace a measured outer boundary on either side
    // of the 1% normalization percentile.
    for (int halfWidth : { 29, 37 }) {
        const float r = static_cast<float>(halfWidth);
        const std::array<cv::Point2f, 4> outer{
            cv::Point2f(400 - r, 300 - r), cv::Point2f(400 + r, 300 - r),
            cv::Point2f(400 + r, 300 + r), cv::Point2f(400 - r, 300 + r)
        };
        cv::Mat nested(600, 800, CV_16UC1, cv::Scalar(1200));
        cv::rectangle(nested, outer[0], outer[2], cv::Scalar(2000), cv::FILLED);
        cv::rectangle(nested, cv::Point(379, 279), cv::Point(421, 321), cv::Scalar(65000), cv::FILLED);
        cv::GaussianBlur(nested, nested, cv::Size(), 1.2);
        json output;
        int code = 0;
        if (!callLuminousV2(nested, RoiRect{}, json::object(), output, code)
            || !validateLuminousV2Success(output, outer, 3.0)) {
            std::cerr << "V2 selected a saturated defect inside a small panel at " << halfWidth << std::endl;
            passed = false;
        }
    }

    // The background rises by more than the panel step across this frame.
    // A saturated interior defect must not become the detected panel.
    const std::array<cv::Point2f, 4> slopedExpected{
        cv::Point2f(153, 127), cv::Point2f(610, 80), cv::Point2f(680, 472), cv::Point2f(104, 502)
    };
    const cv::Mat dim = createUniformLuminousFixture(800, 600, slopedExpected, 1250, true);
    json dimOutput;
    int dimCode = 0;
    if (!callLuminousV2(dim, RoiRect{}, json::object(), dimOutput, dimCode)
        || !validateLuminousV2Success(dimOutput, slopedExpected, 3.0)) {
        std::cerr << "V2 lost a dim panel below one gray8 bin of the saturated leak" << std::endl;
        passed = false;
    }

    cv::Mat sloped = createUniformLuminousFixture(800, 600, slopedExpected, 1800, true);
    for (int y = 0; y < sloped.rows; ++y) {
        auto* row = sloped.ptr<uint16_t>(y);
        for (int x = 0; x < sloped.cols; ++x) {
            row[x] = cv::saturate_cast<uint16_t>(row[x] + 1.5 * x + 0.8 * y);
        }
    }
    cv::GaussianBlur(sloped, sloped, cv::Size(), 1.2);
    json slopedOutput;
    int slopedCode = 0;
    if (!callLuminousV2(sloped, RoiRect{}, json::object(), slopedOutput, slopedCode)
        || !validateLuminousV2Success(slopedOutput, slopedExpected, 3.0)) {
        std::cerr << "V2 dim panel on an uneven background failed" << std::endl;
        passed = false;
    }

    // Here blur levels merge into a single coarse candidate. The diffuse
    // top must not replace the measured line, even without a second box.
    const std::array<cv::Point2f, 4> panel{
        cv::Point2f(120, 100), cv::Point2f(680, 100), cv::Point2f(680, 450), cv::Point2f(120, 450)
    };
    cv::Mat glow = createUniformLuminousFixture(800, 600, panel, 38000, false);
    for (int y = 0; y < 100; ++y) {
        auto* row = glow.ptr<uint16_t>(y);
        std::fill(row + 120, row + 681, static_cast<uint16_t>(1200 + 14720 * std::exp((y - 100) / 20.0)));
    }
    cv::GaussianBlur(glow, glow, cv::Size(), 1.0);
    json glowOutput;
    int glowCode = 0;
    if (!callLuminousV2(glow, RoiRect{}, json::object(), glowOutput, glowCode)
        || !validateLuminousV2Success(glowOutput, panel, 2.0)
        || hasLuminousV2Warning(glowOutput, "InferredTopSide")) {
        std::cerr << "V2 ignored an independently measured edge beneath a halo" << std::endl;
        passed = false;
    }
    return passed;
}

bool RunLuminousAreaV2SyntheticTests()
{
    std::cout << "M_FindLuminousAreaV2 synthetic regression..." << std::endl;
    if (!VerifyIntegerAreaResize()) return false;
    const bool boundaryEvidencePassed = VerifyLuminousBoundaryEvidence();
    const std::array<cv::Point2f, 4> expected{
        cv::Point2f(153.0f, 126.0f),
        cv::Point2f(746.0f, 96.0f),
        cv::Point2f(779.0f, 526.0f),
        cv::Point2f(119.0f, 558.0f)
    };
    double cleanConfidence = -1.0;

    const std::array<cv::Point2f, 4> haloExpected{
        cv::Point2f(651.0f, 402.0f), cv::Point2f(930.0f, 402.0f),
        cv::Point2f(930.0f, 668.0f), cv::Point2f(651.0f, 668.0f)
    };
    json haloOutput;
    int haloReturnCode = 0;
    if (!callLuminousV2(createHaloLuminousFixture(), RoiRect{ 0, 0, 0, 0 }, json::object(),
        haloOutput, haloReturnCode)
        || !validateLuminousV2Success(haloOutput, haloExpected, 5.0)
        || hasLuminousV2Warning(haloOutput, "InferredTopSide")) {
        std::cerr << "V2 halo inference replaced a measured boundary: " << haloOutput.dump() << std::endl;
        return false;
    }

    for (bool severe : { false, true }) {
        cv::Mat image = createRobustLuminousFixture(920, 680, expected, severe);
        json output;
        int returnCode = 0;
        if (!callLuminousV2(image, RoiRect{ 0, 0, 0, 0 }, json::object(), output, returnCode)
            || !validateLuminousV2Success(output, expected, severe ? 18.0 : 10.0)) {
            std::cerr << "V2 " << (severe ? "artifact" : "perspective") << " fixture failed" << std::endl;
            return false;
        }
        if (!severe) {
            cleanConfidence = output.value("Confidence", -1.0);
        }
        // Candidate fits keep their original seeds and merge order. Changing
        // worker scheduling must preserve the complete public result.
        struct RestoreThreadCount {
            int previous = cv::getNumThreads();
            ~RestoreThreadCount() { cv::setNumThreads(previous); }
        } restoreThreads;
        for (int threadCount : { 1, restoreThreads.previous }) {
            cv::setNumThreads(threadCount);
            for (int repeat = 0; repeat < 2; ++repeat) {
                json repeated;
                int repeatedCode = 0;
                if (!callLuminousV2(image, RoiRect{ 0, 0, 0, 0 }, json::object(), repeated, repeatedCode)
                    || repeatedCode != returnCode || repeated != output) {
                    std::cerr << "V2 complete result changed with worker scheduling" << std::endl;
                    return false;
                }
            }
        }
        std::array<std::future<bool>, 4> concurrentChecks;
        for (auto& check : concurrentChecks) {
            check = std::async(std::launch::async, [&] {
                json concurrent;
                int concurrentCode = 0;
                return callLuminousV2(image, RoiRect{ 0, 0, 0, 0 }, json::object(), concurrent, concurrentCode)
                    && concurrentCode == returnCode && concurrent == output;
            });
        }
        for (auto& check : concurrentChecks) {
            if (!check.get()) {
                std::cerr << "V2 complete result changed with concurrent callers" << std::endl;
                return false;
            }
        }
    }

    // Broad supports exercise packed morphology at both working sizes.
    const std::array<cv::Point2f, 4> packedExpected{
        cv::Point2f(73.0f, 61.0f), cv::Point2f(2201.0f, 49.0f),
        cv::Point2f(2259.0f, 1683.0f), cv::Point2f(52.0f, 1719.0f)
    };
    cv::Mat packedImage = createRobustLuminousFixture(2299, 1771, packedExpected, false);
    for (const int processingSize : {1600, 4096}) {
        json packedOutput;
        int packedCode = 0;
        if (!callLuminousV2(packedImage, RoiRect{}, {{"MaxProcessingSize", processingSize}}, packedOutput, packedCode)
            || !validateLuminousV2Success(packedOutput, packedExpected, 8.0)) {
            std::cerr << "V2 large binary-support regression failed at " << processingSize << std::endl;
            return false;
        }
    }

    bool coarseRetentionRegressionsPassed = true;
    cv::Mat manyNestedLuminous = createManyNestedLuminousFixture(920, 680, expected);
    json manyNestedLuminousOutput;
    int manyNestedLuminousReturnCode = 0;
    const auto manyNestedStarted = std::chrono::steady_clock::now();
    if (!callLuminousV2(manyNestedLuminous, RoiRect{ 0, 0, 0, 0 }, json::object(),
        manyNestedLuminousOutput, manyNestedLuminousReturnCode)
        || !validateLuminousV2Success(manyNestedLuminousOutput, expected, 20.0)) {
        std::cerr << "V2 many-inner-block weak-outer regression failed: "
            << manyNestedLuminousOutput.dump() << std::endl;
        coarseRetentionRegressionsPassed = false;
    }
    const double manyNestedElapsedMs = std::chrono::duration<double, std::milli>(
        std::chrono::steady_clock::now() - manyNestedStarted).count();
    std::cout << "Many-inner-block fixture ElapsedMs=" << manyNestedElapsedMs << std::endl;

    const std::array<cv::Point2f, 4> ultraNearFullExpected{
        cv::Point2f(1.0f, 1.0f), cv::Point2f(1598.0f, 1.0f),
        cv::Point2f(1598.0f, 1198.0f), cv::Point2f(1.0f, 1198.0f)
    };
    cv::Mat ultraNearFull = createUniformLuminousFixture(
        1600, 1200, ultraNearFullExpected, 42000, false);
    json ultraNearFullOutput;
    int ultraNearFullReturnCode = 0;
    if (!callLuminousV2(ultraNearFull, RoiRect{ 0, 0, 0, 0 }, json::object(),
        ultraNearFullOutput, ultraNearFullReturnCode)
        || !validateLuminousV2Success(ultraNearFullOutput, ultraNearFullExpected, 6.0)) {
        std::cerr << "V2 99.6-percent near-full regression failed: "
            << ultraNearFullOutput.dump() << std::endl;
        coarseRetentionRegressionsPassed = false;
    }
    if (!coarseRetentionRegressionsPassed) {
        return false;
    }

    const std::array<cv::Point2f, 4> nearFullFrameExpected{
        cv::Point2f(6.0f, 7.0f), cv::Point2f(893.0f, 6.0f),
        cv::Point2f(892.0f, 653.0f), cv::Point2f(7.0f, 654.0f)
    };
    cv::Mat nearFullFrame = createRobustLuminousFixture(
        900, 660, nearFullFrameExpected, false);
    json nearFullFrameOutput;
    int nearFullFrameReturnCode = 0;
    if (!callLuminousV2(nearFullFrame, RoiRect{ 0, 0, 0, 0 }, json::object(),
        nearFullFrameOutput, nearFullFrameReturnCode)
        || !validateLuminousV2Success(nearFullFrameOutput, nearFullFrameExpected, 12.0)) {
        std::cerr << "V2 near-full-frame luminous regression failed: "
            << nearFullFrameOutput.dump() << std::endl;
        return false;
    }

    cv::Mat nearFullUniform = createUniformLuminousFixture(
        900, 660, nearFullFrameExpected, 42000, false);
    json nearFullUniformOutput;
    int nearFullUniformReturnCode = 0;
    if (!callLuminousV2(nearFullUniform, RoiRect{ 0, 0, 0, 0 }, json::object(),
        nearFullUniformOutput, nearFullUniformReturnCode)
        || !validateLuminousV2Success(nearFullUniformOutput, nearFullFrameExpected, 10.0)) {
        std::cerr << "V2 near-full-frame uniform regression failed: "
            << nearFullUniformOutput.dump() << std::endl;
        return false;
    }

    cv::Mat dimOuterWithTinyLeak = createUniformLuminousFixture(
        920, 680, expected, 8500, true);
    json dimOuterWithTinyLeakOutput;
    int dimOuterWithTinyLeakReturnCode = 0;
    if (!callLuminousV2(dimOuterWithTinyLeak, RoiRect{ 0, 0, 0, 0 }, json::object(),
        dimOuterWithTinyLeakOutput, dimOuterWithTinyLeakReturnCode)
        || !validateLuminousV2Success(dimOuterWithTinyLeakOutput, expected, 10.0)) {
        std::cerr << "V2 dim-outer tiny-leak regression failed: "
            << dimOuterWithTinyLeakOutput.dump() << std::endl;
        return false;
    }

    const std::array<cv::Point2f, 4> smallBorderExpected{
        cv::Point2f(0.0f, 249.0f), cv::Point2f(55.0f, 248.0f),
        cv::Point2f(56.0f, 282.0f), cv::Point2f(0.0f, 284.0f)
    };
    cv::Mat smallBorderTarget = createUniformLuminousFixture(
        900, 660, smallBorderExpected, 42000, false);
    json smallBorderOutput;
    int smallBorderReturnCode = 0;
    if (!callLuminousV2(smallBorderTarget, RoiRect{ 0, 0, 0, 0 }, json::object(),
        smallBorderOutput, smallBorderReturnCode)
        || !validateLuminousV2Success(smallBorderOutput, smallBorderExpected, 5.0)) {
        std::cerr << "V2 small border-target regression failed: "
            << smallBorderOutput.dump() << std::endl;
        return false;
    }

    cv::Point2f rotatedVertices[4];
    cv::RotatedRect(cv::Point2f(450.0f, 380.0f), cv::Size2f(500.0f, 230.0f), 58.0f)
        .points(rotatedVertices);
    const std::array<cv::Point2f, 4> rotatedExpected = orderFixtureCorners({
        rotatedVertices[0], rotatedVertices[1], rotatedVertices[2], rotatedVertices[3]
    });
    cv::Mat rotated = createRobustLuminousFixture(900, 760, rotatedExpected, false);
    json rotatedOutput;
    int rotatedReturnCode = 0;
    if (!callLuminousV2(rotated, RoiRect{ 0, 0, 0, 0 }, json::object(), rotatedOutput, rotatedReturnCode)
        || !validateLuminousV2Success(rotatedOutput, rotatedExpected, 14.0)) {
        std::cerr << "V2 large-rotation regression failed" << std::endl;
        return false;
    }

    cv::Point2f diamondVertices[4];
    cv::RotatedRect(cv::Point2f(450.25f, 380.5f), cv::Size2f(500.0f, 230.0f), 45.0f)
        .points(diamondVertices);
    const std::array<cv::Point2f, 4> diamondExpected = orderFixtureCorners({
        diamondVertices[0], diamondVertices[1], diamondVertices[2], diamondVertices[3]
    });
    cv::Mat diamond = createRobustLuminousFixture(900, 760, diamondExpected, false);
    json diamondOutput;
    int diamondReturnCode = 0;
    if (!callLuminousV2(diamond, RoiRect{ 0, 0, 0, 0 }, json::object(), diamondOutput, diamondReturnCode)
        || !validateLuminousV2CanonicalCornerSet(diamondOutput, diamondExpected, 14.0)) {
        std::cerr << "V2 45-degree corner-order regression failed: " << diamondOutput.dump() << std::endl;
        return false;
    }

    // The inset edge of a shallow central obstruction has more samples than
    // the true edge. Both exposed ends still lie on the original line.
    const std::array<cv::Point2f, 4> recessedExpected{
        cv::Point2f(140, 120), cv::Point2f(660, 120), cv::Point2f(660, 480), cv::Point2f(140, 480)
    };
    cv::Mat recessed = createUniformLuminousFixture(800, 600, recessedExpected, 42000, false);
    cv::rectangle(recessed, cv::Point(231, 0), cv::Point(569, 144), cv::Scalar(1200), cv::FILLED);
    cv::GaussianBlur(recessed, recessed, cv::Size(), 1.2);
    json recessedOutput;
    int recessedCode = 0;
    if (!callLuminousV2(recessed, RoiRect{}, json::object(), recessedOutput, recessedCode)
        || !validateLuminousV2DegradedSuccess(recessedOutput, recessedExpected, 3.0,
            cleanConfidence, "PartialTopSupport")) {
        std::cerr << "V2 used the inner edge of a central obstruction" << std::endl;
        return false;
    }

    cv::Mat occlusionBase = createRobustLuminousFixture(920, 680, expected, false);
    cv::Mat localOcclusion = addTopEdgeOcclusion(occlusionBase, expected, 0.42, 0.60);
    json localOcclusionOutput;
    int localOcclusionReturnCode = 0;
    if (!callLuminousV2(localOcclusion, RoiRect{ 0, 0, 0, 0 }, json::object(),
        localOcclusionOutput, localOcclusionReturnCode)
        || !validateLuminousV2Success(localOcclusionOutput, expected, 18.0)) {
        std::cerr << "V2 local-occlusion recovery regression failed" << std::endl;
        return false;
    }

    cv::Mat longOcclusion = addTopEdgeOcclusion(occlusionBase, expected, 0.18, 0.82);
    json longOcclusionOutput;
    int longOcclusionReturnCode = 0;
    if (!callLuminousV2(longOcclusion, RoiRect{ 0, 0, 0, 0 }, json::object(),
        longOcclusionOutput, longOcclusionReturnCode)
        || !validateLuminousV2DegradedSuccess(longOcclusionOutput, expected, 28.0, cleanConfidence)) {
        std::cerr << "V2 inferable long-occlusion recovery regression failed" << std::endl;
        return false;
    }

    const std::array<cv::Point2f, 4> adjacentWeakExpected{
        cv::Point2f(150.0f, 120.0f), cv::Point2f(750.0f, 120.0f),
        cv::Point2f(750.0f, 540.0f), cv::Point2f(150.0f, 540.0f)
    };
    cv::Mat adjacentWeakSides = createTwoWeakAdjacentSidesFixture(
        900, 660, adjacentWeakExpected);
    json adjacentWeakSidesOutput;
    int adjacentWeakSidesReturnCode = 0;
    if (!callLuminousV2(adjacentWeakSides, RoiRect{ 0, 0, 0, 0 }, json::object(),
        adjacentWeakSidesOutput, adjacentWeakSidesReturnCode)
        || !validateLuminousV2DegradedSuccess(
            adjacentWeakSidesOutput, adjacentWeakExpected, 60.0, cleanConfidence, "InferredTopSide")
        || !hasLuminousV2Warning(adjacentWeakSidesOutput, "InferredRightSide")) {
        std::cerr << "V2 adjacent-side inference regression failed: "
            << adjacentWeakSidesOutput.dump() << std::endl;
        return false;
    }

    const std::array<cv::Point2f, 4> nestedInner{
        cv::Point2f(246.0f, 204.0f), cv::Point2f(657.0f, 188.0f),
        cv::Point2f(672.0f, 439.0f), cv::Point2f(228.0f, 458.0f)
    };
    cv::Mat nestedLuminous = createNestedLuminousFixture(
        920, 680, expected, nestedInner);
    json nestedLuminousOutput;
    int nestedLuminousReturnCode = 0;
    if (!callLuminousV2(nestedLuminous, RoiRect{ 0, 0, 0, 0 }, json::object(),
        nestedLuminousOutput, nestedLuminousReturnCode)
        || !validateLuminousV2Success(nestedLuminousOutput, expected, 18.0)) {
        std::cerr << "V2 weak-outer nested-luminous regression failed: "
            << nestedLuminousOutput.dump() << std::endl;
        return false;
    }

    cv::Mat inferredOuterWithNestedLuminous = addTopEdgeOcclusion(
        nestedLuminous, expected, 0.12, 0.88);
    json inferredOuterWithNestedOutput;
    int inferredOuterWithNestedReturnCode = 0;
    if (!callLuminousV2(inferredOuterWithNestedLuminous, RoiRect{ 0, 0, 0, 0 }, json::object(),
        inferredOuterWithNestedOutput, inferredOuterWithNestedReturnCode)
        || !validateLuminousV2DegradedSuccess(
            inferredOuterWithNestedOutput, expected, 30.0, cleanConfidence, "InferredTopSide")) {
        std::cerr << "V2 inferred weak-outer nested-luminous regression failed: "
            << inferredOuterWithNestedOutput.dump() << std::endl;
        return false;
    }

    const std::array<cv::Point2f, 4> clippedExpected{
        cv::Point2f(-28.0f, 132.0f),
        cv::Point2f(520.0f, 108.0f),
        cv::Point2f(548.0f, 504.0f),
        cv::Point2f(46.0f, 532.0f)
    };
    const std::array<cv::Point2f, 4> clippedReferenceExpected{
        cv::Point2f(52.0f, 132.0f),
        cv::Point2f(600.0f, 108.0f),
        cv::Point2f(628.0f, 504.0f),
        cv::Point2f(126.0f, 532.0f)
    };
    cv::Mat clippedReference = createRobustLuminousFixture(700, 640, clippedReferenceExpected, false);
    json clippedReferenceOutput;
    int clippedReferenceReturnCode = 0;
    if (!callLuminousV2(clippedReference, RoiRect{ 0, 0, 0, 0 }, json::object(),
        clippedReferenceOutput, clippedReferenceReturnCode)
        || !validateLuminousV2Success(clippedReferenceOutput, clippedReferenceExpected, 12.0)) {
        std::cerr << "V2 clipped-area clean reference regression failed" << std::endl;
        return false;
    }

    cv::Mat clipped = createRobustLuminousFixture(700, 640, clippedExpected, false);
    json clippedOutput;
    int clippedReturnCode = 0;
    if (!callLuminousV2(clipped, RoiRect{ 0, 0, 0, 0 }, json::object(), clippedOutput, clippedReturnCode)
        || !validateLuminousV2DegradedSuccess(clippedOutput, clippedExpected, 30.0,
            clippedReferenceOutput.value("Confidence", -1.0))) {
        std::cerr << "V2 inferable clipped-corner recovery regression failed" << std::endl;
        return false;
    }

    const std::array<cv::Point2f, 4> candidateLeft{
        cv::Point2f(65.0f, 128.0f), cv::Point2f(485.0f, 116.0f),
        cv::Point2f(492.0f, 462.0f), cv::Point2f(54.0f, 474.0f)
    };
    const std::array<cv::Point2f, 4> candidateRight{
        cv::Point2f(616.0f, 116.0f), cv::Point2f(1036.0f, 128.0f),
        cv::Point2f(1047.0f, 474.0f), cv::Point2f(609.0f, 462.0f)
    };
    cv::Mat leftImage = addTopEdgeOcclusion(
        createRobustLuminousFixture(1100, 590, candidateLeft, false), candidateLeft, 0.40, 0.60);
    cv::Mat rightImage = createRobustLuminousFixture(1100, 590, candidateRight, false);
    json preferredCandidateOutput;
    int preferredCandidateReturnCode = 0;
    if (!callLuminousV2(rightImage, RoiRect{ 0, 0, 0, 0 }, json::object(),
        preferredCandidateOutput, preferredCandidateReturnCode)
        || !validateLuminousV2Success(preferredCandidateOutput, candidateRight, 12.0)) {
        std::cerr << "V2 preferred-candidate clean reference regression failed" << std::endl;
        return false;
    }

    cv::Mat multiCandidateImage;
    cv::max(leftImage, rightImage, multiCandidateImage);
    json multiCandidateOutput;
    int multiCandidateReturnCode = 0;
    if (!callLuminousV2(multiCandidateImage, RoiRect{ 0, 0, 0, 0 }, json::object(),
        multiCandidateOutput, multiCandidateReturnCode)
        || !validateLuminousV2DegradedSuccess(multiCandidateOutput, candidateRight, 20.0,
            preferredCandidateOutput.value("Confidence", -1.0), "MultipleComparableCandidates")) {
        std::cerr << "V2 comparable-candidate preference regression failed" << std::endl;
        return false;
    }

    // ROI coordinates intentionally remain local for compatibility with the
    // existing managed caller, which applies the ROI offset itself.
    cv::Mat local = createRobustLuminousFixture(920, 680, expected, true);
    cv::Mat canvas(820, 1120, CV_16U, cv::Scalar(700));
    const cv::Rect placement(87, 61, local.cols, local.rows);
    local.copyTo(canvas(placement));
    json roiOutput;
    int roiReturnCode = 0;
    if (!callLuminousV2(canvas, RoiRect{ placement.x, placement.y, placement.width, placement.height },
        json::object(), roiOutput, roiReturnCode)
        || !validateLuminousV2Success(roiOutput, expected, 18.0)) {
        std::cerr << "V2 ROI-local coordinate regression failed" << std::endl;
        return false;
    }

    json strictOutput;
    int strictReturnCode = 0;
    if (!callLuminousV2(local, RoiRect{ 0, 0, 0, 0 }, json{ { "MinConfidence", 1.0 } },
        strictOutput, strictReturnCode)
        || strictOutput.value("Success", true)
        || strictOutput.value("FailureReason", std::string()) != "LowConfidence"
        || strictOutput["Corners"].size() != 4) {
        std::cerr << "V2 MinConfidence rejection regression failed: " << strictOutput.dump() << std::endl;
        return false;
    }

    cv::Mat noSignal(360, 480, CV_16UC1, cv::Scalar(2400));
    cv::Mat noiseOnly(360, 480, CV_16UC1);
    cv::RNG failureRng(0xBAD51);
    failureRng.fill(noiseOnly, cv::RNG::NORMAL, 2400.0, 750.0);
    cv::Mat fullFrameGradient(360, 480, CV_16UC1);
    for (int y = 0; y < fullFrameGradient.rows; ++y) {
        uint16_t* row = fullFrameGradient.ptr<uint16_t>(y);
        for (int x = 0; x < fullFrameGradient.cols; ++x) {
            row[x] = static_cast<uint16_t>(1200 + x * 55 + y * 28);
        }
    }
    cv::Mat smallBorderSpot(360, 480, CV_16UC1, cv::Scalar(1200));
    cv::circle(smallBorderSpot, cv::Point(12, 180), 12, cv::Scalar(42000), cv::FILLED, cv::LINE_AA);
    const std::array<cv::Point2f, 4> twoSideOnlyExpected{
        cv::Point2f(-168.0f, 132.0f), cv::Point2f(868.0f, 108.0f),
        cv::Point2f(884.0f, 504.0f), cv::Point2f(-182.0f, 532.0f)
    };
    cv::Mat twoSideOnly = createRobustLuminousFixture(700, 640, twoSideOnlyExpected, false);
    for (const cv::Mat& rejectedImage : { noSignal, noiseOnly, fullFrameGradient, smallBorderSpot, twoSideOnly }) {
        json rejected;
        int rejectedReturnCode = 0;
        if (!callLuminousV2(rejectedImage, RoiRect{ 0, 0, 0, 0 }, json::object(), rejected, rejectedReturnCode)
            || !validateLuminousV2Rejection(rejected)
            || !rejected.contains("Corners")) {
            std::cerr << "V2 algorithm rejection contract failed: " << rejected.dump() << std::endl;
            return false;
        }
    }
    json noSignalOutput;
    int noSignalReturnCode = 0;
    if (!callLuminousV2(noSignal, RoiRect{ 0, 0, 0, 0 }, json::object(), noSignalOutput, noSignalReturnCode)
        || !noSignalOutput["Corners"].empty()) {
        std::cerr << "V2 no-signal result unexpectedly contained corners" << std::endl;
        return false;
    }

    HImage validImage = createHImageFromMat(local);
    char* invalidResult = reinterpret_cast<char*>(static_cast<uintptr_t>(1));
    const int invalidJsonCode = M_FindLuminousAreaV2(
        validImage, RoiRect{ 0, 0, 0, 0 }, "{", &invalidResult);
    if (invalidJsonCode >= 0 || invalidResult != nullptr) {
        std::cerr << "V2 invalid JSON contract failed" << std::endl;
        return false;
    }
    const int invalidConfigCode = M_FindLuminousAreaV2(
        validImage, RoiRect{ 0, 0, 0, 0 }, "{\"MinConfidence\":\"high\"}", &invalidResult);
    if (invalidConfigCode >= 0 || invalidResult != nullptr) {
        std::cerr << "V2 invalid option contract failed" << std::endl;
        return false;
    }

    if (!boundaryEvidencePassed) return false;
    std::cout << "M_FindLuminousAreaV2 synthetic regression passed" << std::endl;
    return true;
}

bool RunLuminousAreaV2CvRaw(const std::filesystem::path& path, bool expectSuccess)
{
    CVCIEFile file;
    if (!ReadCIEFile(path.string(), file) || file.Data.empty()
        || file.Rows <= 0 || file.Cols <= 0 || file.Bpp != 16 || file.Channels <= 0) {
        std::cerr << "Unable to read cvraw: " << path << std::endl;
        return false;
    }

    // Camera cvraw payloads use interleaved BGR channel storage. CIE XYZ files
    // are the planar format; treating a raw payload as one plane can appear to
    // work while actually mixing rows and channels.
    HImage image{};
    image.rows = file.Rows;
    image.cols = file.Cols;
    image.channels = file.Channels;
    image.depth = file.Bpp;
    image.stride = file.Cols * file.Channels * static_cast<int>(sizeof(uint16_t));
    image.pData = file.Data.data();

    char* result = nullptr;
    const auto started = std::chrono::steady_clock::now();
    const int returnCode = M_FindLuminousAreaV2(image, RoiRect{ 0, 0, 0, 0 }, "{}", &result);
    const double elapsedMs = std::chrono::duration<double, std::milli>(
        std::chrono::steady_clock::now() - started).count();
    std::cout << "ReturnCode=" << returnCode << " ElapsedMs=" << elapsedMs << std::endl;
    if (returnCode <= 0 || result == nullptr) {
        return false;
    }
    std::cout << result << std::endl;
    const json output = json::parse(result, nullptr, false);
    FreeResult(result);
    if (output.is_discarded()
        || !output.contains("Corners")
        || !output["Corners"].is_array()) {
        return false;
    }

    if (expectSuccess) {
        return output.value("Success", false) && output["Corners"].size() == 4;
    }

    return !output.value("Success", true)
        && output["Corners"].empty()
        && !output.value("FailureReason", std::string()).empty();
}

bool smokeFreeResultAcceptsNull()
{
    return FreeResult(nullptr) == 0;
}

bool smokeGhostAutomaticHistogramsMatchAcrossThreads()
{
    const RoiRect roi{23, 31, 1201, 947};
    cv::Mat image(1001, 1283, CV_16UC1, cv::Scalar(65535));
    cv::Mat chart = image(cv::Rect(roi.x, roi.y, roi.width, roi.height));
    for (int y = 0; y < chart.rows; ++y) {
        auto* row = chart.ptr<std::uint16_t>(y);
        for (int x = 0; x < chart.cols; ++x) {
            row[x] = static_cast<std::uint16_t>(2000 + (x * 17 + y * 23) % 3300);
        }
    }
    cv::circle(chart, {150, 192}, 22, cv::Scalar(62000), cv::FILLED);
    cv::circle(chart, {450, 286}, 10, cv::Scalar(20200), cv::FILLED);
    cv::circle(chart, {605, 471}, 9, cv::Scalar(15400), cv::FILLED);
    const json config{
        {"normalizeExposure", true}, {"exposureHighPercentile", 0.999},
        {"brightMinArea", 600}, {"brightMaxArea", 2000},
        {"ghostMinArea", 25}, {"ghostMaxArea", 1200}, {"sourceMaskPadding", 3}
    };
    struct RestoreThreadCount {
        int previous = cv::getNumThreads();
        ~RestoreThreadCount() { cv::setNumThreads(previous); }
    } restoreThreadCount;
    const auto run = [&](int threads, const json& options) {
        cv::setNumThreads(threads);
        char* result = nullptr;
        const auto text = options.dump();
        const int code = M_DetectGhosts(createHImageFromMat(image), roi, text.c_str(), &result);
        const std::string output = code > 0 && result != nullptr ? result : "";
        FreeResult(result);
        return output;
    };
    const auto serial = run(1, config);
    const auto parallel = run(8, config);
    const auto output = json::parse(serial, nullptr, false);
    bool passed = serial == parallel && output.is_object() && output.value("success", false)
        && output.value("exposureNormalized", false) && output.at("brightSources").size() == 1
        && output.at("candidates").size() == 1;
    if (passed) {
        // Fix only the bright threshold to exercise the full masked histogram.
        auto reference = config;
        reference["brightThresholdMode"] = "fixed";
        reference["brightThreshold"] = output.at("brightThresholdUsed");
        passed = serial == run(8, reference);
    }
    std::cout << "P2 Ghost automatic histograms: " << (passed ? "PASS" : "FAIL") << std::endl;
    return passed;
}

bool smokeCalArtculationInvalidImageDoesNotThrow()
{
    HImage invalid{};
    RoiRect roi = { 0, 0, 0, 0 };
    return M_CalArtculation(invalid, Variance, roi) == -1.0;
}

bool smokeCalArtculationUsesRawPixelScale()
{
    cv::Mat image8(2, 2, CV_8UC1);
    image8.at<unsigned char>(0, 0) = 0;
    image8.at<unsigned char>(0, 1) = 255;
    image8.at<unsigned char>(1, 0) = 255;
    image8.at<unsigned char>(1, 1) = 0;

    cv::Mat image16(2, 2, CV_16UC1);
    image16.at<unsigned short>(0, 0) = 0;
    image16.at<unsigned short>(0, 1) = 65535;
    image16.at<unsigned short>(1, 0) = 65535;
    image16.at<unsigned short>(1, 1) = 0;

    RoiRect roi = { 0, 0, 0, 0 };
    HImage hImage8 = createHImageFromMat(image8);
    HImage hImage16 = createHImageFromMat(image16);

    const double variance8 = M_CalArtculation(hImage8, Variance, roi);
    const double stddev8 = M_CalArtculation(hImage8, StandardDeviation, roi);
    const double variance16 = M_CalArtculation(hImage16, Variance, roi);
    const double stddev16 = M_CalArtculation(hImage16, StandardDeviation, roi);

    return nearlyEqual(variance8, 16256.25, 1e-9)
        && nearlyEqual(stddev8, 127.5, 1e-9)
        && nearlyEqual(variance16, 1073709056.25, 1e-3)
        && nearlyEqual(stddev16, 32767.5, 1e-9);
}

bool smokeCalArtculationLaplacianMatchesFullFrameReduction()
{
    cv::RNG random(680280);
    const auto checkRois = [&](int type, int width, int height) {
        cv::Mat storage(height + 65, width + 59, type);
        random.fill(storage, cv::RNG::UNIFORM, cv::Scalar::all(0), cv::Scalar::all(CV_MAT_DEPTH(type) == CV_8U ? 256 : 2001));
        cv::Mat image = storage(cv::Rect(9, 4, width, height));
        const cv::Mat original = image.clone();
        const HImage input = createHImageFromMat(image);
        const cv::Mat view(image.rows, image.cols, type, image.data, image.step);
        const RoiRect regions[] = {{13, 17, width - 50, height - 105}, {-14, 35, width - 47, height - 66}};
        for (const auto& roi : regions) {
            const cv::Rect bounds = cv::Rect(roi.x, roi.y, roi.width, roi.height)
                & cv::Rect(0, 0, image.cols, image.rows);
            const cv::Mat area = view(bounds);
            cv::Mat gray;
            if (area.channels() > 1) {
                cv::cvtColor(area, gray, area.channels() == 3 ? cv::COLOR_BGR2GRAY : cv::COLOR_BGRA2GRAY);
            }
            else {
                gray = area;
            }
            cv::Scalar grayMean, grayDeviation;
            cv::meanStdDev(gray, grayMean, grayDeviation);
            if (M_CalArtculation(input, StandardDeviation, roi) != grayDeviation[0]
                || M_CalArtculation(input, Variance, roi) != grayDeviation[0] * grayDeviation[0]) {
                return false;
            }
            cv::Mat laplacian;
            cv::Laplacian(gray, laplacian, CV_32F, 3);
            cv::Scalar mean;
            cv::Scalar stddev;
            cv::meanStdDev(laplacian, mean, stddev);
            if (M_CalArtculation(input, Laplacian, roi) != cv::mean(cv::abs(laplacian))[0]
                || M_CalArtculation(input, VarianceOfLaplacian, roi) != stddev[0] * stddev[0]) {
                return false;
            }
        }
        return cv::norm(image, original, cv::NORM_INF) == 0;
    };
    for (int type : {CV_8UC1, CV_8UC3, CV_16UC1, CV_16UC3, CV_16UC4}) {
        if (!checkRois(type, 767, 568)) return false;
    }
    // The padded color ROIs exceed the banded conversion threshold and cross several band boundaries.
    for (int type : {CV_8UC3, CV_8UC4, CV_16UC3, CV_16UC4}) {
        if (!checkRois(type, 2431, 2037)) return false;
    }
    // A full-scale vertical stripe has a maximum magnitude at every pixel.
    // Check the widest SIMD row and the original variance path beyond its exact reduction range.
    cv::Mat extreme(7, 65536, CV_16UC1);
    for (int y = 0; y < extreme.rows; ++y) {
        auto* row = extreme.ptr<std::uint16_t>(y);
        for (int x = 0; x < extreme.cols; ++x) row[x] = (x & 1) ? 65535 : 0;
    }
    cv::Mat laplacian;
    cv::Laplacian(extreme, laplacian, CV_32F, 3);
    cv::Scalar mean, stddev;
    cv::meanStdDev(laplacian, mean, stddev);
    const HImage input = createHImageFromMat(extreme);
    return M_CalArtculation(input, Laplacian, {0, 0, 0, 0}) == cv::mean(cv::abs(laplacian))[0]
        && M_CalArtculation(input, VarianceOfLaplacian, {0, 0, 0, 0}) == stddev[0] * stddev[0];
}

bool smokeCalArtculationTenengradMatchesFullFrameReduction()
{
    // This image has only X gradients. The old one-direction, unsigned score missed them.
    cv::Mat split(10, 20, CV_16UC1, cv::Scalar(1000));
    split.colRange(10, 20).setTo(3000);
    const HImage frame = createHImageFromMat(split);
    if (M_FocusScoreV1(frame, CalResol, {}, 0) != 0.5
        || M_FocusScoreV1(frame, Variance, {}, 0) != 1000000
        || M_FocusScoreV1(frame, Tenengrad, {}, 0) != 6400000) return false;
    cv::Mat rgb(20, 20, CV_8UC3, cv::Scalar(255, 0, 0));
    rgb.colRange(10, 20).setTo(cv::Scalar(0, 0, 0));
    cv::Mat bgr;
    cv::cvtColor(rgb, bgr, cv::COLOR_RGB2BGR);
    for (const auto algorithm : {Variance, Tenengrad, Laplacian, CalResol}) {
        if (M_FocusScoreV1(createHImageFromMat(rgb), algorithm, {}, 1)
            != M_CalArtculation(createHImageFromMat(bgr), algorithm, {})) return false;
    }
    cv::RNG random(184325);
    const auto checkRois = [&](int type, int width, int height) {
        const double upper = CV_MAT_DEPTH(type) == CV_8U ? 256.0 : 65536.0;
        cv::Mat storage(height + 18, width + 24, type);
        random.fill(storage, cv::RNG::UNIFORM, cv::Scalar::all(0), cv::Scalar::all(upper));
        cv::Mat image = storage(cv::Rect(9, 4, width, height));
        const cv::Mat original = image.clone();
        const HImage input = createHImageFromMat(image);
        const cv::Mat view(image.rows, image.cols, type, image.data, image.step);
        const RoiRect regions[] = {{0, 0, width, height}, {-17, 27, width - 62, height - 62}};
        for (const auto& roi : regions) {
            const cv::Rect bounds = cv::Rect(roi.x, roi.y, roi.width, roi.height)
                & cv::Rect(0, 0, view.cols, view.rows);
            cv::Mat gray = view(bounds);
            if (gray.channels() > 1) {
                cv::Mat converted;
                cv::cvtColor(gray, converted, gray.channels() == 3 ? cv::COLOR_BGR2GRAY : cv::COLOR_BGRA2GRAY);
                gray = std::move(converted);
            }
            cv::Mat horizontal, vertical;
            cv::Sobel(gray, horizontal, CV_32F, 1, 0, 3);
            cv::Sobel(gray, vertical, CV_32F, 0, 1, 3);
            const double expected = (horizontal.dot(horizontal) + vertical.dot(vertical)) / gray.total();
            if (std::abs(M_CalArtculation(input, Tenengrad, roi) - expected) > expected * 1e-6) return false;
        }
        return cv::norm(image, original, cv::NORM_INF) == 0.0;
    };
    for (int type : {CV_8UC1, CV_8UC3, CV_16UC1, CV_16UC3}) {
        if (!checkRois(type, 1093, 763)) return false;
    }
    // Large integer color inputs use grayscale bands with Sobel halo rows.
    for (int type : {CV_8UC3, CV_8UC4, CV_16UC3, CV_16UC4}) {
        if (!checkRois(type, 2433, 2243)) return false;
    }
    return true;
}

bool smokeCalArtculationSquaredGradientMatchesOpenCv()
{
    const auto matches = [](const cv::Mat& gray, HImage input, RoiRect roi) {
        cv::Mat horizontal;
        cv::Mat vertical;
        cv::subtract(gray.colRange(1, gray.cols), gray.colRange(0, gray.cols - 1), horizontal, cv::noArray(), CV_32F);
        cv::subtract(gray.rowRange(1, gray.rows), gray.rowRange(0, gray.rows - 1), vertical, cv::noArray(), CV_32F);
        cv::multiply(horizontal, horizontal, horizontal);
        cv::multiply(vertical, vertical, vertical);
        const double energy = cv::mean(horizontal)[0] + cv::mean(vertical)[0];
        const double frequency = std::sqrt(energy);
        const double rounding = 2.0 * std::numeric_limits<double>::epsilon() * frequency;
        return M_CalArtculation(input, EnergyOfGradient, roi) == energy
            && nearlyEqual(M_CalArtculation(input, SpatialFrequency, roi), frequency, rounding);
    };

    cv::RNG random(794823);
    for (int type : {CV_8UC1, CV_8UC3, CV_16UC1, CV_16UC3}) {
        const double upper = CV_MAT_DEPTH(type) == CV_8U ? 256.0 : 65536.0;
        cv::Mat storage(611, 817, type);
        random.fill(storage, cv::RNG::UNIFORM, cv::Scalar::all(0), cv::Scalar::all(upper));
        cv::Mat image = storage(cv::Rect(9, 3, 781, 571));
        const cv::Mat original = image.clone();
        const HImage input = createHImageFromMat(image);
        const RoiRect roi{-17, 27, 744, 491};
        cv::Mat gray = image(cv::Rect(0, 27, 727, 491));
        if (gray.channels() == 3) {
            cv::Mat converted;
            cv::cvtColor(gray, converted, cv::COLOR_BGR2GRAY);
            gray = std::move(converted);
        }

        if (!matches(gray, input, roi) || cv::norm(image, original, cv::NORM_INF) != 0.0) {
            return false;
        }
    }

    const RoiRect full{0, 0, 0, 0};
    // Full-range 16-bit squares expose the rounded scalar tail of cv::mean.
    cv::Mat fullRange(703, 1129, CV_16UC1);
    cv::RNG(721).fill(fullRange, cv::RNG::UNIFORM, 0, 65536);
    if (!matches(fullRange, createHImageFromMat(fullRange), full)) return false;

    // This sum exceeds the exact double-integer range and keeps the original reduction.
    cv::Mat extreme(1441, 2049, CV_16UC1);
    for (int x = 0; x < extreme.cols; ++x) extreme.col(x).setTo((x & 1) ? 65535 : 0);
    return matches(extreme, createHImageFromMat(extreme), full);
}

bool smokeCalArtculationGray32FloatDoesNotMutateSource()
{
    cv::Mat image(2, 3, CV_32FC1);
    image.at<float>(0, 0) = 1.0f;
    image.at<float>(0, 1) = std::numeric_limits<float>::quiet_NaN();
    image.at<float>(0, 2) = 3.0f;
    image.at<float>(1, 0) = 5.0f;
    image.at<float>(1, 1) = 7.0f;
    image.at<float>(1, 2) = 9.0f;

    HImage hImage = createHImageFromMat(image);
    RoiRect roi = { 0, 0, 0, 0 };
    const double result = M_CalArtculation(hImage, Variance, roi);

    return result >= 0.0
        && std::isnan(image.at<float>(0, 1))
        && image.at<float>(0, 0) == 1.0f
        && image.at<float>(1, 2) == 9.0f;
}

bool smokeCalArtculationGray32FloatKeepsRoiAndNaNs()
{
    cv::Mat image(741, 1031, CV_32FC1);
    cv::RNG random(661327);
    random.fill(image, cv::RNG::UNIFORM, -1000.0, 4500.0);
    const HImage input = createHImageFromMat(image);
    const auto matches = [&](const RoiRect& roi) {
        cv::Mat gray = image(cv::Rect(roi.x, roi.y, roi.width, roi.height)).clone();
        cv::patchNaNs(gray, 0.0f);
        cv::Scalar mean, deviation;
        cv::meanStdDev(gray, mean, deviation);
        cv::Mat laplacian, horizontal, vertical;
        cv::Laplacian(gray, laplacian, CV_32F, 3);
        cv::Sobel(gray, horizontal, CV_32F, 1, 0, 3);
        cv::Sobel(gray, vertical, CV_32F, 0, 1, 3);
        const double energy = (cv::norm(horizontal, cv::NORM_L2SQR) + cv::norm(vertical, cv::NORM_L2SQR)) / gray.total();
        return M_CalArtculation(input, Variance, roi) == deviation[0] * deviation[0]
            && M_CalArtculation(input, Laplacian, roi) == cv::mean(cv::abs(laplacian))[0]
            && std::abs(M_CalArtculation(input, Tenengrad, roi) - energy) <= energy * 1e-12;
    };

    const RoiRect rows = {0, 9, image.cols, 713};
    const RoiRect interior = {11, 13, image.cols - 34, image.rows - 29};
    if (!matches(rows) || !matches(interior)) return false;

    // The last sample of the contiguous ROI lies in its scalar tail.
    image.at<float>(rows.y + rows.height - 1, image.cols - 1) = std::numeric_limits<float>::quiet_NaN();
    if (!matches(rows)) return false;
    image.at<float>(53, 61) = std::numeric_limits<float>::quiet_NaN();
    const cv::Mat original = image.clone();
    return matches(rows) && matches(interior)
        && std::equal(image.datastart, image.dataend, original.datastart);
}

bool smokeGetMinMaxClearsOutputsOnFailure()
{
    uint minValue = 123;
    uint maxValue = 456;

    const int retMissingMax = M_GetMinMax(HImage{}, &minValue, nullptr, -1);
    const bool minCleared = retMissingMax < 0 && minValue == 0;

    minValue = 789;
    maxValue = 321;
    const int retMissingMin = M_GetMinMax(HImage{}, nullptr, &maxValue, -1);
    const bool maxCleared = retMissingMin < 0 && maxValue == 0;

    return minCleared && maxCleared;
}

bool smokeSfrOutputsClearOnFailure()
{
    constexpr int maxLen = 8;
    RoiRect roi = { 0, 0, 0, 0 };

    double freq[maxLen]{};
    int outLen = 123;
    double mtf10 = 1.0;
    double mtf50 = 2.0;
    double mtf10Cy = 3.0;
    double mtf50Cy = 4.0;

    const int singleRet = M_CalSFR(
        HImage{},
        1.0,
        roi,
        freq,
        nullptr,
        maxLen,
        &outLen,
        &mtf10,
        &mtf50,
        &mtf10Cy,
        &mtf50Cy);

    const bool singleCleared = singleRet == -1
        && outLen == 0
        && mtf10 == 0.0
        && mtf50 == 0.0
        && mtf10Cy == 0.0
        && mtf50Cy == 0.0;

    cv::Mat rgb(16, 16, CV_8UC3, cv::Scalar(32, 64, 128));
    HImage rgbImage = createHImageFromMat(rgb);
    double sfrG[maxLen]{};
    double sfrB[maxLen]{};
    double sfrL[maxLen]{};
    int multiOutLen = 456;
    int channelCount = 789;
    double mtf10R = 1.0, mtf50R = 2.0, mtf10CyR = 3.0, mtf50CyR = 4.0;
    double mtf10G = 5.0, mtf50G = 6.0, mtf10CyG = 7.0, mtf50CyG = 8.0;
    double mtf10B = 9.0, mtf50B = 10.0, mtf10CyB = 11.0, mtf50CyB = 12.0;
    double mtf10L = 13.0, mtf50L = 14.0, mtf10CyL = 15.0, mtf50CyL = 16.0;

    const int multiRet = M_CalSFRMultiChannel(
        rgbImage,
        1.0,
        roi,
        freq,
        nullptr,
        sfrG,
        sfrB,
        sfrL,
        maxLen,
        &multiOutLen,
        &channelCount,
        &mtf10R, &mtf50R, &mtf10CyR, &mtf50CyR,
        &mtf10G, &mtf50G, &mtf10CyG, &mtf50CyG,
        &mtf10B, &mtf50B, &mtf10CyB, &mtf50CyB,
        &mtf10L, &mtf50L, &mtf10CyL, &mtf50CyL);

    const bool multiCleared = multiRet == -1
        && multiOutLen == 0
        && channelCount == 0
        && mtf10R == 0.0 && mtf50R == 0.0 && mtf10CyR == 0.0 && mtf50CyR == 0.0
        && mtf10G == 0.0 && mtf50G == 0.0 && mtf10CyG == 0.0 && mtf50CyG == 0.0
        && mtf10B == 0.0 && mtf50B == 0.0 && mtf10CyB == 0.0 && mtf50CyB == 0.0
        && mtf10L == 0.0 && mtf50L == 0.0 && mtf10CyL == 0.0 && mtf50CyL == 0.0;

    return singleCleared && multiCleared;
}

bool hasFiniteSfrCurve(const double* freq, const double* sfr, int outLen)
{
    if (freq == nullptr || sfr == nullptr || outLen <= 1) {
        return false;
    }

    for (int i = 0; i < outLen; ++i) {
        if (!std::isfinite(freq[i]) || !std::isfinite(sfr[i])) {
            return false;
        }
    }
    return freq[0] == 0.0 && sfr[0] >= 0.0;
}

bool smokeSfrCalculatesSyntheticSlantedEdge()
{
    constexpr int maxLen = 512;
    RoiRect roi = { 0, 0, 0, 0 };

    cv::Mat gray = createSlantedEdgeImage(96, 80);
    HImage grayImage = createHImageFromMat(gray);

    double freq[maxLen]{};
    double sfr[maxLen]{};
    int outLen = 0;
    double mtf10 = 0.0, mtf50 = 0.0, mtf10Cy = 0.0, mtf50Cy = 0.0;

    const int singleRet = M_CalSFR(
        grayImage,
        1.0,
        roi,
        freq,
        sfr,
        maxLen,
        &outLen,
        &mtf10,
        &mtf50,
        &mtf10Cy,
        &mtf50Cy);

    const bool singleOk = singleRet == 0
        && hasFiniteSfrCurve(freq, sfr, outLen)
        && std::isfinite(mtf10)
        && std::isfinite(mtf50)
        && std::isfinite(mtf10Cy)
        && std::isfinite(mtf50Cy);

    std::vector<cv::Mat> bgr = { gray, gray, gray };
    cv::Mat color;
    cv::merge(bgr, color);
    HImage colorImage = createHImageFromMat(color);

    double freqMulti[maxLen]{};
    double sfrR[maxLen]{};
    double sfrG[maxLen]{};
    double sfrB[maxLen]{};
    double sfrL[maxLen]{};
    int multiOutLen = 0;
    int channelCount = 0;
    double mtf10R = 0.0, mtf50R = 0.0, mtf10CyR = 0.0, mtf50CyR = 0.0;
    double mtf10G = 0.0, mtf50G = 0.0, mtf10CyG = 0.0, mtf50CyG = 0.0;
    double mtf10B = 0.0, mtf50B = 0.0, mtf10CyB = 0.0, mtf50CyB = 0.0;
    double mtf10L = 0.0, mtf50L = 0.0, mtf10CyL = 0.0, mtf50CyL = 0.0;

    const int multiRet = M_CalSFRMultiChannel(
        colorImage,
        1.0,
        roi,
        freqMulti,
        sfrR,
        sfrG,
        sfrB,
        sfrL,
        maxLen,
        &multiOutLen,
        &channelCount,
        &mtf10R, &mtf50R, &mtf10CyR, &mtf50CyR,
        &mtf10G, &mtf50G, &mtf10CyG, &mtf50CyG,
        &mtf10B, &mtf50B, &mtf10CyB, &mtf50CyB,
        &mtf10L, &mtf50L, &mtf10CyL, &mtf50CyL);

    const bool multiOk = multiRet == 0
        && channelCount == 4
        && hasFiniteSfrCurve(freqMulti, sfrR, multiOutLen)
        && hasFiniteSfrCurve(freqMulti, sfrG, multiOutLen)
        && hasFiniteSfrCurve(freqMulti, sfrB, multiOutLen)
        && hasFiniteSfrCurve(freqMulti, sfrL, multiOutLen)
        && std::isfinite(mtf50R)
        && std::isfinite(mtf50G)
        && std::isfinite(mtf50B)
        && std::isfinite(mtf50L);

    return singleOk && multiOk;
}

bool smokeSfrMatchesSfrmat5MonoFixture()
{
    namespace fs = std::filesystem;
    const fs::path imagePath = findTestDataFile(fs::path("data") / "sfrmat5" / "Test_edge1_mono.tif");
    if (imagePath.empty()) {
        std::cerr << "Missing sfrmat5 fixture image" << std::endl;
        return false;
    }

    cv::Mat image = cv::imread(imagePath.string(), cv::IMREAD_GRAYSCALE);
    if (image.empty()) {
        std::cerr << "Unable to read sfrmat5 fixture image: " << imagePath.string() << std::endl;
        return false;
    }

    constexpr int maxLen = 512;
    double freq[maxLen]{};
    double sfr[maxLen]{};
    int outLen = 0;
    double mtf10 = 0.0, mtf50 = 0.0, mtf10Cy = 0.0, mtf50Cy = 0.0;

    HImage hImage = createHImageFromMat(image);
    RoiRect roi = { 0, 0, 0, 0 };
    const int ret = M_CalSFR(
        hImage,
        1.0,
        roi,
        freq,
        sfr,
        maxLen,
        &outLen,
        &mtf10,
        &mtf50,
        &mtf10Cy,
        &mtf50Cy);

    if (ret != 0 || outLen < 8) {
        return false;
    }

    const double expectedFreqHead[] = {
        0.0,
        0.00810146190394791,
        0.0162029238078958,
        0.0243043857118437
    };
    const double expectedSfrHead[] = {
        1.0,
        0.994476749384265,
        0.981007096897886,
        0.964310831297654
    };

    bool headOk = true;
    for (int i = 0; i < 4; ++i) {
        headOk = headOk
            && nearlyEqual(freq[i], expectedFreqHead[i], 1e-9)
            && nearlyEqual(sfr[i], expectedSfrHead[i], 5e-4);
    }

    return outLen == 125
        && headOk
        && nearlyEqual(mtf50Cy, 0.275311298814052, 5e-4)
        && nearlyEqual(mtf50, mtf50Cy / 0.5, 1e-9)
        && mtf10Cy > mtf50Cy
        && mtf10Cy <= 0.495;
}

bool checkHead(const double* actual, const double* expected, int count, double tolerance)
{
    for (int i = 0; i < count; ++i) {
        if (!nearlyEqual(actual[i], expected[i], tolerance)) {
            return false;
        }
    }
    return true;
}

bool smokeSfrMatchesSfrmat5ColorFixture()
{
    namespace fs = std::filesystem;
    const fs::path imagePath = findTestDataFile(fs::path("data") / "sfrmat5" / "Test_edge1.tif");
    if (imagePath.empty()) {
        std::cerr << "Missing sfrmat5 color fixture image" << std::endl;
        return false;
    }

    cv::Mat image = cv::imread(imagePath.string(), cv::IMREAD_COLOR);
    if (image.empty() || image.channels() != 3) {
        std::cerr << "Unable to read sfrmat5 color fixture image: " << imagePath.string() << std::endl;
        return false;
    }

    constexpr int maxLen = 512;
    double freq[maxLen]{};
    double sfrR[maxLen]{};
    double sfrG[maxLen]{};
    double sfrB[maxLen]{};
    double sfrL[maxLen]{};
    int outLen = 0;
    int channelCount = 0;
    double mtf10R = 0.0, mtf50R = 0.0, mtf10CyR = 0.0, mtf50CyR = 0.0;
    double mtf10G = 0.0, mtf50G = 0.0, mtf10CyG = 0.0, mtf50CyG = 0.0;
    double mtf10B = 0.0, mtf50B = 0.0, mtf10CyB = 0.0, mtf50CyB = 0.0;
    double mtf10L = 0.0, mtf50L = 0.0, mtf10CyL = 0.0, mtf50CyL = 0.0;

    HImage hImage = createHImageFromMat(image);
    RoiRect roi = { 0, 0, 0, 0 };
    const int ret = M_CalSFRMultiChannel(
        hImage,
        1.0,
        roi,
        freq,
        sfrR,
        sfrG,
        sfrB,
        sfrL,
        maxLen,
        &outLen,
        &channelCount,
        &mtf10R, &mtf50R, &mtf10CyR, &mtf50CyR,
        &mtf10G, &mtf50G, &mtf10CyG, &mtf50CyG,
        &mtf10B, &mtf50B, &mtf10CyB, &mtf50CyB,
        &mtf10L, &mtf50L, &mtf10CyL, &mtf50CyL);

    if (ret != 0 || channelCount != 4 || outLen != 125) {
        return false;
    }

    const double expectedFreqHead[] = {
        0.0,
        0.00810162007171458,
        0.0162032401434292,
        0.0243048602151437
    };
    const double expectedRHead[] = { 1.0, 0.994170788105408, 0.979802607375787, 0.961734032776102 };
    const double expectedGHead[] = { 1.0, 0.994336792329949, 0.980432969921805, 0.963128342257561 };
    const double expectedBHead[] = { 1.0, 0.994452465494764, 0.980877926545115, 0.963960313609583 };
    const double expectedLHead[] = { 1.0, 0.994307358099263, 0.980331198399311, 0.962885281074278 };

    const bool headsOk = checkHead(freq, expectedFreqHead, 4, 1e-9)
        && checkHead(sfrR, expectedRHead, 4, 5e-4)
        && checkHead(sfrG, expectedGHead, 4, 5e-4)
        && checkHead(sfrB, expectedBHead, 4, 5e-4)
        && checkHead(sfrL, expectedLHead, 4, 5e-4);

    return headsOk
        && nearlyEqual(mtf10CyR, 0.418457380085611, 5e-4)
        && nearlyEqual(mtf10CyG, 0.42082300769394, 5e-4)
        && nearlyEqual(mtf10CyB, 0.424989047410745, 5e-4)
        && nearlyEqual(mtf10CyL, 0.420342418069725, 5e-4)
        && nearlyEqual(mtf50CyR, 0.26980517721886, 5e-4)
        && nearlyEqual(mtf50CyG, 0.272567771934206, 5e-4)
        && nearlyEqual(mtf50CyB, 0.275718530671458, 5e-4)
        && nearlyEqual(mtf50CyL, 0.27195747068128, 5e-4)
        && nearlyEqual(mtf50R, mtf50CyR / 0.5, 1e-9)
        && nearlyEqual(mtf50G, mtf50CyG / 0.5, 1e-9)
        && nearlyEqual(mtf50B, mtf50CyB / 0.5, 1e-9)
        && nearlyEqual(mtf50L, mtf50CyL / 0.5, 1e-9);
}

cv::Mat makeSyntheticBmwTargetImage()
{
    const int size = 720;
    const cv::Scalar background(95, 145, 82);
    cv::Mat image(size, size, CV_8UC3, background);

    cv::Point center(size / 2, size / 2);
    cv::Size radius(165, 165);
    cv::Scalar black(8, 8, 8);

    cv::ellipse(image, center, radius, 0.0, 270.0, 360.0, black, cv::FILLED, cv::LINE_AA);
    cv::ellipse(image, center, radius, 0.0, 90.0, 180.0, black, cv::FILLED, cv::LINE_AA);
    cv::GaussianBlur(image, image, cv::Size(5, 5), 0.9);

    cv::Mat rotated;
    cv::Mat transform = cv::getRotationMatrix2D(center, 4.0, 1.0);
    cv::warpAffine(image, rotated, transform, image.size(), cv::INTER_LINEAR, cv::BORDER_CONSTANT, background);
    return rotated;
}

bool smokeSfrBmw4In1SyntheticTarget()
{
    cv::Mat image = makeSyntheticBmwTargetImage();
    HImage hImage = createHImageFromMat(image);

    json config;
    config["MinArea"] = 2000;
    config["MaxTargets"] = 1;
    config["RoiWidth"] = 72;
    config["RoiHeight"] = 72;
    config["CloseKernel"] = 17;
    config["EdgeOffsetRatio"] = 0.42;
    config["MaxCurveLength"] = 128;

    char* result = nullptr;
    const int ret = M_CalSFRBmw4In1(hImage, { 0, 0, 0, 0 }, config.dump().c_str(), &result);

    bool ok = false;
    if (ret > 0 && result != nullptr) {
        json output = json::parse(result, nullptr, false);
        ok = !output.is_discarded()
            && output.contains("result")
            && output["result"].is_array()
            && !output["result"].empty();

        if (ok) {
            const json& point = output["result"][0];
            ok = point.contains("data")
                && point["data"].is_array()
                && point["data"].size() == 4;
        }

        if (ok) {
            for (const auto& curve : output["result"][0]["data"]) {
                ok = curve.contains("id")
                    && curve.contains("frequency")
                    && curve.contains("domainSamplingData")
                    && curve["frequency"].is_array()
                    && curve["domainSamplingData"].is_array()
                    && curve["frequency"].size() >= 8
                    && curve["domainSamplingData"].size() == curve["frequency"].size();
                if (!ok) {
                    break;
                }
            }
        }
    }

    FreeResult(result);
    return ok;
}

cv::Mat makeSyntheticDistortionP9Image()
{
    cv::Mat image(560, 560, CV_8UC1, cv::Scalar(12));
    const std::array<cv::Point, 9> points = {
        cv::Point(120, 98), cv::Point(280, 116), cv::Point(440, 96),
        cv::Point(136, 280), cv::Point(280, 280), cv::Point(424, 280),
        cv::Point(118, 444), cv::Point(280, 424), cv::Point(442, 446)
    };

    for (const cv::Point& point : points) {
        cv::circle(image, point, 24, cv::Scalar(230), cv::FILLED, cv::LINE_AA);
    }

    cv::GaussianBlur(image, image, cv::Size(3, 3), 0.6);
    return image;
}

bool validateDistortionP9Json(const json& output)
{
    if (output.is_discarded()
        || !output.value("success", false)
        || !output.contains("points")
        || !output["points"].is_array()
        || output["points"].size() != 9
        || !output.contains("metrics")
        || !output["metrics"].is_object()) {
        return false;
    }

    const json& metrics = output["metrics"];
    const double h = metrics.value("horizontalTvPercent", std::numeric_limits<double>::quiet_NaN());
    const double v = metrics.value("verticalTvPercent", std::numeric_limits<double>::quiet_NaN());
    return std::isfinite(h) && std::isfinite(v);
}

bool smokeDistortionP9SyntheticTarget()
{
    cv::Mat image = makeSyntheticDistortionP9Image();
    HImage hImage = createHImageFromMat(image);

    json config;
    config["threshold"] = 100;
    config["minRectSize"] = 30;
    config["maxRectSize"] = 80;

    char* result = nullptr;
    const int ret = M_CalDistortionP9(hImage, { 0, 0, 0, 0 }, config.dump().c_str(), &result);

    bool ok = false;
    if (ret > 0 && result != nullptr) {
        json output = json::parse(result, nullptr, false);
        ok = validateDistortionP9Json(output);
        if (ok) {
            ok = output["points"][0].value("name", "") == "TL"
                && output["points"][4].value("name", "") == "C"
                && output["points"][8].value("name", "") == "BR"
                && output["metrics"].value("horizontalTvPercent", 0.0) > 10.0
                && output["metrics"].value("verticalTvPercent", 0.0) > 10.0;
        }
    }

    FreeResult(result);
    return ok;
}

bool smokeDistortionP9RecoversUnevenBrightGrid()
{
    cv::Mat image(900, 1200, CV_16UC1, cv::Scalar(4));
    const std::array<int, 9> levels = { 2200, 6500, 52000, 2800, 9000, 61000, 3300, 13000, 56000 };
    for (int row = 0; row < 3; ++row) {
        for (int col = 0; col < 3; ++col) {
            cv::circle(image, cv::Point(220 + col * 380, 190 + row * 260), 26,
                cv::Scalar(levels[static_cast<size_t>(row * 3 + col)]), cv::FILLED);
        }
    }

    HImage hImage = createHImageFromMat(image);
    char* result = nullptr;
    const int ret = M_CalDistortionP9(hImage, { 0, 0, 0, 0 }, "{}", &result);
    bool ok = ret > 0 && result != nullptr;
    if (ok) {
        const json output = json::parse(result, nullptr, false);
        ok = validateDistortionP9Json(output)
            && output.value("statusCode", "") == "ok_with_warnings"
            && output.value("candidateCount", 0) >= 9
            && output["candidatePoints"].empty();
        if (ok) {
            for (int id = 0; id < 9; ++id) {
                const auto& point = output["points"][static_cast<size_t>(id)];
                ok = std::hypot(point.value("x", 0.0) - (220 + id % 3 * 380),
                    point.value("y", 0.0) - (190 + id / 3 * 260)) < 2.0
                    && point["boundingRect"].is_null();
                if (!ok) break;
            }
        }
    }
    FreeResult(result);
    if (!ok) return false;

    result = nullptr;
    const int explicitRet = M_CalDistortionP9(hImage, { 0, 0, 0, 0 }, "{\"threshold\":20000}", &result);
    ok = explicitRet > 0 && result != nullptr;
    if (ok) {
        const json output = json::parse(result, nullptr, false);
        ok = !output.is_discarded() && !output.value("success", true)
            && output.value("statusCode", "") == "too_few_candidates";
    }
    FreeResult(result);
    if (!ok) return false;

    result = nullptr;
    const int sizeRet = M_CalDistortionP9(hImage, { 0, 0, 0, 0 }, "{\"minRectSize\":1000}", &result);
    ok = sizeRet > 0 && result != nullptr;
    if (ok) {
        const json output = json::parse(result, nullptr, false);
        ok = !output.is_discarded() && !output.value("success", true)
            && output.value("statusCode", "") == "no_candidates";
    }
    FreeResult(result);
    return ok;
}

bool smokeDistortionP9ReportsMissingPoint()
{
    cv::Mat image = makeSyntheticDistortionP9Image();
    cv::circle(image, cv::Point(442, 446), 36, cv::Scalar(12), cv::FILLED, cv::LINE_AA);
    HImage hImage = createHImageFromMat(image);

    json config;
    config["threshold"] = 100;
    config["minRectSize"] = 30;
    config["maxRectSize"] = 80;

    char* result = nullptr;
    const int ret = M_CalDistortionP9(hImage, { 0, 0, 0, 0 }, config.dump().c_str(), &result);

    bool ok = false;
    if (ret > 0 && result != nullptr) {
        json output = json::parse(result, nullptr, false);
        ok = !output.is_discarded()
            && output.value("success", true) == false
            && output.value("statusCode", "") == "too_few_candidates"
            && output.value("candidateCount", 0) == 8
            && output.contains("candidatePoints")
            && output["candidatePoints"].is_array()
            && output["candidatePoints"].size() == 8
            && output.contains("diagnostics")
            && output["diagnostics"].value("missingCount", 0) == 1;
    }

    FreeResult(result);
    return ok;
}

bool smokeDistortionP9ReportsExtraCandidateWarning()
{
    cv::Mat image = makeSyntheticDistortionP9Image();
    cv::circle(image, cv::Point(52, 52), 20, cv::Scalar(230), cv::FILLED, cv::LINE_AA);
    HImage hImage = createHImageFromMat(image);

    json config;
    config["threshold"] = 100;
    config["minRectSize"] = 30;
    config["maxRectSize"] = 80;

    char* result = nullptr;
    const int ret = M_CalDistortionP9(hImage, { 0, 0, 0, 0 }, config.dump().c_str(), &result);

    bool ok = false;
    if (ret > 0 && result != nullptr) {
        json output = json::parse(result, nullptr, false);
        ok = validateDistortionP9Json(output)
            && output.value("statusCode", "") == "ok_with_warnings"
            && output.value("candidateCount", 0) == 10
            && output.contains("warnings")
            && output["warnings"].is_array()
            && !output["warnings"].empty()
            && output.contains("candidatePoints")
            && output["candidatePoints"].is_array()
            && output["candidatePoints"].size() == 10
            && output["diagnostics"].value("extraCount", 0) == 1;
    }

    FreeResult(result);
    return ok;
}

bool smokeDistortionP9KeepsForegroundLabelOrder()
{
    constexpr RoiRect largeRoi{41, 39, 3291, 2901};
    constexpr RoiRect compactRoi{41, 39, 1000, 740};
    const cv::Rect imageBounds(7, 3, 3341, 2961);
    cv::Mat storage(2987, 3380, CV_16UC1, cv::Scalar(321));
    cv::Mat image = storage(imageBounds);
    for (int y : {126, 345, 580}) {
        for (int x : {150, 414, 687}) {
            cv::circle(image, cv::Point(x, y), 35, cv::Scalar(53000), -1);
            cv::circle(image, cv::Point(x + 7, y + 2), 32, cv::Scalar(53000), -1);
        }
    }
    // Equal-area components enter the same 2-row label block in reverse pixel-row order.
    image(cv::Rect(803, 234, 34, 34)).setTo(cv::Scalar(53000));
    image(cv::Rect(898, 233, 34, 34)).setTo(cv::Scalar(53000));
    // The large ROI keeps this speck in the label mask, but the size filter rejects it.
    image.at<ushort>(2908, 3301) = 53000;
    const cv::Mat original = storage.clone();
    const auto detect = [](const HImage& source, const RoiRect& roi, const char* config) {
        char* result = nullptr;
        const int length = M_CalDistortionP9(source, roi, config, &result);
        json output;
        if (length > 0 && result != nullptr) {
            output = json::parse(result, result + length - 1, nullptr, false);
        }
        FreeResult(result);
        return output;
    };
    // The large color ROI uses bands, while the compact ROI keeps the full-frame conversion.
    cv::Mat colorStorage;
    cv::cvtColor(storage, colorStorage, cv::COLOR_GRAY2BGR);
    cv::add(colorStorage, cv::Scalar(21, 73, 191), colorStorage);
    const cv::Mat colorOriginal = colorStorage.clone();
    const cv::Mat colorImage = colorStorage(imageBounds);
    for (const cv::Mat& source : {image, colorImage}) {
        const HImage input = createHImageFromMat(source);
        for (const auto* config : {R"({"minRectSize":10})", R"({"threshold":20000,"minRectSize":10})"}) {
            json large = detect(input, largeRoi, config);
            json reference = detect(input, compactRoi, config);
            if (!large.is_object() || !reference.is_object()
                || !large.value("success", false) || large.value("candidateCount", 0) != 11) {
                return false;
            }
            large.erase("image");
            reference.erase("image");
            if (large != reference) return false;
        }
    }
    if (cv::norm(storage, original, cv::NORM_INF) != 0.0
        || cv::norm(colorStorage, colorOriginal, cv::NORM_INF) != 0.0) return false;

    // Automatic thresholding must leave the borrowed 8-bit pixels intact.
    cv::Mat byteStorage;
    storage.convertTo(byteStorage, CV_8U, 1.0 / 256.0);
    const cv::Mat byteOriginal = byteStorage.clone();
    const cv::Mat byteImage = byteStorage(imageBounds);
    const json byteResult = detect(createHImageFromMat(byteImage), largeRoi, R"({"minRectSize":10})");
    return byteResult.is_object() && byteResult.value("success", false)
        && byteResult.value("candidateCount", 0) == 11
        && cv::norm(byteStorage, byteOriginal, cv::NORM_INF) == 0.0;
}

std::filesystem::path findDesktopDistortionP9Fixture()
{
    char* userProfile = nullptr;
    size_t userProfileLength = 0;
    if (_dupenv_s(&userProfile, &userProfileLength, "USERPROFILE") != 0 || userProfile == nullptr || userProfile[0] == '\0') {
        std::free(userProfile);
        return {};
    }

    std::filesystem::path path = std::filesystem::path(userProfile) / "Desktop" / "DistortionP9" / "DistortionP9.tiff";
    std::free(userProfile);
    return std::filesystem::exists(path) ? path : std::filesystem::path();
}

bool smokeDistortionP9DesktopFixtureIfPresent()
{
    namespace fs = std::filesystem;
    fs::path imagePath = findDesktopDistortionP9Fixture();
    if (imagePath.empty()) {
        std::cout << "DistortionP9 desktop fixture not present; skipped" << std::endl;
        return true;
    }

    cv::Mat image = cv::imread(imagePath.string(), cv::IMREAD_UNCHANGED);
    if (image.empty()) {
        std::cerr << "Unable to read DistortionP9 fixture: " << imagePath.string() << std::endl;
        return false;
    }

    HImage hImage = createHImageFromMat(image);

    json config;
    config["CommonParams"] = { { "brightNumX", 3 }, { "brightNumY", 3 } };
    config["Point9Params"] = {
        { "threshold", 20000 },
        { "outRectSizeMin", 40 },
        { "outRectSizeMax", 400 },
        { "erodeKernel", 3 },
        { "erodeTime", 0 }
    };

    char* result = nullptr;
    const int ret = M_CalDistortionP9(hImage, { 0, 0, 0, 0 }, config.dump().c_str(), &result);

    bool ok = false;
    if (ret > 0 && result != nullptr) {
        json output = json::parse(result, nullptr, false);
        ok = validateDistortionP9Json(output);
        if (ok) {
            const json& center = output["points"][4];
            const json& metrics = output["metrics"];
            ok = nearlyEqual(center.value("x", 0.0), 4798.57, 5.0)
                && nearlyEqual(center.value("y", 0.0), 3217.30, 5.0)
                && nearlyEqual(metrics.value("horizontalTvPercent", 0.0), 9.58, 0.5)
                && nearlyEqual(metrics.value("verticalTvPercent", 0.0), 9.58, 0.5);
        }
    }

    FreeResult(result);
    return ok;
}

bool smokeSurfaceDefectDetectsSyntheticBrightAndDark()
{
    cv::Mat image(160, 220, CV_8UC1, cv::Scalar(128));
    cv::rectangle(image, cv::Rect(42, 46, 24, 18), cv::Scalar(190), cv::FILLED);
    cv::rectangle(image, cv::Rect(142, 92, 28, 20), cv::Scalar(70), cv::FILLED);

    HImage hImage = createHImageFromMat(image);
    RoiRect roi = { 0, 0, 0, 0 };
    json config = {
        { "scales", { 31 } },
        { "brightThreshold", 0.05 },
        { "darkThreshold", 0.05 },
        { "minArea", 20 },
        { "muraMinArea", 2000 },
        { "openKernel", 1 },
        { "closeKernel", 3 },
        { "mergeDistance", 5 }
    };

    char* result = nullptr;
    int ret = M_DetectSurfaceDefects(hImage, roi, config.dump().c_str(), &result);
    if (ret <= 0 || result == nullptr) {
        return false;
    }

    json output = json::parse(result, nullptr, false);
    FreeResult(result);
    if (output.is_discarded() || !output.value("success", false)) {
        return false;
    }

    const auto& summary = output.at("summary");
    if (summary.value("brightCount", 0) < 1 || summary.value("darkCount", 0) < 1) {
        return false;
    }

    bool hasBright = false;
    bool hasDark = false;
    for (const auto& defect : output.at("defects")) {
        const std::string polarity = defect.value("polarity", "");
        hasBright = hasBright || polarity == "bright";
        hasDark = hasDark || polarity == "dark";
    }

    return hasBright && hasDark;
}

namespace {

using SurfaceDefectConfig = cvcore::surface_defect::SurfaceDefectConfig;
using SurfaceDefectItem = cvcore::surface_defect::SurfaceDefectItem;
using SurfaceDefectResult = cvcore::surface_defect::SurfaceDefectResult;

constexpr double kSurfaceDefectComparisonTolerance = 1e-9;

struct SurfaceDefectTestCase
{
    std::string name;
    cv::Mat image;
    RoiRect roi{ 0, 0, 0, 0 };
    SurfaceDefectConfig config;
};

struct SurfaceDefectDiffReport
{
    bool exactMatch = true;
    double maxNumericDiff = 0.0;
    int mismatchCount = 0;
    std::vector<std::string> samples;
};

struct SurfaceDefectBenchmarkRow
{
    std::string name;
    int requestedComponents = 0;
    int detectedComponents = 0;
    double prepareMs = 0.0;
    double coldMs = 0.0;
    double warmMs = 0.0;
};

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
    cv::patchNaNs(gray32, 0.0);
    return !gray32.empty();
}

void buildSignedRelativeDelta(const cv::Mat& source32, int scale, cv::Mat& delta)
{
    cv::Mat background;
    cv::GaussianBlur(source32, background, cv::Size(scale, scale), 0.0, 0.0, cv::BORDER_REPLICATE);

    cv::Mat denominator;
    cv::absdiff(background, cv::Scalar::all(0.0), denominator);
    cv::Mat epsilon(denominator.size(), denominator.type(), cv::Scalar::all(1e-6));
    cv::max(denominator, epsilon, denominator);

    cv::subtract(source32, background, delta);
    cv::divide(delta, denominator, delta);
}

void thresholdResidual(const cv::Mat& residual, double threshold, int openKernel, int closeKernel, cv::Mat& mask)
{
    cv::threshold(residual, mask, threshold, 255.0, cv::THRESH_BINARY);
    mask.convertTo(mask, CV_8U);

    int openSize = normalizedOddKernel(openKernel);
    if (openSize > 1) {
        cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(openSize, openSize));
        cv::morphologyEx(mask, mask, cv::MORPH_OPEN, kernel);
    }

    int closeSize = normalizedOddKernel(closeKernel);
    if (closeSize > 1) {
        cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(closeSize, closeSize));
        cv::morphologyEx(mask, mask, cv::MORPH_CLOSE, kernel);
    }
}

double aspectRatio(const cv::Rect& rect)
{
    const int minSide = (std::max)(1, (std::min)(rect.width, rect.height));
    const int maxSide = (std::max)(rect.width, rect.height);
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

json surfaceDefectConfigToJson(const SurfaceDefectConfig& config)
{
    return json{
        { "channel", config.channel },
        { "scales", config.scales },
        { "darkThreshold", config.darkThreshold },
        { "brightThreshold", config.brightThreshold },
        { "minArea", config.minArea },
        { "maxArea", config.maxArea },
        { "muraMinArea", config.muraMinArea },
        { "openKernel", config.openKernel },
        { "closeKernel", config.closeKernel },
        { "mergeDistance", config.mergeDistance },
        { "maxDefects", config.maxDefects },
        { "enableDark", config.enableDark },
        { "enableBright", config.enableBright },
        { "enableLineDetect", config.enableLineDetect },
        { "lineAspectRatio", config.lineAspectRatio },
        { "minSeverity", config.minSeverity },
        { "minorSeverity", config.minorSeverity },
        { "majorSeverity", config.majorSeverity },
        { "criticalSeverity", config.criticalSeverity }
    };
}

void appendComponentsReference(
    const cv::Mat& signedDelta,
    const cv::Mat& mask,
    const std::string& polarity,
    int scale,
    const SurfaceDefectConfig& config,
    std::vector<SurfaceDefectItem>& defects)
{
    cv::Mat labels;
    cv::Mat stats;
    cv::Mat centroids;
    const int labelCount = cv::connectedComponentsWithStats(mask, labels, stats, centroids, 8, CV_32S);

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

        cv::Mat componentMask;
        cv::compare(labels(rect), label, componentMask, cv::CMP_EQ);

        const cv::Mat componentDelta = signedDelta(rect);
        cv::Scalar mean = cv::mean(componentDelta, componentMask);
        double minDelta = 0.0;
        double maxDelta = 0.0;
        cv::minMaxLoc(componentDelta, &minDelta, &maxDelta, nullptr, nullptr, componentMask);

        const double maxDeltaAbs = (std::max)(std::abs(minDelta), std::abs(maxDelta));
        const double severity = maxDeltaAbs * std::sqrt(static_cast<double>(area));
        if (severity < config.minSeverity) {
            continue;
        }

        const double aspect = aspectRatio(rect);
        SurfaceDefectItem item;
        item.scale = scale;
        item.polarity = polarity;
        item.boundingRect = rect;
        item.center = cv::Point2d(centroids.at<double>(label, 0), centroids.at<double>(label, 1));
        item.area = area;
        item.meanDelta = mean[0];
        item.minDelta = minDelta;
        item.maxDelta = maxDelta;
        item.maxDeltaAbs = maxDeltaAbs;
        item.severity = severity;
        item.aspectRatio = aspect;
        item.fillRatio = static_cast<double>(area) / static_cast<double>((std::max)(1, rect.area()));
        item.type = classifyDefect(polarity, area, aspect, scale, config);
        defects.push_back(std::move(item));
    }
}

std::vector<SurfaceDefectItem> mergeDefectsReference(std::vector<SurfaceDefectItem> defects, const SurfaceDefectConfig& config)
{
    std::sort(defects.begin(), defects.end(), [](const auto& a, const auto& b) {
        return a.severity > b.severity;
    });

    std::vector<SurfaceDefectItem> selected;
    selected.reserve(defects.size());
    for (const SurfaceDefectItem& defect : defects) {
        bool duplicate = false;
        for (const SurfaceDefectItem& existing : selected) {
            if (defect.polarity == existing.polarity &&
                rectsTouchOrOverlap(defect.boundingRect, existing.boundingRect, config.mergeDistance)) {
                duplicate = true;
                break;
            }
        }

        if (duplicate) {
            continue;
        }

        selected.push_back(defect);
        if (config.maxDefects > 0 && static_cast<int>(selected.size()) >= config.maxDefects) {
            break;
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

cvcore::surface_defect::SurfaceDefectSummary summarizeReference(const std::vector<SurfaceDefectItem>& defects, const SurfaceDefectConfig& config)
{
    cvcore::surface_defect::SurfaceDefectSummary summary;
    summary.defectCount = static_cast<int>(defects.size());
    double totalSeverity = 0.0;
    for (const SurfaceDefectItem& defect : defects) {
        if (defect.polarity == "dark") {
            summary.darkCount++;
        }
        else if (defect.polarity == "bright") {
            summary.brightCount++;
        }

        summary.maxSeverity = (std::max)(summary.maxSeverity, defect.severity);
        totalSeverity += defect.severity;
    }

    summary.meanSeverity = defects.empty() ? 0.0 : totalSeverity / static_cast<double>(defects.size());
    summary.grade = gradeForSeverity(summary.maxSeverity, config);
    return summary;
}

SurfaceDefectResult detectSurfaceDefectsReference(const cv::Mat& image, const SurfaceDefectConfig& config)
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
    for (int scale : scales) {
        cv::Mat delta;
        buildSignedRelativeDelta(source32, scale, delta);

        if (config.enableBright && config.brightThreshold > 0.0) {
            cv::Mat brightMask;
            thresholdResidual(delta, config.brightThreshold, config.openKernel, config.closeKernel, brightMask);
            appendComponentsReference(delta, brightMask, "bright", scale, config, defects);
        }

        if (config.enableDark && config.darkThreshold > 0.0) {
            cv::Mat darkResidual;
            cv::multiply(delta, -1.0, darkResidual);
            cv::Mat darkMask;
            thresholdResidual(darkResidual, config.darkThreshold, config.openKernel, config.closeKernel, darkMask);
            appendComponentsReference(delta, darkMask, "dark", scale, config, defects);
        }
    }

    result.defects = mergeDefectsReference(std::move(defects), config);
    result.summary = summarizeReference(result.defects, config);
    result.success = true;
    result.statusCode = "ok";
    result.message = result.defects.empty() ? "No surface defects detected." : "ok";
    return result;
}

double durationToMs(const std::chrono::steady_clock::duration& duration)
{
    return std::chrono::duration_cast<std::chrono::duration<double, std::milli>>(duration).count();
}

bool compareSurfaceDefectOutputs(
    const json& actual,
    const SurfaceDefectResult& expected,
    const SurfaceDefectConfig& config,
    const cv::Mat& originalImage,
    const RoiRect& roi,
    SurfaceDefectDiffReport& report)
{
    auto fail = [&](const std::string& path, const std::string& message) {
        report.exactMatch = false;
        report.mismatchCount++;
        if (report.samples.size() < 8) {
            report.samples.push_back(path + ": " + message);
        }
    };

    auto compareDouble = [&](const std::string& path, double actualValue, double expectedValue) {
        const double diff = std::abs(actualValue - expectedValue);
        report.maxNumericDiff = (std::max)(report.maxNumericDiff, diff);
        if (diff > kSurfaceDefectComparisonTolerance) {
            fail(path, "numeric mismatch actual=" + std::to_string(actualValue) + " expected=" + std::to_string(expectedValue));
        }
    };

    if (!actual.is_object()) {
        fail("$", "output is not an object");
        return false;
    }

    const cv::Rect mroi(roi.x, roi.y, roi.width, roi.height);
    const cv::Rect imageRect(0, 0, originalImage.cols, originalImage.rows);
    const bool useRoi = (mroi.width > 0 && mroi.height > 0 && (mroi & imageRect) == mroi);
    const cv::Rect expectedRoi = useRoi ? mroi : cv::Rect(0, 0, originalImage.cols, originalImage.rows);
    const cv::Point origin = useRoi ? cv::Point(mroi.x, mroi.y) : cv::Point(0, 0);
    const json expectedConfig = surfaceDefectConfigToJson(config);

    if (actual.value("algorithm", "") != "SurfaceDefect") {
        fail("$.algorithm", "unexpected algorithm");
    }
    if (actual.value("version", "") != "0.1") {
        fail("$.version", "unexpected version");
    }
    if (!actual.value("success", false) || !expected.success) {
        fail("$.success", "unexpected success flag");
    }
    if (actual.value("statusCode", "") != expected.statusCode) {
        fail("$.statusCode", "unexpected status code");
    }
    if (actual.value("message", "") != expected.message) {
        fail("$.message", "unexpected message");
    }
    if (actual.value("count", -1) != static_cast<int>(expected.defects.size())) {
        fail("$.count", "unexpected defect count");
    }

    if (!actual.contains("image") || !actual.at("image").is_object()) {
        fail("$.image", "missing image object");
        return false;
    }

    const json& image = actual.at("image");
    if (image.value("width", -1) != originalImage.cols) {
        fail("$.image.width", "unexpected width");
    }
    if (image.value("height", -1) != originalImage.rows) {
        fail("$.image.height", "unexpected height");
    }
    if (!image.contains("roi") || !image.at("roi").is_object()) {
        fail("$.image.roi", "missing roi");
    }
    else {
        const json& actualRoi = image.at("roi");
        if (actualRoi.value("x", -1) != expectedRoi.x) {
            fail("$.image.roi.x", "unexpected roi x");
        }
        if (actualRoi.value("y", -1) != expectedRoi.y) {
            fail("$.image.roi.y", "unexpected roi y");
        }
        if (actualRoi.value("w", -1) != expectedRoi.width) {
            fail("$.image.roi.w", "unexpected roi width");
        }
        if (actualRoi.value("h", -1) != expectedRoi.height) {
            fail("$.image.roi.h", "unexpected roi height");
        }
    }

    if (actual.value("configUsed", json::object()) != expectedConfig) {
        fail("$.configUsed", "unexpected config");
    }

    if (!actual.contains("summary") || !actual.at("summary").is_object()) {
        fail("$.summary", "missing summary");
        return false;
    }

    const json& summary = actual.at("summary");
    if (summary.value("defectCount", -1) != expected.summary.defectCount) {
        fail("$.summary.defectCount", "unexpected summary count");
    }
    if (summary.value("darkCount", -1) != expected.summary.darkCount) {
        fail("$.summary.darkCount", "unexpected dark count");
    }
    if (summary.value("brightCount", -1) != expected.summary.brightCount) {
        fail("$.summary.brightCount", "unexpected bright count");
    }
    compareDouble("$.summary.maxSeverity", summary.value("maxSeverity", 0.0), expected.summary.maxSeverity);
    compareDouble("$.summary.meanSeverity", summary.value("meanSeverity", 0.0), expected.summary.meanSeverity);
    if (summary.value("grade", "") != expected.summary.grade) {
        fail("$.summary.grade", "unexpected grade");
    }

    if (!actual.contains("diagnostics") || !actual.at("diagnostics").is_object()) {
        fail("$.diagnostics", "missing diagnostics");
        return false;
    }

    const json& diagnostics = actual.at("diagnostics");
    if (diagnostics.value("roiUsed", !useRoi) != useRoi) {
        fail("$.diagnostics.roiUsed", "unexpected roi flag");
    }
    if (diagnostics.value("relativeResidual", false) != true) {
        fail("$.diagnostics.relativeResidual", "unexpected residual flag");
    }
    if (diagnostics.value("background", "") != "gaussian") {
        fail("$.diagnostics.background", "unexpected background");
    }

    if (!actual.contains("defects") || !actual.at("defects").is_array()) {
        fail("$.defects", "missing defects array");
        return false;
    }

    const json& defects = actual.at("defects");
    if (defects.size() != expected.defects.size()) {
        fail("$.defects", "unexpected defect array size");
    }

    const size_t count = (std::min)(defects.size(), expected.defects.size());
    for (size_t i = 0; i < count; ++i) {
        const json& actualDefect = defects.at(i);
        const SurfaceDefectItem& expectedDefect = expected.defects[i];
        const std::string basePath = "$.defects[" + std::to_string(i) + "]";
        const cv::Rect expectedRect(
            expectedDefect.boundingRect.x + origin.x,
            expectedDefect.boundingRect.y + origin.y,
            expectedDefect.boundingRect.width,
            expectedDefect.boundingRect.height);
        const cv::Point2d expectedCenter(expectedDefect.center.x + origin.x, expectedDefect.center.y + origin.y);

        if (actualDefect.value("id", -1) != expectedDefect.id) {
            fail(basePath + ".id", "unexpected id");
        }
        if (actualDefect.value("type", "") != expectedDefect.type) {
            fail(basePath + ".type", "unexpected type");
        }
        if (actualDefect.value("polarity", "") != expectedDefect.polarity) {
            fail(basePath + ".polarity", "unexpected polarity");
        }
        if (actualDefect.value("grade", "") != gradeForSeverity(expectedDefect.severity, config)) {
            fail(basePath + ".grade", "unexpected grade");
        }
        if (actualDefect.value("scale", -1) != expectedDefect.scale) {
            fail(basePath + ".scale", "unexpected scale");
        }
        if (actualDefect.value("x", (std::numeric_limits<int>::lowest)()) != expectedRect.x) {
            fail(basePath + ".x", "unexpected x");
        }
        if (actualDefect.value("y", (std::numeric_limits<int>::lowest)()) != expectedRect.y) {
            fail(basePath + ".y", "unexpected y");
        }
        if (actualDefect.value("w", (std::numeric_limits<int>::lowest)()) != expectedRect.width) {
            fail(basePath + ".w", "unexpected width");
        }
        if (actualDefect.value("h", (std::numeric_limits<int>::lowest)()) != expectedRect.height) {
            fail(basePath + ".h", "unexpected height");
        }
        compareDouble(basePath + ".centerX", actualDefect.value("centerX", 0.0), expectedCenter.x);
        compareDouble(basePath + ".centerY", actualDefect.value("centerY", 0.0), expectedCenter.y);
        if (actualDefect.value("area", -1) != expectedDefect.area) {
            fail(basePath + ".area", "unexpected area");
        }
        compareDouble(basePath + ".meanDelta", actualDefect.value("meanDelta", 0.0), expectedDefect.meanDelta);
        compareDouble(basePath + ".minDelta", actualDefect.value("minDelta", 0.0), expectedDefect.minDelta);
        compareDouble(basePath + ".maxDelta", actualDefect.value("maxDelta", 0.0), expectedDefect.maxDelta);
        compareDouble(basePath + ".maxDeltaAbs", actualDefect.value("maxDeltaAbs", 0.0), expectedDefect.maxDeltaAbs);
        compareDouble(basePath + ".severity", actualDefect.value("severity", 0.0), expectedDefect.severity);
        compareDouble(basePath + ".aspectRatio", actualDefect.value("aspectRatio", 0.0), expectedDefect.aspectRatio);
        compareDouble(basePath + ".fillRatio", actualDefect.value("fillRatio", 0.0), expectedDefect.fillRatio);

        if (!actualDefect.contains("boundingRect") || !actualDefect.at("boundingRect").is_object()) {
            fail(basePath + ".boundingRect", "missing boundingRect");
        }
        else {
            const json& boundingRect = actualDefect.at("boundingRect");
            if (boundingRect.value("x", (std::numeric_limits<int>::lowest)()) != expectedRect.x
                || boundingRect.value("y", (std::numeric_limits<int>::lowest)()) != expectedRect.y
                || boundingRect.value("w", (std::numeric_limits<int>::lowest)()) != expectedRect.width
                || boundingRect.value("h", (std::numeric_limits<int>::lowest)()) != expectedRect.height) {
                fail(basePath + ".boundingRect", "unexpected bounding rect");
            }
        }
    }

    return report.exactMatch;
}

cv::Mat makeSurfaceDefectFlatImage8U(int width, int height)
{
    return cv::Mat(height, width, CV_8UC1, cv::Scalar(128)).clone();
}

cv::Mat makeSurfaceDefectBgrImage8U()
{
    cv::Mat image(240, 320, CV_8UC3, cv::Scalar(112, 118, 126));
    cv::rectangle(image, cv::Rect(52, 46, 30, 20), cv::Scalar(210, 210, 210), cv::FILLED);
    cv::rectangle(image, cv::Rect(184, 138, 28, 22), cv::Scalar(36, 36, 36), cv::FILLED);
    cv::rectangle(image, cv::Rect(68, 170, 116, 8), cv::Scalar(202, 202, 202), cv::FILLED);
    cv::rectangle(image, cv::Rect(236, 58, 14, 72), cv::Scalar(44, 44, 44), cv::FILLED);
    return image;
}

cv::Mat makeSurfaceDefectRoi16UImage()
{
    cv::Mat image(320, 420, CV_16UC1, cv::Scalar(32768));
    cv::rectangle(image, cv::Rect(90, 58, 18, 96), cv::Scalar(56320), cv::FILLED);
    cv::rectangle(image, cv::Rect(228, 174, 30, 20), cv::Scalar(12000), cv::FILLED);
    cv::rectangle(image, cv::Rect(256, 48, 56, 10), cv::Scalar(54800), cv::FILLED);
    cv::rectangle(image, cv::Rect(116, 206, 12, 54), cv::Scalar(14500), cv::FILLED);
    return image;
}

cv::Mat makeSurfaceDefectNonContiguousView()
{
    cv::Mat backing(280, 280, CV_8UC1, cv::Scalar(128));
    for (int y = 0; y < 8; ++y) {
        for (int x = 0; x < 8; ++x) {
            const int left = 18 + x * 30;
            const int top = 16 + y * 30;
            const cv::Rect rect(left, top, 12, 12);
            if (((x + y) % 2) == 0) {
                cv::rectangle(backing, rect, cv::Scalar(214 - (x + y)), cv::FILLED);
            }
            else {
                cv::rectangle(backing, rect, cv::Scalar(42 + (x + y)), cv::FILLED);
            }
        }
    }

    return backing(cv::Rect(10, 12, 252, 240));
}

cv::Mat makeSurfaceDefectSelectionImage16U()
{
    cv::Mat image(360, 360, CV_16UC1, cv::Scalar(32000));
    for (int y = 0; y < 6; ++y) {
        for (int x = 0; x < 6; ++x) {
            const int left = 30 + x * 52;
            const int top = 28 + y * 52;
            const cv::Rect rect(left, top, 14, 14);
            const unsigned short value = ((x + y) % 2 == 0)
                ? static_cast<unsigned short>(51000 - (x + y) * 120)
                : static_cast<unsigned short>(11800 + (x + y) * 120);
            cv::rectangle(image, rect, cv::Scalar(value), cv::FILLED);
        }
    }

    return image;
}

SurfaceDefectTestCase makeSurfaceDefectFlatCase()
{
    SurfaceDefectTestCase testCase;
    testCase.name = "flat-no-defect";
    testCase.image = makeSurfaceDefectFlatImage8U(240, 180);
    testCase.config.scales = { 31 };
    testCase.config.brightThreshold = 0.5;
    testCase.config.darkThreshold = 0.5;
    testCase.config.minArea = 20;
    testCase.config.maxArea = 0;
    testCase.config.minSeverity = 0.05;
    return testCase;
}

SurfaceDefectTestCase makeSurfaceDefectBgrCase()
{
    SurfaceDefectTestCase testCase;
    testCase.name = "bgr-line-and-blobs";
    testCase.image = makeSurfaceDefectBgrImage8U();
    testCase.config.channel = -1;
    testCase.config.scales = { 31, 61, 121 };
    testCase.config.brightThreshold = 0.03;
    testCase.config.darkThreshold = 0.03;
    testCase.config.minArea = 18;
    testCase.config.maxArea = 0;
    testCase.config.muraMinArea = 1200;
    testCase.config.openKernel = 1;
    testCase.config.closeKernel = 3;
    testCase.config.mergeDistance = 5;
    testCase.config.minSeverity = 0.0;
    testCase.config.lineAspectRatio = 6.0;
    return testCase;
}

SurfaceDefectTestCase makeSurfaceDefectRoi16BitCase()
{
    SurfaceDefectTestCase testCase;
    testCase.name = "roi-16bit";
    testCase.image = makeSurfaceDefectRoi16UImage();
    testCase.roi = { 38, 42, 260, 192 };
    testCase.config.channel = -1;
    testCase.config.scales = { 31, 61 };
    testCase.config.brightThreshold = 0.025;
    testCase.config.darkThreshold = 0.025;
    testCase.config.minArea = 16;
    testCase.config.maxArea = 0;
    testCase.config.muraMinArea = 1200;
    testCase.config.openKernel = 1;
    testCase.config.closeKernel = 5;
    testCase.config.mergeDistance = 4;
    testCase.config.minSeverity = 0.0;
    testCase.config.lineAspectRatio = 5.0;
    return testCase;
}

SurfaceDefectTestCase makeSurfaceDefectNonContiguousSelectionCase()
{
    SurfaceDefectTestCase testCase;
    testCase.name = "non-contiguous-selection";
    testCase.image = makeSurfaceDefectNonContiguousView();
    testCase.config.scales = { 31 };
    testCase.config.brightThreshold = 0.04;
    testCase.config.darkThreshold = 0.04;
    testCase.config.minArea = 14;
    testCase.config.maxArea = 0;
    testCase.config.muraMinArea = 2000;
    testCase.config.openKernel = 1;
    testCase.config.closeKernel = 3;
    testCase.config.mergeDistance = 2;
    testCase.config.maxDefects = 8;
    testCase.config.minSeverity = 0.0;
    return testCase;
}

SurfaceDefectBenchmarkRow runSurfaceDefectBenchmarkRow(
    const std::string& name,
    const cv::Mat& image,
    const RoiRect& roi,
    const SurfaceDefectConfig& config,
    int requestedComponents,
    int warmIterations)
{
    SurfaceDefectBenchmarkRow row;
    row.name = name;
    row.requestedComponents = requestedComponents;

    const auto prepareStart = std::chrono::steady_clock::now();
    const std::string configJson = surfaceDefectConfigToJson(config).dump();
    HImage hImage = createHImageFromMat(image);
    const auto prepareEnd = std::chrono::steady_clock::now();
    row.prepareMs = durationToMs(prepareEnd - prepareStart);

    char* result = nullptr;
    const auto coldStart = std::chrono::steady_clock::now();
    const int coldRet = M_DetectSurfaceDefects(hImage, roi, configJson.c_str(), &result);
    const auto coldEnd = std::chrono::steady_clock::now();
    row.coldMs = durationToMs(coldEnd - coldStart);

    if (coldRet <= 0 || result == nullptr) {
        std::ostringstream message;
        message << "SurfaceDefect benchmark cold run failed for " << name << " ret=" << coldRet;
        throw std::runtime_error(message.str());
    }

    json coldJson = json::parse(result, nullptr, false);
    FreeResult(result);
    if (coldJson.is_discarded()) {
        throw std::runtime_error("SurfaceDefect benchmark cold JSON parse failed for " + name);
    }

    row.detectedComponents = coldJson.value("count", 0);

    double warmTotal = 0.0;
    for (int i = 0; i < warmIterations; ++i) {
        char* warmResult = nullptr;
        const auto warmStart = std::chrono::steady_clock::now();
        const int warmRet = M_DetectSurfaceDefects(hImage, roi, configJson.c_str(), &warmResult);
        const auto warmEnd = std::chrono::steady_clock::now();
        warmTotal += durationToMs(warmEnd - warmStart);

        if (warmRet <= 0 || warmResult == nullptr) {
            throw std::runtime_error("SurfaceDefect benchmark warm run failed for " + name);
        }
        FreeResult(warmResult);
    }

    row.warmMs = warmTotal / static_cast<double>(warmIterations);
    return row;
}

bool runSurfaceDefectEquivalenceCase(const SurfaceDefectTestCase& testCase, SurfaceDefectDiffReport& aggregate)
{
    HImage hImage = createHImageFromMat(testCase.image);
    const std::string configJson = surfaceDefectConfigToJson(testCase.config).dump();

    char* result = nullptr;
    const int ret = M_DetectSurfaceDefects(hImage, testCase.roi, configJson.c_str(), &result);
    if (ret <= 0 || result == nullptr) {
        std::cerr << "SurfaceDefect case " << testCase.name << " returned " << ret << std::endl;
        return false;
    }

    json actual = json::parse(result, nullptr, false);
    FreeResult(result);
    if (actual.is_discarded()) {
        std::cerr << "SurfaceDefect case " << testCase.name << " produced invalid JSON" << std::endl;
        return false;
    }

    const cv::Rect referenceRoi(testCase.roi.x, testCase.roi.y, testCase.roi.width, testCase.roi.height);
    const cv::Rect imageRect(0, 0, testCase.image.cols, testCase.image.rows);
    const bool useRoi = (referenceRoi.width > 0 && referenceRoi.height > 0 && (referenceRoi & imageRect) == referenceRoi);
    const cv::Mat referenceImage = useRoi ? testCase.image(referenceRoi) : testCase.image;
    SurfaceDefectResult reference = detectSurfaceDefectsReference(referenceImage, testCase.config);
    SurfaceDefectDiffReport report;
    compareSurfaceDefectOutputs(actual, reference, testCase.config, testCase.image, testCase.roi, report);
    aggregate.exactMatch = aggregate.exactMatch && report.exactMatch;
    aggregate.maxNumericDiff = std::max(aggregate.maxNumericDiff, report.maxNumericDiff);
    aggregate.mismatchCount += report.mismatchCount;
    aggregate.samples.insert(aggregate.samples.end(), report.samples.begin(), report.samples.end());

    if (!report.exactMatch) {
        std::cerr << "SurfaceDefect case " << testCase.name << " mismatch count=" << report.mismatchCount
                  << " maxNumericDiff=" << report.maxNumericDiff << std::endl;
        for (const std::string& sample : report.samples) {
            std::cerr << "  " << sample << std::endl;
        }
        return false;
    }

    return true;
}

SurfaceDefectTestCase makeLargeSurfaceDefectComponentCase(bool includeIsolatedPixels)
{
    SurfaceDefectTestCase testCase;
    testCase.name = includeIsolatedPixels ? "large-roi-area-filtered-labels" : "large-roi-few-labels";
    testCase.image = cv::Mat(1050, 1060, CV_8UC1, cv::Scalar(128));
    testCase.roi = { 5, 7, 1043, 1031 };
    cv::Mat roi = testCase.image(cv::Rect(5, 7, 1043, 1031));
    if (includeIsolatedPixels) {
        for (int y = 12; y < 1000; y += 12) {
            for (int x = 12; x < 1000; x += 12) {
                roi.at<unsigned char>(y, x) = 224;
            }
        }
    }

    // Keep irregular components at both ROI edges and an oversized component.
    cv::rectangle(roi, cv::Rect(0, 23, 6, 7), cv::Scalar(224), cv::FILLED);
    cv::rectangle(roi, cv::Rect(4, 27, 5, 3), cv::Scalar(206), cv::FILLED);
    cv::rectangle(roi, cv::Rect(roi.cols - 6, roi.rows - 11, 6, 7), cv::Scalar(212), cv::FILLED);
    cv::rectangle(roi, cv::Rect(1008, 1005, 13, 11), cv::Scalar(224), cv::FILLED);
    testCase.config.scales = { 31 };
    testCase.config.enableDark = false;
    testCase.config.brightThreshold = 0.2;
    testCase.config.closeKernel = 1;
    testCase.config.minArea = 4;
    testCase.config.maxArea = 80;
    return testCase;
}

std::vector<SurfaceDefectTestCase> buildSurfaceDefectEquivalenceCases()
{
    std::vector<SurfaceDefectTestCase> cases;
    cases.push_back(makeSurfaceDefectFlatCase());
    cases.push_back(makeSurfaceDefectBgrCase());
    cases.push_back(makeSurfaceDefectRoi16BitCase());
    cases.push_back(makeSurfaceDefectNonContiguousSelectionCase());
    auto largeRoi = makeSurfaceDefectRoi16BitCase();
    largeRoi.name = "large-roi-16bit-dark-border";
    cv::Mat padded;
    cv::copyMakeBorder(largeRoi.image, padded, 11, 211, 17, 233, cv::BORDER_CONSTANT, cv::Scalar::all(0));
    largeRoi.image = std::move(padded);
    // Large enough for the fused residual, with a partial vector at the end.
    largeRoi.roi = { 7, 5, 651, 515 };
    cases.push_back(std::move(largeRoi));
    cases.push_back(makeLargeSurfaceDefectComponentCase(false));
    cases.push_back(makeLargeSurfaceDefectComponentCase(true));
    auto closedRoi = makeLargeSurfaceDefectComponentCase(false);
    closedRoi.name = "large-roi-cross-closing-and-reused-labels";
    closedRoi.config.scales = { 19, 31 };
    closedRoi.config.closeKernel = 3;
    closedRoi.config.enableDark = true;
    cv::rectangle(closedRoi.image, cv::Rect(5, 7, 5, 8), cv::Scalar(45), cv::FILLED);
    cv::rectangle(closedRoi.image, cv::Rect(10, 10, 4, 5), cv::Scalar(70), cv::FILLED);
    cases.push_back(std::move(closedRoi));
    return cases;
}

cv::Mat makeSurfaceDefectBenchmarkImage(int gridSide, int cellSize, int spotSize, int activeSide)
{
    const int imageSize = gridSide * cellSize;
    cv::Mat image(imageSize, imageSize, CV_8UC1, cv::Scalar(128));
    const int startCell = (gridSide - activeSide) / 2;
    const int gap = (cellSize - spotSize) / 2;

    for (int gy = 0; gy < activeSide; ++gy) {
        for (int gx = 0; gx < activeSide; ++gx) {
            const int cellX = startCell + gx;
            const int cellY = startCell + gy;
            const int left = cellX * cellSize + gap;
            const int top = cellY * cellSize + gap;
            const cv::Rect rect(left, top, spotSize, spotSize);
            const bool bright = ((cellX + cellY) % 2) == 0;
            cv::rectangle(image, rect, cv::Scalar(bright ? 224 : 32), cv::FILLED);
        }
    }

    return image;
}

std::vector<SurfaceDefectBenchmarkRow> runSurfaceDefectBenchmarks()
{
    std::vector<SurfaceDefectBenchmarkRow> rows;
    const int gridSide = 32;
    const int cellSize = 48;
    const int spotSize = 18;
    const std::array<int, 6> activeSides = { 1, 2, 4, 8, 16, 32 };
    SurfaceDefectConfig config;
    config.scales = { 31 };
    config.brightThreshold = 0.03;
    config.darkThreshold = 0.03;
    config.minArea = 12;
    config.maxArea = 0;
    config.muraMinArea = 2000;
    config.openKernel = 1;
    config.closeKernel = 3;
    config.mergeDistance = 2;
    config.maxDefects = 0;
    config.minSeverity = 0.0;
    config.lineAspectRatio = 8.0;

    const int warmIterations = 5;
    for (int activeSide : activeSides) {
        const auto prepareStart = std::chrono::steady_clock::now();
        cv::Mat image = makeSurfaceDefectBenchmarkImage(gridSide, cellSize, spotSize, activeSide);
        const auto prepareEnd = std::chrono::steady_clock::now();
        SurfaceDefectBenchmarkRow row = runSurfaceDefectBenchmarkRow(
            "grid-" + std::to_string(activeSide * activeSide),
            image,
            { 0, 0, 0, 0 },
            config,
            activeSide * activeSide,
            warmIterations);
        row.prepareMs += durationToMs(prepareEnd - prepareStart);
        rows.push_back(std::move(row));
    }

    return rows;
}

bool runSurfaceDefectEquivalenceTests()
{
    auto cases = buildSurfaceDefectEquivalenceCases();
    SurfaceDefectTestCase ranked;
    ranked.name = "capped-equal-severity-grid";
    ranked.image = makeSurfaceDefectBenchmarkImage(96, 28, 10, 96);
    ranked.config.scales = { 13, 19 };
    ranked.config.brightThreshold = 0.042;
    ranked.config.darkThreshold = 0.042;
    ranked.config.minArea = 8;
    ranked.config.openKernel = 1;
    ranked.config.closeKernel = 3;
    ranked.config.maxDefects = 127;
    ranked.config.mergeDistance = 2;

    SurfaceDefectTestCase spatial = ranked;
    spatial.name = "uncapped-cross-scale-grid";
    spatial.image = makeSurfaceDefectBenchmarkImage(32, 28, 10, 32);
    spatial.config.maxDefects = 0;
    spatial.config.mergeDistance = 1;
    cases.push_back(std::move(ranked));
    cases.push_back(std::move(spatial));

    SurfaceDefectDiffReport aggregate;
    for (const SurfaceDefectTestCase& testCase : cases) {
        if (!runSurfaceDefectEquivalenceCase(testCase, aggregate)) {
            return false;
        }
    }

    std::cout << "SurfaceDefect equivalence cases passed: " << cases.size()
              << ", maxNumericDiff=" << std::setprecision(15) << aggregate.maxNumericDiff
              << ", mismatchCount=" << aggregate.mismatchCount << std::endl;
    return aggregate.mismatchCount == 0 && aggregate.maxNumericDiff <= kSurfaceDefectComparisonTolerance;
}

bool runSurfaceDefectBenchmarkMode()
{
    std::vector<SurfaceDefectBenchmarkRow> rows;
    try {
        rows = runSurfaceDefectBenchmarks();
    }
    catch (const std::exception& ex) {
        std::cerr << ex.what() << std::endl;
        return false;
    }

    std::cout << "SurfaceDefect benchmark (Release|x64)" << std::endl;
    std::cout << std::left
              << std::setw(14) << "case"
              << std::setw(14) << "components"
              << std::setw(14) << "detected"
              << std::setw(14) << "prepare_ms"
              << std::setw(14) << "cold_ms"
              << std::setw(14) << "warm_ms"
              << std::endl;

    for (const SurfaceDefectBenchmarkRow& row : rows) {
        std::cout << std::left
                  << std::setw(14) << row.name
                  << std::setw(14) << row.requestedComponents
                  << std::setw(14) << row.detectedComponents
                  << std::setw(14) << std::fixed << std::setprecision(3) << row.prepareMs
                  << std::setw(14) << row.coldMs
                  << std::setw(14) << row.warmMs
                  << std::endl;
    }

    return true;
}

} // namespace

bool smokeConvertImageHandlesStrideAndOwnedBuffer()
{
    const int width = 7;
    const int height = 5;
    const int channels = 3;
    const int stride = 32;
    std::vector<unsigned char> padded(static_cast<size_t>(height) * stride, 0);

    for (int y = 0; y < height; ++y) {
        unsigned char* row = padded.data() + static_cast<size_t>(y) * stride;
        for (int x = 0; x < width; ++x) {
            row[x * channels + 0] = static_cast<unsigned char>(10 + x);
            row[x * channels + 1] = static_cast<unsigned char>(20 + y);
            row[x * channels + 2] = static_cast<unsigned char>(80 + x + y);
        }
    }

    HImage himg{};
    himg.rows = height;
    himg.cols = width;
    himg.channels = channels;
    himg.depth = 8;
    himg.stride = stride;
    himg.isDispose = false;
    himg.pData = padded.data();

    cv::Mat source(height, width, CV_8UC3, padded.data(), stride);
    cv::Mat expected;
    cv::cvtColor(source, expected, cv::COLOR_BGR2GRAY);
    struct ScaleCase { int targetWidth; int targetHeight; int expectedScale; };
    const ScaleCase cases[] = {
        { 7, 5, 1 }, { 14, 10, 1 }, { 4, 2, 2 },
        { 2, 2, 2 }, // Rounded scale 3: equidistant factors retain the smaller 2.
        { 2, 1, 4 }, { 1, 1, 4 } // Rounded scale 6: retain 4 instead of 8.
    };
    for (const ScaleCase& test : cases) {
        unsigned char* output = nullptr;
        int length = 0;
        int scaleFactor = 0;
        const int ret = M_ConvertImage(himg, &output, &length, &scaleFactor, test.targetWidth, test.targetHeight);
        const int expectedWidth = std::max(width / test.expectedScale, 1);
        const int expectedHeight = std::max(height / test.expectedScale, 1);
        bool ok = ret == 0 && output != nullptr
            && length == expectedWidth * expectedHeight && scaleFactor == test.expectedScale;
        if (ok) {
            for (int y = 0; y < expectedHeight && ok; ++y) {
                for (int x = 0; x < expectedWidth; ++x) {
                    if (output[y * expectedWidth + x] != expected.at<unsigned char>(y * test.expectedScale, x * test.expectedScale)) {
                        ok = false;
                        break;
                    }
                }
            }
        }
        M_FreeHImageData(output);
        if (!ok) {
            std::cerr << "M_ConvertImage scale/pixel contract failed for target "
                << test.targetWidth << "x" << test.targetHeight << ": return=" << ret
                << ", scale=" << scaleFactor << ", expected=" << test.expectedScale << std::endl;
            return false;
        }
    }
    return true;
}

bool smokeRemoveMoireMatchesSeparateWorkBuffers()
{
    struct Case { int width; int height; int type; };
    const Case cases[] = {{47, 35, CV_16UC3}, {47, 35, CV_32FC1}, {4099, 2049, CV_16UC3}};
    cv::RNG random(5138);
    for (const auto& [width, height, type] : cases) {
        cv::Mat backing(height + 2, width + 4, type);
        if (type == CV_16UC3) random.fill(backing, cv::RNG::UNIFORM, 0, 65536);
        else random.fill(backing, cv::RNG::UNIFORM, -1000, 1000);
        const cv::Mat saved = backing.clone();
        const cv::Mat region = backing(cv::Rect(2, 1, width, height));
        const HImage image = createHImageFromMat(region);
        const cv::Mat source = HImageToMatView(image);

        cv::Mat blurred, downsampled, smoothed, upsampled, expected;
        cv::GaussianBlur(source, blurred, cv::Size(5, 5), 0);
        cv::pyrDown(blurred, downsampled);
        cv::GaussianBlur(downsampled, smoothed, cv::Size(5, 5), 0);
        cv::pyrUp(smoothed, upsampled, source.size());
        cv::addWeighted(source, 1.5, upsampled, -0.5, 0, expected);

        HImage output{};
        const int status = M_RemoveMoire(image, &output);
        const cv::Mat actual = HImageToMatView(output);
        const bool passed = status == 0 && output.pData != image.pData && !output.isDispose
            && actual.type() == expected.type() && actual.size() == expected.size()
            && cv::norm(actual, expected, cv::NORM_INF) == 0 && cv::norm(backing, saved, cv::NORM_INF) == 0;
        M_FreeHImageData(output.pData);
        if (!passed) return false;
    }
    return true;
}

bool smokeConvertImageClearsOutputsOnFailure()
{
    unsigned char* output = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    int length = 123;
    int scaleFactor = 456;

    const int ret = M_ConvertImage(HImage{}, &output, &length, &scaleFactor, 0, 512);

    return ret < 0
        && output == nullptr
        && length == 0
        && scaleFactor == 0;
}

bool smokeFindLightBeadsKeepsDarkCandidateCoordinates()
{
    cv::Mat image(287, 361, CV_8UC1, cv::Scalar(0));
    for (int row = 0; row < 3; ++row) {
        for (int column = 0; column < 4; ++column) {
            if (row == 1 && column == 2) continue;
            cv::circle(image, cv::Point(101 + column * 21, 92 + row * 22), 4, cv::Scalar(220), -1);
        }
    }
    const cv::Mat original = image.clone();
    const HImage input = createHImageFromMat(image);
    const RoiRect roi{39, 53, 279, 198};
    const auto detect = [&](HImage inputImage, const char* config) {
        char* result = nullptr;
        const int length = M_FindLightBeads(inputImage, roi, config, &result);
        json output;
        if (length > 0 && result != nullptr) {
            output = json::parse(result, result + length - 1, nullptr, false);
        }
        FreeResult(result);
        return output;
    };

    const json expected = json::parse(R"({
        "BlackCenterCount": 3, "BlackCenters": [[73,50],[89,65],[105,65]],
        "CenterCount": 11, "Centers": [[126,84],[105,84],[84,84],[63,84],[126,62],[84,62],[63,62],[126,40],[105,40],[84,40],[63,40]],
        "ExpectedCount": 12, "MissingCount": 1
    })");
    constexpr auto withDark = R"({"Threshold":30,"MinSize":2,"MaxSize":24,"Rows":3,"Cols":4})";
    if (detect(input, withDark) != expected) {
        return false;
    }

    json withoutDark = expected;
    withoutDark["BlackCenterCount"] = 0;
    withoutDark["BlackCenters"] = json::array();
    withoutDark["ExpectedCount"] = 0;
    withoutDark["MissingCount"] = 0;
    cv::Mat color16;
    cv::cvtColor(image, color16, cv::COLOR_GRAY2BGR);
    color16.convertTo(color16, CV_16U, 257.0);
    const cv::Mat originalColor16 = color16.clone();
    return detect(input, R"({"Threshold":20,"MinSize":2,"MaxSize":0,"Rows":0,"Cols":0})") == withoutDark
        && cv::norm(image, original, cv::NORM_INF) == 0.0
        && detect(createHImageFromMat(color16), withDark) == expected
        && cv::norm(color16, originalColor16, cv::NORM_INF) == 0.0;
}

bool smokeDetectKeyRegionsKeepsOrderAndCoordinates()
{
    for (int type : {CV_16UC3, CV_16UC4}) {
        // Cover both the large packed mask and the smaller byte-mask fallback.
        const cv::Size size = type == CV_16UC3 ? cv::Size(2263, 2049) : cv::Size(1277, 1051);
        cv::Mat storage(size.height + 5, size.width + 17, type, cv::Scalar(50, 100, 300, 401));
        cv::Mat image = storage(cv::Rect(cv::Point(7, 2), size));
        json expected = json::array();
        for (int y : {160, 385, 610}) {
            for (int x : {160, 439, 721, 993}) {
                cv::rectangle(image, cv::Rect(x, y, 139, 92), cv::Scalar(49000, 61000, 52000, 2300), -1);
                expected.push_back({{"Height", 84}, {"Width", 127}, {"X", x + 6}, {"Y", y + 4}});
            }
        }
        const cv::Mat original = storage.clone();
        const HImage input = createHImageFromMat(image);
        const RoiRect roi = type == CV_16UC3 ? RoiRect{42, 32, 2189, 1997} : RoiRect{42, 32, 1172, 945};
        for (int threshold : {-1, 100}) {
            const std::string config = json{
                {"Threshold", threshold}, {"MinArea", 100}, {"MaxArea", 0}, {"MarginRatio", 0.05}
            }.dump();
            char* result = nullptr;
            const int length = M_DetectKeyRegions(input, roi, config.c_str(), &result);
            json output;
            if (length > 0 && result != nullptr) {
                output = json::parse(result, result + length - 1, nullptr, false);
            }
            FreeResult(result);
            if (!output.is_object() || output.value("Count", 0) != 12
                || output.value("KeyRegions", json::array()) != expected) {
                return false;
            }
        }
        if (cv::norm(storage, original, cv::NORM_INF) != 0.0) {
            return false;
        }
    }
    return true;
}

bool smokeLegacyLuminousLargeMasksKeepGeometry()
{
    for (int type : {CV_16UC3, CV_8UC1}) {
        cv::Mat original(2081, 2294, type, cv::Scalar::all(0));
        const cv::Scalar bright = type == CV_16UC3 ? cv::Scalar(41000, 52000, 62000) : cv::Scalar(220);
        cv::rectangle(original, {607, 471}, {1512, 1200}, bright, cv::FILLED);
        const RoiRect roi{53, 37, 2175, 2013};

        for (const bool rotated : {true, false}) {
            cv::Mat storage = original.clone();
            cv::Mat image = storage(cv::Rect(0, 0, 2281, 2081));
            const auto config = json{{"Threshold", rotated ? 20 : -1}, {"UseRotatedRect", rotated}}.dump();
            const auto expected = rotated
                ? json{{"Corners", {{549.0, 429.0}, {549.0, 1168.0}, {1464.0, 1168.0}, {1464.0, 429.0}}}}
                : json{{"Height", 738}, {"Width", 914}, {"X", 550}, {"Y", 430}};
            char* result = nullptr;
            const int length = M_FindLuminousArea(createHImageFromMat(image), roi, config.c_str(), &result);
            json output;
            if (length > 0 && result != nullptr) output = json::parse(result, result + length - 1, nullptr, false);
            FreeResult(result);
            if (output != expected) return false;

            cv::Mat expectedStorage = original.clone();
            if (type == CV_8UC1) {
                cv::Mat gray = expectedStorage(cv::Rect(roi.x, roi.y, roi.width, roi.height));
                cv::GaussianBlur(gray, gray, cv::Size(5, 5), 0);
                cv::createCLAHE(2.0, cv::Size(8, 8))->apply(gray, gray);
            }
            if (cv::norm(storage, expectedStorage, cv::NORM_INF) != 0.0) return false;
        }
    }
    return true;
}

bool smokeDrawPoiImageInvalidArgsClearOutput()
{
    cv::Mat image(8, 8, CV_8UC3, cv::Scalar(20, 40, 60));
    HImage himg = createHImageFromMat(image);

    HImage out{};
    out.rows = 123;
    out.cols = 456;
    out.stride = 789;
    out.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));

    const int nullPointsRet = M_DrawPoiImage(himg, &out, 2, nullptr, 2, 1);
    const bool nullPointsCleared = nullPointsRet < 0
        && out.rows == 0
        && out.cols == 0
        && out.stride == 0
        && out.pData == nullptr;

    int points[] = { 1, 1, 3 };
    out.rows = 123;
    out.cols = 456;
    out.stride = 789;
    out.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int oddCountRet = M_DrawPoiImage(himg, &out, 2, points, 3, 1);
    const bool oddCountCleared = oddCountRet < 0
        && out.rows == 0
        && out.cols == 0
        && out.stride == 0
        && out.pData == nullptr;

    out.rows = 123;
    out.cols = 456;
    out.stride = 789;
    out.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int badRadiusRet = M_DrawPoiImage(himg, &out, 0, points, 2, 1);
    const bool badRadiusCleared = badRadiusRet < 0
        && out.rows == 0
        && out.cols == 0
        && out.stride == 0
        && out.pData == nullptr;

    return nullPointsCleared && oddCountCleared && badRadiusCleared;
}

bool smokeDrawPoiImageWritesOwnedPackedOutput()
{
    cv::RNG random(680280);
    for (int type : {CV_8UC1, CV_8UC3, CV_16UC1, CV_16UC3}) {
        cv::Mat storage(53, 87, type);
        random.fill(storage, cv::RNG::UNIFORM, cv::Scalar::all(0),
            cv::Scalar::all(storage.depth() == CV_8U ? 256 : 65536));
        cv::Mat source = storage(cv::Rect(9, 3, 67, 43));
        const cv::Mat original = storage.clone();
        const HImage input = createHImageFromMat(source);
        int points[] = {0, 0, 13, 11, 65, 42, -2, 8};
        const int coordinateCount = static_cast<int>(std::size(points));
        for (int thickness : {-1, 1, 3}) {
            cv::Mat expected;
            if (source.channels() == 1) {
                cv::cvtColor(source, expected, cv::COLOR_GRAY2BGR);
            }
            else {
                expected = source.clone();
            }
            const int red = source.depth() == CV_8U ? 255 : 65535;
            for (int i = 0; i < coordinateCount; i += 2) {
                cv::circle(expected, cv::Point(points[i], points[i + 1]), 5, cv::Scalar(0, 0, red), thickness);
            }

            HImage output{};
            const int status = M_DrawPoiImage(input, &output, 5, points, coordinateCount, thickness);
            const bool matches = status == 0 && output.pData != nullptr && output.pData != input.pData
                && !output.isDispose && output.rows == input.rows && output.cols == input.cols
                && output.channels == 3 && output.depth == input.depth
                && output.stride == static_cast<int>(expected.step)
                && cv::norm(HImageToMatView(output), expected, cv::NORM_INF) == 0.0;
            M_FreeHImageData(output.pData);
            if (!matches || cv::norm(storage, original, cv::NORM_INF) != 0.0) {
                return false;
            }
        }
    }
    return true;
}

bool smokeChannelExportsInvalidArgsClearOutput()
{
    cv::Mat gray(8, 8, CV_8UC1, cv::Scalar(80));
    HImage grayImage = createHImageFromMat(gray);

    HImage whiteBalanceOut{};
    whiteBalanceOut.rows = 123;
    whiteBalanceOut.cols = 456;
    whiteBalanceOut.stride = 789;
    whiteBalanceOut.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int whiteRet = M_GetWhiteBalance(grayImage, &whiteBalanceOut, 1.0, 1.0, 1.0);
    const bool whiteBalanceCleared = whiteRet < 0
        && whiteBalanceOut.rows == 0
        && whiteBalanceOut.cols == 0
        && whiteBalanceOut.stride == 0
        && whiteBalanceOut.pData == nullptr;

    cv::Mat color(8, 8, CV_8UC3, cv::Scalar(10, 20, 30));
    HImage colorImage = createHImageFromMat(color);
    HImage extractOut{};
    extractOut.rows = 123;
    extractOut.cols = 456;
    extractOut.stride = 789;
    extractOut.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int extractRet = M_ExtractChannel(colorImage, &extractOut, 3);
    const bool extractCleared = extractRet < 0
        && extractOut.rows == 0
        && extractOut.cols == 0
        && extractOut.stride == 0
        && extractOut.pData == nullptr;

    HImage finiteOut{};
    finiteOut.rows = 123;
    finiteOut.cols = 456;
    finiteOut.stride = 789;
    finiteOut.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int finiteRet = M_GetWhiteBalance(colorImage, &finiteOut, std::numeric_limits<double>::quiet_NaN(), 1.0, 1.0);
    const bool finiteCleared = finiteRet < 0
        && finiteOut.rows == 0
        && finiteOut.cols == 0
        && finiteOut.stride == 0
        && finiteOut.pData == nullptr;

    return whiteBalanceCleared && extractCleared && finiteCleared;
}

bool smokeGammaInvalidArgsClearOutput()
{
    cv::Mat color(8, 8, CV_8UC3, cv::Scalar(10, 20, 30));
    HImage colorImage = createHImageFromMat(color);

    HImage zeroGammaOut{};
    zeroGammaOut.rows = 123;
    zeroGammaOut.cols = 456;
    zeroGammaOut.stride = 789;
    zeroGammaOut.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int zeroRet = M_ApplyGammaCorrection(colorImage, &zeroGammaOut, 0.0);
    const bool zeroCleared = zeroRet < 0
        && zeroGammaOut.rows == 0
        && zeroGammaOut.cols == 0
        && zeroGammaOut.stride == 0
        && zeroGammaOut.pData == nullptr;

    HImage nonFiniteGammaOut{};
    nonFiniteGammaOut.rows = 123;
    nonFiniteGammaOut.cols = 456;
    nonFiniteGammaOut.stride = 789;
    nonFiniteGammaOut.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int nonFiniteRet = M_ApplyGammaCorrection(
        colorImage,
        &nonFiniteGammaOut,
        std::numeric_limits<double>::infinity());
    const bool nonFiniteCleared = nonFiniteRet < 0
        && nonFiniteGammaOut.rows == 0
        && nonFiniteGammaOut.cols == 0
        && nonFiniteGammaOut.stride == 0
        && nonFiniteGammaOut.pData == nullptr;

    return zeroCleared && nonFiniteCleared;
}

bool IsOwnedBgr8Image(const HImage& image, int rows, int cols)
{
    return image.pData != nullptr
        && image.rows == rows
        && image.cols == cols
        && image.channels == 3
        && image.depth == 8
        && image.stride >= cols * 3;
}

bool smokeAutoAdjustExportsNormalizeInputFormats()
{
    cv::Mat floatColor(6, 7, CV_32FC3);
    cv::randu(floatColor, cv::Scalar::all(0.0), cv::Scalar::all(1.0));
    HImage floatImage = createHImageFromMat(floatColor);

    HImage autoLevelsOut{};
    const int autoLevelsRet = M_AutoLevelsAdjust(floatImage, &autoLevelsOut);
    const bool autoLevelsOk = autoLevelsRet == 0
        && IsOwnedBgr8Image(autoLevelsOut, floatColor.rows, floatColor.cols);
    M_FreeHImageData(autoLevelsOut.pData);

    cv::Mat constantBgr(5, 5, CV_8UC3, cv::Scalar(80, 80, 80));
    HImage constantImage = createHImageFromMat(constantBgr);

    HImage constantAutoLevelsOut{};
    const int constantAutoLevelsRet = M_AutoLevelsAdjust(constantImage, &constantAutoLevelsOut);
    bool constantAutoLevelsOk = constantAutoLevelsRet == 0
        && IsOwnedBgr8Image(constantAutoLevelsOut, constantBgr.rows, constantBgr.cols);
    if (constantAutoLevelsOk) {
        cv::Mat outView(
            constantAutoLevelsOut.rows,
            constantAutoLevelsOut.cols,
            CV_8UC3,
            constantAutoLevelsOut.pData,
            static_cast<size_t>(constantAutoLevelsOut.stride));
        cv::Mat diff;
        cv::absdiff(outView, constantBgr, diff);
        constantAutoLevelsOk = cv::countNonZero(diff.reshape(1)) == 0;
    }
    M_FreeHImageData(constantAutoLevelsOut.pData);

    HImage constantToneOut{};
    const int constantToneRet = M_AutomaticToneAdjustment(constantImage, &constantToneOut);
    bool constantToneOk = constantToneRet == 0
        && IsOwnedBgr8Image(constantToneOut, constantBgr.rows, constantBgr.cols);
    if (constantToneOk) {
        cv::Mat outView(
            constantToneOut.rows,
            constantToneOut.cols,
            CV_8UC3,
            constantToneOut.pData,
            static_cast<size_t>(constantToneOut.stride));
        cv::Mat diff;
        cv::absdiff(outView, constantBgr, diff);
        constantToneOk = cv::countNonZero(diff.reshape(1)) == 0;
    }
    M_FreeHImageData(constantToneOut.pData);

    cv::Mat bgra(5, 6, CV_8UC4, cv::Scalar(10, 40, 90, 255));
    HImage bgraImage = createHImageFromMat(bgra);

    HImage colorOut{};
    const int colorRet = M_AutomaticColorAdjustment(bgraImage, &colorOut);
    const bool colorOk = colorRet == 0
        && IsOwnedBgr8Image(colorOut, bgra.rows, bgra.cols);
    M_FreeHImageData(colorOut.pData);

    HImage toneOut{};
    const int toneRet = M_AutomaticToneAdjustment(bgraImage, &toneOut);
    const bool toneOk = toneRet == 0
        && IsOwnedBgr8Image(toneOut, bgra.rows, bgra.cols);
    M_FreeHImageData(toneOut.pData);

    cv::Mat gray(4, 4, CV_8UC1, cv::Scalar(120));
    HImage grayImage = createHImageFromMat(gray);
    HImage grayOut{};
    grayOut.rows = 123;
    grayOut.cols = 456;
    grayOut.stride = 789;
    grayOut.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int grayRet = M_AutoLevelsAdjust(grayImage, &grayOut);
    const bool grayCleared = grayRet < 0
        && grayOut.rows == 0
        && grayOut.cols == 0
        && grayOut.stride == 0
        && grayOut.pData == nullptr;

    return autoLevelsOk
        && constantAutoLevelsOk
        && constantToneOk
        && colorOk
        && toneOk
        && grayCleared;
}

bool smokeFusionReturnsOwnedHImage()
{
    namespace fs = std::filesystem;

    fs::path imageDir = fs::temp_directory_path() / "colorvision_native_fusion_smoke";
    fs::create_directories(imageDir);
    fs::path imagePath = imageDir / "fusion_input.png";

    cv::Mat image(16, 24, CV_8UC3, cv::Scalar(12, 80, 160));
    if (!cv::imwrite(imagePath.string(), image)) {
        fs::remove_all(imageDir);
        return false;
    }

    json files = json::array({ imagePath.string() });
    HImage outImage{};
    const int ret = M_Fusion(files.dump().c_str(), &outImage);
    bool ok = ret == 0
        && outImage.pData != nullptr
        && outImage.rows == image.rows
        && outImage.cols == image.cols
        && outImage.channels == image.channels()
        && outImage.depth == 8
        && outImage.stride >= image.cols * image.channels();

    M_FreeHImageData(outImage.pData);
    if (ok) {
        // The color offsets keep every frame's grayscale texture identical.
        // With equal focus weights, the symmetric offsets average to zero.
        constexpr int width = 833, height = 643;
        cv::Mat expected(height, width, CV_8UC3);
        for (int y = 0; y < height; ++y) {
            auto* row = expected.ptr<cv::Vec3b>(y);
            for (int x = 0; x < width; ++x) {
                const auto value = static_cast<uchar>(40 + (x / 17 * 13 + y / 13 * 37) % 160);
                row[x] = cv::Vec3b(value, value, value);
            }
        }
        files.clear();
        cv::Mat sample(height, width, CV_8UC3);
        for (const int offset : {-1, 0, 1, -2, 2}) {
            cv::add(expected, cv::Scalar(9 * offset, -7 * offset, 10 * offset), sample);
            const auto path = imageDir / ("fusion_stack_" + std::to_string(files.size()) + ".png");
            if (!cv::imwrite(path.string(), sample)) {
                ok = false;
                break;
            }
            files.push_back(path.string());
            if (files.size() != 3 && files.size() != 5) continue;

            HImage stacked{};
            ok = M_Fusion(files.dump().c_str(), &stacked) == 0 && stacked.pData
                && stacked.rows == height && stacked.cols == width && stacked.channels == 3
                && stacked.depth == 8 && stacked.stride >= width * 3;
            if (ok) {
                const cv::Mat result(height, width, CV_8UC3, stacked.pData, stacked.stride);
                ok = cv::norm(expected, result, cv::NORM_INF) == 0.0;
            }
            M_FreeHImageData(stacked.pData);
            if (!ok) break;
        }
    }
    fs::remove_all(imageDir);
    return ok;
}

bool smokeFusionKeepsFocusAcrossBands()
{
    namespace fs = std::filesystem;

    // Odd width exercises both the vector blend and its scalar tail. The
    // isolated stripes reach across internal bands and touch both image edges.
    constexpr int width = 2731;
    constexpr int height = 1603;
    constexpr int stripeRows[] = { 0, 157, 322, 797, 1442, height - 1 };
    constexpr uchar background = 27;
    constexpr uchar stripe = 231;
    constexpr uchar flat = 105;
    constexpr uchar mean = (background + flat) / 2;
    cv::Mat textured(height, width, CV_8UC1, cv::Scalar(background));
    for (const int row : stripeRows) {
        textured.row(row).setTo(cv::Scalar(stripe));
    }
    const cv::Mat textureless(height, width, CV_8UC1, cv::Scalar(flat));

    const fs::path imageDir = fs::temp_directory_path()
        / ("colorvision_native_fusion_bands_" + std::to_string(GetCurrentProcessId()));
    fs::create_directories(imageDir);
    const fs::path texturedPath = imageDir / "stripes.bmp";
    const fs::path texturelessPath = imageDir / "flat.bmp";
    HImage output{};
    bool ok = cv::imwrite(texturedPath.string(), textured) && cv::imwrite(texturelessPath.string(), textureless);
    if (ok) {
        const json files = json::array({ texturedPath.string(), texturelessPath.string() });
        ok = M_Fusion(files.dump().c_str(), &output) == 0
            && output.pData && output.rows == height && output.cols == width
            && output.channels == 1 && output.depth == 8 && output.stride == width;
    }
    if (ok) {
        const cv::Mat actual(height, width, CV_8UC1, output.pData, output.stride);
        for (int row = 0; row < height; ++row) {
            // The two five-row box filters extend a stripe's focus by four
            // rows in each direction. Beyond that support, both weights vanish.
            const bool hasFocus = std::any_of(std::begin(stripeRows), std::end(stripeRows),
                [row](int stripeRow) { return std::abs(row - stripeRow) <= 4; });
            const uchar expected = hasFocus ? textured.ptr<uchar>(row)[0] : mean;
            const auto* samples = actual.ptr<uchar>(row);
            if (!std::all_of(samples, samples + width, [expected](uchar value) { return value == expected; })) {
                std::cerr << "M_Fusion focus-band mismatch at row " << row << std::endl;
                ok = false;
                break;
            }
        }
    }
    M_FreeHImageData(output.pData);
    std::error_code cleanupError;
    fs::remove(texturedPath, cleanupError);
    fs::remove(texturelessPath, cleanupError);
    fs::remove(imageDir, cleanupError);
    return ok;
}

bool smokeFusionKeepsConfidenceAcrossBands()
{
    namespace fs = std::filesystem;
    constexpr int height = 1603;
    const fs::path directory = fs::temp_directory_path()
        / ("colorvision_native_fusion_confidence_" + std::to_string(GetCurrentProcessId()));
    fs::create_directories(directory);
    const fs::path stripesPath = directory / "stripes.bmp";
    const fs::path flatPath = directory / "flat.bmp";
    std::vector<cv::Vec3b> reference(height);
    bool ok = true;
    // Each row is horizontally constant. The narrow image uses the whole-frame
    // path and gives an independent reference for the same confidence profile.
    for (const int width : {73, 8203}) {
        cv::Mat textured(height, width, CV_8UC3, cv::Scalar(41, 51, 32));
        const cv::Mat flat(height, width, CV_8UC3, cv::Scalar(158, 104, 73));
        for (const int row : {0, 158, 160, 317, 642, 1281, height - 1})
            textured.row(row).setTo(cv::Scalar(197, 226, 173));
        HImage output{};
        if (cv::imwrite(stripesPath.string(), textured) && cv::imwrite(flatPath.string(), flat)) {
            const auto path = flatPath.string();
            const json files = json::array({path, path, stripesPath.string(), path, path, path});
            ok = M_Fusion(files.dump().c_str(), &output) == 0 && output.pData
                && output.rows == height && output.cols == width && output.channels == 3
                && output.depth == 8 && output.stride == width * 3;
        }
        else ok = false;
        if (ok) {
            const cv::Mat actual(height, width, CV_8UC3, output.pData, output.stride);
            for (int row = 0; row < height; ++row) {
                const auto* pixels = actual.ptr<cv::Vec3b>(row);
                if (width == 73) reference[row] = pixels[0];
                if (!std::all_of(pixels, pixels + width, [&](const cv::Vec3b& pixel) { return pixel == reference[row]; })) {
                    std::cerr << "M_Fusion confidence-band mismatch at row " << row << std::endl;
                    ok = false;
                    break;
                }
            }
        }
        M_FreeHImageData(output.pData);
        if (!ok) break;
    }
    std::error_code cleanupError;
    fs::remove(stripesPath, cleanupError);
    fs::remove(flatPath, cleanupError);
    fs::remove(directory, cleanupError);
    return ok;
}

bool smokeStitchImagesReturnsOwnedHImage()
{
    namespace fs = std::filesystem;

    fs::path imageDir = fs::temp_directory_path() / "colorvision_native_stitch_smoke";
    fs::create_directories(imageDir);
    fs::path imagePath1 = imageDir / "stitch_input_1.png";
    fs::path imagePath2 = imageDir / "stitch_input_2.png";

    cv::Mat image1(8, 8, CV_8UC3, cv::Scalar(10, 20, 30));
    cv::Mat image2(8, 8, CV_8UC3, cv::Scalar(90, 100, 110));
    if (!cv::imwrite(imagePath1.string(), image1) || !cv::imwrite(imagePath2.string(), image2)) {
        fs::remove_all(imageDir);
        return false;
    }

    json config;
    config["ImageFiles"] = json::array({ imagePath1.string(), imagePath2.string() });

    HImage outImage{};
    const int ret = M_StitchImages(config.dump().c_str(), &outImage);
    const bool ok = ret == 0
        && outImage.pData != nullptr
        && outImage.rows == image2.rows
        && outImage.cols == image2.cols
        && outImage.channels == image2.channels()
        && outImage.depth == 8
        && outImage.stride >= image2.cols * image2.channels();

    M_FreeHImageData(outImage.pData);
    fs::remove_all(imageDir);
    return ok;
}

bool smokeHImageExportsClearOutputOnFailure()
{
    HImage fusionOut{};
    fusionOut.rows = 123;
    fusionOut.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int fusionRet = M_Fusion("{", &fusionOut);

    HImage stitchOut{};
    stitchOut.rows = 456;
    stitchOut.pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    const int stitchRet = M_StitchImages("{", &stitchOut);

    return fusionRet < 0
        && fusionOut.pData == nullptr
        && fusionOut.rows == 0
        && stitchRet < 0
        && stitchOut.pData == nullptr
        && stitchOut.rows == 0;
}

using CudaFusionBatchFn = int(__cdecl*)(const char*, HImage*, int, int*);

bool smokeCudaFusionBatchClearsOutputsOnFailure()
{
    std::cout << "CUDA fusion batch failure-clear smoke..." << std::endl;

    HMODULE module = LoadLibraryW(L"opencv_cuda.dll");
    if (module == nullptr) {
        std::cout << "  skipped: opencv_cuda.dll is not available" << std::endl;
        return true;
    }

    auto fn = reinterpret_cast<CudaFusionBatchFn>(GetProcAddress(module, "CM_Fusion_Batch"));
    if (fn == nullptr) {
        FreeLibrary(module);
        return false;
    }

    HImage outImages[2]{};
    outImages[0].rows = 123;
    outImages[0].cols = 456;
    outImages[0].stride = 789;
    outImages[0].pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(1));
    outImages[1].rows = 321;
    outImages[1].cols = 654;
    outImages[1].stride = 987;
    outImages[1].pData = reinterpret_cast<unsigned char*>(static_cast<uintptr_t>(2));
    int outCount = 42;

    const int ret = fn(nullptr, outImages, 2, &outCount);
    FreeLibrary(module);

    return ret == -1
        && outCount == 0
        && outImages[0].pData == nullptr
        && outImages[0].rows == 0
        && outImages[0].cols == 0
        && outImages[0].stride == 0
        && outImages[1].pData == nullptr
        && outImages[1].rows == 0
        && outImages[1].cols == 0
        && outImages[1].stride == 0;
}

// Test 1: Use fixed threshold
void testFixedThreshold(cv::Mat testImg)
{
    std::cout << "\n=== Test 1: Fixed Threshold (Threshold=100) ===" << std::endl;

    // Create test image
//    cv::Mat testImg = createTestImage(640, 480, 200, 150);
    HImage himg = createHImageFromMat(testImg);

    // Set ROI to empty (use entire image)
    RoiRect roi = {0, 0, 0, 0};

    // Create config JSON (fixed threshold=100)
    json config;
    config["Threshold"] = 100;
    config["UseRotatedRect"] = false;
    std::string configStr = config.dump();

    // Call function
    char* result = nullptr;
    int ret = M_FindLuminousArea(himg, roi, configStr.c_str(), &result);

    if (ret > 0 && result != nullptr) {
        std::cout << "Success! Return value: " << ret << std::endl;
        std::cout << "Result JSON: " << result << std::endl;

        // Parse result
        json resultJson = json::parse(result);
        if (resultJson.contains("X") && resultJson.contains("Y") && 
            resultJson.contains("Width") && resultJson.contains("Height")) {
            std::cout << "Luminous area: X=" << resultJson["X"] 
                      << ", Y=" << resultJson["Y"]
                      << ", Width=" << resultJson["Width"]
                      << ", Height=" << resultJson["Height"] << std::endl;
        }

        FreeResult(result);
    } else {
        std::cout << "Failed! Error code: " << ret << std::endl;
    }
}

// Test 2: Use auto threshold (OTSU method, Threshold=-1)
void testAutoThresholdExplicit(cv::Mat testImg)
{
    std::cout << "\n=== Test 2: Auto Threshold (Threshold=-1, OTSU) ===" << std::endl;

    // Create test image
//    cv::Mat testImg = createTestImage(640, 480, 200, 150);
    HImage himg = createHImageFromMat(testImg);

    // Set ROI to empty (use entire image)
    RoiRect roi = {0, 0, 0, 0};

    // Create config JSON (set Threshold=-1 to enable auto threshold)
    json config;
    config["Threshold"] = -1;
    config["UseRotatedRect"] = false;
    std::string configStr = config.dump();

    // Call function
    char* result = nullptr;
    int ret = M_FindLuminousArea(himg, roi, configStr.c_str(), &result);

    if (ret > 0 && result != nullptr) {
        std::cout << "Success! Return value: " << ret << std::endl;
        std::cout << "Result JSON: " << result << std::endl;

        // Parse result
        json resultJson = json::parse(result);
        if (resultJson.contains("X") && resultJson.contains("Y") && 
            resultJson.contains("Width") && resultJson.contains("Height")) {
            std::cout << "Luminous area: X=" << resultJson["X"] 
                      << ", Y=" << resultJson["Y"]
                      << ", Width=" << resultJson["Width"]
                      << ", Height=" << resultJson["Height"] << std::endl;
        }

        FreeResult(result);
    } else {
        std::cout << "Failed! Error code: " << ret << std::endl;
    }
}

// Test 3: Omit Threshold parameter (default use auto threshold)
void testAutoThresholdOmitted()
{
    std::cout << "\n=== Test 3: Auto Threshold (Omit Threshold parameter) ===" << std::endl;

    // Create test image
    cv::Mat testImg = createTestImage(640, 480, 200, 150);
    HImage himg = createHImageFromMat(testImg);

    // Set ROI to empty (use entire image)
    RoiRect roi = {0, 0, 0, 0};

    // Create config JSON (does not contain Threshold parameter)
    json config;
    config["UseRotatedRect"] = false;
    std::string configStr = config.dump();

    // Call function
    char* result = nullptr;
    int ret = M_FindLuminousArea(himg, roi, configStr.c_str(), &result);

    if (ret > 0 && result != nullptr) {
        std::cout << "Success! Return value: " << ret << std::endl;
        std::cout << "Result JSON: " << result << std::endl;

        // Parse result
        json resultJson = json::parse(result);
        if (resultJson.contains("X") && resultJson.contains("Y") && 
            resultJson.contains("Width") && resultJson.contains("Height")) {
            std::cout << "Luminous area: X=" << resultJson["X"] 
                      << ", Y=" << resultJson["Y"]
                      << ", Width=" << resultJson["Width"]
                      << ", Height=" << resultJson["Height"] << std::endl;
        }

        FreeResult(result);
    } else {
        std::cout << "Failed! Error code: " << ret << std::endl;
    }
}

// Test 4: Use rotated rect mode + auto threshold
void testRotatedRectWithAutoThreshold()
{
    std::cout << "\n=== Test 4: Rotated Rect + Auto Threshold ===" << std::endl;

    // Create test image
    cv::Mat testImg = createTestImage(640, 480, 200, 150);
    HImage himg = createHImageFromMat(testImg);

    // Set ROI to empty (use entire image)
    RoiRect roi = {0, 0, 0, 0};

    // Create config JSON
    json config;
    config["Threshold"] = -1;
    config["UseRotatedRect"] = true;
    std::string configStr = config.dump();

    // Call function
    char* result = nullptr;
    int ret = M_FindLuminousArea(himg, roi, configStr.c_str(), &result);

    if (ret > 0 && result != nullptr) {
        std::cout << "Success! Return value: " << ret << std::endl;
        std::cout << "Result JSON: " << result << std::endl;

        // Parse result
        json resultJson = json::parse(result);
        if (resultJson.contains("Corners")) {
            std::cout << "Rotated rect corners: " << resultJson["Corners"] << std::endl;
        }

        FreeResult(result);
    } else {
        std::cout << "Failed! Error code: " << ret << std::endl;
    }
}

// Test 5: Use ROI + auto threshold
void testWithROIAndAutoThreshold()
{
    std::cout << "\n=== Test 5: ROI + Auto Threshold ===" << std::endl;

    // Create test image
    cv::Mat testImg = createTestImage(640, 480, 200, 150);
    HImage himg = createHImageFromMat(testImg);

    // Set ROI (only process center area)
    RoiRect roi = {100, 100, 440, 280};

    // Create config JSON (omit Threshold)
    json config;
    config["UseRotatedRect"] = false;
    std::string configStr = config.dump();

    // Call function
    char* result = nullptr;
    int ret = M_FindLuminousArea(himg, roi, configStr.c_str(), &result);

    if (ret > 0 && result != nullptr) {
        std::cout << "Success! Return value: " << ret << std::endl;
        std::cout << "Result JSON: " << result << std::endl;

        // Parse result
        json resultJson = json::parse(result);
        if (resultJson.contains("X") && resultJson.contains("Y") && 
            resultJson.contains("Width") && resultJson.contains("Height")) {
            std::cout << "Luminous area (relative to ROI): X=" << resultJson["X"] 
                      << ", Y=" << resultJson["Y"]
                      << ", Width=" << resultJson["Width"]
                      << ", Height=" << resultJson["Height"] << std::endl;
        }
    } else {
        std::cout << "Failed! Error code: " << ret << std::endl;
    }
}

// Test 6: Test from real image file
void testWithRealImage(const std::string& imagePath)
{
    std::cout << "\n=== Test 6: Test from real image file ===" << std::endl;
    std::cout << "Image path: " << imagePath << std::endl;

    // Read image
    cv::Mat image = cv::imread(imagePath, cv::IMREAD_UNCHANGED);

    if (image.empty()) {
        std::cout << "Warning: Cannot read image file, skipping this test" << std::endl;
        std::cout << "You can provide a valid image path to test real images" << std::endl;
        return;
    }

    std::cout << "Image size: " << image.cols << "x" << image.rows 
              << ", Channels: " << image.channels() 
              << ", Depth: " << image.depth() << std::endl;

    HImage himg = createHImageFromMat(image);
    RoiRect roi = {0, 0, 0, 0};

    // Test fixed threshold
    std::cout << "\n--- Fixed Threshold (Threshold=100) ---" << std::endl;
    json config1;
    config1["Threshold"] = 100;
    config1["UseRotatedRect"] = false;
    std::string configStr1 = config1.dump();

    char* result1 = nullptr;
    int ret1 = M_FindLuminousArea(himg, roi, configStr1.c_str(), &result1);
    if (ret1 > 0 && result1 != nullptr) {
        std::cout << "Result: " << result1 << std::endl;
        FreeResult(result1);
    }

    // Test auto threshold
    std::cout << "\n--- Auto Threshold (OTSU) ---" << std::endl;
    json config2;
    config2["UseRotatedRect"] = false;
    std::string configStr2 = config2.dump();

    char* result2 = nullptr;
    int ret2 = M_FindLuminousArea(himg, roi, configStr2.c_str(), &result2);
    if (ret2 > 0 && result2 != nullptr) {
        std::cout << "Result: " << result2 << std::endl;
        FreeResult(result2);
    }
}

bool RunSfrAnalysisTests();

bool RunBmwLocalizationTests();

struct NativeTestCommand
{
    const char* name;
    int minimumArgc;
    int maximumArgc;
    const char* arguments;
};

static constexpr NativeTestCommand nativeTestCommands[] = {
    { "--help", 2, 2, "" },
    { "--image-helpers-only", 2, 2, "" },
    { "--bmw-only", 2, 2, "" },
    { "--sfr-only", 2, 2, "" },
    { "--grid-distortion-v2", 2, 2, "" },
    { "--surface-defect-equivalence", 2, 2, "" },
    { "--surface-defect-benchmark", 2, 2, "" },
    { "--cuda-fusion-benchmark", 7, 9, "<dll> <width> <height> <images> <warm-iterations> [prewarm] [function]" },
    { "--cuda-fusion-compare", 7, 8, "<reference-dll> <candidate-dll> <width> <height> <images> [channels]" },
    { "--cuda-fusion-ab-benchmark", 8, 8, "<reference-dll> <candidate-dll> <width> <height> <images> <iterations>" },
    { "--cuda-fusion-verify", 3, 3, "<candidate-dll>" },
    { "--calibration-smoke", 2, 2, "" },
    { "--calibration-cache-small-budget", 2, 2, "" },
    { "--calibration-real-data", 3, 3, "<test-root>" },
    { "--p2-only", 2, 2, "" },
    { "--native-log", 2, 2, "" },
    { "--pseudo-color", 2, 2, "" },
    { "--luminous-v2-only", 2, 2, "" },
    { "--find-cross-only", 2, 2, "" },
    { "--find-cross-cvraw", 3, 13, "<file.cvraw> [x y width height [expectedCenterX expectedCenterY expectedRotation centerTolerance rotationTolerance minConfidence]]" },
    { "--luminous-v2-cvraw", 3, 3, "<file.cvraw>" },
    { "--luminous-v2-cvraw-reject", 3, 3, "<file.cvraw>" },
    { "--distortion-p9-only", 2, 2, "" },
};

static void printNativeTestUsage(std::ostream& output)
{
    output << "Usage: opencv_helper_test.exe [image-path]" << std::endl
        << "       opencv_helper_test.exe <mode> [mode arguments]" << std::endl
        << "No arguments, or one image path, runs the default smoke suite." << std::endl
        << "Modes:" << std::endl;
    for (const NativeTestCommand& command : nativeTestCommands) {
        output << "  " << command.name;
        if (command.arguments[0] != '\0') {
            output << " " << command.arguments;
        }
        output << std::endl;
    }
}

int main(int argc, char* argv[])
{
    // Reject malformed invocations before any suite, image read, or device probe.
    // Otherwise a mistyped focused mode can silently run the default suite and pass.
    if (argc > 1) {
        const std::string requested = argv[1];
        if (requested.rfind("--", 0) == 0) {
            const NativeTestCommand* selected = nullptr;
            for (const NativeTestCommand& command : nativeTestCommands) {
                if (requested == command.name) {
                    selected = &command;
                    break;
                }
            }
            const bool validFindCrossCount = requested != "--find-cross-cvraw"
                || argc == 3 || argc == 7 || argc == 13;
            if (selected == nullptr || argc < selected->minimumArgc
                || argc > selected->maximumArgc || !validFindCrossCount) {
                std::cerr << (selected == nullptr ? "Unknown mode: " : "Invalid argument count for mode: ")
                    << requested << std::endl;
                printNativeTestUsage(std::cerr);
                return 2;
            }
            if (requested == "--help") {
                printNativeTestUsage(std::cout);
                return 0;
            }
        }
        else if (argc != 2) {
            std::cerr << "The default suite accepts at most one image path." << std::endl;
            printNativeTestUsage(std::cerr);
            return 2;
        }
    }
    if (argc == 2 && std::string(argv[1]) == "--image-helpers-only") {
        const bool passed = smokeHImageHelpersValidateLayoutAndOwnership()
            && smokeConvertImageHandlesStrideAndOwnedBuffer()
            && smokeConvertImageClearsOutputsOnFailure()
            && smokeFindLightBeadsKeepsDarkCandidateCoordinates()
            && smokeDetectKeyRegionsKeepsOrderAndCoordinates()
            && smokeLegacyLuminousLargeMasksKeepGeometry()
            && smokeDrawPoiImageInvalidArgsClearOutput()
            && smokeDrawPoiImageWritesOwnedPackedOutput()
            && smokeCalArtculationLaplacianMatchesFullFrameReduction()
            && smokeCalArtculationTenengradMatchesFullFrameReduction()
            && smokeCalArtculationSquaredGradientMatchesOpenCv()
            && smokeCalArtculationGray32FloatDoesNotMutateSource()
            && smokeCalArtculationGray32FloatKeepsRoiAndNaNs()
            && smokeFusionReturnsOwnedHImage()
            && smokeFusionKeepsFocusAcrossBands()
            && smokeFusionKeepsConfidenceAcrossBands()
            && smokeRemoveMoireMatchesSeparateWorkBuffers();
        std::cout << "Image helper focused tests: " << (passed ? "PASS" : "FAIL") << std::endl;
        return passed ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--bmw-only") return RunBmwLocalizationTests() ? 0 : 1;
    if (argc == 2 && std::string(argv[1]) == "--sfr-only") {
        const bool diagnostics = RunSfrAnalysisTests();
        const bool legacy = smokeSfrOutputsClearOnFailure() && smokeSfrCalculatesSyntheticSlantedEdge()
            && smokeSfrMatchesSfrmat5MonoFixture() && smokeSfrMatchesSfrmat5ColorFixture() && smokeSfrBmw4In1SyntheticTarget();
        std::cout << "SFR legacy compatibility: " << (legacy ? "PASS" : "FAIL") << std::endl;
        return diagnostics && legacy ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--grid-distortion-v2") {
        return RunGridDistortionV2Tests() ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--surface-defect-equivalence") {
        return runSurfaceDefectEquivalenceTests() ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--surface-defect-benchmark") {
        return runSurfaceDefectBenchmarkMode() ? 0 : 1;
    }
    if (argc >= 2 && std::string(argv[1]).rfind("--cuda-fusion-", 0) == 0) {
        return RunCudaFusionCommand(argc, argv);
    }
    if (argc == 2 && std::string(argv[1]) == "--calibration-smoke") {
        return RunCalibrationApiSmokeTests() ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--calibration-cache-small-budget") {
        return RunCalibrationCacheSmallBudgetTests() ? 0 : 1;
    }
    if (argc == 3 && std::string(argv[1]) == "--calibration-real-data") {
        return RunCalibrationRealDataTests(std::filesystem::u8path(argv[2])) ? 0 : 1;
    }

    if (argc == 2 && std::string(argv[1]) == "--p2-only") {
        return (RunP2AlgorithmTests() && smokeGhostAutomaticHistogramsMatchAcrossThreads()) ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--native-log") {
        return RunNativeLoggingTests() ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--pseudo-color") {
        return RunPseudoColorTests() ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--luminous-v2-only") {
        return RunLuminousAreaV2SyntheticTests() ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--find-cross-only") {
        return RunFindCrossLocalSyntheticTests() ? 0 : 1;
    }
    if (argc >= 2 && std::string(argv[1]) == "--find-cross-cvraw") {
        return RunFindCrossLocalCvRawCommand(argc, argv);
    }
    if (argc == 3 && std::string(argv[1]) == "--luminous-v2-cvraw") {
        return RunLuminousAreaV2CvRaw(std::filesystem::u8path(argv[2]), true) ? 0 : 1;
    }
    if (argc == 3 && std::string(argv[1]) == "--luminous-v2-cvraw-reject") {
        return RunLuminousAreaV2CvRaw(std::filesystem::u8path(argv[2]), false) ? 0 : 1;
    }
    if (argc == 2 && std::string(argv[1]) == "--distortion-p9-only") {
        const bool passed = smokeDistortionP9SyntheticTarget()
            && smokeDistortionP9RecoversUnevenBrightGrid()
            && smokeDistortionP9ReportsMissingPoint()
            && smokeDistortionP9ReportsExtraCandidateWarning()
            && smokeDistortionP9KeepsForegroundLabelOrder()
            && smokeDistortionP9DesktopFixtureIfPresent();
        std::cout << "DistortionP9 focused tests: " << (passed ? "PASS" : "FAIL") << std::endl;
        return passed ? 0 : 1;
    }

    std::cout << "========================================" << std::endl;
    std::cout << "M_FindLuminousArea smoke test" << std::endl;
    std::cout << "========================================" << std::endl;

    if (!RunCalibrationApiSmokeTests()) {
        std::cerr << "Calibration API smoke test failed" << std::endl;
        return 1;
    }

    if (!smokeHImageHelpersValidateLayoutAndOwnership()) {
        std::cerr << "HImage helper validation test failed" << std::endl;
        return 1;
    }

    if (!smokeFindLuminousArea()) {
        std::cerr << "Smoke test failed" << std::endl;
        return 1;
    }

    if (!RunLuminousAreaV2SyntheticTests()) {
        std::cerr << "M_FindLuminousAreaV2 synthetic regression failed" << std::endl;
        return 1;
    }

    if (!RunFindCrossLocalSyntheticTests()) {
        std::cerr << "M_FindCrossLocal synthetic regression failed" << std::endl;
        return 1;
    }

    if (!smokeInvalidJsonDoesNotThrow()) {
        std::cerr << "Invalid JSON guard test failed" << std::endl;
        return 1;
    }

    if (!smokeFreeResultAcceptsNull()) {
        std::cerr << "FreeResult(nullptr) test failed" << std::endl;
        return 1;
    }

    if (!smokeCalArtculationInvalidImageDoesNotThrow()) {
        std::cerr << "M_CalArtculation invalid image guard test failed" << std::endl;
        return 1;
    }

    if (!smokeCalArtculationUsesRawPixelScale()) {
        std::cerr << "M_CalArtculation raw pixel scale test failed" << std::endl;
        return 1;
    }

    if (!smokeCalArtculationLaplacianMatchesFullFrameReduction()) {
        std::cerr << "M_CalArtculation Laplacian reduction test failed" << std::endl;
        return 1;
    }

    if (!smokeCalArtculationTenengradMatchesFullFrameReduction()) {
        std::cerr << "M_CalArtculation Tenengrad reduction test failed" << std::endl;
        return 1;
    }

    if (!smokeCalArtculationSquaredGradientMatchesOpenCv()) {
        std::cerr << "M_CalArtculation squared gradient test failed" << std::endl;
        return 1;
    }

    if (!smokeCalArtculationGray32FloatDoesNotMutateSource() || !smokeCalArtculationGray32FloatKeepsRoiAndNaNs()) {
        std::cerr << "M_CalArtculation Gray32Float ROI or source mutation test failed" << std::endl;
        return 1;
    }

    if (!smokeGetMinMaxClearsOutputsOnFailure()) {
        std::cerr << "M_GetMinMax failure-clear test failed" << std::endl;
        return 1;
    }

    if (!smokeSfrOutputsClearOnFailure()) {
        std::cerr << "M_CalSFR failure-clear test failed" << std::endl;
        return 1;
    }

    if (!smokeSfrCalculatesSyntheticSlantedEdge()) {
        std::cerr << "M_CalSFR synthetic slanted-edge test failed" << std::endl;
        return 1;
    }

    if (!smokeSfrMatchesSfrmat5MonoFixture()) {
        std::cerr << "M_CalSFR sfrmat5 fixture regression test failed" << std::endl;
        return 1;
    }

    if (!smokeSfrMatchesSfrmat5ColorFixture()) {
        std::cerr << "M_CalSFRMultiChannel sfrmat5 color fixture regression test failed" << std::endl;
        return 1;
    }

    if (!smokeSfrBmw4In1SyntheticTarget()) {
        std::cerr << "M_CalSFRBmw4In1 synthetic BMW target test failed" << std::endl;
        return 1;
    }

    if (!smokeDistortionP9SyntheticTarget()) {
        std::cerr << "M_CalDistortionP9 synthetic point9 test failed" << std::endl;
        return 1;
    }

    if (!smokeDistortionP9RecoversUnevenBrightGrid()) {
        std::cerr << "M_CalDistortionP9 uneven-brightness recovery test failed" << std::endl;
        return 1;
    }

    if (!smokeDistortionP9ReportsMissingPoint()) {
        std::cerr << "M_CalDistortionP9 missing-point diagnostic test failed" << std::endl;
        return 1;
    }

    if (!smokeDistortionP9ReportsExtraCandidateWarning()) {
        std::cerr << "M_CalDistortionP9 extra-candidate warning test failed" << std::endl;
        return 1;
    }

    if (!smokeDistortionP9KeepsForegroundLabelOrder()) {
        std::cerr << "M_CalDistortionP9 foreground labeling test failed" << std::endl;
        return 1;
    }

    if (!smokeDistortionP9DesktopFixtureIfPresent()) {
        std::cerr << "M_CalDistortionP9 desktop fixture test failed" << std::endl;
        return 1;
    }

    if (!smokeSurfaceDefectDetectsSyntheticBrightAndDark()) {
        std::cerr << "M_DetectSurfaceDefects synthetic bright/dark test failed" << std::endl;
        return 1;
    }

    if (!smokeConvertImageHandlesStrideAndOwnedBuffer()) {
        std::cerr << "M_ConvertImage stride/ownership test failed" << std::endl;
        return 1;
    }

    if (!smokeConvertImageClearsOutputsOnFailure()) {
        std::cerr << "M_ConvertImage failure-clear test failed" << std::endl;
        return 1;
    }

    if (!smokeRemoveMoireMatchesSeparateWorkBuffers()) {
        std::cerr << "M_RemoveMoire output or ownership test failed" << std::endl;
        return 1;
    }

    if (!smokeFindLightBeadsKeepsDarkCandidateCoordinates()) {
        std::cerr << "M_FindLightBeads dark candidate coordinates test failed" << std::endl;
        return 1;
    }

    if (!smokeDetectKeyRegionsKeepsOrderAndCoordinates()) {
        std::cerr << "M_DetectKeyRegions ordered coordinates test failed" << std::endl;
        return 1;
    }

    if (!smokeLegacyLuminousLargeMasksKeepGeometry()) {
        std::cerr << "M_FindLuminousArea large mask geometry test failed" << std::endl;
        return 1;
    }

    if (!smokeDrawPoiImageInvalidArgsClearOutput()) {
        std::cerr << "M_DrawPoiImage invalid-args clear test failed" << std::endl;
        return 1;
    }

    if (!smokeDrawPoiImageWritesOwnedPackedOutput()) {
        std::cerr << "M_DrawPoiImage owned packed output test failed" << std::endl;
        return 1;
    }

    if (!smokeChannelExportsInvalidArgsClearOutput()) {
        std::cerr << "Channel export invalid-args clear test failed" << std::endl;
        return 1;
    }

    if (!smokeGammaInvalidArgsClearOutput()) {
        std::cerr << "Gamma invalid-args clear test failed" << std::endl;
        return 1;
    }

    if (!smokeAutoAdjustExportsNormalizeInputFormats()) {
        std::cerr << "Auto-adjust export format normalization test failed" << std::endl;
        return 1;
    }

    if (!smokeFusionReturnsOwnedHImage()) {
        std::cerr << "M_Fusion ownership test failed" << std::endl;
        return 1;
    }

    if (!smokeFusionKeepsFocusAcrossBands() || !smokeFusionKeepsConfidenceAcrossBands()) {
        std::cerr << "M_Fusion band test failed" << std::endl;
        return 1;
    }

    if (!smokeStitchImagesReturnsOwnedHImage()) {
        std::cerr << "M_StitchImages ownership test failed" << std::endl;
        return 1;
    }

    if (!smokeHImageExportsClearOutputOnFailure()) {
        std::cerr << "HImage export failure-clear test failed" << std::endl;
        return 1;
    }

    if (!smokeCudaFusionBatchClearsOutputsOnFailure()) {
        std::cerr << "CUDA fusion batch failure-clear test failed" << std::endl;
        return 1;
    }

    if (!RunP2AlgorithmTests() || !smokeGhostAutomaticHistogramsMatchAcrossThreads()) {
        std::cerr << "P2 native algorithm regression tests failed" << std::endl;
        return 1;
    }

    if (!RunNativeLoggingTests()) {
        std::cerr << "Native logging tests failed" << std::endl;
        return 1;
    }

    if (!RunPseudoColorTests()) {
        std::cerr << "Pseudo-color regression tests failed" << std::endl;
        return 1;
    }

    cv::Mat image = createTestImage(640, 480, 200, 150);
    testFixedThreshold(image);
    testAutoThresholdExplicit(image);
    testAutoThresholdOmitted();
    testRotatedRectWithAutoThreshold();
    testWithROIAndAutoThreshold();

    if (argc > 1) {
        testWithRealImage(argv[1]);
    }

    std::cout << "\n========================================" << std::endl;
    std::cout << "All tests completed!" << std::endl;
    std::cout << "========================================" << std::endl;

    return 0;
}

