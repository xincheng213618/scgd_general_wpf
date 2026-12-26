// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <memory>
#include <optional>
#include <span>
#include <string>

namespace cvcore::calibration {

// Keep the desktop ABI stable. Newer cvCamera versions assign Lut and AngleShift differently.
enum class CalibrationType : std::int32_t {
    DarkNoise = 0,
    DefectWPoint = 1,
    DefectBPoint = 2,
    DefectPoint = 3,
    Dsnu = 4,
    Uniformity = 5,
    Luminance = 6,
    LumOneColor = 7,
    LumFourColor = 8,
    LumMultiColor = 9,
    LumColor = 10, // Reserved by the legacy ABI; there is no implementation.
    Distortion = 11,
    ColorShift = 12,
    LineArity = 13,
    ColorDiff = 14,
    AngleShift = 15,
    Lut = 16,
};

struct ImageView {
    std::uint32_t width = 0;
    std::uint32_t height = 0;
    std::uint32_t bitsPerChannel = 0;
    std::uint32_t channels = 0;
    std::uint8_t* data = nullptr;
    std::size_t dataLength = 0;
};

struct NonzeroSampleSpan {
    std::size_t first;
    std::size_t end;
};

struct BgrNonzeroRows {
    // One span per RAW row. Columns remain in Uniformity's sensor sample coordinates.
    std::span<const NonzeroSampleSpan> rows;
    std::size_t firstSample = 0;
};

struct ExecutionOptions {
    // Legacy local calibration uses interleaved BGR and rgbType == 0, but the
    // fields remain explicit so the new module does not narrow the old ABI.
    bool interleavedBgr = true;
    std::int32_t rgbType = 0;
    std::array<std::uint32_t, 4> roi{}; // x, y, width, height
    std::array<std::uint32_t, 4> ob{};  // left, right, top, bottom
    std::array<float, 3> exposure{};
    // Internal execution request; the public V1 options layout stays unchanged.
    std::int32_t rawOutputFlip = -99; // -99: none, 0: vertical, 1: horizontal, -1: both
    bool preserveRawLayout = false; // V2 returns corrected RAW in the declared input layout.
    BgrNonzeroRows correctedBgrRows{}; // Set only for the Distortion immediately after the fused map pair.
};

struct ColorTransform {
    CalibrationType type = CalibrationType::LumFourColor;
    std::int32_t kind = 0; // 0: 3x3 matrix, 1: legacy one-color a/b/c/d, 2: luminance
    std::int32_t channels = 3;
    std::array<double, 9> coefficients{}; // effective factors, including exposure/gain
};

void writeColorTransform(const ImageView& raw, bool interleavedBgr, const ColorTransform& transform, float* cieData);

class CalibrationItem {
public:
    virtual ~CalibrationItem() = default;

    [[nodiscard]] virtual CalibrationType type() const noexcept = 0;
    [[nodiscard]] virtual bool isColorTransform() const noexcept { return false; }
    [[nodiscard]] virtual std::optional<std::int32_t> requiredInputDepth() const noexcept { return {}; }
    [[nodiscard]] virtual bool colorTransform(const ExecutionOptions&, ColorTransform&) const { return false; }
    [[nodiscard]] virtual bool prepareColorTransform(
        const ImageView&, const ExecutionOptions&, ColorTransform&, std::string&) const { return false; }
    [[nodiscard]] virtual bool requiresDistinctOutput() const noexcept { return false; }
    [[nodiscard]] virtual bool supportsDistinctOutput() const noexcept
    {
        return requiresDistinctOutput();
    }

    // Process-file-cache hooks. Stateless items may be used directly by
    // independent contexts. Stateful geometric items instead return a fresh
    // executor whose immutable OpenCV maps share the prototype's storage.
    [[nodiscard]] virtual bool shareInstanceAcrossContexts() const noexcept { return false; }
    [[nodiscard]] virtual std::unique_ptr<CalibrationItem> cloneForContext() const { return nullptr; }
    [[nodiscard]] virtual std::uint64_t cacheFootprintBytes() const noexcept { return 0; }

    // Basic items mutate RAW in place. Color items write planar float XYZ to
    // cieData (X plane, then Y, then Z); Luminance writes the first plane.
    virtual bool apply(
        const ImageView& raw,
        float* cieData,
        const ExecutionOptions& options,
        std::string& error) = 0;

    // Optional exact fast paths. A requested output flip must be included in
    // the result; false must leave RAW untouched for the ordinary fallback.
    virtual bool tryApplyWithFlip(const ImageView&, const ExecutionOptions&) const
    {
        return false;
    }

    virtual bool tryApplyWithNext(
        const CalibrationItem&, const ImageView&, const ExecutionOptions&) const
    {
        return false;
    }

    // Geometric transforms whose output depends on pixels that may be
    // overwritten require this path. Map corrections also implement it so a
    // read-only caller buffer can be corrected directly into a work/output
    // buffer without first materializing an unchanged full-frame copy.
    virtual bool applyOutOfPlace(
        const ImageView& source,
        const ImageView& destination,
        const ExecutionOptions& options,
        std::string& error)
    {
        error = "Calibration does not support a distinct output buffer";
        return false;
    }

    // An exact leading pair may fill the context's distinct RAW scratch.
    virtual bool tryApplyWithNextTo(const CalibrationItem&, const ImageView&,
        const ImageView&, const ExecutionOptions&) const
    {
        return false;
    }

    // Optionally materialize DSNU, ordered DefectPoint and Uniformity into one destination.
    virtual bool tryApplyWithDefectsTo(const CalibrationItem&, const CalibrationItem&,
        const ImageView&, const ImageView&, const ExecutionOptions&) const
    {
        return false;
    }

    // Exact edge spans used when this item completed an adjacent fused map pair.
    virtual BgrNonzeroRows nonzeroBgrRows(const ImageView&, const ExecutionOptions&) const noexcept
    {
        return {};
    }

    // A preflight before seeding scratch for geometry that can consume the flip.
    virtual bool canFuseRawFlip(const ImageView&, const ImageView&, const ExecutionOptions&) const
    {
        return false;
    }
};

[[nodiscard]] bool isColorCalibration(CalibrationType type) noexcept;
[[nodiscard]] bool isSupportedCalibration(CalibrationType type) noexcept;

// Each group owns only its algorithms. The context tries the matching group;
// nullptr with an empty error means "not handled by this group".
std::unique_ptr<CalibrationItem> loadBasicCalibration(
    CalibrationType type,
    const std::filesystem::path& file,
    std::string& error);

using CalibrationFileDigest = std::array<std::uint8_t, 32>;
enum class MapSourceMatch { Equal, Different, Error };

// Pins one opened map revision across comparison and any necessary reload.
class VerifiedMapSource {
public:
    virtual ~VerifiedMapSource() = default;
    virtual MapSourceMatch compare(const CalibrationItem&, std::string&) = 0;
    virtual std::unique_ptr<CalibrationItem> load(CalibrationFileDigest&, std::string&) = 0;
};

std::unique_ptr<VerifiedMapSource> openVerifiedMapSource(
    CalibrationType type,
    const std::filesystem::path& file,
    std::string& error);

std::unique_ptr<CalibrationItem> loadColorCalibration(
    CalibrationType type,
    const std::filesystem::path& file,
    std::string& error);

std::unique_ptr<CalibrationItem> loadGeometricCalibration(
    CalibrationType type,
    const std::filesystem::path& file,
    std::string& error);

} // namespace cvcore::calibration
