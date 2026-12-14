// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "calibration_core.h"

#include <nlohmann/json.hpp>
#include <opencv2/core.hpp>

#include <algorithm>
#include <atomic>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <fstream>
#include <limits>
#include <memory>
#include <optional>
#include <stdexcept>
#include <string>
#include <type_traits>
#include <utility>

#ifdef _MSC_VER
#pragma float_control(precise, on, push)
#pragma fp_contract(off)
#endif

#include "calibration_color_eval.h"

namespace cvcore::calibration {
namespace {

using Json = nlohmann::json;

const char* calibrationName(CalibrationType type) noexcept
{
    switch (type) {
    case CalibrationType::Luminance:
        return "Luminance";
    case CalibrationType::LumOneColor:
        return "LumOneColor";
    case CalibrationType::LumFourColor:
        return "LumFourColor";
    case CalibrationType::LumMultiColor:
        return "LumMultiColor";
    default:
        return "Color";
    }
}

Json readJson(const std::filesystem::path& file)
{
    std::ifstream input(file, std::ios::binary);
    if (!input) {
        throw std::runtime_error("Unable to open calibration file");
    }

    Json root = Json::parse(input, nullptr, true, true);
    if (!root.is_object()) {
        throw std::runtime_error("Calibration JSON root must be an object");
    }
    return root;
}

// JsonCpp's legacy asDouble/asFloat behavior maps absent and null members to
// zero. Preserve that for old files while rejecting types that the old reader
// could not convert either.
double legacyDouble(const Json& root, const char* name)
{
    const auto value = root.find(name);
    if (value == root.end() || value->is_null()) {
        return 0.0;
    }
    if (value->is_boolean()) {
        return value->get<bool>() ? 1.0 : 0.0;
    }
    if (!value->is_number()) {
        throw std::runtime_error(std::string("Calibration member '") + name + "' must be numeric");
    }
    return value->get<double>();
}

double legacyFloatAsDouble(const Json& value, const char* name)
{
    if (value.is_null()) {
        return 0.0;
    }
    if (value.is_boolean()) {
        return value.get<bool>() ? 1.0 : 0.0;
    }
    if (!value.is_number()) {
        throw std::runtime_error(std::string("Calibration member '") + name + "' must be numeric");
    }

    // LumMultiColor historically calls JsonCpp::asFloat before assigning to a
    // double array. The float round-trip is observable in the final CIE bits.
    return static_cast<double>(static_cast<float>(value.get<double>()));
}

std::optional<std::int32_t> legacyBitsPerChannel(const Json& root)
{
    const auto value = root.find("bpp");
    if (value == root.end() || !value->is_number_integer()) {
        return std::nullopt;
    }

    if (value->is_number_unsigned()) {
        const auto number = value->get<std::uint64_t>();
        if (number > static_cast<std::uint64_t>((std::numeric_limits<std::int32_t>::max)())) {
            return std::nullopt;
        }
        return static_cast<std::int32_t>(number);
    }

    const auto number = value->get<std::int64_t>();
    if (number < (std::numeric_limits<std::int32_t>::min)()
        || number > (std::numeric_limits<std::int32_t>::max)()) {
        return std::nullopt;
    }
    return static_cast<std::int32_t>(number);
}

void readLegacyLumFields(const Json& root, std::array<double, 10>& values)
{
    values = {
        legacyDouble(root, "Texp_x"),
        legacyDouble(root, "Texp_y"),
        legacyDouble(root, "Texp_z"),
        legacyDouble(root, "Gain_x"),
        legacyDouble(root, "Gain_y"),
        legacyDouble(root, "Gain_z"),
        legacyDouble(root, "a"),
        legacyDouble(root, "b"),
        legacyDouble(root, "c"),
        legacyDouble(root, "d")
    };
}

bool validateColorImage(
    CalibrationType type,
    const std::optional<std::int32_t>& configuredBpp,
    const ImageView& raw,
    std::string& error)
{
    const std::uint32_t expectedChannels = type == CalibrationType::Luminance ? 1 : 3;
    if (raw.channels != expectedChannels) {
        error = std::string(calibrationName(type)) + " requires "
            + std::to_string(expectedChannels) + " source channel(s)";
        return false;
    }
    if (configuredBpp.has_value()
        && raw.bitsPerChannel != static_cast<std::uint32_t>(*configuredBpp)) {
        error = std::string(calibrationName(type)) + " calibration expects "
            + std::to_string(*configuredBpp) + "-bit RAW data";
        return false;
    }
    if (raw.height > static_cast<std::uint32_t>((std::numeric_limits<int>::max)())) {
        error = "RAW height exceeds OpenCV's parallel range";
        return false;
    }
    return true;
}

template <typename Function>
void parallelRows(std::uint32_t height, Function&& function)
{
    cv::parallel_for_(cv::Range(0, static_cast<int>(height)),
        [&function](const cv::Range& range) {
            for (int row = range.start; row < range.end; ++row) {
                function(static_cast<std::uint32_t>(row));
            }
        });
}

template <typename Source>
void transformInterleavedPlane(
    const Source* source,
    float* destination,
    std::size_t rowOffset,
    std::size_t width,
    double redCoefficient,
    double greenCoefficient,
    double blueCoefficient)
{
    const Source* current = source + rowOffset * 3;
    const Source* const end = current + width * 3;
    float* output = destination + rowOffset;
    for (; current < end; current += 3) {
        *output++ = color::matrixPlane(redCoefficient, greenCoefficient, blueCoefficient,
            current[2], current[1], current[0]);
    }
}

template <typename Source>
void transformPlanarPlane(
    const Source* red,
    const Source* green,
    const Source* blue,
    float* destination,
    std::size_t rowOffset,
    std::size_t width,
    double redCoefficient,
    double greenCoefficient,
    double blueCoefficient)
{
    const std::size_t end = rowOffset + width;
    for (std::size_t index = rowOffset; index < end; ++index) {
        destination[index] = color::matrixPlane(redCoefficient, greenCoefficient, blueCoefficient,
            red[index], green[index], blue[index]);
    }
}

class ColorCalibrationItem : public CalibrationItem {
public:
    ColorCalibrationItem(CalibrationType type, std::optional<std::int32_t> configuredBpp)
        : type_(type), configuredBpp_(configuredBpp)
    {
    }

    [[nodiscard]] CalibrationType type() const noexcept override { return type_; }
    [[nodiscard]] bool isColorTransform() const noexcept override { return true; }
    [[nodiscard]] std::optional<std::int32_t> requiredInputDepth() const noexcept override { return configuredBpp_; }
    [[nodiscard]] bool shareInstanceAcrossContexts() const noexcept override { return true; }

    bool prepareColorTransform(
        const ImageView& raw,
        const ExecutionOptions& options,
        ColorTransform& transform,
        std::string& error) const override
    {
        if (!validateColorImage(type_, configuredBpp_, raw, error)) return false;
        if (!std::all_of(options.exposure.begin(), options.exposure.end(),
            [](float exposure) { return std::isfinite(exposure) && exposure > 0; })) {
            error = "Color calibration exposure must be finite and positive";
            return false;
        }
        ColorTransform prepared;
        if (!colorTransform(options, prepared)) {
            error = "Unable to prepare color calibration factors";
            return false;
        }
        if (!std::all_of(prepared.coefficients.begin(), prepared.coefficients.end(),
            [](double factor) { return std::isfinite(factor); })) {
            error = "Non-finite color calibration factor";
            return false;
        }
        transform = prepared;
        return true;
    }

    bool apply(
        const ImageView& raw,
        float* cieData,
        const ExecutionOptions& options,
        std::string& error) override
    {
        if (cieData == nullptr) {
            error = std::string(calibrationName(type_)) + " CIE output pointer is null";
            return false;
        }
        if (!validateColorImage(type_, configuredBpp_, raw, error)) return false;

        // V1 writers preserve exceptional legacy arithmetic. V2 calls
        // prepareColorTransform before any frame writes to reject invalid factors.
        ColorTransform transform;
        if (!colorTransform(options, transform)) {
            error = "Unable to prepare color calibration factors";
            return false;
        }
        writeColorTransform(raw, options.interleavedBgr, transform, cieData);
        return true;
    }

private:
    CalibrationType type_;
    std::optional<std::int32_t> configuredBpp_;
};

class LuminanceCalibration final : public ColorCalibrationItem {
public:
    LuminanceCalibration(std::optional<std::int32_t> configuredBpp, double coefficient)
        : ColorCalibrationItem(CalibrationType::Luminance, configuredBpp), coefficient_(coefficient)
    {
    }

    bool colorTransform(const ExecutionOptions& options, ColorTransform& transform) const override
    {
        transform = { type(), 2, 1, {} };
        transform.coefficients[0] = coefficient_ / options.exposure[0];
        return true;
    }

private:
    double coefficient_;
};

template <typename Source>
void writeLuminance(const Source* source, float* destination, const ImageView& raw, double factor)
{
    const std::size_t width = raw.width;
    if constexpr (std::is_same_v<Source, std::uint16_t>) {
        if (color::tryScaleMono16(source, destination, width * raw.height, factor)) return;
    }
    parallelRows(raw.height, [=](std::uint32_t row) {
        const std::size_t begin = static_cast<std::size_t>(row) * width;
        const std::size_t end = begin + width;
        for (std::size_t index = begin; index < end; ++index) {
            destination[index] = color::scale(factor, source[index]);
        }
    });
}

class OneColorCalibration final : public ColorCalibrationItem {
public:
    OneColorCalibration(
        std::optional<std::int32_t> configuredBpp,
        const std::array<double, 10>& values)
        : ColorCalibrationItem(CalibrationType::LumOneColor, configuredBpp),
          gain_{ values[3], values[4], values[5] },
          coefficient_{ values[6], values[7], values[8], values[9] }
    {
    }

    bool colorTransform(const ExecutionOptions& options, ColorTransform& transform) const override
    {
        transform = { type(), 1, 3, {} };
        transform.coefficients[0] = coefficient_[0] / options.exposure[0] / gain_[0];
        transform.coefficients[1] = coefficient_[1] / options.exposure[1] / gain_[1];
        transform.coefficients[2] = coefficient_[2] / options.exposure[2] / gain_[2];
        transform.coefficients[3] = coefficient_[3] / options.exposure[2] / gain_[2];
        return true;
    }

private:
    std::array<double, 3> gain_;
    std::array<double, 4> coefficient_;
};

template <typename Source>
void writeOneColor(const Source* source, float* destination, const ImageView& raw, bool interleavedBgr,
    const std::array<double, 9>& factor)
{
    const std::size_t width = raw.width;
    const std::size_t pixels = width * raw.height;
    float* const outX = destination;
    float* const outY = destination + pixels;
    float* const outZ = destination + pixels * 2;

    parallelRows(raw.height, [=, &factor](std::uint32_t row) {
        const std::size_t begin = static_cast<std::size_t>(row) * width;
        const std::size_t end = begin + width;
        if (interleavedBgr) {
            const Source* rowStart = source + begin * 3;
            float* x = outX + begin;
            float* y = outY + begin;
            float* z = outZ + begin;
            for (std::size_t i = 0; i < width; ++i) {
                x[i] = color::oneColorX(factor.data(), rowStart[i * 3 + 2], rowStart[i * 3]);
            }
            for (std::size_t i = 0; i < width; ++i) {
                y[i] = color::scale(factor[1], rowStart[i * 3 + 1]);
            }
            for (std::size_t i = 0; i < width; ++i) {
                z[i] = color::scale(factor[2], rowStart[i * 3]);
            }
            return;
        }

        const Source* const red = source;
        const Source* const green = source + pixels;
        const Source* const blue = source + pixels * 2;
        for (std::size_t index = begin; index < end; ++index) {
            outX[index] = color::oneColorX(factor.data(), red[index], blue[index]);
        }
        for (std::size_t index = begin; index < end; ++index) {
            outY[index] = color::scale(factor[1], green[index]);
        }
        for (std::size_t index = begin; index < end; ++index) {
            outZ[index] = color::scale(factor[2], blue[index]);
        }
    });
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
template<typename Source>
bool canVectorizeColorMatrix(const Source* source, float* destination, std::size_t pixels,
    const std::array<double, 9>& factor)
{
    constexpr std::size_t minimumVectorPixels = 256;
    return pixels >= minimumVectorPixels && reinterpret_cast<std::uintptr_t>(source) % alignof(Source) == 0
        && reinterpret_cast<std::uintptr_t>(destination) % alignof(float) == 0
        && cv::checkHardwareSupport(CV_CPU_AVX2) && cv::checkHardwareSupport(CV_CPU_SSSE3)
        && std::all_of(factor.begin(), factor.end(), [](double value) { return std::abs(value) <= color::BgrMatrixFactorLimit; });
}

template<bool Planar = false, typename Source>
bool tryStreamColorMatrix(
    const Source* source, float* destination, std::size_t pixels,
    const double* factor)
{
    constexpr std::size_t cacheLineBytes = 64;
    constexpr std::size_t pixelsPerBlock = cacheLineBytes / sizeof(float);
    constexpr std::size_t minimumPixels = 5'000'000;
    constexpr bool defaultRoundingRequired = Planar || std::is_same_v<Source, std::uint8_t>;
    const auto address = reinterpret_cast<std::uintptr_t>(destination);
    if (pixels < minimumPixels || pixels % pixelsPerBlock != 0
        || pixels / pixelsPerBlock > static_cast<std::size_t>((std::numeric_limits<int>::max)())) {
        return false;
    }
    if constexpr (defaultRoundingRequired) {
        // Streaming changes the partition of the original row execution.
        if (!color::defaultMatrixControls()) return false;
    }

    auto* outX = destination;
    auto* outY = destination + pixels;
    auto* outZ = destination + pixels * 2;
    // All three planes have the same alignment. The workers write whole cache
    // lines, and the scalar prefix and tail never share one of those lines.
    const std::size_t prefix = (cacheLineBytes - address % cacheLineBytes) % cacheLineBytes / sizeof(float);
    const auto blockCount = static_cast<int>((pixels - prefix) / pixelsPerBlock);
    const auto scalar = [&](std::size_t begin, std::size_t count) {
        if constexpr (Planar) {
            const auto* green = source + pixels;
            const auto* blue = green + pixels;
            transformPlanarPlane(source, green, blue, outX, begin, count, factor[0], factor[1], factor[2]);
            transformPlanarPlane(source, green, blue, outY, begin, count, factor[3], factor[4], factor[5]);
            transformPlanarPlane(source, green, blue, outZ, begin, count, factor[6], factor[7], factor[8]);
        }
        else {
            transformInterleavedPlane(source, outX, begin, count, factor[0], factor[1], factor[2]);
            transformInterleavedPlane(source, outY, begin, count, factor[3], factor[4], factor[5]);
            transformInterleavedPlane(source, outZ, begin, count, factor[6], factor[7], factor[8]);
        }
    };
    if (prefix != 0) scalar(0, prefix);
    std::atomic<bool> incompatibleWorkers{false};
    cv::parallel_for_(cv::Range(0, blockCount), [&](const cv::Range& range) {
        const auto begin = prefix + static_cast<std::size_t>(range.start) * pixelsPerBlock;
        const auto count = static_cast<std::size_t>(range.size()) * pixelsPerBlock;
        if constexpr (defaultRoundingRequired) {
            if (!color::defaultMatrixControls()) {
                incompatibleWorkers.store(true, std::memory_order_relaxed);
                return;
            }
        }
        if constexpr (Planar) {
            color::matrixPlanarBlocks<true>(source + begin, outX + begin, outY + begin, outZ + begin,
                count, factor, pixels);
        }
        else {
            color::matrixBgrBlocks<true>(source + begin * 3, outX + begin, outY + begin, outZ + begin,
                count, factor);
        }
    }, 4.0 * cv::getNumThreads());
    if constexpr (defaultRoundingRequired) {
        // All stores are fenced before an incompatible worker forces the
        // caller to overwrite the output using the original row partition.
        if (incompatibleWorkers.load(std::memory_order_relaxed)) return false;
    }
    const auto tail = prefix + static_cast<std::size_t>(blockCount) * pixelsPerBlock;
    if (tail != pixels) scalar(tail, pixels - tail);
    return true;
}
#endif

class MatrixColorCalibration final : public ColorCalibrationItem {
public:
    MatrixColorCalibration(
        CalibrationType type,
        std::optional<std::int32_t> configuredBpp,
        std::array<double, 9> coefficient,
        std::array<double, 3> gain,
        bool usesGain)
        : ColorCalibrationItem(type, configuredBpp),
          coefficient_(std::move(coefficient)),
          gain_(std::move(gain)),
          usesGain_(usesGain)
    {
    }

    bool colorTransform(const ExecutionOptions& options, ColorTransform& transform) const override
    {
        transform = { type(), 0, 3, {} };
        for (std::size_t i = 0; i < transform.coefficients.size(); ++i) {
            transform.coefficients[i] = coefficient_[i] / options.exposure[i % 3];
            if (usesGain_) transform.coefficients[i] /= gain_[i % 3];
        }
        return true;
    }

private:
    std::array<double, 9> coefficient_;
    std::array<double, 3> gain_;
    bool usesGain_;
};

template <typename Source>
void writeMatrixColor(const Source* source, float* destination, const ImageView& raw, bool interleavedBgr,
    const std::array<double, 9>& factor)
{
    const std::size_t width = raw.width;
    const std::size_t pixels = width * raw.height;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    const bool useVectors = canVectorizeColorMatrix(source, destination, pixels, factor);
    if (useVectors) {
        if (interleavedBgr && tryStreamColorMatrix(source, destination, pixels, factor.data())) return;
        if constexpr (std::is_same_v<Source, std::uint16_t>) {
            if (!interleavedBgr && tryStreamColorMatrix<true>(source, destination, pixels, factor.data())) return;
        }
    }
    const bool useRowVectors = useVectors && color::defaultMatrixControls();
#endif
    float* const outX = destination;
    float* const outY = destination + pixels;
    float* const outZ = destination + pixels * 2;

    parallelRows(raw.height, [=, &factor](std::uint32_t row) {
        std::size_t begin = static_cast<std::size_t>(row) * width;
        if (interleavedBgr) {
            std::size_t remaining = width;
#if defined(_M_X64) && !defined(_M_ARM64EC)
            const auto vectorPixels = width / 4 * 4;
            if (useRowVectors && vectorPixels != 0 && color::defaultMatrixControls()) {
                color::matrixBgrBlocks<false>(source + begin * 3, outX + begin, outY + begin, outZ + begin,
                    vectorPixels, factor.data());
                begin += vectorPixels;
                remaining -= vectorPixels;
            }
#endif
            transformInterleavedPlane(source, outX, begin, remaining, factor[0], factor[1], factor[2]);
            transformInterleavedPlane(source, outY, begin, remaining, factor[3], factor[4], factor[5]);
            transformInterleavedPlane(source, outZ, begin, remaining, factor[6], factor[7], factor[8]);
            return;
        }

        std::size_t remaining = width;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        const auto vectorPixels = width / 4 * 4;
        if (useRowVectors && vectorPixels != 0 && color::defaultMatrixControls()) {
            color::matrixPlanarBlocks<false>(source + begin, outX + begin, outY + begin, outZ + begin,
                vectorPixels, factor.data(), pixels);
            begin += vectorPixels;
            remaining -= vectorPixels;
        }
#endif
        const Source* const red = source;
        const Source* const green = source + pixels;
        const Source* const blue = source + pixels * 2;
        transformPlanarPlane(red, green, blue, outX, begin, remaining, factor[0], factor[1], factor[2]);
        transformPlanarPlane(red, green, blue, outY, begin, remaining, factor[3], factor[4], factor[5]);
        transformPlanarPlane(red, green, blue, outZ, begin, remaining, factor[6], factor[7], factor[8]);
    });
}

template <typename Source>
void writeColor(const ImageView& raw, bool interleavedBgr, const ColorTransform& transform, float* cieData)
{
    const auto* source = reinterpret_cast<const Source*>(raw.data);
    switch (transform.kind) {
    case 2:
        writeLuminance(source, cieData, raw, transform.coefficients[0]);
        break;
    case 1:
        writeOneColor(source, cieData, raw, interleavedBgr, transform.coefficients);
        break;
    default:
        writeMatrixColor(source, cieData, raw, interleavedBgr, transform.coefficients);
    }
}

std::unique_ptr<CalibrationItem> loadLuminance(const Json& root)
{
    std::array<double, 10> values{};
    readLegacyLumFields(root, values);
    return std::make_unique<LuminanceCalibration>(legacyBitsPerChannel(root), values[6]);
}

std::unique_ptr<CalibrationItem> loadOneColor(const Json& root)
{
    std::array<double, 10> values{};
    readLegacyLumFields(root, values);
    return std::make_unique<OneColorCalibration>(legacyBitsPerChannel(root), values);
}

std::unique_ptr<CalibrationItem> loadFourColor(const Json& root)
{
    // Read all fields, including the historically unused Texp/Gain members,
    // so malformed legacy files fail at the same stage as before.
    std::array<double, 10> common{};
    readLegacyLumFields(root, common);
    std::array<double, 9> coefficient = {
        common[6], common[7], common[8], common[9],
        legacyDouble(root, "e"), legacyDouble(root, "f"),
        legacyDouble(root, "g"), legacyDouble(root, "h"), legacyDouble(root, "i")
    };
    const std::array<double, 3> gain = { common[3], common[4], common[5] };
    return std::make_unique<MatrixColorCalibration>(
        CalibrationType::LumFourColor,
        legacyBitsPerChannel(root),
        std::move(coefficient),
        gain,
        false);
}

std::unique_ptr<CalibrationItem> loadMultiColor(const Json& root)
{
    const auto pa = root.find("pa");
    if (pa == root.end() || !pa->is_array() || pa->empty()) {
        throw std::runtime_error("LumMultiColor member 'pa' must be a non-empty array");
    }
    if (pa->size() < 9) {
        throw std::runtime_error("LumMultiColor member 'pa' must contain at least 9 coefficients");
    }

    std::array<double, 9> coefficient{};
    for (std::size_t index = 0; index < coefficient.size(); ++index) {
        coefficient[index] = legacyFloatAsDouble((*pa)[index], "pa");
    }

    std::array<double, 3> gain{};
    const auto gainValue = root.find("Gain");
    if (gainValue != root.end() && !gainValue->is_null() && !gainValue->is_array()) {
        throw std::runtime_error("LumMultiColor member 'Gain' must be an array");
    }
    for (std::size_t index = 0; index < gain.size(); ++index) {
        if (gainValue != root.end() && gainValue->is_array() && index < gainValue->size()) {
            gain[index] = legacyFloatAsDouble((*gainValue)[index], "Gain");
        }
        // Missing legacy Gain values become zero through JsonCpp::asFloat.
    }

    return std::make_unique<MatrixColorCalibration>(
        CalibrationType::LumMultiColor,
        legacyBitsPerChannel(root),
        std::move(coefficient),
        gain,
        true);
}

} // namespace

#if defined(_M_X64) && !defined(_M_ARM64EC)
bool color::tryStreamBgr24Matrix(const std::uint8_t* source, float* destination, std::size_t pixels,
    const double* factor)
{
    return tryStreamColorMatrix(source, destination, pixels, factor);
}

bool color::tryStreamPlanar16Matrix(const std::uint16_t* source, float* destination, std::size_t pixels,
    const double* factor)
{
    return tryStreamColorMatrix<true>(source, destination, pixels, factor);
}
#endif

// Color consumes the complete frame. ROI and optical-black bounds apply to
// the spatial stages in the calibration plan.
void writeColorTransform(const ImageView& raw, bool interleavedBgr, const ColorTransform& transform, float* cieData)
{
    if (raw.bitsPerChannel == 8) writeColor<std::uint8_t>(raw, interleavedBgr, transform, cieData);
    else writeColor<std::uint16_t>(raw, interleavedBgr, transform, cieData);
}

std::unique_ptr<CalibrationItem> loadColorCalibration(
    CalibrationType type,
    const std::filesystem::path& file,
    std::string& error)
{
    if (type != CalibrationType::Luminance
        && type != CalibrationType::LumOneColor
        && type != CalibrationType::LumFourColor
        && type != CalibrationType::LumMultiColor) {
        return nullptr;
    }

    error.clear();
    try {
        const Json root = readJson(file);
        switch (type) {
        case CalibrationType::Luminance:
            return loadLuminance(root);
        case CalibrationType::LumOneColor:
            return loadOneColor(root);
        case CalibrationType::LumFourColor:
            return loadFourColor(root);
        case CalibrationType::LumMultiColor:
            return loadMultiColor(root);
        default:
            return nullptr;
        }
    }
    catch (const std::exception& exception) {
        error = std::string("Unable to load ") + calibrationName(type)
            + " calibration: " + exception.what();
        return nullptr;
    }
    catch (...) {
        error = std::string("Unable to load ") + calibrationName(type)
            + " calibration: unknown error";
        return nullptr;
    }
}

} // namespace cvcore::calibration

#ifdef _MSC_VER
#pragma float_control(pop)
#endif
