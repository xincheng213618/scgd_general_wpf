#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <opencv2/opencv.hpp>
#include <opencv2/geometry.hpp>
#include <nlohmann/json.hpp>

#include "../../Native/include/opencv_media_export.h"

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <exception>
#include <functional>
#include <iostream>
#include <limits>
#include <string>
#include <utility>
#include <vector>

namespace {

using json = nlohmann::json;

HImage MakeImageView(cv::Mat& image)
{
    HImage view{};
    view.rows = image.rows;
    view.cols = image.cols;
    view.channels = image.channels();
    view.depth = CvDepthToHImageDepth(image.depth());
    view.stride = static_cast<int>(image.step);
    view.isDispose = false;
    view.pData = image.data;
    return view;
}

void Expect(bool condition, const std::string& message, bool& success)
{
    if (!condition) {
        std::cerr << "P2 test failure: " << message << std::endl;
        success = false;
    }
}

bool IsFiniteNumber(const json& value)
{
    return value.is_number() && std::isfinite(value.get<double>());
}

bool IsFinitePoint(const json& value)
{
    return value.is_object() && value.contains("x") && value.contains("y") &&
        IsFiniteNumber(value.at("x")) && IsFiniteNumber(value.at("y"));
}

double PointDistance(const json& point, const cv::Point2d& expected)
{
    return std::hypot(point.at("x").get<double>() - expected.x, point.at("y").get<double>() - expected.y);
}

template <typename Callable>
bool InvokeJsonExport(const char* name, Callable&& callable, json& output)
{
    char* rawResult = nullptr;
    const int returnValue = callable(&rawResult);
    if (returnValue <= 0 || rawResult == nullptr) {
        std::cerr << name << " returned " << returnValue << " without an owned JSON result." << std::endl;
        return false;
    }

    const size_t actualLength = std::strlen(rawResult) + 1;
    output = json::parse(rawResult, nullptr, false);
    const int freeResult = FreeResult(rawResult);
    if (returnValue != static_cast<int>(actualLength)) {
        std::cerr << name << " returned an incorrect JSON buffer length." << std::endl;
        return false;
    }
    if (freeResult != 0) {
        std::cerr << name << " result release failed." << std::endl;
        return false;
    }
    if (output.is_discarded() || !output.is_object()) {
        std::cerr << name << " returned invalid JSON." << std::endl;
        return false;
    }
    return true;
}

bool TestGhostExport()
{
    cv::Mat image = cv::Mat::zeros(192, 256, CV_8UC1);
    const cv::Point brightCenter(62, 96);
    const cv::Point extraBrightCenter(132, 48);
    const cv::Point ghostCenter(190, 100);
    cv::circle(image, brightCenter, 12, cv::Scalar(255), cv::FILLED, cv::LINE_8);
    cv::circle(image, extraBrightCenter, 10, cv::Scalar(245), cv::FILLED, cv::LINE_8);
    cv::circle(image, ghostCenter, 8, cv::Scalar(90), cv::FILLED, cv::LINE_8);

    const json config = {
        { "brightThresholdMode", "fixed" },
        { "ghostThresholdMode", "fixed" },
        { "brightThreshold", 0.75 },
        { "ghostThreshold", 0.20 },
        { "brightGridRows", 1 },
        { "brightGridCols", 1 },
        { "brightMinArea", 100 },
        { "brightMaxArea", 1000 },
        { "brightMinSize", 8 },
        { "brightMaxSize", 40 },
        { "ghostMinArea", 40 },
        { "ghostMaxArea", 500 },
        { "ghostMinSize", 5 },
        { "ghostMaxSize", 30 },
        { "brightOpenKernel", 1 },
        { "brightCloseKernel", 1 },
        { "ghostOpenKernel", 1 },
        { "ghostCloseKernel", 1 },
        { "sourceMaskPadding", 3 },
        { "minDistanceFromBright", 40.0 },
        { "minRelativeIntensity", 0.05 },
        { "maxCandidates", 8 }
    };
    const std::string configText = config.dump();
    HImage view = MakeImageView(image);

    json output;
    if (!InvokeJsonExport("M_DetectGhosts", [&](char** result) {
        return M_DetectGhosts(view, RoiRect{}, configText.c_str(), result);
    }, output)) {
        return false;
    }

    bool success = true;
    Expect(output.value("success", false), "Ghost detection did not succeed.", success);
    Expect(output.value("algorithm", std::string()) == "GhostDetection", "Ghost metadata is missing.", success);
    Expect(output.contains("brightSources") && output.at("brightSources").is_array() &&
        output.at("brightSources").size() == 1, "Expected exactly one bright source.", success);
    Expect(output.contains("candidates") && output.at("candidates").is_array() &&
        output.at("candidates").size() == 1,
        "Expected only the dim circle, not the extra bright source, to be a ghost candidate.", success);

    if (output.contains("brightSources") && !output.at("brightSources").empty()) {
        const json& source = output.at("brightSources").front();
        Expect(IsFinitePoint(source.value("center", json())), "Bright-source center is not finite.", success);
        if (IsFinitePoint(source.value("center", json()))) {
            Expect(PointDistance(source.at("center"), brightCenter) <= 1.5, "Bright-source center is inaccurate.", success);
        }
    }
    if (output.contains("candidates") && !output.at("candidates").empty()) {
        const json& candidate = output.at("candidates").front();
        Expect(IsFinitePoint(candidate.value("center", json())), "Ghost center is not finite.", success);
        if (IsFinitePoint(candidate.value("center", json()))) {
            Expect(PointDistance(candidate.at("center"), ghostCenter) <= 1.5, "Ghost center is inaccurate.", success);
        }
        Expect(candidate.value("area", 0) >= 150, "Ghost area is unexpectedly small.", success);
        Expect(candidate.value("meanIntensity", 0.0) > 0.30, "Ghost mean intensity was not measured.", success);
        Expect(candidate.value("peakIntensity", 0.0) >= candidate.value("meanIntensity", 0.0),
            "Ghost peak intensity is below its mean.", success);
        Expect(candidate.value("relativeIntensity", 0.0) > 0.20, "Ghost relative intensity is unexpectedly low.", success);
        Expect(IsFiniteNumber(candidate.value("severity", json())), "Ghost severity is not finite.", success);
    }
    return success;
}

bool TestEnhancedGhostExport()
{
    cv::Mat image(192, 256, CV_16UC1);
    for (int y = 0; y < image.rows; ++y) {
        std::uint16_t* row = image.ptr<std::uint16_t>(y);
        for (int x = 0; x < image.cols; ++x) {
            row[x] = static_cast<std::uint16_t>(5000 + x * 20 + y * 5);
        }
    }

    const cv::Point brightCenter(45, 96);
    const cv::Point ghostCenter(180, 96);
    const cv::Point directionalDecoy(45, 30);
    cv::circle(image, brightCenter, 11, cv::Scalar(60000), cv::FILLED, cv::LINE_AA);
    cv::circle(image, ghostCenter, 11, cv::Scalar(19000), cv::FILLED, cv::LINE_AA);
    cv::circle(image, directionalDecoy, 9, cv::Scalar(19000), cv::FILLED, cv::LINE_AA);

    const cv::Rect roi(7, 11, image.cols, image.rows);
    cv::Mat parent(image.rows + 30, image.cols + 38, CV_16UC3, cv::Scalar::all(65535));
    cv::Mat color = parent(cv::Rect(3, 5, image.cols + 22, image.rows + 18));
    cv::Mat colorRoi = color(roi);
    cv::cvtColor(image, colorRoi, cv::COLOR_GRAY2BGR);

    const json config = {
        { "brightThresholdMode", "fixed" },
        { "ghostThresholdMode", "fixed" },
        { "brightThreshold", 0.55 },
        { "ghostThreshold", 0.07 },
        { "brightMinArea", 80 },
        { "brightMaxArea", 1000 },
        { "brightMinSize", 7 },
        { "brightMaxSize", 40 },
        { "ghostMinArea", 30 },
        { "ghostMaxArea", 2000 },
        { "ghostMinSize", 4 },
        { "ghostMaxSize", 50 },
        { "brightOpenKernel", 1 },
        { "brightCloseKernel", 1 },
        { "ghostOpenKernel", 1 },
        { "ghostCloseKernel", 3 },
        { "sourceMaskPadding", 5 },
        { "minDistanceFromBright", 30.0 },
        { "normalizeExposure", true },
        { "exposureLowPercentile", 0.01 },
        { "exposureHighPercentile", 0.995 },
        { "backgroundKernel", 41 },
        { "multiScaleLevels", 3 },
        { "multiScaleFactor", 1.6 },
        { "multiScaleThresholdFactor", 0.85 },
        { "opticalCenter", { { "x", 128.0 + roi.x }, { "y", 96.0 + roi.y } } },
        { "useDirectionalConfidence", true },
        { "minDirectionConfidence", 0.75 },
        { "maxCandidates", 8 }
    };
    const std::string configText = config.dump();
    HImage view = MakeImageView(color);

    json output;
    if (!InvokeJsonExport("M_DetectGhosts enhanced", [&](char** result) {
        return M_DetectGhosts(view, RoiRect{roi.x, roi.y, roi.width, roi.height}, configText.c_str(), result);
    }, output)) {
        return false;
    }

    bool success = true;
    Expect(output.value("success", false), "Enhanced Ghost detection did not succeed.", success);
    Expect(output.at("roi") == json{{"x", roi.x}, {"y", roi.y}, {"width", roi.width}, {"height", roi.height}},
        "Enhanced Ghost did not retain the requested ROI.", success);
    Expect(output.value("exposureNormalized", false), "Exposure normalization was not applied.", success);
    Expect(output.value("backgroundModelUsed", false), "Background model was not applied.", success);
    Expect(output.value("analyzedScaleLevels", 0) == 3, "Ghost scale-level count is incorrect.", success);
    Expect(output.contains("candidates") && output.at("candidates").is_array() && output.at("candidates").size() == 1,
        "Directional filtering did not retain exactly the aligned ghost.", success);
    if (output.contains("candidates") && output.at("candidates").size() == 1) {
        const json& candidate = output.at("candidates").front();
        Expect(PointDistance(candidate.at("center"), ghostCenter + roi.tl()) <= 2.0, "Enhanced Ghost center is inaccurate.", success);
        Expect(PointDistance(candidate.at("centerInRoi"), ghostCenter) <= 2.0, "Enhanced Ghost ROI center is inaccurate.", success);
        Expect(candidate.value("directionConfidence", 0.0) > 0.95, "Aligned Ghost direction confidence is too low.", success);
        Expect(candidate.value("directionAngleDegrees", 180.0) < 5.0, "Aligned Ghost direction angle is too large.", success);
        Expect(candidate.value("scaleSupport", 0.0) >= 2.0 / 3.0, "Ghost is not supported across enough scales.", success);
        Expect(candidate.value("confidence", 0.0) > 0.50, "Enhanced Ghost confidence is unexpectedly low.", success);
    }
    return success;
}

bool TestRepeatedGhostScales()
{
    const RoiRect roi{7, 9, 113, 87};
    cv::Mat image = cv::Mat::zeros(111, 137, CV_16UC1);
    cv::Mat chart = image(cv::Rect(roi.x, roi.y, roi.width, roi.height));
    cv::circle(chart, {19, 42}, 6, cv::Scalar(60000), cv::FILLED, cv::LINE_8);
    cv::circle(chart, {70, 30}, 4, cv::Scalar(20000), cv::FILLED, cv::LINE_8);
    cv::circle(chart, {83, 65}, 4, cv::Scalar(9000), cv::FILLED, cv::LINE_8);

    const HImage view = MakeImageView(image);
    json config = {
        { "brightThresholdMode", "fixed" }, { "brightThreshold", 0.40 },
        { "ghostThresholdMode", "fixed" }, { "ghostThreshold", 0.04 },
        { "backgroundKernel", 15 }, { "multiScaleFactor", 1.001 },
        { "multiScaleThresholdFactor", 1.0 }, { "sourceMaskPadding", 3 }
    };
    const auto run = [&](json& output) {
        const std::string text = config.dump();
        return InvokeJsonExport("M_DetectGhosts repeated scales", [&](char** result) {
            return M_DetectGhosts(view, roi, text.c_str(), result);
        }, output);
    };

    json single;
    if (!run(single)) {
        return false;
    }
    // All eight levels round to the same 15 x 15 Gaussian kernel.
    config["multiScaleLevels"] = 8;
    json repeated;
    if (!run(repeated)) {
        return false;
    }
    bool success = true;
    Expect(single.value("success", false) && single.at("candidates").size() == 2,
        "The repeated-scale fixture must contain two ghosts.", success);
    Expect(single.value("analyzedScaleLevels", 0) == 1 && repeated.value("analyzedScaleLevels", 0) == 8,
        "Repeated filters must retain their original level count.", success);
    repeated["analyzedScaleLevels"] = 1;
    Expect(repeated == single, "Identical filters and thresholds changed the ghost result.", success);

    config["ghostThreshold"] = 0.19;
    config["multiScaleThresholdFactor"] = 0.8;
    json varyingThresholds;
    if (!run(varyingThresholds)) {
        return false;
    }
    const auto& candidates = varyingThresholds.at("candidates");
    Expect(varyingThresholds.value("success", false) && candidates.size() == 2
        && candidates[0].value("scaleSupport", 0.0) == 1.0 && candidates[1].value("scaleSupport", 0.0) == 0.5,
        "Shared filters must count each distinct threshold vote.", success);
    return success;
}

bool TestFixedGhostScalePredicates()
{
    const RoiRect roi{17, 13, 1163, 947};
    cv::Mat image(971, 1207, CV_16UC1, cv::Scalar(64700));
    cv::Mat chart = image(cv::Rect(roi.x, roi.y, roi.width, roi.height));
    for (int y = 0; y < chart.rows; ++y) {
        auto* row = chart.ptr<std::uint16_t>(y);
        for (int x = 0; x < chart.cols; ++x) {
            row[x] = static_cast<std::uint16_t>(2000 + (x * 19 + y * 31) % 32);
        }
    }
    cv::circle(chart, {23, 192}, 31, cv::Scalar(61500), cv::FILLED);
    cv::circle(chart, {450, 286}, 13, cv::Scalar(26400), cv::FILLED);
    cv::circle(chart, {790, 622}, 11, cv::Scalar(22400), cv::FILLED);

    const HImage view = MakeImageView(image);
    json config = {
        { "brightThresholdMode", "fixed" }, { "brightThreshold", 0.68 },
        { "brightMinArea", 700 }, { "ghostMinArea", 45 }, { "ghostMaxArea", 2600 },
        { "ghostOpenKernel", 3 }, { "ghostCloseKernel", 5 }, { "sourceMaskPadding", 20 },
        { "multiScaleLevels", 8 }, { "multiScaleFactor", 1.30 }
    };
    const auto run = [&](const json& options, json& output) {
        const std::string text = options.dump();
        return InvokeJsonExport("M_DetectGhosts fixed scale predicates", [&](char** result) {
            return M_DetectGhosts(view, roi, text.c_str(), result);
        }, output);
    };

    bool success = true;
    for (const double thresholdFactor : {1.0, 0.999}) {
        config["multiScaleThresholdFactor"] = thresholdFactor;
        json automatic;
        if (!run(config, automatic)) {
            return false;
        }
        Expect(automatic.value("success", false) && automatic.at("candidates").size() == 2,
            "Expected two ghosts in the large clipped-source fixture.", success);

        auto fixedConfig = config;
        fixedConfig["ghostThresholdMode"] = "fixed";
        fixedConfig["ghostThreshold"] = automatic.at("ghostThresholdUsed");
        json fixed;
        if (!run(fixedConfig, fixed)) {
            return false;
        }
        Expect(fixed == automatic, "Fixed scale predicates changed the complete ghost result.", success);
    }
    // A rejected source must report the same partial result after completing all eight responses.
    config["brightThreshold"] = 1.0;
    json noSources;
    if (!run(config, noSources)) {
        return false;
    }
    Expect(noSources.value("statusCode", std::string()) == "no_bright_sources"
        && noSources.value("analyzedScaleLevels", 0) == 8,
        "Automatic multiscale analysis lost its source rejection or scale count.", success);

    config["multiScaleLevels"] = 1;
    json singleScale;
    if (!run(config, singleScale)) {
        return false;
    }
    Expect(singleScale.value("analyzedScaleLevels", 0) == 1, "Expected one reference scale.", success);
    singleScale["analyzedScaleLevels"] = 8;
    Expect(noSources == singleScale, "Automatic multiscale analysis changed the source rejection result.", success);
    return success;
}

bool TestGhostScaleMembership()
{
    const RoiRect roi{17, 13, 1163, 947};
    cv::Mat image(971, 1207, CV_16UC1, cv::Scalar(0));
    cv::Mat chart = image(cv::Rect(roi.x, roi.y, roi.width, roi.height));
    // The two bands set the automatic cutoff to 0.2 and leave a dark corridor for the ghosts.
    chart.colRange(0, 500).setTo(cv::Scalar(13107));
    chart.colRange(chart.cols - 500, chart.cols).setTo(cv::Scalar(52428));
    cv::circle(chart, {93, 92}, 31, cv::Scalar(62000), cv::FILLED, cv::LINE_8);

    const HImage view = MakeImageView(image);
    json config = {
        { "brightThresholdMode", "fixed" }, { "brightThreshold", 0.88 },
        { "brightOpenKernel", 1 }, { "brightCloseKernel", 1 },
        { "ghostThresholdMode", "auto" }, { "ghostOpenKernel", 1 }, { "ghostCloseKernel", 1 },
        { "sourceMaskPadding", 20 }, { "multiScaleLevels", 8 }, { "multiScaleFactor", 1.30 }
    };
    const auto run = [&](double thresholdFactor, const cv::Point2d& center, double expectedSupport) {
        config["multiScaleThresholdFactor"] = thresholdFactor;
        const std::string text = config.dump();
        json output;
        if (!InvokeJsonExport("M_DetectGhosts scale membership", [&](char** result) {
            return M_DetectGhosts(view, roi, text.c_str(), result);
        }, output)) {
            return false;
        }

        bool success = true;
        Expect(output.value("success", false) && output.value("ghostThresholdUsed", -1.0) == 0.2,
            "Automatic ghost scale membership did not use the expected cutoff.", success);
        const auto& candidates = output.at("candidates");
        const auto match = std::find_if(candidates.begin(), candidates.end(), [&](const json& candidate) {
            return PointDistance(candidate.at("centerInRoi"), center) == 0.0;
        });
        Expect(match != candidates.end() && match->value("scaleSupport", -1.0) == expectedSupport,
            "Ghost scale membership did not preserve its foreground and support.", success);
        return success;
    };

    // This circle clears only the final threshold and contributes the highest of the eight bits.
    cv::circle(chart, {563, 341}, 40, cv::Scalar(3080), cv::FILLED, cv::LINE_8);
    const bool finalScale = run(0.8, {563, 341}, 1.0 / 8.0);

    // This spot clears the raw threshold and the two identical 5 x 5 masks.
    cv::circle(chart, {563, 341}, 40, cv::Scalar(0), cv::FILLED, cv::LINE_8);
    chart(cv::Rect(579, 573, 3, 2)).setTo(cv::Scalar(34078));
    return run(1.0, {580, 573.5}, 3.0 / 8.0) && finalScale;
}

bool TestKeyboardHaloExport()
{
    cv::Mat image = cv::Mat::zeros(160, 160, CV_8UC1);
    const cv::Rect keyRect(60, 60, 40, 40);
    const cv::Rect haloBounds(46, 46, 68, 68);
    image(haloBounds).setTo(cv::Scalar(50));
    image(keyRect).setTo(cv::Scalar(220));

    const json config = {
        { "keyRects", json::array({ {
            { "x", keyRect.x }, { "y", keyRect.y },
            { "width", keyRect.width }, { "height", keyRect.height }
        } }) },
        { "innerInsetRatio", 0.10 },
        { "haloGapRatio", 0.10 },
        { "haloWidthRatio", 0.25 },
        { "minimumValidPixels", 10 }
    };
    const std::string configText = config.dump();
    HImage view = MakeImageView(image);

    json output;
    if (!InvokeJsonExport("M_AnalyzeKeyboardHalo", [&](char** result) {
        return M_AnalyzeKeyboardHalo(view, RoiRect{}, configText.c_str(), result);
    }, output)) {
        return false;
    }

    bool success = true;
    Expect(output.value("success", false), "Keyboard halo measurement did not succeed.", success);
    Expect(output.value("keyRectSource", std::string()) == "config", "Explicit key rectangles were not used.", success);
    Expect(output.contains("keys") && output.at("keys").is_array() && output.at("keys").size() == 1,
        "Expected one key halo measurement.", success);
    if (output.contains("keys") && output.at("keys").size() == 1) {
        const json& key = output.at("keys").front();
        const double expectedKeyMean = 220.0 / 255.0;
        const double expectedHaloMean = 50.0 / 255.0;
        const double expectedRatio = 50.0 / 220.0;
        Expect(key.value("ratioValid", false), "Halo/key ratio is invalid.", success);
        Expect(std::abs(key.value("keyMean", -1.0) - expectedKeyMean) <= 0.01,
            "Key mean does not match the synthetic key.", success);
        Expect(std::abs(key.value("haloMean", -1.0) - expectedHaloMean) <= 0.01,
            "Halo mean does not match the synthetic ring.", success);
        Expect(std::abs(key.value("haloToKeyRatio", -1.0) - expectedRatio) <= 0.02,
            "Halo/key ratio is outside tolerance.", success);
    }

    const std::array<int, 5> supportedTypes = {
        CV_16UC1, CV_8UC3, CV_16UC3, CV_8UC4, CV_16UC4
    };
    for (const int type : supportedTypes) {
        cv::Mat typedImage = cv::Mat::zeros(160, 160, type);
        const bool is8Bit = typedImage.depth() == CV_8U;
        const double peak = is8Bit ? 255.0 : 65535.0;
        const double keyValue = is8Bit ? 220.0 : 220.0 * 257.0;
        const double haloValue = is8Bit ? 50.0 : 50.0 * 257.0;
        typedImage(haloBounds).setTo(cv::Scalar::all(haloValue));
        typedImage(keyRect).setTo(cv::Scalar::all(keyValue));
        typedImage(cv::Rect(65, 65, 1, 1)).setTo(cv::Scalar::all(0));
        typedImage(cv::Rect(66, 65, 1, 1)).setTo(cv::Scalar::all(peak));
        typedImage(cv::Rect(47, 47, 1, 1)).setTo(cv::Scalar::all(0));
        typedImage(cv::Rect(48, 47, 1, 1)).setTo(cv::Scalar::all(peak));

        const json typedConfig = {
            { "minimumValidPixels", 10 },
            { "keys", json::array({ {
                { "id", 7 }, { "name", "K7" },
                { "rect", {
                    { "x", keyRect.x }, { "y", keyRect.y },
                    { "width", keyRect.width }, { "height", keyRect.height }
                } },
                { "keyInsetPixels", 4 },
                { "haloGapPixels", 4 },
                { "haloWidthPixels", 10 },
                { "keyValidMin", 0.50 },
                { "haloValidMin", 0.10 }
            } }) }
        };
        const std::string typedConfigText = typedConfig.dump();
        HImage typedView = MakeImageView(typedImage);
        json typedOutput;
        if (!InvokeJsonExport("M_AnalyzeKeyboardHalo typed", [&](char** result) {
            return M_AnalyzeKeyboardHalo(typedView, RoiRect{}, typedConfigText.c_str(), result);
        }, typedOutput)) {
            return false;
        }
        Expect(typedOutput.value("success", false), "A supported 8/16-bit keyboard image failed.", success);
        if (typedOutput.contains("keys") && typedOutput.at("keys").size() == 1) {
            const json& typedKey = typedOutput.at("keys").front();
            Expect(typedKey.value("id", 0) == 7 && typedKey.value("name", std::string()) == "K7",
                "Per-key identity was not preserved.", success);
            Expect(typedKey.value("keyValid", false) && typedKey.value("haloValid", false),
                "Per-key validity is incorrect for a supported image type.", success);
            const int keyPixels = 32 * 32;
            const int haloPixels = 68 * 68 - 48 * 48;
            const double expectedKeyMean = ((keyPixels - 2) * keyValue + peak) / ((keyPixels - 1) * peak);
            const double expectedHaloMean = ((haloPixels - 2) * haloValue + peak) / ((haloPixels - 1) * peak);
            Expect(typedKey.value("keyPixelCount", -1) == keyPixels &&
                typedKey.value("keyValidPixelCount", -1) == keyPixels - 1,
                "The key threshold should exclude zero and retain the saturated pixel.", success);
            Expect(typedKey.value("haloPixelCount", -1) == haloPixels &&
                typedKey.value("haloValidPixelCount", -1) == haloPixels - 1,
                "The halo threshold should exclude zero and retain the saturated pixel.", success);
            Expect(std::abs(typedKey.value("keyMean", -1.0) - expectedKeyMean) <= 1e-12,
                "Normalized key mean differs from the included samples.", success);
            Expect(std::abs(typedKey.value("haloMean", -1.0) - expectedHaloMean) <= 1e-12,
                "Normalized halo mean differs from the included samples.", success);
        }
    }

    json standaloneConfig = config;
    standaloneConfig.erase("keyRects");
    standaloneConfig["keys"] = json::array({
        {
            { "name", "key-only" }, { "rect", {
                { "x", keyRect.x }, { "y", keyRect.y },
                { "width", keyRect.width }, { "height", keyRect.height }
            } }, { "calculateHalo", false }
        },
        {
            { "name", "halo-only" }, { "rect", {
                { "x", keyRect.x }, { "y", keyRect.y },
                { "width", keyRect.width }, { "height", keyRect.height }
            } }, { "calculateKey", false }
        }
    });
    const std::string standaloneConfigText = standaloneConfig.dump();
    json standaloneOutput;
    if (!InvokeJsonExport("M_AnalyzeKeyboardHalo standalone", [&](char** result) {
        return M_AnalyzeKeyboardHalo(view, RoiRect{}, standaloneConfigText.c_str(), result);
    }, standaloneOutput)) {
        return false;
    }
    Expect(standaloneOutput.value("success", false), "Standalone key/halo calculation failed.", success);
    if (standaloneOutput.contains("keys") && standaloneOutput.at("keys").size() == 2) {
        const json& keyOnly = standaloneOutput.at("keys").at(0);
        const json& haloOnly = standaloneOutput.at("keys").at(1);
        Expect(keyOnly.value("keyValid", false) && !keyOnly.value("haloValid", true),
            "Key-only result validity is incorrect.", success);
        Expect(!haloOnly.value("keyValid", true) && haloOnly.value("haloValid", false),
            "Halo-only result validity is incorrect.", success);
    }

    cv::Mat incrementalImage = image.clone();
    const cv::Rect neighboringKey(106, 70, 6, 20);
    incrementalImage(neighboringKey).setTo(cv::Scalar(255));
    json incrementalConfig = {
        { "minimumValidPixels", 10 },
        { "excludeKeyRectsFromHalo", true },
        { "haloExclusionRects", json::array({ {
            { "x", neighboringKey.x }, { "y", neighboringKey.y },
            { "width", neighboringKey.width }, { "height", neighboringKey.height }
        } }) },
        { "keys", json::array({ {
            { "name", "dirty-key" },
            { "rect", {
                { "x", keyRect.x }, { "y", keyRect.y },
                { "width", keyRect.width }, { "height", keyRect.height }
            } },
            { "keyInsetPixels", 4 },
            { "haloGapPixels", 4 },
            { "haloWidthPixels", 10 }
        } }) }
    };
    const std::string incrementalConfigText = incrementalConfig.dump();
    HImage incrementalView = MakeImageView(incrementalImage);
    json incrementalOutput;
    if (!InvokeJsonExport("M_AnalyzeKeyboardHalo incremental", [&](char** result) {
        return M_AnalyzeKeyboardHalo(incrementalView, RoiRect{}, incrementalConfigText.c_str(), result);
    }, incrementalOutput)) {
        return false;
    }
    if (incrementalOutput.contains("keys") && incrementalOutput.at("keys").size() == 1) {
        Expect(std::abs(incrementalOutput.at("keys").front().value("haloMean", -1.0) - 50.0 / 255.0) <= 0.01,
            "Incremental halo measurement did not exclude a neighboring key.", success);
    }

    cv::Mat offsetImage = cv::Mat::zeros(100, 120, CV_8UC1);
    const cv::Rect offsetInput(20, 30, 20, 20);
    offsetImage(cv::Rect(50, 30, 20, 20)).setTo(cv::Scalar(200));
    const json offsetConfig = {
        { "keys", json::array({ {
            { "rect", {
                { "x", offsetInput.x }, { "y", offsetInput.y },
                { "width", offsetInput.width }, { "height", offsetInput.height }
            } },
            { "calculateHalo", false },
            { "keyOffsetX", 30 },
            { "keyInsetPixels", 0 }
        } }) }
    };
    const std::string offsetConfigText = offsetConfig.dump();
    HImage offsetView = MakeImageView(offsetImage);
    json offsetOutput;
    if (!InvokeJsonExport("M_AnalyzeKeyboardHalo offset", [&](char** result) {
        return M_AnalyzeKeyboardHalo(offsetView, RoiRect{}, offsetConfigText.c_str(), result);
    }, offsetOutput)) {
        return false;
    }
    if (offsetOutput.contains("keys") && offsetOutput.at("keys").size() == 1) {
        Expect(std::abs(offsetOutput.at("keys").front().value("keyMean", -1.0) - 200.0 / 255.0) <= 0.01,
            "Per-key sampling offset was not applied.", success);
    }

    json automaticConfig = config;
    automaticConfig.erase("keyRects");
    automaticConfig["detection"] = {
        { "threshold", 0.50 }, { "minArea", 500 }, { "maxArea", 2500 },
        { "openKernel", 1 }, { "closeKernel", 1 }
    };
    const std::string automaticConfigText = automaticConfig.dump();
    json automaticOutput;
    if (!InvokeJsonExport("M_AnalyzeKeyboardHalo automatic", [&](char** result) {
        return M_AnalyzeKeyboardHalo(view, RoiRect{}, automaticConfigText.c_str(), result);
    }, automaticOutput)) {
        return false;
    }
    Expect(automaticOutput.value("success", false), "Automatic key detection did not produce a halo measurement.", success);
    Expect(automaticOutput.value("keyRectSource", std::string()) == "automatic",
        "Automatic key detection source metadata is incorrect.", success);
    Expect(automaticOutput.contains("keys") && automaticOutput.at("keys").size() == 1,
        "Automatic key detection did not find exactly one key.", success);
    return success;
}

bool TestKeyboardHaloRegionConversion()
{
    bool success = true;
    cv::RNG random(694229);
    for (int type : {CV_16UC3, CV_8UC4}) {
        cv::Mat storage(1110, 1708, type);
        random.fill(storage, cv::RNG::UNIFORM, cv::Scalar::all(0),
            cv::Scalar::all(storage.depth() == CV_16U ? 65536 : 256));
        cv::Mat image = storage(cv::Rect(7, 3, 1681, 1081));
        const cv::Mat original = storage.clone();
        HImage input = MakeImageView(image);
        json config = json::parse(R"({
            "gray": {"mode":"luminance","validMin":0.09,"validMax":0.90},
            "haloWidthRatio": 0.25,
            "excludeKeyRectsFromHalo": true,
            "keys": [
                {"id":7,"name":"K7","rect":{"x":512,"y":369,"width":64,"height":64},
                 "keyOffsetX":-3,"keyOffsetY":8,"haloOffsetX":5,"haloOffsetY":6,
                 "keyInsetPixels":3,"haloGapPixels":8,"haloWidthPixels":16},
                {"id":9,"name":"K9","rect":{"x":584,"y":408,"width":42,"height":58},
                 "calculateHalo":false,"keyInsetPixels":3},
                {"id":1,"name":"Outside","rect":{"x":1710,"y":1157,"width":32,"height":20}}
            ],
            "haloExclusionRects": [{"x":485,"y":365,"width":29,"height":23}]
        })");
        json referenceConfig = config;
        referenceConfig["keys"][0]["haloWidthPixels"] = -1; // 0.25 × 64 gives the same width.
        const auto run = [&](const json& parameters, json& output) {
            const std::string text = parameters.dump();
            return InvokeJsonExport("M_AnalyzeKeyboardHalo cropped gray", [&](char** result) {
                return M_AnalyzeKeyboardHalo(input, RoiRect{}, text.c_str(), result);
            }, output);
        };
        json cropped;
        json reference;
        if (!run(config, cropped) || !run(referenceConfig, reference)) return false;
        Expect(cropped == reference && cropped.value("statusCode", std::string()) == "partial",
            "Cropped gray conversion changed measurements or per-key ordering.", success);
        const json expectedHaloBounds = {{"x",493},{"y",351},{"width",112},{"height",112}};
        Expect(cropped.at("keys").at(0).at("haloBounds") == expectedHaloBounds,
            "Cropped gray conversion changed full-frame halo coordinates.", success);
        Expect(cv::norm(storage, original, cv::NORM_INF) == 0.0,
            "Keyboard halo measurement modified the input image.", success);
    }
    return success;
}

bool TestKeyboardHaloBulkExport()
{
    constexpr int KeyRows = 10;
    constexpr int KeyCols = 20;
    constexpr int KeyCount = KeyRows * KeyCols;
    cv::Mat image(3692, 5544, CV_16UC1, cv::Scalar(1000));
    json keys = json::array();
    int id = 0;
    for (int row = 0; row < KeyRows; ++row) {
        for (int col = 0; col < KeyCols; ++col) {
            const cv::Rect rect(100 + col * 260, 100 + row * 330, 120, 60);
            image(rect).setTo(cv::Scalar(40000));
            keys.push_back({
                { "id", ++id },
                { "name", "K" + std::to_string(id) },
                { "rect", {
                    { "x", rect.x }, { "y", rect.y },
                    { "width", rect.width }, { "height", rect.height }
                } },
                { "keyInsetPixels", 5 },
                { "haloGapPixels", 10 },
                { "haloWidthPixels", 20 }
            });
        }
    }

    const json config = {
        { "gray", { { "mode", "luminance" }, { "validMin", 0.0 }, { "validMax", 1.0 } } },
        { "minimumValidPixels", 1 },
        { "excludeKeyRectsFromHalo", true },
        { "keys", std::move(keys) }
    };
    const std::string configText = config.dump();
    HImage view = MakeImageView(image);
    json output;
    const auto started = std::chrono::steady_clock::now();
    const bool invoked = InvokeJsonExport("M_AnalyzeKeyboardHalo 200 keys", [&](char** result) {
        return M_AnalyzeKeyboardHalo(view, RoiRect{}, configText.c_str(), result);
    }, output);
    const auto elapsed = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - started).count();
    std::cout << "KeyboardHalo 200-key elapsed: " << elapsed << " ms" << std::endl;
    if (!invoked) {
        return false;
    }

    bool success = true;
    Expect(output.value("success", false), "200-key keyboard measurement did not succeed.", success);
    Expect(output.contains("keys") && output.at("keys").size() == KeyCount,
        "200-key keyboard measurement returned an incorrect result count.", success);
    if (output.contains("keys") && output.at("keys").size() == KeyCount) {
        for (const json& key : output.at("keys")) {
            Expect(key.value("status", std::string()) == "ok",
                "A 200-key keyboard measurement was not valid.", success);
        }
    }
    return success;
}

bool TestLedArrayExport()
{
    constexpr int Rows = 3;
    constexpr int Cols = 4;
    cv::Mat image = cv::Mat::zeros(180, 220, CV_8UC1);
    std::array<std::array<cv::Point, Cols>, Rows> centers{};
    for (int row = 0; row < Rows; ++row) {
        for (int col = 0; col < Cols; ++col) {
            centers[static_cast<size_t>(row)][static_cast<size_t>(col)] = cv::Point(40 + col * 45, 45 + row * 45);
            cv::circle(image, centers[static_cast<size_t>(row)][static_cast<size_t>(col)], 5,
                cv::Scalar(205), cv::FILLED, cv::LINE_8);
        }
    }

    json detections = json::array();
    int sourceId = 1;
    for (int row = Rows - 1; row >= 0; --row) {
        for (int col = Cols - 1; col >= 0; --col) {
            const cv::Point point = centers[static_cast<size_t>(row)][static_cast<size_t>(col)];
            detections.push_back({
                { "id", sourceId++ },
                { "center", { { "x", point.x }, { "y", point.y } } },
                { "boundingRect", { { "x", point.x - 5 }, { "y", point.y - 5 }, { "width", 11 }, { "height", 11 } } },
                { "area", 81.0 }
            });
        }
    }

    const json config = {
        { "rows", Rows },
        { "cols", Cols },
        { "sampleRadius", 3 },
        { "assignmentGatePixels", 12.0 },
        { "minimumBrightness", 0.50 },
        { "minimumArea", 60.0 },
        { "maximumArea", 100.0 },
        { "detections", std::move(detections) }
    };
    const std::string configText = config.dump();
    HImage view = MakeImageView(image);

    json output;
    if (!InvokeJsonExport("M_AnalyzeLedArray", [&](char** result) {
        return M_AnalyzeLedArray(view, RoiRect{}, configText.c_str(), result);
    }, output)) {
        return false;
    }

    bool success = true;
    Expect(output.value("success", false), "LED array analysis did not succeed.", success);
    Expect(output.value("detectionSource", std::string()) == "config", "Explicit LED detections were not used.", success);
    Expect(output.value("expectedCount", 0) == Rows * Cols, "LED expected count is incorrect.", success);
    Expect(output.value("matchedCount", 0) == Rows * Cols, "Not all LED detections were matched.", success);
    Expect(output.value("missingCount", -1) == 0, "Complete LED array contains missing points.", success);
    Expect(output.value("extraCount", -1) == 0, "Complete LED array contains extra points.", success);
    Expect(output.contains("points") && output.at("points").is_array() && output.at("points").size() == Rows * Cols,
        "LED output point count is incorrect.", success);

    if (output.contains("points") && output.at("points").size() == Rows * Cols) {
        for (int index = 0; index < Rows * Cols; ++index) {
            const json& point = output.at("points").at(static_cast<size_t>(index));
            const int expectedRow = index / Cols;
            const int expectedCol = index % Cols;
            Expect(point.value("id", 0) == index + 1, "LED point IDs are not stable.", success);
            Expect(point.value("row", -1) == expectedRow && point.value("col", -1) == expectedCol,
                "LED points are not in row-major order.", success);
            Expect(point.value("detected", false), "A complete LED grid cell is not marked detected.", success);
            if (IsFinitePoint(point.value("detectedCenter", json()))) {
                Expect(PointDistance(point.at("detectedCenter"),
                    centers[static_cast<size_t>(expectedRow)][static_cast<size_t>(expectedCol)]) <= 1.0,
                    "LED detected center is unstable.", success);
            }
            else {
                Expect(false, "LED detected center is not finite.", success);
            }
        }
    }

    json automaticConfig = config;
    automaticConfig.erase("detections");
    automaticConfig["detection"] = {
        { "threshold", 0.50 }, { "minArea", 60 }, { "maxArea", 100 },
        { "openKernel", 1 }, { "closeKernel", 1 }
    };
    const std::string automaticConfigText = automaticConfig.dump();
    json automaticOutput;
    if (!InvokeJsonExport("M_AnalyzeLedArray automatic", [&](char** result) {
        return M_AnalyzeLedArray(view, RoiRect{}, automaticConfigText.c_str(), result);
    }, automaticOutput)) {
        return false;
    }
    Expect(automaticOutput.value("success", false), "Automatic LED detection did not produce a grid.", success);
    Expect(automaticOutput.value("detectionSource", std::string()) == "automatic",
        "Automatic LED detection source metadata is incorrect.", success);
    Expect(automaticOutput.value("matchedCount", 0) == Rows * Cols,
        "Automatic LED detection did not match the complete grid.", success);

    cv::Mat gray16, color16;
    image.convertTo(gray16, CV_16U, 257.0);
    cv::cvtColor(gray16, color16, cv::COLOR_GRAY2BGR);
    // A bright-looking decoy stays just below the normalized detection threshold.
    cv::circle(color16, cv::Point(14, 15), 5, cv::Scalar(32767, 32100, 0), cv::FILLED);
    cv::Mat storage(1105, 1037, CV_16UC3, cv::Scalar::all(65535));
    cv::Mat large = storage(cv::Rect(3, 5, 1025, 1097));
    color16.copyTo(large(cv::Rect(0, 0, color16.cols, color16.rows)));
    const RoiRect search{0, 0, color16.cols, color16.rows};
    const auto detect = [&](cv::Mat& frame, const std::string& parameters, json& result) {
        return InvokeJsonExport("M_AnalyzeLedArray 16-bit sampling", [&](char** raw) {
            return M_AnalyzeLedArray(MakeImageView(frame), search, parameters.c_str(), raw);
        }, result);
    };
    json circularConfig = config;
    for (auto& detection : circularConfig["detections"]) detection.erase("boundingRect");
    for (const auto& parameters : {automaticConfigText, circularConfig.dump()}) {
        json smallResult, largeResult;
        if (!detect(color16, parameters, smallResult) || !detect(large, parameters, largeResult)) return false;
        smallResult.erase("imageSize");
        largeResult.erase("imageSize");
        Expect(smallResult.value("matchedCount", 0) == Rows * Cols && smallResult == largeResult,
            "Large 16-bit frame changed rectangle or circle brightness sampling.", success);
    }
    return success;
}

bool TestLedArrayWrappedRotationExport()
{
    cv::Mat image(150, 190, CV_8UC1, cv::Scalar(180));
    json detections = json::array();
    const auto addDetection = [&](int x, int y) {
        detections.push_back({
            { "id", detections.size() + 1 },
            { "center", { { "x", x }, { "y", y } } }
        });
    };

    // The diagonal pairs form the largest consensus across the ±45° seam.
    // Each diagonal direction alone has fewer detections than the horizontal pairs.
    for (int pair = 0; pair < 10; ++pair) {
        const int x = 24 + (pair % 5) * 30;
        const int y = 38 + (pair / 5) * 46;
        const int offsetY = pair < 3 ? 7 : (pair < 6 ? -7 : 0);
        addDetection(x, y);
        addDetection(x + 8, y + offsetY);
    }

    const std::string configText = json{
        { "rows", 1 }, { "cols", 1 }, { "detections", std::move(detections) }
    }.dump();
    const HImage view = MakeImageView(image);
    json output;
    if (!InvokeJsonExport("M_AnalyzeLedArray wrapped rotation", [&](char** result) {
        return M_AnalyzeLedArray(view, RoiRect{}, configText.c_str(), result);
    }, output)) {
        return false;
    }

    bool success = true;
    const double angle = output.value("angleDegrees", 0.0);
    Expect(std::abs(std::abs(angle) - 45.0) < 1e-6, "LED rotation consensus lost the wrapped diagonal pairs.", success);
    return success;
}

cv::Point2d TransformPoint(const cv::Mat& matrix, const cv::Point2d& point)
{
    return cv::Point2d(
        matrix.at<double>(0, 0) * point.x + matrix.at<double>(0, 1) * point.y + matrix.at<double>(0, 2),
        matrix.at<double>(1, 0) * point.x + matrix.at<double>(1, 1) * point.y + matrix.at<double>(1, 2));
}

struct RotatedFixture
{
    cv::Mat image;
    cv::Mat mask;
    cv::Point2d centerOffset;
};

cv::Mat CreateAsymmetricTemplate()
{
    cv::Mat templ = cv::Mat::zeros(35, 45, CV_8UC1);
    cv::rectangle(templ, cv::Rect(5, 5, 8, 25), cv::Scalar(255), cv::FILLED);
    cv::rectangle(templ, cv::Rect(5, 23, 29, 7), cv::Scalar(255), cv::FILLED);
    cv::circle(templ, cv::Point(35, 8), 4, cv::Scalar(145), cv::FILLED, cv::LINE_8);
    cv::rectangle(templ, cv::Rect(19, 10, 7, 6), cv::Scalar(80), cv::FILLED);
    return templ;
}

RotatedFixture RotateFixture(const cv::Mat& templ, double angleDegrees)
{
    const cv::Point2d rotationCenter(templ.cols * 0.5, templ.rows * 0.5);
    cv::Mat matrix = cv::getRotationMatrix2D(rotationCenter, angleDegrees, 1.0);
    const std::array<cv::Point2d, 4> corners = {
        cv::Point2d(0.0, 0.0),
        cv::Point2d(static_cast<double>(templ.cols), 0.0),
        cv::Point2d(static_cast<double>(templ.cols), static_cast<double>(templ.rows)),
        cv::Point2d(0.0, static_cast<double>(templ.rows))
    };

    double minX = std::numeric_limits<double>::max();
    double minY = std::numeric_limits<double>::max();
    double maxX = std::numeric_limits<double>::lowest();
    double maxY = std::numeric_limits<double>::lowest();
    for (const cv::Point2d& corner : corners) {
        const cv::Point2d transformed = TransformPoint(matrix, corner);
        minX = std::min(minX, transformed.x);
        minY = std::min(minY, transformed.y);
        maxX = std::max(maxX, transformed.x);
        maxY = std::max(maxY, transformed.y);
    }
    matrix.at<double>(0, 2) -= minX;
    matrix.at<double>(1, 2) -= minY;

    const cv::Size canvasSize(
        std::max(1, static_cast<int>(std::ceil(maxX - minX))),
        std::max(1, static_cast<int>(std::ceil(maxY - minY))));
    RotatedFixture fixture;
    cv::warpAffine(templ, fixture.image, matrix, canvasSize, cv::INTER_LINEAR, cv::BORDER_CONSTANT, cv::Scalar(0));
    cv::Mat sourceMask(templ.size(), CV_8U, cv::Scalar(255));
    cv::warpAffine(sourceMask, fixture.mask, matrix, canvasSize, cv::INTER_NEAREST, cv::BORDER_CONSTANT, cv::Scalar(0));

    std::vector<cv::Point> nonZero;
    cv::findNonZero(fixture.mask, nonZero);
    const cv::Rect contentBounds = cv::boundingRect(nonZero);
    fixture.image = fixture.image(contentBounds).clone();
    fixture.mask = fixture.mask(contentBounds).clone();
    fixture.centerOffset = TransformPoint(matrix, rotationCenter) - cv::Point2d(contentBounds.x, contentBounds.y);
    return fixture;
}

bool TestRotatedTemplateExport()
{
    cv::Mat templ = CreateAsymmetricTemplate();

    constexpr double EmbeddedAngle = 20.0;
    const RotatedFixture fixture = RotateFixture(templ, EmbeddedAngle);
    // Use a response large enough for cached bands, with suppression near a band boundary.
    cv::Mat source = cv::Mat::zeros(512, 704, CV_8UC1);
    const std::array<cv::Point, 2> targetOrigins{ cv::Point(135, 90), cv::Point(518, 112) };
    for (const cv::Point& topLeft : targetOrigins) {
        fixture.image.copyTo(source(cv::Rect(topLeft, fixture.image.size())), fixture.mask);
    }

    const json config = {
        { "angleMin", 10.0 },
        { "angleMax", 30.0 },
        { "angleStep", 2.0 },
        { "scoreThreshold", 0.80 },
        { "maxMatches", targetOrigins.size() },
        { "nmsRadius", 20.0 },
        { "pyramidLevels", 1 },
        { "subpixel", true }
    };
    const std::string configText = config.dump();
    HImage sourceView = MakeImageView(source);
    HImage templateView = MakeImageView(templ);

    json output;
    json serialOutput;
    {
        struct RestoreThreads {
            int count = cv::getNumThreads();
            ~RestoreThreads() { cv::setNumThreads(count); }
        } restore;
        const auto run = [&](json& result) {
            return InvokeJsonExport("M_MatchRotatedTemplate", [&](char** raw) {
                return M_MatchRotatedTemplate(sourceView, templateView, RoiRect{}, configText.c_str(), raw);
            }, result);
        };
        cv::setNumThreads(4);
        if (!run(output)) return false;
        cv::setNumThreads(1);
        if (!run(serialOutput)) return false;
    }

    bool success = true;
    Expect(output == serialOutput, "Parallel template poses changed the candidate result or order.", success);
    Expect(output.value("success", false), "Rotated-template matching did not succeed.", success);
    if (output.contains("matches") && output.at("matches").is_array()) {
        const json& matches = output.at("matches");
        Expect(matches.size() == targetOrigins.size(), "Rotated-template matching did not return both peaks.", success);
        for (const json& match : matches) {
            Expect(IsFinitePoint(match.value("center", json())), "Template-match center is not finite.", success);
            Expect(std::abs(match.value("angleDegrees", -999.0) - EmbeddedAngle) <= 2.1,
                "Template-match angle is outside one search step.", success);
            Expect(match.value("score", 0.0) >= 0.80, "Template-match score is below threshold.", success);
        }
        for (const cv::Point& topLeft : targetOrigins) {
            const cv::Point2d center = cv::Point2d(topLeft) + fixture.centerOffset;
            Expect(std::any_of(matches.begin(), matches.end(), [&](const json& match) {
                return IsFinitePoint(match.value("center", json())) && PointDistance(match.at("center"), center) <= 2.0;
            }), "Rotated-template matching lost an expected peak.", success);
        }
    }
    else {
        Expect(false, "Rotated-template matching did not return a match array.", success);
    }

    cv::Mat constantTemplate(templ.size(), templ.type(), cv::Scalar(96));
    HImage constantTemplateView = MakeImageView(constantTemplate);
    json rejectedOutput;
    if (!InvokeJsonExport("M_MatchRotatedTemplate constant template", [&](char** result) {
        return M_MatchRotatedTemplate(sourceView, constantTemplateView, RoiRect{}, configText.c_str(), result);
    }, rejectedOutput)) {
        return false;
    }
    Expect(!rejectedOutput.value("success", true), "Constant template produced a false-positive match.", success);
    Expect(rejectedOutput.value("statusCode", std::string()) == "invalid_template",
        "Constant template did not return invalid_template.", success);
    return success;
}

bool TestScaledOccludedTemplateExport()
{
    cv::Mat templ = CreateAsymmetricTemplate();
    constexpr double EmbeddedScale = 1.30;
    constexpr double EmbeddedAngle = 16.0;
    cv::Mat scaledTemplate;
    cv::resize(templ, scaledTemplate, cv::Size(), EmbeddedScale, EmbeddedScale, cv::INTER_LINEAR);
    const RotatedFixture fixture = RotateFixture(scaledTemplate, EmbeddedAngle);

    cv::Mat source = cv::Mat::zeros(260, 380, CV_8UC1);
    const cv::Point topLeft(150, 95);
    fixture.image.copyTo(source(cv::Rect(topLeft, fixture.image.size())), fixture.mask);
    const cv::Rect occlusion(
        topLeft.x + fixture.image.cols * 2 / 3,
        topLeft.y + fixture.image.rows / 4,
        std::max(2, fixture.image.cols / 4),
        std::max(2, fixture.image.rows / 2));
    source(occlusion).setTo(cv::Scalar(0));
    const cv::Point2d expectedCenter = cv::Point2d(topLeft) + fixture.centerOffset;

    const json config = {
        { "angleMin", 10.0 }, { "angleMax", 22.0 }, { "angleStep", 2.0 },
        { "scaleMin", 1.10 }, { "scaleMax", 1.40 }, { "scaleStep", 0.10 },
        { "featureMode", "gradient" }, { "occlusionTolerance", 0.35 },
        { "scoreThreshold", 0.78 }, { "maxMatches", 1 }, { "nmsRadius", 24.0 },
        { "pyramidLevels", 1 }, { "subpixel", true }
    };
    const std::string configText = config.dump();
    HImage sourceView = MakeImageView(source);
    HImage templateView = MakeImageView(templ);
    json output;
    if (!InvokeJsonExport("M_MatchRotatedTemplate scale/gradient/occlusion", [&](char** result) {
        return M_MatchRotatedTemplate(sourceView, templateView, RoiRect{}, configText.c_str(), result);
    }, output)) {
        return false;
    }

    bool success = true;
    Expect(output.value("success", false), "Scaled occluded gradient template was not matched.", success);
    Expect(output.contains("matches") && !output.at("matches").empty(),
        "Scaled template search returned no matches.", success);
    if (output.contains("matches") && !output.at("matches").empty()) {
        const json& match = output.at("matches").front();
        Expect(PointDistance(match.at("center"), expectedCenter) <= 3.0,
            "Scaled template center is outside tolerance.", success);
        Expect(std::abs(match.value("angleDegrees", -999.0) - EmbeddedAngle) <= 2.1,
            "Scaled template angle is outside one search step.", success);
        Expect(std::abs(match.value("scale", 0.0) - EmbeddedScale) <= 0.11,
            "Scaled template factor is outside one search step.", success);
        Expect(match.value("score", 0.0) >= 0.78, "Robust template score is below threshold.", success);
        Expect(match.value("visibleFraction", 1.0) < 0.90,
            "Occlusion-tolerant result did not report trimmed visibility.", success);
    }
    return success;
}

bool TestLargeTemplateRoiNormalization()
{
    cv::Mat templ = CreateAsymmetricTemplate();
    cv::Mat storage(605, 1060, CV_16UC1, cv::Scalar(28000));
    cv::Mat source = storage(cv::Rect(3, 0, 1051, 605));
    source.at<unsigned short>(0, 0) = 0;
    source.at<unsigned short>(source.rows - 1, source.cols - 1) = 65535;

    const cv::Point topLeft(407, 257);
    const RoiRect roi{ topLeft.x, topLeft.y, 133, 125 };
    cv::Mat target = source(cv::Rect(topLeft, templ.size()));
    const std::string config = json{
        { "angleMin", 0.0 }, { "angleMax", 0.0 }, { "angleStep", 1.0 },
        { "featureMode", "gradient" }, { "scoreThreshold", 0.8 },
        { "maxMatches", 1 }, { "pyramidLevels", 1 }, { "subpixel", false }
    }.dump();
    const auto run = [&](json& output) {
        return InvokeJsonExport("M_MatchRotatedTemplate large ROI", [&](char** result) {
            return M_MatchRotatedTemplate(MakeImageView(source), MakeImageView(templ), roi, config.c_str(), result);
        }, output);
    };

    // The ROI's signal spans less than one percent of the full image range.
    templ.convertTo(target, CV_16U, 1.0, 28000.0);
    json lowContrast;
    if (!run(lowContrast)) return false;
    bool success = true;
    Expect(lowContrast.value("statusCode", std::string()) == "invalid_source",
        "Large ROI ignored extrema outside the retained rows.", success);

    templ.convertTo(target, CV_16U, 120.0, 28000.0);
    json output;
    if (!run(output)) return false;
    const json matches = output.value("matches", json::array());
    Expect(output.value("success", false) && matches.size() == 1,
        "Gradient matching did not find the high-contrast target on the ROI edge.", success);
    if (matches.size() == 1) {
        const cv::Point2d expected = cv::Point2d(topLeft) + cv::Point2d(templ.cols * 0.5, templ.rows * 0.5);
        Expect(PointDistance(matches.front().at("center"), expected) <= 1.0,
            "Large gradient ROI changed the source match coordinates.", success);
    }
    return success;
}

bool TestTemplateRefinementMatchesOpenCv()
{
    cv::Mat templ(65, 73, CV_8UC1);
    cv::RNG random(149211);
    random.fill(templ, cv::RNG::UNIFORM, 0, 256);
    templ.at<std::uint8_t>(0, 0) = 0;
    templ.at<std::uint8_t>(0, 1) = 255;
    cv::Mat source = cv::Mat::zeros(68, 76, CV_8UC1);
    templ.copyTo(source(cv::Rect(cv::Point(2, 1), templ.size())));

    const std::string config = json{
        { "angleMin", 0.0 }, { "angleMax", 0.0 }, { "angleStep", 1.0 },
        { "featureMode", "intensity" }, { "scoreThreshold", 0.9 },
        { "maxMatches", 1 }, { "pyramidLevels", 2 }, { "subpixel", false }
    }.dump();
    json output;
    if (!InvokeJsonExport("M_MatchRotatedTemplate exact refinement", [&](char** result) {
        return M_MatchRotatedTemplate(MakeImageView(source), MakeImageView(templ), RoiRect{}, config.c_str(), result);
    }, output)) {
        return false;
    }

    // The full search fits inside every coarse peak's refinement window.
    cv::Mat source32, templ32, response;
    source.convertTo(source32, CV_32F, 1.0 / 255);
    templ.convertTo(templ32, CV_32F, 1.0 / 255);
    const cv::Mat mask(templ.size(), CV_8U, cv::Scalar(255));
    cv::matchTemplate(source32, templ32, response, cv::TM_CCORR_NORMED, mask);
    double score = 0.0;
    cv::Point location;
    cv::minMaxLoc(response, nullptr, &score, nullptr, &location);
    const json matches = output.value("matches", json::array());
    bool success = true;
    Expect(output.value("success", false) && matches.size() == 1, "Expected a single template refinement peak.", success);
    if (matches.size() == 1) {
        const auto& match = matches.front();
        const cv::Point2d center = cv::Point2d(location) + cv::Point2d(templ.cols * 0.5, templ.rows * 0.5);
        Expect(match.value("rawScore", -1.0) == score && PointDistance(match.at("center"), center) == 0.0,
            "Refinement changed OpenCV's peak location or raw correlation score.", success);
    }
    return success;
}

void DrawCross(cv::Mat& image, const cv::Point& center, int armLength, int thickness)
{
    cv::line(image, cv::Point(center.x - armLength, center.y), cv::Point(center.x + armLength, center.y),
        cv::Scalar(255), thickness, cv::LINE_8);
    cv::line(image, cv::Point(center.x, center.y - armLength), cv::Point(center.x, center.y + armLength),
        cv::Scalar(255), thickness, cv::LINE_8);
}

bool TestBinocularFusionExport()
{
    cv::Mat image = cv::Mat::zeros(240, 320, CV_8UC1);
    const cv::Point center(160, 120);
    DrawCross(image, center, 13, 5);
    DrawCross(image, cv::Point(162, 55), 13, 5);
    DrawCross(image, cv::Point(158, 185), 13, 5);
    DrawCross(image, cv::Point(85, 122), 13, 5);
    DrawCross(image, cv::Point(235, 118), 13, 5);

    const json config = {
        { "threshold", 128.0 },
        { "blurKernel", 1 },
        { "morphKernel", 1 },
        { "minArea", 100 },
        { "maxArea", 1000 },
        { "pixelSize", 3.76 },
        { "focalLength", 30.0 },
        { "opticalCenter", { { "x", center.x }, { "y", center.y } } },
        { "maxCandidates", 16 }
    };
    const std::string configText = config.dump();
    HImage view = MakeImageView(image);

    json output;
    if (!InvokeJsonExport("M_CalBinocularFusion", [&](char** result) {
        return M_CalBinocularFusion(view, RoiRect{}, configText.c_str(), result);
    }, output)) {
        return false;
    }

    bool success = true;
    Expect(output.value("success", false), "Five-cross binocular fusion did not succeed.", success);
    Expect(output.contains("points") && output.at("points").is_object(), "Binocular roles are missing.", success);
    if (output.contains("points") && output.at("points").is_object()) {
        const json& points = output.at("points");
        const std::array<const char*, 5> roles = { "center", "top", "bottom", "left", "right" };
        for (const char* role : roles) {
            Expect(points.contains(role) && points.at(role).is_object(), std::string("Missing binocular role: ") + role, success);
            if (points.contains(role) && points.at(role).is_object()) {
                Expect(points.at(role).value("role", std::string()) == role,
                    std::string("Incorrect binocular role label: ") + role, success);
                Expect(IsFinitePoint(points.at(role).value("center", json())),
                    std::string("Non-finite binocular point: ") + role, success);
            }
        }
        if (points.contains("center") && IsFinitePoint(points.at("center").value("center", json()))) {
            Expect(PointDistance(points.at("center").at("center"), center) <= 3.0,
                "Detected binocular center is outside tolerance.", success);
        }
    }
    Expect(IsFiniteNumber(output.value("rollDegrees", json())), "Binocular roll is not finite.", success);
    Expect(IsFiniteNumber(output.value("horizontalOffsetDegrees", json())), "Horizontal offset angle is not finite.", success);
    Expect(IsFiniteNumber(output.value("verticalOffsetDegrees", json())), "Vertical offset angle is not finite.", success);

    cv::Mat padded;
    const cv::Point padding(317, 173);
    cv::copyMakeBorder(image, padded, padding.y, 644, padding.x, 414, cv::BORDER_CONSTANT);
    const cv::Point paddedCenter = center + padding;
    json paddedConfig = config;
    paddedConfig["opticalCenter"] = { { "x", paddedCenter.x }, { "y", paddedCenter.y } };
    const std::string paddedConfigText = paddedConfig.dump();
    cv::Mat mono16;
    cv::Mat bgr16;
    padded.convertTo(mono16, CV_16U, 257.0);
    cv::cvtColor(mono16, bgr16, cv::COLOR_GRAY2BGR);
    const auto runPadded = [&](cv::Mat& frame, json& result, RoiRect roi = {}) {
        return InvokeJsonExport("M_CalBinocularFusion large frame", [&](char** raw) {
            return M_CalBinocularFusion(MakeImageView(frame), roi, paddedConfigText.c_str(), raw);
        }, result);
    };
    json paddedResult;
    json mono16Result;
    json bgr16Result;
    if (!runPadded(padded, paddedResult) || !runPadded(mono16, mono16Result) || !runPadded(bgr16, bgr16Result)) {
        return false;
    }
    Expect(paddedResult.value("success", false) && mono16Result == paddedResult && bgr16Result == paddedResult,
        "Large five-cross detection must produce the same geometry at both sample depths.", success);

    json chartResult;
    if (!runPadded(bgr16, chartResult, {padding.x, padding.y, image.cols, image.rows})) {
        return false;
    }
    Expect(chartResult.value("success", false) && chartResult.at("candidates") == bgr16Result.at("candidates"),
        "Compact component labels must preserve candidate order, weighted centers and shape scores.", success);

    const std::array<cv::Point, 5> positions = {
        center, cv::Point(162, 55), cv::Point(158, 185), cv::Point(85, 122), cv::Point(235, 118)
    };
    const auto expectRejectedShape = [&](const char* name, bool circles) {
        cv::Mat negativeImage = cv::Mat::zeros(image.size(), image.type());
        for (const cv::Point& position : positions) {
            if (circles) {
                cv::circle(negativeImage, position, 11, cv::Scalar(255), cv::FILLED, cv::LINE_8);
            }
            else {
                cv::rectangle(negativeImage, cv::Rect(position.x - 10, position.y - 10, 21, 21),
                    cv::Scalar(255), cv::FILLED, cv::LINE_8);
            }
        }
        HImage negativeView = MakeImageView(negativeImage);
        json negativeOutput;
        const bool invoked = InvokeJsonExport(name, [&](char** result) {
            return M_CalBinocularFusion(negativeView, RoiRect{}, configText.c_str(), result);
        }, negativeOutput);
        Expect(invoked, std::string(name) + " did not return structured JSON.", success);
        if (invoked) {
            Expect(!negativeOutput.value("success", true),
                std::string(name) + " was incorrectly accepted as five crosses.", success);
        }
    };
    expectRejectedShape("M_CalBinocularFusion solid squares", false);
    expectRejectedShape("M_CalBinocularFusion solid circles", true);

    // Symmetric alternatives exercise deterministic ranking beyond the retained 32 pairs.
    constexpr int gridWidth = 16;
    constexpr int gridHeight = 8;
    constexpr int spacing = 55;
    cv::Mat gridStorage = cv::Mat::zeros(gridHeight * spacing + 8, gridWidth * spacing + 16, CV_8UC1);
    cv::Mat grid = gridStorage(cv::Rect(6, 2, gridWidth * spacing, gridHeight * spacing));
    for (int row = 0; row < gridHeight; ++row) {
        for (int column = 0; column < gridWidth; ++column) {
            DrawCross(grid, cv::Point(column * spacing + spacing / 2, row * spacing + spacing / 2), 13, 5);
        }
    }
    json denseConfig = config;
    denseConfig["maxCandidates"] = gridWidth * gridHeight;
    denseConfig["opticalCenter"] = {{"x", 467}, {"y", 247}};
    const std::string denseConfigText = denseConfig.dump();
    json denseOutput;
    if (!InvokeJsonExport("M_CalBinocularFusion dense candidates", [&](char** result) {
        return M_CalBinocularFusion(MakeImageView(grid), RoiRect{}, denseConfigText.c_str(), result);
    }, denseOutput)) {
        return false;
    }
    Expect(denseOutput.value("success", false), "Dense binocular candidate selection failed.", success);
    Expect(denseOutput.contains("candidates") && denseOutput.at("candidates").size() == gridWidth * gridHeight,
        "Dense binocular fixture did not preserve all candidates.", success);
    const json densePoints = denseOutput.value("points", json::object());
    const std::array<std::pair<const char*, int>, 5> expectedRoles = {{
        {"center", 72}, {"top", 22}, {"bottom", 122}, {"left", 101}, {"right", 43}
    }};
    for (const auto& [role, id] : expectedRoles) {
        Expect(densePoints.contains(role) && densePoints.at(role).value("candidateId", -1) == id,
            std::string("Dense binocular ranking changed for role: ") + role, success);
    }
    return success;
}

cv::Point ProjectStereoPoint(
    const cv::Point3d& point,
    const cv::Matx33d& camera,
    const cv::Vec3d& translation)
{
    const cv::Vec3d cameraPoint(point.x + translation[0], point.y + translation[1], point.z + translation[2]);
    return cv::Point(
        cvRound(camera(0, 0) * cameraPoint[0] / cameraPoint[2] + camera(0, 2)),
        cvRound(camera(1, 1) * cameraPoint[1] / cameraPoint[2] + camera(1, 2)));
}

bool TestBinocularColorRoiNormalization()
{
    const RoiRect roi{397, 640, 755, 405};
    cv::Mat gray(3063, 2797, CV_8UC1, cv::Scalar(25));
    // Both extrema lie outside the retained rows. The top cross reaches into the blur halo.
    gray.at<uchar>(0, 0) = 0;
    gray.at<uchar>(gray.rows - 1, gray.cols - 1) = 255;
    const cv::Point center(759, 832);
    const std::array positions{center, cv::Point(766, 657), cv::Point(754, 977), cv::Point(599, 829), cv::Point(926, 835)};
    for (const auto& point : positions) {
        cv::line(gray, point - cv::Point(16, 0), point + cv::Point(16, 0), cv::Scalar(206), 7, cv::LINE_8);
        cv::line(gray, point - cv::Point(0, 16), point + cv::Point(0, 16), cv::Scalar(206), 7, cv::LINE_8);
    }

    cv::Mat mono16;
    cv::Mat bgr16;
    gray.convertTo(mono16, CV_16U, 257.0);
    cv::cvtColor(mono16, bgr16, cv::COLOR_GRAY2BGR);
    const json config = {
        { "threshold", 128.0 }, { "blurKernel", 11 }, { "morphKernel", 1 },
        { "minArea", 60 }, { "maxArea", 2000 }, { "maxCandidates", 16 },
        { "opticalCenter", { { "x", center.x }, { "y", center.y } } }
    };
    const std::string text = config.dump();
    const auto run = [&](cv::Mat& image, json& output) {
        return InvokeJsonExport("M_CalBinocularFusion color ROI normalization", [&](char** result) {
            return M_CalBinocularFusion(MakeImageView(image), roi, text.c_str(), result);
        }, output);
    };

    struct RestoreThreads {
        int count;
        ~RestoreThreads() { cv::setNumThreads(count); }
    } restoreThreads{cv::getNumThreads()};
    json reference, serial, parallel;
    cv::setNumThreads(1);
    if (!run(gray, reference) || !run(bgr16, serial)) return false;
    cv::setNumThreads(4);
    if (!run(bgr16, parallel)) return false;

    bool success = true;
    Expect(reference.value("success", false) && reference.at("candidates").size() == 5
        && serial == reference && parallel == serial,
        "Retained grayscale rows must keep complete-image extrema and the surrounding Gaussian samples.", success);
    return success;
}

bool TestStereoBinocularFusionExport()
{
    const cv::Matx33d camera(
        600.0, 0.0, 320.0,
        0.0, 600.0, 240.0,
        0.0, 0.0, 1.0);
    const cv::Vec3d rightTranslation(-80.0, 0.0, 0.0);
    const std::array<cv::Point3d, 5> worldPoints = {
        cv::Point3d(0.0, 0.0, 1200.0),
        cv::Point3d(0.0, -120.0, 1200.0),
        cv::Point3d(0.0, 120.0, 1200.0),
        cv::Point3d(-120.0, 0.0, 1200.0),
        cv::Point3d(120.0, 0.0, 1200.0)
    };

    cv::Mat left = cv::Mat::zeros(480, 640, CV_8UC1);
    cv::Mat right = cv::Mat::zeros(480, 640, CV_8UC1);
    for (const cv::Point3d& point : worldPoints) {
        DrawCross(left, ProjectStereoPoint(point, camera, cv::Vec3d()), 11, 5);
        DrawCross(right, ProjectStereoPoint(point, camera, rightTranslation), 11, 5);
    }

    const json detection = {
        { "threshold", 128.0 }, { "blurKernel", 1 }, { "morphKernel", 1 },
        { "minArea", 80 }, { "maxArea", 800 }, { "maxCandidates", 16 }
    };
    const json config = {
        { "leftDetection", detection },
        { "rightDetection", detection },
        { "minimumParallaxPixels", 5.0 },
        { "maximumReprojectionErrorPixels", 1.5 },
        { "calibration", {
            { "leftCameraMatrix", { 600.0, 0.0, 320.0, 0.0, 600.0, 240.0, 0.0, 0.0, 1.0 } },
            { "rightCameraMatrix", { 600.0, 0.0, 320.0, 0.0, 600.0, 240.0, 0.0, 0.0, 1.0 } },
            { "leftDistCoeffs", { 0.0, 0.0, 0.0, 0.0, 0.0 } },
            { "rightDistCoeffs", { 0.0, 0.0, 0.0, 0.0, 0.0 } },
            { "rotation", { 1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0 } },
            { "translation", { -80.0, 0.0, 0.0 } }
        } }
    };
    const std::string configText = config.dump();
    HImage leftView = MakeImageView(left);
    HImage rightView = MakeImageView(right);
    json output;
    if (!InvokeJsonExport("M_CalStereoBinocularFusion", [&](char** result) {
        return M_CalStereoBinocularFusion(
            leftView, rightView, RoiRect{}, RoiRect{}, configText.c_str(), result);
    }, output)) {
        return false;
    }

    bool success = true;
    Expect(output.value("success", false), "Calibrated stereo fusion did not succeed.", success);
    Expect(output.value("validPointCount", 0) == 5, "Stereo fusion did not triangulate all five crosses.", success);
    Expect(std::abs(output.value("baselineMm", 0.0) - 80.0) <= 1e-6,
        "Stereo baseline is incorrect.", success);
    Expect(std::abs(output.value("meanDepthMm", 0.0) - 1200.0) <= 5.0,
        "Stereo mean depth is outside tolerance.", success);
    Expect(output.value("meanReprojectionErrorPixels", 99.0) <= 0.25,
        "Stereo reprojection error is unexpectedly high.", success);
    Expect(output.value("confidence", 0.0) >= 0.70, "Stereo confidence is unexpectedly low.", success);
    Expect(output.contains("points") && output.at("points").is_array() && output.at("points").size() == 5,
        "Stereo result does not contain five point records.", success);
    if (output.contains("points") && output.at("points").is_array()) {
        for (const json& point : output.at("points")) {
            Expect(point.value("valid", false), "A stereo point failed quality limits.", success);
            Expect(point.contains("pointMm") && IsFiniteNumber(point.at("pointMm").at("z")),
                "Stereo point depth is not finite.", success);
        }
    }
    return success;
}

bool TestFailureResultClearing()
{
    cv::Mat image(32, 32, CV_8UC1, cv::Scalar(32));
    cv::Mat templ(7, 9, CV_8UC1, cv::Scalar(64));
    HImage imageView = MakeImageView(image);
    HImage templateView = MakeImageView(templ);
    const HImage emptyImage{};

    using ExportCall = std::function<int(HImage, const char*, char**)>;
    const std::vector<std::pair<std::string, ExportCall>> calls = {
        { "M_DetectGhosts", [](HImage input, const char* config, char** result) {
            return M_DetectGhosts(input, RoiRect{}, config, result);
        } },
        { "M_AnalyzeKeyboardHalo", [](HImage input, const char* config, char** result) {
            return M_AnalyzeKeyboardHalo(input, RoiRect{}, config, result);
        } },
        { "M_AnalyzeLedArray", [](HImage input, const char* config, char** result) {
            return M_AnalyzeLedArray(input, RoiRect{}, config, result);
        } },
        { "M_MatchRotatedTemplate", [templateView](HImage input, const char* config, char** result) {
            return M_MatchRotatedTemplate(input, templateView, RoiRect{}, config, result);
        } },
        { "M_CalBinocularFusion", [](HImage input, const char* config, char** result) {
            return M_CalBinocularFusion(input, RoiRect{}, config, result);
        } }
    };

    bool success = true;
    for (const auto& item : calls) {
        char* invalidJsonResult = reinterpret_cast<char*>(static_cast<std::uintptr_t>(1));
        const int invalidJsonReturn = item.second(imageView, "{not-json", &invalidJsonResult);
        Expect(invalidJsonReturn < 0, item.first + " accepted invalid JSON.", success);
        Expect(invalidJsonResult == nullptr, item.first + " did not clear result for invalid JSON.", success);

        char* emptyImageResult = reinterpret_cast<char*>(static_cast<std::uintptr_t>(1));
        const int emptyImageReturn = item.second(emptyImage, "{}", &emptyImageResult);
        Expect(emptyImageReturn < 0, item.first + " accepted an empty image.", success);
        Expect(emptyImageResult == nullptr, item.first + " did not clear result for an empty image.", success);
    }

    char* invalidStereoJsonResult = reinterpret_cast<char*>(static_cast<std::uintptr_t>(1));
    const int invalidStereoJsonReturn = M_CalStereoBinocularFusion(
        imageView, imageView, RoiRect{}, RoiRect{}, "{not-json", &invalidStereoJsonResult);
    Expect(invalidStereoJsonReturn < 0, "M_CalStereoBinocularFusion accepted invalid JSON.", success);
    Expect(invalidStereoJsonResult == nullptr,
        "M_CalStereoBinocularFusion did not clear result for invalid JSON.", success);

    char* emptyStereoImageResult = reinterpret_cast<char*>(static_cast<std::uintptr_t>(1));
    const int emptyStereoImageReturn = M_CalStereoBinocularFusion(
        emptyImage, imageView, RoiRect{}, RoiRect{}, "{}", &emptyStereoImageResult);
    Expect(emptyStereoImageReturn < 0, "M_CalStereoBinocularFusion accepted an empty image.", success);
    Expect(emptyStereoImageResult == nullptr,
        "M_CalStereoBinocularFusion did not clear result for an empty image.", success);
    return success;
}

template <typename Callable>
bool RunCase(const char* name, Callable&& callable)
{
    try {
        const bool success = callable();
        std::cout << "P2 " << name << ": " << (success ? "PASS" : "FAIL") << std::endl;
        return success;
    }
    catch (const std::exception& error) {
        std::cerr << "P2 " << name << " threw: " << error.what() << std::endl;
        return false;
    }
    catch (...) {
        std::cerr << "P2 " << name << " threw an unknown exception." << std::endl;
        return false;
    }
}

} // namespace

bool RunP2AlgorithmTests()
{
    bool success = true;
    success = RunCase("Ghost", TestGhostExport) && success;
    success = RunCase("EnhancedGhost", TestEnhancedGhostExport) && success;
    success = RunCase("RepeatedGhostScales", TestRepeatedGhostScales) && success;
    success = RunCase("FixedGhostScalePredicates", TestFixedGhostScalePredicates) && success;
    success = RunCase("GhostScaleMembership", TestGhostScaleMembership) && success;
    success = RunCase("KeyboardHalo", TestKeyboardHaloExport) && success;
    success = RunCase("KeyboardHaloRegionConversion", TestKeyboardHaloRegionConversion) && success;
    success = RunCase("KeyboardHaloBulk", TestKeyboardHaloBulkExport) && success;
    success = RunCase("LedArray", TestLedArrayExport) && success;
    success = RunCase("LedArrayWrappedRotation", TestLedArrayWrappedRotationExport) && success;
    success = RunCase("RotatedTemplate", TestRotatedTemplateExport) && success;
    success = RunCase("ScaledOccludedTemplate", TestScaledOccludedTemplateExport) && success;
    success = RunCase("LargeTemplateRoiNormalization", TestLargeTemplateRoiNormalization) && success;
    success = RunCase("TemplateRefinementMatchesOpenCv", TestTemplateRefinementMatchesOpenCv) && success;
    success = RunCase("BinocularFusion", TestBinocularFusionExport) && success;
    success = RunCase("BinocularColorRoiNormalization", TestBinocularColorRoiNormalization) && success;
    success = RunCase("StereoBinocularFusion", TestStereoBinocularFusionExport) && success;
    success = RunCase("FailureResultClearing", TestFailureResultClearing) && success;
    return success;
}
