// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "calibration_geometric.h"

#include <opencv2/calib3d.hpp>
#include <opencv2/core.hpp>
#include <opencv2/imgproc.hpp>

#include <nlohmann/json.hpp>

#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <fstream>
#include <limits>
#include <memory>
#include <mutex>
#include <new>
#include <string>
#include <type_traits>
#include <utility>
#include <vector>

#if defined(_M_X64)
#include <immintrin.h>
#endif

namespace cvcore::calibration {
namespace {

using json = nlohmann::json;

bool readJson(const std::filesystem::path& file, json& root, std::string& error)
{
    std::ifstream stream(file, std::ios::binary);
    if (!stream) {
        error = "Unable to open calibration file";
        return false;
    }

    try {
        stream >> root;
    }
    catch (const json::exception& exception) {
        error = "Invalid calibration JSON: " + std::string(exception.what());
        return false;
    }

    if (!root.is_object()) {
        error = "Calibration JSON root must be an object";
        return false;
    }
    return true;
}

bool readInt(const json& root, const char* key, int& value, std::string& error)
{
    const auto iterator = root.find(key);
    if (iterator == root.end() || !iterator->is_number()) {
        error = std::string("Missing numeric calibration field: ") + key;
        return false;
    }

    const double candidate = iterator->get<double>();
    if (!std::isfinite(candidate)
        || candidate < static_cast<double>((std::numeric_limits<int>::min)())
        || candidate > static_cast<double>((std::numeric_limits<int>::max)())) {
        error = std::string("Calibration field is outside the integer range: ") + key;
        return false;
    }
    value = static_cast<int>(candidate);
    return true;
}

bool readDouble(const json& root, const char* key, double& value, std::string& error)
{
    const auto iterator = root.find(key);
    if (iterator == root.end() || !iterator->is_number()) {
        error = std::string("Missing numeric calibration field: ") + key;
        return false;
    }
    value = iterator->get<double>();
    if (!std::isfinite(value)) {
        error = std::string("Calibration field must be finite: ") + key;
        return false;
    }
    return true;
}

bool readDoubleArray(
    const json& root,
    const char* key,
    std::vector<double>& values,
    std::string& error)
{
    const auto iterator = root.find(key);
    if (iterator == root.end() || !iterator->is_array()) {
        error = std::string("Missing calibration array: ") + key;
        return false;
    }

    values.clear();
    values.reserve(iterator->size());
    for (const auto& entry : *iterator) {
        if (!entry.is_number()) {
            error = std::string("Calibration array contains a non-number: ") + key;
            return false;
        }
        const double value = entry.get<double>();
        if (!std::isfinite(value)) {
            error = std::string("Calibration array contains a non-finite value: ") + key;
            return false;
        }
        values.push_back(value);
    }
    return true;
}

int imageType(const ImageView& image)
{
    const int depth = image.bitsPerChannel == 8 ? CV_8U : CV_16U;
    return CV_MAKETYPE(depth, static_cast<int>(image.channels));
}

std::size_t imageByteCount(const ImageView& image)
{
    return static_cast<std::size_t>(image.width)
        * static_cast<std::size_t>(image.height)
        * static_cast<std::size_t>(image.channels)
        * static_cast<std::size_t>(image.bitsPerChannel / 8);
}

bool validCvDimensions(const ImageView& image, std::string& error)
{
    if (image.width > static_cast<std::uint32_t>((std::numeric_limits<int>::max)())
        || image.height > static_cast<std::uint32_t>((std::numeric_limits<int>::max)())) {
        error = "Image dimensions exceed OpenCV's integer range";
        return false;
    }
    return true;
}

bool copyResultToRaw(const cv::Mat& result, const ImageView& raw, std::string& error)
{
    if (result.cols != static_cast<int>(raw.width)
        || result.rows != static_cast<int>(raw.height)
        || result.type() != imageType(raw)) {
        error = "Calibration result layout does not match the in-place RAW buffer";
        return false;
    }
    if (!result.isContinuous()) {
        error = "Calibration result is not contiguous";
        return false;
    }
    std::memcpy(raw.data, result.data, imageByteCount(raw));
    return true;
}

bool validDistinctOutput(
    const ImageView& source,
    const ImageView& destination,
    std::string& error)
{
    if (source.data == destination.data) {
        error = "Geometric calibration requires distinct source and destination buffers";
        return false;
    }
    if (destination.data == nullptr
        || source.width != destination.width
        || source.height != destination.height
        || source.bitsPerChannel != destination.bitsPerChannel
        || source.channels != destination.channels
        || destination.dataLength < imageByteCount(source)) {
        error = "Geometric calibration output layout does not match its source";
        return false;
    }
    return true;
}

bool validLegacyRoi(
    const ExecutionOptions& options,
    int fullWidth,
    int fullHeight)
{
    const auto x = static_cast<std::uint64_t>(options.roi[0]);
    const auto y = static_cast<std::uint64_t>(options.roi[1]);
    const auto width = static_cast<std::uint64_t>(options.roi[2]);
    const auto height = static_cast<std::uint64_t>(options.roi[3]);
    return width != 0 && height != 0
        && x + width < static_cast<std::uint64_t>(fullWidth)
        && y + height < static_cast<std::uint64_t>(fullHeight);
}

struct FixedMapPixel {
    int x;
    int y;
    std::uint16_t fraction;
};

struct FixedMatMaps {
    const cv::Mat& coordinates;
    const cv::Mat& interpolation;

    bool validFor(cv::Size size) const
    {
        return coordinates.type() == CV_16SC2 && interpolation.type() == CV_16UC1
            && coordinates.size() == size && interpolation.size() == size;
    }

    struct Row {
        const cv::Vec2s* coordinates;
        const std::uint16_t* interpolation;
        FixedMapPixel at(int column) const noexcept
        {
            return {coordinates[column][0], coordinates[column][1], interpolation[column]};
        }
    };

    Row row(int y) const
    {
        return {coordinates.ptr<cv::Vec2s>(y), interpolation.ptr<std::uint16_t>(y)};
    }
};

bool supportsFixedMapRemap()
{
    static const bool supported = cv::getVersionString() == "5.0.0";
    return supported;
}

// Narrow groups retain exactly seven bits for X relative to the anchor and its
// column, seven for Y relative to the anchor, and ten for the fraction.
// Irregular bands retain the original two 11-bit offsets and 10-bit fraction.
class PackedFixedMaps {
    static constexpr int narrowColumns = 128;
    static constexpr int wideColumns = 256;
    static constexpr std::size_t padding = sizeof(std::uint32_t);
    static_assert(cv::INTER_TAB_SIZE2 == 1024);

    struct Run {
        std::uint16_t end;
        cv::Vec2s origin;
    };
    static_assert(sizeof(Run) == 6);

    struct Band {
        std::unique_ptr<std::uint8_t[]> words;
        std::unique_ptr<cv::Vec2s[]> anchors;
        bool narrow = false;
    };

    int groupCount(int columns) const noexcept { return (size_.width + columns - 1) / columns; }

    static consteval int groupColumns(bool narrow) { return narrow ? narrowColumns : wideColumns; }
    static consteval int sampleBytes(bool narrow) { return narrow ? 3 : 4; }
    static consteval int offsetBits(bool narrow) { return narrow ? 7 : 11; }

public:
    static constexpr int bandRows = 16;

    explicit PackedFixedMaps(cv::Size size, bool allocateBands = true)
        : size_(size)
        , bands_(allocateBands ? static_cast<std::size_t>(1 + (size.height - 1) / bandRows) : 0)
        , allowNarrow_(cv::checkHardwareSupport(CV_CPU_AVX2))
    {
    }

    cv::Size size() const noexcept { return size_; }
    bool validFor(cv::Size size) const noexcept { return size_ == size; }
    bool hasRuns() const noexcept { return !runs_.empty(); }
    const cv::Mat& runFractions() const noexcept { return runFractions_; }

    static std::shared_ptr<const PackedFixedMaps> tryCreateRuns(const cv::Mat& coordinates,
        const cv::Mat& interpolation)
    {
        constexpr std::size_t minimumPixels = 5'000'000;
        constexpr int limit = (std::numeric_limits<short>::max)();
        const auto size = coordinates.size();
        if (coordinates.total() < minimumPixels || size.width >= limit || size.height >= limit
            || coordinates.type() != CV_16SC2 || interpolation.type() != CV_16UC1 || interpolation.size() != size
            || !supportsFixedMapRemap() || !cv::checkHardwareSupport(CV_CPU_AVX2) || cv::getNumThreads() < 4) {
            return {};
        }
        // Prefer the dense renderer for models without long regular coordinates.
        const auto maximumRuns = coordinates.total() / 32;
        try {
            std::vector<std::vector<Run>> rowRuns(size.height);
            std::atomic<std::size_t> count = 0;
            cv::parallel_for_(cv::Range(0, size.height), [&](const cv::Range& range) {
                for (int y = range.start; y < range.end && count.load(std::memory_order_relaxed) < maximumRuns; ++y) {
                    auto& runs = rowRuns[y];
                    describeRuns(coordinates.ptr<cv::Vec2s>(y), size.width, runs);
                    count.fetch_add(runs.size(), std::memory_order_relaxed);
                }
            }, 2.0 * cv::getNumThreads());
            if (count.load(std::memory_order_relaxed) >= maximumRuns) return {};
            auto result = std::make_shared<PackedFixedMaps>(size, false);
            result->runs_.reserve(count.load(std::memory_order_relaxed));
            result->runOffsets_.reserve(static_cast<std::size_t>(size.height) + 1);
            for (const auto& row : rowRuns) {
                result->runOffsets_.push_back(static_cast<std::uint32_t>(result->runs_.size()));
                result->runs_.insert(result->runs_.end(), row.begin(), row.end());
            }
            result->runOffsets_.push_back(static_cast<std::uint32_t>(result->runs_.size()));
            result->runFractions_ = interpolation;
            return result;
        }
        catch (const std::bad_alloc&) {
            return {};
        }
        catch (const cv::Exception& ex) {
            if (ex.code != cv::Error::StsNoMem) throw;
            return {};
        }
    }

    std::uint64_t footprintBytes() const noexcept
    {
        if (hasRuns()) {
            return sizeof(*this) + runs_.capacity() * sizeof(Run) + runOffsets_.capacity() * sizeof(std::uint32_t)
                + static_cast<std::uint64_t>(runFractions_.total()) * runFractions_.elemSize();
        }
        std::uint64_t bytes = sizeof(*this) + bands_.capacity() * sizeof(Band);
        for (std::size_t i = 0; i < bands_.size(); ++i) {
            const int rows = (std::min)(bandRows, size_.height - static_cast<int>(i) * bandRows);
            const auto& band = bands_[i];
            bytes += static_cast<std::uint64_t>(rows) * (band.narrow
                ? size_.width * sampleBytes(true) + groupCount(narrowColumns) * sizeof(cv::Vec2s)
                : size_.width * sampleBytes(false) + groupCount(wideColumns) * sizeof(cv::Vec2s)) + padding;
        }
        return bytes;
    }

    bool packBand(int first, const cv::Mat& coordinates, const cv::Mat& interpolation)
    {
        auto& band = bands_[first / bandRows];
        return (allowNarrow_ && pack<true>(band, coordinates, interpolation))
            || pack<false>(band, coordinates, interpolation);
    }

    struct Row {
        const std::uint8_t* words;
        const cv::Vec2s* anchors;
        bool narrow;

        template<bool Narrow>
        FixedMapPixel at(int column) const noexcept
        {
            constexpr int columns = groupColumns(Narrow);
            constexpr int bits = offsetBits(Narrow), bias = 1 << (bits - 1);
            constexpr std::uint32_t mask = (1 << bits) - 1;
            auto word = std::uint32_t{};
            std::memcpy(&word, words + static_cast<std::size_t>(column) * sampleBytes(Narrow), sizeof(word));
            const auto origin = anchors[column / columns];
            const int x = origin[0] + static_cast<int>(word & mask);
            const int y = origin[1] + static_cast<int>((word >> bits) & mask);
            const auto fraction = static_cast<std::uint16_t>((word >> (2 * bits)) & (cv::INTER_TAB_SIZE2 - 1));
            if constexpr (Narrow) return {x + column, y, fraction};
            else return {x - bias, y - bias, fraction};
        }

        FixedMapPixel at(int column) const noexcept
        {
            return narrow ? at<true>(column) : at<false>(column);
        }
    };

    Row row(int y) const noexcept
    {
        const auto& band = bands_[y / bandRows];
        const int inBand = y % bandRows;
        const auto rowSamples = static_cast<std::size_t>(inBand) * size_.width;
        return band.narrow
            ? Row{band.words.get() + rowSamples * sampleBytes(true),
                band.anchors.get() + inBand * groupCount(narrowColumns), true}
            : Row{band.words.get() + rowSamples * sampleBytes(false),
                band.anchors.get() + inBand * groupCount(wideColumns), false};
    }

    template<bool Narrow>
    struct TypedRow {
        Row data;
        FixedMapPixel at(int column) const noexcept { return data.at<Narrow>(column); }
    };

    struct RunRow {
        const Run* first;
        const Run* limit;
        const std::uint16_t* fractions;
        mutable const Run* active;
        mutable int start = 0;

        FixedMapPixel at(int column) const noexcept
        {
            if (column < start || column >= active->end) {
                if (column == active->end && active + 1 < limit) ++active;
                else active = std::upper_bound(first, limit, column,
                    [](int x, const Run& run) { return x < run.end; });
                start = active == first ? 0 : (active - 1)->end;
            }
            return {active->origin[0] + column - start, active->origin[1], fractions[column]};
        }
    };

    RunRow runRow(int y) const noexcept
    {
        const auto* first = runs_.data() + runOffsets_[y];
        const auto* end = runs_.data() + runOffsets_[y + 1];
        return {first, end, runFractions_.ptr<std::uint16_t>(y), first};
    }

    template<typename Callback>
    void visitRow(int y, const Callback& apply) const
    {
        if (hasRuns()) {
            apply(runRow(y));
            return;
        }
        const auto values = row(y);
        if (values.narrow) apply(TypedRow<true>{values});
        else apply(TypedRow<false>{values});
    }

    void unpackRow(int y, cv::Vec2s* coordinates, std::uint16_t* interpolation) const
    {
        const auto values = row(y);
        if (values.narrow) {
            unpack<true>(values, coordinates, interpolation);
        }
        else {
            unpack<false>(values, coordinates, interpolation);
        }
    }

    void restoreRunCoordinates(int y, cv::Vec2s* output) const noexcept
    {
        const auto row = runRow(y);
        int column = 0;
        for (const auto* run = row.first; run != row.limit; ++run) {
            int x = run->origin[0];
#if defined(_M_X64)
            const int first = column;
            const auto ramp = _mm_setr_epi32(0, 1, 2, 3);
            const auto step = _mm_set1_epi32(4);
            const auto yBits = _mm_set1_epi32(std::bit_cast<std::int32_t>(
                static_cast<std::uint32_t>(static_cast<std::uint16_t>(run->origin[1])) << 16));
            const auto low = _mm_set1_epi32(0xffff);
            auto samples = _mm_add_epi32(_mm_set1_epi32(x), ramp);
            for (; column + 4 <= run->end; column += 4) {
                _mm_storeu_si128(reinterpret_cast<__m128i*>(output + column),
                    _mm_or_si128(_mm_and_si128(samples, low), yBits));
                samples = _mm_add_epi32(samples, step);
            }
            x += column - first;
#endif
            for (; column < run->end; ++column, ++x)
                output[column] = cv::Vec2s(static_cast<short>(x), run->origin[1]);
        }
    }

private:
    static void describeRuns(const cv::Vec2s* coordinates, int width, std::vector<Run>& runs)
    {
        int start = 0, column = 1;
        const auto endRun = [&](int end) {
            runs.push_back({static_cast<std::uint16_t>(end), coordinates[start]});
            start = end;
        };
#if defined(_M_X64)
        const auto low = _mm_set1_epi32(0xffff);
        const auto highest = _mm_set1_epi32((std::numeric_limits<short>::max)());
        const auto step = _mm_set1_epi32(1);
        for (; column + 4 <= width; column += 4) {
            const auto previous = _mm_loadu_si128(reinterpret_cast<const __m128i*>(coordinates + column - 1));
            const auto next = _mm_loadu_si128(reinterpret_cast<const __m128i*>(coordinates + column));
            const auto consecutive = _mm_cmpeq_epi32(_mm_add_epi16(previous, step), next);
            const auto wrap = _mm_cmpeq_epi32(_mm_and_si128(previous, low), highest);
            auto changes = static_cast<unsigned>(~_mm_movemask_ps(_mm_castsi128_ps(_mm_andnot_si128(wrap, consecutive)))) & 15U;
            for (; changes; changes &= changes - 1)
                endRun(column + std::countr_zero(changes));
        }
#endif
        for (; column < width; ++column) {
            if (coordinates[column][0] != coordinates[column - 1][0] + 1
                || coordinates[column][1] != coordinates[column - 1][1])
                endRun(column);
        }
        endRun(width);
    }

    template<bool Narrow>
    bool pack(Band& result, const cv::Mat& coordinates, const cv::Mat& interpolation)
    {
        constexpr int columns = groupColumns(Narrow);
        constexpr int bytes = sampleBytes(Narrow);
        constexpr int bits = offsetBits(Narrow), bias = 1 << (bits - 1);
        constexpr std::uint32_t mask = (1 << bits) - 1;
        const int groups = groupCount(columns);
        const auto rowBytes = static_cast<std::size_t>(size_.width) * bytes;
        Band band{std::make_unique_for_overwrite<std::uint8_t[]>(coordinates.rows * rowBytes + padding),
            std::make_unique_for_overwrite<cv::Vec2s[]>(static_cast<std::size_t>(coordinates.rows) * groups), Narrow};
#if defined(_M_X64)
        const auto coordinateBits = _mm_set1_epi32(mask);
        const auto fractionBits = _mm_set1_epi32(cv::INTER_TAB_SIZE2 - 1);
        const auto zero = _mm_setzero_si128();
        const auto ramp = _mm_setr_epi32(0, 1, 2, 3);
        const auto packBytes = _mm_setr_epi8(0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, -1, -1, -1, -1);
#endif
        for (int y = 0; y < coordinates.rows; ++y) {
            const auto* positions = coordinates.ptr<cv::Vec2s>(y);
            const auto* fractions = interpolation.ptr<std::uint16_t>(y);
            auto* rowWords = band.words.get() + static_cast<std::size_t>(y) * rowBytes;
            auto* anchors = band.anchors.get() + y * groups;
            for (int group = 0; group < groups; ++group) {
                const int start = group * columns;
                const int end = (std::min)(start + columns, size_.width);
                const auto origin = positions[start];
                if constexpr (Narrow) {
                    const int xAnchor = origin[0] - start - bias;
                    const int yAnchor = origin[1] - bias;
                    constexpr int minimumAnchor = (std::numeric_limits<short>::min)();
                    if (xAnchor < minimumAnchor || yAnchor < minimumAnchor) return false;
                    anchors[group] = cv::Vec2s(static_cast<short>(xAnchor), static_cast<short>(yAnchor));
                }
                else {
                    anchors[group] = origin;
                }
                int column = start;
#if defined(_M_X64)
                const auto offsetX = _mm_set1_epi32(bias - origin[0]);
                const auto offsetY = _mm_set1_epi32(bias - origin[1]);
                for (; column + 4 <= end; column += 4) {
                    const auto xy = _mm_loadu_si128(reinterpret_cast<const __m128i*>(positions + column));
                    auto x = _mm_add_epi32(_mm_srai_epi32(_mm_slli_epi32(xy, 16), 16), offsetX);
                    if constexpr (Narrow) {
                        x = _mm_sub_epi32(x, _mm_add_epi32(_mm_set1_epi32(column - start), ramp));
                    }
                    const auto yOffset = _mm_add_epi32(_mm_srai_epi32(xy, 16), offsetY);
                    const auto frac = _mm_unpacklo_epi16(
                        _mm_loadl_epi64(reinterpret_cast<const __m128i*>(fractions + column)), zero);
                    const auto invalid = _mm_or_si128(
                        _mm_andnot_si128(coordinateBits, _mm_or_si128(x, yOffset)),
                        _mm_andnot_si128(fractionBits, frac));
                    if (_mm_movemask_epi8(_mm_cmpeq_epi32(invalid, zero)) != 0xffff) return false;
                    auto word = _mm_or_si128(x, _mm_or_si128(_mm_slli_epi32(yOffset, bits), _mm_slli_epi32(frac, 2 * bits)));
                    if constexpr (Narrow) word = _mm_shuffle_epi8(word, packBytes);
                    _mm_storeu_si128(reinterpret_cast<__m128i*>(rowWords + static_cast<std::size_t>(column) * bytes), word);
                }
#endif
                for (; column < end; ++column) {
                    const auto x = static_cast<std::uint32_t>(positions[column][0] - origin[0] + bias
                        - (Narrow ? column - start : 0));
                    const auto yOffset = static_cast<std::uint32_t>(positions[column][1] - origin[1] + bias);
                    const auto fraction = fractions[column];
                    if ((x | yOffset) > mask || fraction >= cv::INTER_TAB_SIZE2) return false;
                    const auto word = x | (yOffset << bits) | (static_cast<std::uint32_t>(fraction) << (2 * bits));
                    std::memcpy(rowWords + static_cast<std::size_t>(column) * bytes, &word, bytes);
                }
            }
        }
        // The final narrow SIMD store and decoder's 4th byte may use the padding.
        std::memset(band.words.get() + coordinates.rows * rowBytes, 0, padding);
        result = std::move(band);
        return true;
    }

    template<bool Narrow>
    void unpack(const Row& values, cv::Vec2s* coordinates, std::uint16_t* interpolation) const
    {
        constexpr int columns = groupColumns(Narrow);
        constexpr int bytes = sampleBytes(Narrow);
        constexpr int bits = offsetBits(Narrow), bias = 1 << (bits - 1);
        const int groups = groupCount(columns);
#if defined(_M_X64)
        const auto mask = _mm_set1_epi32((1 << bits) - 1);
        const auto ramp = _mm_setr_epi32(0, 1, 2, 3);
        const auto expand = _mm_setr_epi8(0, 1, 2, -1, 3, 4, 5, -1, 6, 7, 8, -1, 9, 10, 11, -1);
        const auto valuesAt = [&](int column) {
            const auto word = _mm_loadu_si128(reinterpret_cast<const __m128i*>(values.words + static_cast<std::size_t>(column) * bytes));
            if constexpr (Narrow) return _mm_shuffle_epi8(word, expand);
            else return word;
        };
#endif
        for (int group = 0; group < groups; ++group) {
            const int start = group * columns;
            const int end = (std::min)(start + columns, size_.width);
            int column = start;
#if defined(_M_X64)
            const auto origin = values.anchors[group];
            const auto offsetX = _mm_set1_epi32(Narrow ? origin[0] : origin[0] - bias);
            const auto offsetY = _mm_set1_epi32(Narrow ? origin[1] : origin[1] - bias);
            for (; column + 8 <= end; column += 8) {
                const auto first = valuesAt(column);
                const auto second = valuesAt(column + 4);
                auto firstX = _mm_add_epi32(offsetX, _mm_and_si128(first, mask));
                auto secondX = _mm_add_epi32(offsetX, _mm_and_si128(second, mask));
                if constexpr (Narrow) {
                    const auto columns = _mm_add_epi32(_mm_set1_epi32(column), ramp);
                    firstX = _mm_add_epi32(firstX, columns);
                    secondX = _mm_add_epi32(secondX, _mm_add_epi32(columns, _mm_set1_epi32(4)));
                }
                const auto x = _mm_packs_epi32(firstX, secondX);
                const auto y = _mm_packs_epi32(
                    _mm_add_epi32(offsetY, _mm_and_si128(_mm_srli_epi32(first, bits), mask)),
                    _mm_add_epi32(offsetY, _mm_and_si128(_mm_srli_epi32(second, bits), mask)));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(coordinates + column), _mm_unpacklo_epi16(x, y));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(coordinates + column + 4), _mm_unpackhi_epi16(x, y));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(interpolation + column),
                    _mm_packs_epi32(_mm_srli_epi32(first, 2 * bits), _mm_srli_epi32(second, 2 * bits)));
            }
#endif
            for (; column < end; ++column) {
                const auto pixel = values.at<Narrow>(column);
                coordinates[column] = cv::Vec2s(static_cast<short>(pixel.x), static_cast<short>(pixel.y));
                interpolation[column] = pixel.fraction;
            }
        }
    }

    cv::Size size_;
    std::vector<Band> bands_;
    bool allowNarrow_;
    std::vector<Run> runs_;
    std::vector<std::uint32_t> runOffsets_;
    cv::Mat runFractions_;
};

void remapPackedBands(const cv::Mat& source, cv::Mat& destination, const PackedFixedMaps& packed)
{
    const int threads = cv::getNumThreads();
    constexpr int largeBandRows = 16;
    constexpr std::size_t largeBandScratchLimit = 16 * 1024 * 1024;
    // Limit the combined scratch footprint for wide images with many workers.
    const auto largeBandScratch = static_cast<std::size_t>(destination.cols) * largeBandRows
        * (sizeof(cv::Vec2s) + sizeof(std::uint16_t)) * (std::max)(1, threads);
    const int bandRows = largeBandScratch > largeBandScratchLimit ? 4 : largeBandRows;
    cv::parallel_for_(cv::Range(0, 1 + (destination.rows - 1) / bandRows), [&](const cv::Range& range) {
        const int scratchRows = (std::min)(bandRows, destination.rows);
        cv::Mat coordinates(scratchRows, destination.cols, CV_16SC2);
        cv::Mat interpolation(scratchRows, destination.cols, CV_16UC1);
        for (int band = range.start; band < range.end; ++band) {
            const int first = band * bandRows;
            const int rows = (std::min)(bandRows, destination.rows - first);
            for (int y = 0; y < rows; ++y) {
                packed.unpackRow(first + y, coordinates.ptr<cv::Vec2s>(y), interpolation.ptr<std::uint16_t>(y));
            }
            auto outputBand = destination.rowRange(first, first + rows);
            cv::remap(source, outputBand, coordinates.rowRange(0, rows), interpolation.rowRange(0, rows),
                cv::INTER_LINEAR, cv::BORDER_CONSTANT);
        }
    }, threads);
}

#if defined(_M_X64)
template<typename Maps>
bool canRemapFixedBgr16(cv::Size source, cv::Size result, const Maps& maps)
{
    // Keep the fixed-map interpolation and float rounding verified against OpenCV 5.0.0.
    constexpr auto maximumDimension = (std::numeric_limits<short>::max)();
    constexpr std::size_t minimumPixels = 5'000'000;
    return supportsFixedMapRemap() && cv::useOptimized() && source.width >= 3 && source.height >= 2
        && source.width < maximumDimension && source.height < maximumDimension
        && result.width < maximumDimension && result.height < maximumDimension
        && static_cast<std::size_t>(result.area()) >= minimumPixels
        && maps.validFor(result);
}

const auto& fixedRemapWeights()
{
    static const auto weights = [] {
        constexpr auto scale = static_cast<float>(cv::INTER_TAB_SIZE);
        std::array<cv::Vec4f, cv::INTER_TAB_SIZE2> table;
        for (int i = 0; i != cv::INTER_TAB_SIZE2; ++i) {
            const float u = static_cast<float>(i % cv::INTER_TAB_SIZE) / scale;
            const float v = static_cast<float>(i / cv::INTER_TAB_SIZE) / scale;
            table[i] = cv::Vec4f((1.0F - u) * (1.0F - v), u * (1.0F - v), (1.0F - u) * v, u * v);
        }
        return table;
    }();
    return weights;
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
template<typename Sample, int Channels>
void remapRunBorderPixel(const cv::Mat& source, Sample* output, int x, int y, std::uint16_t fraction)
{
    fraction &= cv::INTER_TAB_SIZE2 - 1;
    static constexpr Sample zero[Channels]{};
    const auto pixel = [&](int column, int row) -> const Sample* {
        return static_cast<unsigned>(column) < static_cast<unsigned>(source.cols)
                && static_cast<unsigned>(row) < static_cast<unsigned>(source.rows)
            ? source.ptr<Sample>(row) + column * Channels : zero;
    };
    const auto* a = pixel(x, y);
    const auto* b = pixel(x + 1, y);
    const auto* c = pixel(x, y + 1);
    const auto* d = pixel(x + 1, y + 1);
    if constexpr (sizeof(Sample) == 2) {
        const auto& f = fixedRemapWeights()[fraction];
        output[0] = cv::saturate_cast<Sample>(a[0] * f[0] + b[0] * f[1] + c[0] * f[2] + d[0] * f[3]);
    }
    else {
        const int u = fraction & 31, v = fraction >> 5;
        const int w00 = (32 - u) * (32 - v), w01 = u * (32 - v), w10 = (32 - u) * v, w11 = u * v;
        // Float fractions are exact multiples of 1/1024. OpenCV's 15-bit
        // table adjustment at an integer location cannot change 8-bit rounding.
        for (int channel = 0; channel < Channels; ++channel)
            output[channel] = static_cast<Sample>((a[channel] * w00 + b[channel] * w01
                + c[channel] * w10 + d[channel] * w11 + 512) >> 10);
    }
}

template<typename Sample>
void remapRunMonoEight(const Sample* top, const Sample* bottom, const std::uint16_t* indices, Sample* destination)
{
    const auto weights = _mm256_cvtepu16_epi32(_mm_loadu_si128(reinterpret_cast<const __m128i*>(indices)));
    const auto ix = _mm256_and_si256(weights, _mm256_set1_epi32(31));
    const auto iy = _mm256_and_si256(_mm256_srli_epi32(weights, 5), _mm256_set1_epi32(31));
    if constexpr (sizeof(Sample) == 2) {
        const auto bin = _mm256_set1_ps(1.0F / 32);
        const auto one = _mm256_set1_ps(1.0F);
        const auto mx = _mm256_mul_ps(_mm256_cvtepi32_ps(ix), bin);
        const auto my = _mm256_mul_ps(_mm256_cvtepi32_ps(iy), bin);
        const auto rx = _mm256_sub_ps(one, mx);
        const auto ry = _mm256_sub_ps(one, my);
        const auto load = [](const Sample* p) {
            return _mm256_cvtepi32_ps(_mm256_cvtepu16_epi32(_mm_loadu_si128(reinterpret_cast<const __m128i*>(p))));
        };
        const auto a = _mm256_mul_ps(load(top), _mm256_mul_ps(rx, ry));
        const auto b = _mm256_mul_ps(load(top + 1), _mm256_mul_ps(mx, ry));
        const auto c = _mm256_mul_ps(load(bottom), _mm256_mul_ps(rx, my));
        const auto d = _mm256_mul_ps(load(bottom + 1), _mm256_mul_ps(mx, my));
        const auto values = _mm256_cvtps_epi32(_mm256_add_ps(_mm256_add_ps(_mm256_add_ps(a, b), c), d));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(destination),
            _mm_packus_epi32(_mm256_castsi256_si128(values), _mm256_extracti128_si256(values, 1)));
    }
    else {
        const auto steps = _mm256_set1_epi32(32);
        const auto rx = _mm256_sub_epi32(steps, ix);
        const auto ry = _mm256_sub_epi32(steps, iy);
        const auto load = [](const Sample* p) {
            return _mm256_cvtepu8_epi32(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(p)));
        };
        const auto a = _mm256_mullo_epi32(load(top), _mm256_mullo_epi32(rx, ry));
        const auto b = _mm256_mullo_epi32(load(top + 1), _mm256_mullo_epi32(ix, ry));
        const auto c = _mm256_mullo_epi32(load(bottom), _mm256_mullo_epi32(rx, iy));
        const auto d = _mm256_mullo_epi32(load(bottom + 1), _mm256_mullo_epi32(ix, iy));
        const auto values = _mm256_srli_epi32(_mm256_add_epi32(_mm256_add_epi32(_mm256_add_epi32(a, b),
            _mm256_add_epi32(c, d)), _mm256_set1_epi32(512)), 10);
        const auto narrow = _mm_packus_epi32(_mm256_castsi256_si128(values), _mm256_extracti128_si256(values, 1));
        _mm_storel_epi64(reinterpret_cast<__m128i*>(destination), _mm_packus_epi16(narrow, narrow));
    }
}

void remapRunBgrFour(const std::uint8_t* top, const std::uint8_t* bottom, const std::uint16_t* indices,
    std::uint8_t* destination)
{
    const auto upper = _mm_loadu_si128(reinterpret_cast<const __m128i*>(top));
    const auto lower = _mm_loadu_si128(reinterpret_cast<const __m128i*>(bottom));
    const auto evenPick = _mm_setr_epi8(0, 3, 1, 4, 2, 5, -1, -1, 6, 9, 7, 10, 8, 11, -1, -1);
    const auto oddPick = _mm_setr_epi8(3, 6, 4, 7, 5, 8, -1, -1, 9, 12, 10, 13, 11, 14, -1, -1);
    const auto weights = _mm_cvtepu16_epi32(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(indices)));
    const auto ix = _mm_and_si128(weights, _mm_set1_epi32(31));
    const auto iy = _mm_and_si128(_mm_srli_epi32(weights, 5), _mm_set1_epi32(31));
    const auto steps = _mm_set1_epi32(32);
    const auto hx = _mm_or_si128(_mm_sub_epi32(steps, ix), _mm_slli_epi32(ix, 16));
    const auto topWeights = _mm256_broadcastsi128_si256(_mm_mullo_epi32(hx, _mm_sub_epi32(steps, iy)));
    const auto bottomWeights = _mm256_broadcastsi128_si256(_mm_mullo_epi32(hx, iy));
    const auto twoPixels = [&](const __m128i pick, const __m256i weightIndex) {
        const auto a = _mm256_madd_epi16(_mm256_cvtepu8_epi16(_mm_shuffle_epi8(upper, pick)),
            _mm256_permutevar8x32_epi32(topWeights, weightIndex));
        const auto b = _mm256_madd_epi16(_mm256_cvtepu8_epi16(_mm_shuffle_epi8(lower, pick)),
            _mm256_permutevar8x32_epi32(bottomWeights, weightIndex));
        return _mm256_srli_epi32(_mm256_add_epi32(_mm256_add_epi32(a, b), _mm256_set1_epi32(512)), 10);
    };
    const auto even = twoPixels(evenPick, _mm256_setr_epi32(0, 0, 0, 0, 2, 2, 2, 2));
    const auto odd = twoPixels(oddPick, _mm256_setr_epi32(1, 1, 1, 1, 3, 3, 3, 3));
    const auto narrow = _mm256_packs_epi32(even, odd);
    const auto bytes = _mm256_packus_epi16(narrow, narrow);
    const auto combined = _mm_unpacklo_epi64(_mm256_castsi256_si128(bytes), _mm256_extracti128_si256(bytes, 1));
    const auto output = _mm_shuffle_epi8(combined, _mm_setr_epi8(
        0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, -1, -1, -1, -1));
    _mm_storel_epi64(reinterpret_cast<__m128i*>(destination), output);
    const auto tail = _mm_cvtsi128_si32(_mm_srli_si128(output, 8));
    std::memcpy(destination + 8, &tail, sizeof(tail));
}

template<typename Sample, int Channels>
__declspec(noinline) bool remapFixedRuns(const cv::Mat& source, cv::Mat& result, const PackedFixedMaps& maps)
{
    constexpr unsigned controlMask = 0xffc0U, defaultControls = 0x1f80U;
    constexpr int vectorPixels = Channels == 3 ? 4 : 8;
    // Four BGR24 outputs use five source pixels. The 16-byte load needs
    // one byte beyond those 15, so keep one additional source pixel in range.
    constexpr int extraPixel = Channels == 3 ? 1 : 0;
    std::atomic<bool> compatible = true;
    cv::parallel_for_(cv::Range(0, result.rows), [&](const cv::Range& range) {
        if ((_mm_getcsr() & controlMask) != defaultControls) {
            compatible.store(false, std::memory_order_relaxed);
            return;
        }
        for (int y = range.start; y < range.end; ++y) {
            const auto row = maps.runRow(y);
            auto* output = result.ptr<Sample>(y);
            int column = 0;
            for (const auto* run = row.first; run != row.limit; ++run) {
                const int sourceY = run->origin[1];
                int sourceX = run->origin[0];
                const auto pixel = [&] {
                    remapRunBorderPixel<Sample, Channels>(source, output + column * Channels, sourceX, sourceY, row.fractions[column]);
                    ++column;
                    ++sourceX;
                };
                if (static_cast<unsigned>(sourceY) < static_cast<unsigned>(source.rows - 1)) {
                    while (column < run->end && sourceX < 0) pixel();
                    const auto* top = source.ptr<Sample>(sourceY);
                    const auto* bottom = source.ptr<Sample>(sourceY + 1);
                    for (; column + vectorPixels <= run->end && sourceX + vectorPixels + extraPixel < source.cols;
                        column += vectorPixels, sourceX += vectorPixels) {
                        if constexpr (Channels == 3) {
                            remapRunBgrFour(top + sourceX * 3, bottom + sourceX * 3,
                                row.fractions + column, output + column * 3);
                        }
                        else remapRunMonoEight(top + sourceX, bottom + sourceX, row.fractions + column, output + column);
                    }
                }
                while (column < run->end) pixel();
            }
        }
    });
    return compatible.load(std::memory_order_relaxed);
}

bool tryRemapFixedRuns(const cv::Mat& source, cv::Mat& result, const PackedFixedMaps& maps)
{
    constexpr unsigned controlMask = 0xffc0U, defaultControls = 0x1f80U;
    if (source.rows < 2 || source.cols < 2 || (_mm_getcsr() & controlMask) != defaultControls
        || !cv::checkHardwareSupport(CV_CPU_AVX2) || !supportsFixedMapRemap()) return false;
    switch (source.type()) {
    case CV_8UC1: return remapFixedRuns<std::uint8_t, 1>(source, result, maps);
    case CV_8UC3: return remapFixedRuns<std::uint8_t, 3>(source, result, maps);
    case CV_16UC1:
        if (reinterpret_cast<std::uintptr_t>(source.data) % alignof(std::uint16_t) == 0
            && reinterpret_cast<std::uintptr_t>(result.data) % alignof(std::uint16_t) == 0
            && source.step[0] % alignof(std::uint16_t) == 0
            && result.step[0] % alignof(std::uint16_t) == 0)
            return remapFixedRuns<std::uint16_t, 1>(source, result, maps);
        return false;
    default: return false;
    }
}
#endif

struct OpticalRowSpan {
    int first;
    int end;
};

struct SharedOpticalEdgePlan {
    std::mutex mutex;
    std::vector<NonzeroSampleSpan> sourceRows;
    std::shared_ptr<const std::vector<OpticalRowSpan>> outputRows;
};

template<bool flipRows, bool flipColumns, bool pairAvx2 = false, bool opticalEdges = false, typename Maps>
__declspec(noinline) void remapFixedBgr16(const cv::Mat& source, cv::Mat& result,
    const Maps& maps, std::span<const OpticalRowSpan> opticalRows = {})
{
    const auto& weights = fixedRemapWeights();
    const auto zero = _mm_setzero_si128();
    const auto bias = _mm_set1_epi32(0x8000);
    const auto sign = _mm_set1_epi16(-32768);
    const auto stride = source.step1();
    const auto* sourcePixels = source.ptr<std::uint16_t>();
    const auto loadFourSamples = [&](const std::uint16_t* samples) {
        return _mm_cvtepi32_ps(_mm_unpacklo_epi16(
            _mm_loadl_epi64(reinterpret_cast<const __m128i*>(samples)), zero));
    };
    const auto lookupPixel = [&](int column, int row) -> const std::uint16_t* {
        static constexpr std::uint16_t border[3]{};
        return static_cast<unsigned>(column) < static_cast<unsigned>(source.cols)
                && static_cast<unsigned>(row) < static_cast<unsigned>(source.rows)
            ? sourcePixels + row * stride + 3 * column : border;
    };
    cv::parallel_for_(cv::Range(0, result.rows), [&](const cv::Range& rows) {
        // Rebuild one coordinate row so BGR48 keeps the existing SIMD kernel.
        std::unique_ptr<cv::Vec2s[]> runCoordinates;
        if constexpr (std::is_same_v<Maps, PackedFixedMaps>) {
            if (maps.hasRuns()) runCoordinates.reset(new (std::nothrow) cv::Vec2s[result.cols]);
        }
        for (int y = rows.start; y < rows.end; ++y) {
            const auto renderRow = [&](const auto& row) {
                auto* out = result.ptr<std::uint16_t>(flipRows ? result.rows - 1 - y : y);
                int first = 0, end = result.cols;
                if constexpr (opticalEdges) {
                    static_assert(!flipRows && !flipColumns);
                    first = opticalRows[y].first;
                    end = opticalRows[y].end;
                    std::memset(out, 0, static_cast<std::size_t>(first) * 3 * sizeof(std::uint16_t));
                    std::memset(out + end * 3, 0, static_cast<std::size_t>(result.cols - end) * 3 * sizeof(std::uint16_t));
                    out += first * 3;
                }
                // For a reversed row, decrement before each store so the pointer
                // stays within the output row after writing its first pixel.
                if constexpr (flipColumns) out += 3 * result.cols;
                for (int x = first; x < end; ++x, out += flipColumns ? 0 : 3) {
                    if constexpr (flipColumns) out -= 3;
                    const auto pixel = row.at(x);
                    const int sourceX = pixel.x;
                    const int sourceY = pixel.y;
                    const auto& weight = weights[pixel.fraction & (cv::INTER_TAB_SIZE2 - 1)];
#if !defined(_M_ARM64EC)
                    if constexpr (pairAvx2) {
                        if (x + 1 < end
                            && static_cast<unsigned>(sourceX) < static_cast<unsigned>(source.cols - 2)
                            && static_cast<unsigned>(sourceY) < static_cast<unsigned>(source.rows - 1)) {
                            const auto next = row.at(x + 1);
                            const int nextX = next.x;
                            const int nextY = next.y;
                            if (static_cast<unsigned>(nextX) < static_cast<unsigned>(source.cols - 2)
                                && static_cast<unsigned>(nextY) < static_cast<unsigned>(source.rows - 1)) {
                                // AVX lanes are two independent copies of the established SSE interpolation.
                                const auto* firstTop = sourcePixels + sourceY * stride + 3 * sourceX;
                                const auto* secondTop = sourcePixels + nextY * stride + 3 * nextX;
                                const auto* firstBottom = firstTop + stride;
                                const auto* secondBottom = secondTop + stride;
                                const auto loadPair = [](const std::uint16_t* first, const std::uint16_t* second) {
                                    const auto joined = _mm_unpacklo_epi64(
                                        _mm_loadl_epi64(reinterpret_cast<const __m128i*>(first)),
                                        _mm_loadl_epi64(reinterpret_cast<const __m128i*>(second)));
                                    return _mm256_cvtepi32_ps(_mm256_cvtepu16_epi32(joined));
                                };
                                const auto& nextWeight = weights[next.fraction & (cv::INTER_TAB_SIZE2 - 1)];
                                const auto factors = _mm256_insertf128_ps(_mm256_castps128_ps256(_mm_loadu_ps(weight.val)),
                                    _mm_loadu_ps(nextWeight.val), 1);
                                const auto a = _mm256_mul_ps(loadPair(firstTop, secondTop),
                                    _mm256_shuffle_ps(factors, factors, _MM_SHUFFLE(0, 0, 0, 0)));
                                const auto b = _mm256_mul_ps(loadPair(firstTop + 3, secondTop + 3),
                                    _mm256_shuffle_ps(factors, factors, _MM_SHUFFLE(1, 1, 1, 1)));
                                const auto c = _mm256_mul_ps(loadPair(firstBottom, secondBottom),
                                    _mm256_shuffle_ps(factors, factors, _MM_SHUFFLE(2, 2, 2, 2)));
                                const auto d = _mm256_mul_ps(loadPair(firstBottom + 3, secondBottom + 3),
                                    _mm256_shuffle_ps(factors, factors, _MM_SHUFFLE(3, 3, 3, 3)));
                                const auto weighted = _mm256_add_ps(_mm256_add_ps(_mm256_add_ps(a, b), c), d);
                                const auto rounded = _mm256_cvtps_epi32(weighted);
                                const auto packed = _mm_packus_epi32(_mm256_castsi256_si128(rounded),
                                    _mm256_extracti128_si256(rounded, 1));
                                const auto ordered = flipColumns
                                    ? _mm_setr_epi8(8, 9, 10, 11, 12, 13, 0, 1, 2, 3, 4, 5, -1, -1, -1, -1)
                                    : _mm_setr_epi8(0, 1, 2, 3, 4, 5, 8, 9, 10, 11, 12, 13, -1, -1, -1, -1);
                                const auto twoPixels = _mm_shuffle_epi8(packed, ordered);
                                // A reversed row stores the second mapped pixel at
                                // the lower address, with the same interpolation.
                                auto* pairOutput = flipColumns ? out - 3 : out;
                                _mm_storel_epi64(reinterpret_cast<__m128i*>(pairOutput), twoPixels);
                                const auto tail = static_cast<std::uint32_t>(_mm_cvtsi128_si32(_mm_srli_si128(twoPixels, 8)));
                                std::memcpy(pairOutput + 4, &tail, sizeof(tail));
                                ++x;
                                out += flipColumns ? -3 : 3;
                                continue;
                            }
                        }
                    }
#endif
                    if (static_cast<unsigned>(sourceX) < static_cast<unsigned>(source.cols - 2)
                        && static_cast<unsigned>(sourceY) < static_cast<unsigned>(source.rows - 1)) {
                        // The fourth loaded component belongs to the next pixel.
                        // The column check above keeps both loads inside this row.
                        const auto* top = sourcePixels + sourceY * stride + 3 * sourceX;
                        const auto* bottom = top + stride;
                        const auto factors = _mm_loadu_ps(weight.val);
                        const auto a = _mm_mul_ps(loadFourSamples(top), _mm_shuffle_ps(factors, factors, _MM_SHUFFLE(0, 0, 0, 0)));
                        const auto b = _mm_mul_ps(loadFourSamples(top + 3), _mm_shuffle_ps(factors, factors, _MM_SHUFFLE(1, 1, 1, 1)));
                        const auto c = _mm_mul_ps(loadFourSamples(bottom), _mm_shuffle_ps(factors, factors, _MM_SHUFFLE(2, 2, 2, 2)));
                        const auto d = _mm_mul_ps(loadFourSamples(bottom + 3), _mm_shuffle_ps(factors, factors, _MM_SHUFFLE(3, 3, 3, 3)));
                        // Match cv::remap's float addition order before rounding to 16 bits.
                        const auto weighted = _mm_add_ps(_mm_add_ps(_mm_add_ps(a, b), c), d);
                        // SSE2 packs signed values, so shift the unsigned range first.
                        const auto ints = _mm_sub_epi32(_mm_cvtps_epi32(weighted), bias);
                        const auto packed = _mm_xor_si128(_mm_packs_epi32(ints, ints), sign);
                        const auto bg = static_cast<std::uint32_t>(_mm_cvtsi128_si32(packed));
                        std::memcpy(out, &bg, sizeof(bg));
                        out[2] = static_cast<std::uint16_t>(_mm_extract_epi16(packed, 2));
                        continue;
                    }
                    if (sourceX < -1 || sourceX >= source.cols || sourceY < -1 || sourceY >= source.rows) {
                        std::fill_n(out, 3, std::uint16_t{0});
                        continue;
                    }
                    const auto* topLeft = lookupPixel(sourceX, sourceY);
                    const auto* topRight = lookupPixel(sourceX + 1, sourceY);
                    const auto* bottomLeft = lookupPixel(sourceX, sourceY + 1);
                    const auto* bottomRight = lookupPixel(sourceX + 1, sourceY + 1);
                    for (int c = 0; c != 3; ++c) {
                        out[c] = cv::saturate_cast<std::uint16_t>(topLeft[c] * weight[0]
                            + topRight[c] * weight[1] + bottomLeft[c] * weight[2] + bottomRight[c] * weight[3]);
                    }
                }
            };
            if constexpr (std::is_same_v<Maps, PackedFixedMaps>) {
                if (runCoordinates) {
                    maps.restoreRunCoordinates(y, runCoordinates.get());
                    renderRow(FixedMatMaps::Row{runCoordinates.get(), maps.runFractions().ptr<std::uint16_t>(y)});
                }
                else maps.visitRow(y, renderRow);
            }
            else renderRow(maps.row(y));
        }
#if !defined(_M_ARM64EC)
        if constexpr (pairAvx2) _mm256_zeroupper();
#endif
    });
}

template<typename Maps>
bool tryRemapFixedBgr16(const cv::Mat& source, cv::Mat& result,
    const Maps& maps, int flip,
    std::span<const OpticalRowSpan> opticalRows)
{
    if (source.type() != CV_16UC3
        || reinterpret_cast<std::uintptr_t>(source.data) % alignof(std::uint16_t) != 0
        || reinterpret_cast<std::uintptr_t>(result.data) % alignof(std::uint16_t) != 0
        || !canRemapFixedBgr16(source.size(), result.size(), maps)) {
        return false;
    }
    const bool useOpticalEdges = flip == -99 && opticalRows.size() == static_cast<std::size_t>(result.rows);
#if !defined(_M_ARM64EC)
    if (cv::checkHardwareSupport(CV_CPU_AVX2)) {
        if (useOpticalEdges) {
            remapFixedBgr16<false, false, true, true>(source, result, maps, opticalRows);
        }
        else {
            switch (flip) {
            case 0: remapFixedBgr16<true, false, true>(source, result, maps); break;
            case 1: remapFixedBgr16<false, true, true>(source, result, maps); break;
            case -1: remapFixedBgr16<true, true, true>(source, result, maps); break;
            default: remapFixedBgr16<false, false, true>(source, result, maps); break;
            }
        }
        return true;
    }
#endif
    if (useOpticalEdges) {
        remapFixedBgr16<false, false, false, true>(source, result, maps, opticalRows);
        return true;
    }
    switch (flip) {
    case 0: remapFixedBgr16<true, false>(source, result, maps); break;
    case 1: remapFixedBgr16<false, true>(source, result, maps); break;
    case -1: remapFixedBgr16<true, true>(source, result, maps); break;
    default: remapFixedBgr16<false, false>(source, result, maps); break;
    }
    return true;
}
#endif

bool buildFisheyeFixedMaps(const std::array<float, 9>& camera, const std::array<float, 5>& distortion,
    const cv::Mat& newCamera, cv::Size size, int offsetX, int offsetY, cv::Mat& coordinates, cv::Mat& interpolation,
    PackedFixedMaps* packed = nullptr)
{
    cv::Matx33d projection;
    newCamera.convertTo(projection, CV_64F);
    const auto inverse = (projection * cv::Matx33d::eye()).inv(cv::DECOMP_SVD);
    if (!packed) {
        coordinates.create(size, CV_16SC2);
        interpolation.create(size, CV_16UC1);
    }
    std::atomic<bool> representable = true;

    // Keep OpenCV's row recurrence and float rounding before fixed-point conversion.
    // A worker needs only one band of temporary float coordinates.
    constexpr int bandRows = PackedFixedMaps::bandRows;
    cv::parallel_for_(cv::Range(0, 1 + (size.height - 1) / bandRows), [&](const cv::Range& range) {
        const int scratchHeight = (std::min)(bandRows, size.height);
        cv::Mat mapX(scratchHeight, size.width, CV_32FC1), mapY(scratchHeight, size.width, CV_32FC1);
        cv::Mat packedCoordinates, packedInterpolation;
        if (packed) {
            packedCoordinates.create(scratchHeight, size.width, CV_16SC2);
            packedInterpolation.create(scratchHeight, size.width, CV_16UC1);
        }
        for (int band = range.start; band < range.end; ++band) {
            if (!representable.load(std::memory_order_relaxed)) return;
            const int first = band * bandRows;
            const int rows = (std::min)(bandRows, size.height - first);
            for (int index = 0; index < rows; ++index) {
                const int row = first + index;
                auto* xOut = mapX.ptr<float>(index);
                auto* yOut = mapY.ptr<float>(index);
                double xNumerator = row * inverse(0, 1) + inverse(0, 2);
                double yNumerator = row * inverse(1, 1) + inverse(1, 2);
                double denominator = row * inverse(2, 1) + inverse(2, 2);
                for (int column = 0; column < size.width; ++column) {
                    double u, v;
                    if (denominator <= 0) {
                        constexpr auto infinity = std::numeric_limits<double>::infinity();
                        u = xNumerator > 0 ? -infinity : infinity;
                        v = yNumerator > 0 ? -infinity : infinity;
                    }
                    else {
                        const auto x = xNumerator / denominator, y = yNumerator / denominator;
                        const auto radius = std::sqrt(x * x + y * y);
                        const auto theta = std::atan(radius);
                        const auto theta2 = theta * theta, theta4 = theta2 * theta2;
                        const auto theta6 = theta4 * theta2, theta8 = theta4 * theta4;
                        const auto distorted = theta * (1 + distortion[0] * theta2 + distortion[1] * theta4
                            + distortion[2] * theta6 + distortion[3] * theta8);
                        const auto scale = radius == 0 ? 1.0 : distorted / radius;
                        u = camera[0] * x * scale + camera[2];
                        v = camera[4] * y * scale + camera[5];
                    }
                    xOut[column] = static_cast<float>(u);
                    yOut[column] = static_cast<float>(v);
                    xNumerator += inverse(0, 0);
                    yNumerator += inverse(1, 0);
                    denominator += inverse(2, 0);
                }
            }
            auto xBand = mapX.rowRange(0, rows), yBand = mapY.rowRange(0, rows);
            if (offsetX > 0) xBand -= static_cast<float>(offsetX);
            if (offsetY > 0) yBand -= static_cast<float>(offsetY);
            auto coordinateBand = packed ? packedCoordinates.rowRange(0, rows) : coordinates.rowRange(first, first + rows);
            auto interpolationBand = packed ? packedInterpolation.rowRange(0, rows) : interpolation.rowRange(first, first + rows);
            cv::convertMaps(xBand, yBand, coordinateBand, interpolationBand, CV_16SC2);
            if (packed && !packed->packBand(first, coordinateBand, interpolationBand)) {
                representable.store(false, std::memory_order_relaxed);
                return;
            }
        }
    }, packed ? 2.0 * cv::getNumThreads() : -1.0);
    return representable.load(std::memory_order_relaxed);
}

class DistortionCalibration final : public CalibrationItem {
public:
    DistortionCalibration() = default;

    [[nodiscard]] CalibrationType type() const noexcept override
    {
        return CalibrationType::Distortion;
    }

    [[nodiscard]] bool requiresDistinctOutput() const noexcept override
    {
        return true;
    }

#if defined(_M_X64)
    bool canFuseRawFlip(const ImageView& source, const ImageView& destination,
        const ExecutionOptions& options) const override
    {
        if (source.bitsPerChannel != 16 || source.channels != 3 || !options.interleavedBgr || options.rgbType != 0
            || destination.width != source.width || destination.height != source.height
            || destination.bitsPerChannel != source.bitsPerChannel || destination.channels != source.channels
            || (options.rawOutputFlip != 0 && options.rawOutputFlip != 1 && options.rawOutputFlip != -1)
            || reinterpret_cast<std::uintptr_t>(source.data) % alignof(std::uint16_t) != 0
            || reinterpret_cast<std::uintptr_t>(destination.data) % alignof(std::uint16_t) != 0) {
            return false;
        }

        const bool useRoi = validLegacyRoi(options, width_, height_);
        const std::int64_t roiX = useRoi ? options.roi[0] : 0;
        const std::int64_t roiY = useRoi ? options.roi[1] : 0;
        const auto width = useRoi ? options.roi[2] : static_cast<std::uint32_t>(width_);
        const auto height = useRoi ? options.roi[3] : static_cast<std::uint32_t>(height_);
        constexpr auto maximumDimension = static_cast<std::uint32_t>((std::numeric_limits<short>::max)());
        if (width == 0 || height == 0 || width >= maximumDimension || height >= maximumDimension
            || source.width != width || source.height != height) {
            return false;
        }
        const cv::Size result(static_cast<int>(width), static_cast<int>(height));
        // Let ordinary execution build maps for a new ROI before fusing its flip.
        if (useRoi && (roiX_ != roiX || roiY_ != roiY || roiWidth_ != result.width || roiHeight_ != result.height)) {
            return false;
        }

        const std::int64_t offsetX = static_cast<std::int64_t>(width) / 2 - cameraCenterX_ + roiX;
        const std::int64_t offsetY = static_cast<std::int64_t>(height) / 2 - cameraCenterY_ + roiY;
        const std::int64_t sourceWidth = static_cast<std::int64_t>(width) - (useFisheye_ ? std::abs(offsetX) : 0);
        const std::int64_t sourceHeight = static_cast<std::int64_t>(height) - (useFisheye_ ? std::abs(offsetY) : 0);
        if (sourceWidth < 3 || sourceHeight < 2 || sourceWidth >= maximumDimension || sourceHeight >= maximumDimension) {
            return false;
        }
        const cv::Size remapSource(static_cast<int>(sourceWidth), static_cast<int>(sourceHeight));
        if (!useRoi && packed_) return canRemapFixedBgr16(remapSource, result, *packed_);
        return canRemapFixedBgr16(remapSource, result, FixedMatMaps{
            useRoi ? roiCoordinates_ : coordinates_, useRoi ? roiInterpolation_ : interpolation_});
    }
#endif

    [[nodiscard]] std::unique_ptr<CalibrationItem> cloneForContext() const override
    {
        return std::unique_ptr<CalibrationItem>(new DistortionCalibration(*this));
    }

    [[nodiscard]] std::uint64_t cacheFootprintBytes() const noexcept override
    {
        std::uint64_t bytes = sizeof(*this)
            + static_cast<std::uint64_t>(coordinates_.total()) * coordinates_.elemSize()
            + static_cast<std::uint64_t>(interpolation_.total()) * interpolation_.elemSize();
        if (packed_) bytes += packed_->footprintBytes();
#if defined(_M_X64)
        if (sharedOpticalPlan_) {
            // Reserve the bounded full-frame plan and its exact source key in the asset budget.
            bytes += sizeof(SharedOpticalEdgePlan)
                + static_cast<std::uint64_t>(packed_ ? packed_->size().height : coordinates_.rows) * (sizeof(NonzeroSampleSpan) + sizeof(OpticalRowSpan));
        }
#endif
        return bytes;
    }

    bool load(const json& root, std::string& error)
    {
        if (!readInt(root, "w", width_, error)
            || !readInt(root, "h", height_, error)) {
            return false;
        }
        if (width_ <= 0 || height_ <= 0) {
            error = "Distortion calibration dimensions must be positive";
            return false;
        }

        showWidth_ = width_;
        showHeight_ = height_;
        if (root.contains("s_w") && !readInt(root, "s_w", showWidth_, error)) {
            return false;
        }
        if (root.contains("s_h") && !readInt(root, "s_h", showHeight_, error)) {
            return false;
        }
        if (showWidth_ <= 0 || showHeight_ <= 0) {
            error = "Distortion output dimensions must be positive";
            return false;
        }

        useFisheye_ = root.value("useFisheye", false);
        if (root.contains("alpha")) {
            if (!readDouble(root, "alpha", alpha_, error)) {
                return false;
            }
        }

        std::vector<double> camera;
        std::vector<double> distortion;
        if (!readDoubleArray(root, "cameraMatrix", camera, error)
            || !readDoubleArray(root, "distCoeffs", distortion, error)) {
            return false;
        }
        if (camera.size() < cameraMatrix_.size()) {
            error = "cameraMatrix must contain nine values";
            return false;
        }
        if (distortion.size() < 4) {
            error = "distCoeffs must contain at least four values";
            return false;
        }

        for (std::size_t index = 0; index < cameraMatrix_.size(); ++index) {
            cameraMatrix_[index] = static_cast<float>(camera[index]);
        }
        for (std::size_t index = 0;
             index < distortionCoefficients_.size() && index < distortion.size();
             ++index) {
            distortionCoefficients_[index] = static_cast<float>(distortion[index]);
        }

        if (useFisheye_) {
            cameraCenterX_ = static_cast<int>(cameraMatrix_[2]);
            cameraCenterY_ = static_cast<int>(cameraMatrix_[5]);
            cameraMatrix_[2] = static_cast<float>(width_ / 2);
            cameraMatrix_[5] = static_cast<float>(height_ / 2);
        }

        try {
            buildMaps(width_, height_, 0, 0, false, coordinates_, interpolation_, &packed_);
#if defined(_M_X64) && !defined(_M_ARM64EC)
            if (!useFisheye_) {
                packed_ = PackedFixedMaps::tryCreateRuns(coordinates_, interpolation_);
                if (packed_) {
                    coordinates_.release();
                    interpolation_.release();
                }
            }
#endif
        }
        catch (const cv::Exception& exception) {
            error = "Unable to create distortion maps: " + std::string(exception.what());
            return false;
        }
#if defined(_M_X64)
        const cv::Size frameSize(width_, height_);
        if (packed_ ? canRemapFixedBgr16(frameSize, frameSize, *packed_)
                    : canRemapFixedBgr16(frameSize, frameSize, FixedMatMaps{coordinates_, interpolation_})) {
            try {
                sharedOpticalPlan_ = std::make_shared<SharedOpticalEdgePlan>();
            }
            catch (const std::bad_alloc&) {
                // The executor can still use the original local plan or remap.
            }
        }
#endif
        return true;
    }

    bool apply(
        const ImageView& raw,
        float*,
        const ExecutionOptions& options,
        std::string& error) override
    {
        fallbackScratch_.create(
            static_cast<int>(raw.height),
            static_cast<int>(raw.width),
            imageType(raw));
        ImageView destination = raw;
        destination.data = fallbackScratch_.data;
        destination.dataLength = fallbackScratch_.total() * fallbackScratch_.elemSize();
        return applyOutOfPlace(raw, destination, options, error)
            && copyResultToRaw(fallbackScratch_, raw, error);
    }

    bool applyOutOfPlace(
        const ImageView& raw,
        const ImageView& destination,
        const ExecutionOptions& options,
        std::string& error) override
    {
        if (!validCvDimensions(raw, error)) {
            return false;
        }
        if (!validDistinctOutput(raw, destination, error)) {
            return false;
        }

        try {
            const bool useRoi = validLegacyRoi(options, width_, height_);
            const cv::Mat* selectedCoordinates = &coordinates_;
            const cv::Mat* selectedInterpolation = &interpolation_;
            const auto* selectedPacked = useRoi ? nullptr : packed_.get();
            int offsetX = width_ / 2 - cameraCenterX_;
            int offsetY = height_ / 2 - cameraCenterY_;

            if (useRoi) {
                const int roiX = static_cast<int>(options.roi[0]);
                const int roiY = static_cast<int>(options.roi[1]);
                const int roiWidth = static_cast<int>(options.roi[2]);
                const int roiHeight = static_cast<int>(options.roi[3]);
                if (raw.width != static_cast<std::uint32_t>(roiWidth)
                    || raw.height != static_cast<std::uint32_t>(roiHeight)) {
                    error = "Distortion ROI dimensions do not match the RAW buffer";
                    return false;
                }

                if (roiX_ != roiX || roiY_ != roiY
                    || roiWidth_ != roiWidth || roiHeight_ != roiHeight
                    || roiCoordinates_.empty() || roiInterpolation_.empty()) {
                    buildMaps(roiWidth, roiHeight, roiX, roiY, true, roiCoordinates_, roiInterpolation_);
                    roiX_ = roiX;
                    roiY_ = roiY;
                    roiWidth_ = roiWidth;
                    roiHeight_ = roiHeight;
                }
                selectedCoordinates = &roiCoordinates_;
                selectedInterpolation = &roiInterpolation_;
                offsetX = roiWidth / 2 - cameraCenterX_ + roiX;
                offsetY = roiHeight / 2 - cameraCenterY_ + roiY;
            }
            else {
                if (raw.width != static_cast<std::uint32_t>(width_)
                    || raw.height != static_cast<std::uint32_t>(height_)) {
                    error = "RAW dimensions do not match the distortion calibration";
                    return false;
                }
                const auto size = selectedPacked ? selectedPacked->size() : selectedCoordinates->size();
                if (size.width != static_cast<int>(raw.width) || size.height != static_cast<int>(raw.height)) {
                    error = "Distortion show size cannot be written to an in-place RAW buffer";
                    return false;
                }
            }

            cv::Mat source(
                static_cast<int>(raw.height),
                static_cast<int>(raw.width),
                imageType(raw),
                raw.data);
            cv::Mat output(
                static_cast<int>(destination.height),
                static_cast<int>(destination.width),
                imageType(destination),
                destination.data);
            cv::Mat remapSource = source;
            cv::Rect sourceRect(0, 0, source.cols, source.rows);

            if (useFisheye_ && (offsetX != 0 || offsetY != 0)) {
                // The legacy integer warp is exactly a zero-bordered view of
                // this cropped source rectangle. Maps are rebased to the
                // rectangle in buildMaps, avoiding a full-frame translation.
                const int copyWidth = source.cols - std::abs(offsetX);
                const int copyHeight = source.rows - std::abs(offsetY);
                if (copyWidth <= 0 || copyHeight <= 0) {
                    output.setTo(cv::Scalar::all(0));
                    return true;
                }
                sourceRect = cv::Rect((std::max)(0, -offsetX), (std::max)(0, -offsetY), copyWidth, copyHeight);
                remapSource = source(sourceRect);
            }

#if defined(_M_X64)
            const auto tryFastRemap = [&](const auto& maps) {
                std::span<const OpticalRowSpan> opticalRows;
                if (options.rawOutputFlip == -99 && options.correctedBgrRows.rows.size() == raw.height
                    && remapSource.type() == CV_16UC3) {
                    const auto mapRoi = useRoi ? options.roi : std::array<std::uint32_t, 4>{};
                    opticalRows = opticalEdgeRows(options.correctedBgrRows, mapRoi, sourceRect, output.size(), maps);
                }
                return tryRemapFixedBgr16(remapSource, output, maps, options.rawOutputFlip, opticalRows);
            };
#endif
            if (selectedPacked) {
#if defined(_M_X64)
                if (tryFastRemap(*selectedPacked)) return true;
#endif
#if defined(_M_X64) && !defined(_M_ARM64EC)
                if (selectedPacked->hasRuns()) {
                    if (!tryRemapFixedRuns(remapSource, output, *selectedPacked)) {
                        // Match the original OpenCV call's full-frame tiling for
                        // unusual layouts or floating-point controls.
                        cv::Mat coordinates(output.size(), CV_16SC2);
                        cv::parallel_for_(cv::Range(0, output.rows), [&](const cv::Range& rows) {
                            for (int y = rows.start; y < rows.end; ++y)
                                selectedPacked->restoreRunCoordinates(y, coordinates.ptr<cv::Vec2s>(y));
                        });
                        cv::remap(remapSource, output, coordinates, selectedPacked->runFractions(),
                            cv::INTER_LINEAR, cv::BORDER_CONSTANT);
                    }
                }
                else
#endif
                remapPackedBands(remapSource, output, *selectedPacked);
            }
            else {
#if defined(_M_X64)
                if (tryFastRemap(FixedMatMaps{*selectedCoordinates, *selectedInterpolation})) return true;
#endif
                cv::remap(remapSource, output, *selectedCoordinates, *selectedInterpolation,
                    cv::INTER_LINEAR, cv::BORDER_CONSTANT);
            }
            // The backend can still decline after the context's preflight.
            if (options.rawOutputFlip != -99) cv::flip(output, output, options.rawOutputFlip);
            return true;
        }
        catch (const cv::Exception& exception) {
            error = "Distortion calibration failed: " + std::string(exception.what());
            return false;
        }
    }

private:
#if defined(_M_X64)
    template<typename Maps>
    static std::vector<OpticalRowSpan> buildOpticalEdgeRows(
        BgrNonzeroRows sourceRows, const cv::Rect& sourceRect, cv::Size outputSize, const Maps& maps)
    {
        std::vector<OpticalRowSpan> rows(outputSize.height);
        std::vector<OpticalRowSpan> sourceEnvelopes(static_cast<std::size_t>(sourceRect.height) + 1);
        const auto cropFirst = sourceRows.firstSample + static_cast<std::size_t>(sourceRect.x) * 3;
        const auto cropEnd = cropFirst + static_cast<std::size_t>(sourceRect.width) * 3;
        const auto sourceSpan = [&](int y) -> OpticalRowSpan {
            const auto& span = sourceRows.rows[sourceRect.y + y];
            const auto first = (std::max)(span.first, cropFirst);
            const auto end = (std::min)(span.end, cropEnd);
            if (first >= end) return {0, 0};
            // Keep whole pixels whose BGR samples touch the gain span.
            // Shift the first possible base X one pixel left for the right tap.
            return {static_cast<int>((first - cropFirst) / 3) - 1,
                static_cast<int>((end - cropFirst + 2) / 3)};
        };
        // Entries represent base Y from -1 through height-1. A bounding
        // union of the two sampled rows may include gaps, which is safe.
        OpticalRowSpan previous{0, 0};
        for (int y = 0; y < sourceRect.height; ++y) {
            const auto current = sourceSpan(y);
            if (previous.first == previous.end) sourceEnvelopes[y] = current;
            else if (current.first == current.end) sourceEnvelopes[y] = previous;
            else sourceEnvelopes[y] = {(std::min)(previous.first, current.first),
                (std::max)(previous.end, current.end)};
            previous = current;
        }
        sourceEnvelopes.back() = previous;

        cv::parallel_for_(cv::Range(0, outputSize.height), [&](const cv::Range& range) {
            for (int y = range.start; y < range.end; ++y) {
                const auto scanRow = [&](const auto& row) {
                    const auto mayHaveNonzeroTap = [&](int x) {
                        const auto pixel = row.at(x);
                        const int sourceX = pixel.x;
                        const auto sourceY = static_cast<std::size_t>(pixel.y + 1);
                        if (sourceY >= sourceEnvelopes.size()) return false;
                        const auto& envelope = sourceEnvelopes[sourceY];
                        return sourceX >= envelope.first && sourceX < envelope.end;
                    };
                    int first = 0, end = outputSize.width;
                    while (first < end && !mayHaveNonzeroTap(first)) ++first;
                    while (end > first && !mayHaveNonzeroTap(end - 1)) --end;
                    rows[y] = {first, end};
                };
                if constexpr (std::is_same_v<Maps, PackedFixedMaps>) maps.visitRow(y, scanRow);
                else scanRow(maps.row(y));
            }
        });
        const bool hasEdges = std::any_of(rows.begin(), rows.end(), [&](const OpticalRowSpan& row) {
            return row.first != 0 || row.end != outputSize.width;
        });
        return hasEdges ? std::move(rows) : std::vector<OpticalRowSpan>{};
    }

    template<typename Maps>
    std::span<const OpticalRowSpan> opticalEdgeRows(BgrNonzeroRows sourceRows,
        const std::array<std::uint32_t, 4>& roi, const cv::Rect& sourceRect, cv::Size outputSize, const Maps& maps)
    {
        if (opticalPlanAttempted_) {
            if (opticalPlanRows_ && opticalPlanInput_.rows.data() == sourceRows.rows.data()
                && opticalPlanInput_.rows.size() == sourceRows.rows.size()
                && opticalPlanInput_.firstSample == sourceRows.firstSample
                && opticalPlanRoi_ == roi && opticalPlanSourceRect_ == sourceRect
                && opticalPlanOutput_ == outputSize) {
                return *opticalPlanRows_;
            }
            return {};
        }
        if (!canRemapFixedBgr16(sourceRect.size(), outputSize, maps)) return {};
        std::unique_lock<std::mutex> cacheLock;
        if (sharedOpticalPlan_ && roi == std::array<std::uint32_t, 4>{} && sourceRows.firstSample == 0) {
            // Full-frame coordinates are identical across clones. A concurrent
            // caller can remap its current frame and retry on the next one.
            cacheLock = std::unique_lock<std::mutex>(sharedOpticalPlan_->mutex, std::try_to_lock);
            if (!cacheLock) return {};
        }
        opticalPlanAttempted_ = true;
        try {
            if (cacheLock) {
                auto& plan = *sharedOpticalPlan_;
                if (!plan.outputRows) {
                    std::vector<NonzeroSampleSpan> input(sourceRows.rows.begin(), sourceRows.rows.end());
                    auto output = std::make_shared<const std::vector<OpticalRowSpan>>(
                        buildOpticalEdgeRows(sourceRows, sourceRect, outputSize, maps));
                    plan.sourceRows = std::move(input);
                    plan.outputRows = std::move(output);
                    opticalPlanRows_ = plan.outputRows;
                }
                else if (std::ranges::equal(plan.sourceRows, sourceRows.rows,
                    [](const NonzeroSampleSpan& first, const NonzeroSampleSpan& second) {
                        return first.first == second.first && first.end == second.end;
                    })) {
                    opticalPlanRows_ = plan.outputRows;
                }
                cacheLock.unlock();
            }
            if (!opticalPlanRows_) {
                opticalPlanRows_ = std::make_shared<const std::vector<OpticalRowSpan>>(
                    buildOpticalEdgeRows(sourceRows, sourceRect, outputSize, maps));
            }
            opticalPlanInput_ = sourceRows;
            opticalPlanRoi_ = roi;
            opticalPlanSourceRect_ = sourceRect;
            opticalPlanOutput_ = outputSize;
            return *opticalPlanRows_;
        }
        catch (const std::bad_alloc&) {
            return {};
        }
        catch (const cv::Exception&) {
            return {};
        }
    }
#endif

    DistortionCalibration(const DistortionCalibration& source)
        : width_(source.width_)
        , height_(source.height_)
        , showWidth_(source.showWidth_)
        , showHeight_(source.showHeight_)
        , cameraCenterX_(source.cameraCenterX_)
        , cameraCenterY_(source.cameraCenterY_)
        , alpha_(source.alpha_)
        , useFisheye_(source.useFisheye_)
        , cameraMatrix_(source.cameraMatrix_)
        , distortionCoefficients_(source.distortionCoefficients_)
        , coordinates_(source.coordinates_)
        , interpolation_(source.interpolation_)
        , packed_(source.packed_)
#if defined(_M_X64)
        , sharedOpticalPlan_(source.sharedOpticalPlan_)
#endif
    {
    }

    void buildMaps(
        int outputWidth,
        int outputHeight,
        int roiX,
        int roiY,
        bool roi,
        cv::Mat& coordinates,
        cv::Mat& interpolation,
        std::shared_ptr<const PackedFixedMaps>* packedResult = nullptr) const
    {
        cv::Mat mapX;
        cv::Mat mapY;
        std::array<float, 9> adjusted = cameraMatrix_;
        if (roi) {
            if (useFisheye_) {
                adjusted[2] = static_cast<float>(outputWidth / 2);
                adjusted[5] = static_cast<float>(outputHeight / 2);
            }
            else {
                adjusted[2] -= static_cast<float>(roiX);
                adjusted[5] -= static_cast<float>(roiY);
            }
        }

        cv::Mat camera(3, 3, CV_32FC1, adjusted.data());
        const cv::Size imageSize(outputWidth, outputHeight);
        if (useFisheye_) {
            cv::Mat distortion(4, 1, CV_32FC1,
                const_cast<float*>(distortionCoefficients_.data()));
            cv::Mat newCamera;
            const cv::Size newSize = roi
                ? imageSize
                : cv::Size(showWidth_, showHeight_);
            cv::fisheye::estimateNewCameraMatrixForUndistortRectify(
                camera,
                distortion,
                imageSize,
                cv::Matx33d::eye(),
                newCamera,
                alpha_,
                newSize);

            const int offsetX = roi
                ? outputWidth / 2 - cameraCenterX_ + roiX
                : width_ / 2 - cameraCenterX_;
            const int offsetY = roi
                ? outputHeight / 2 - cameraCenterY_ + roiY
                : height_ / 2 - cameraCenterY_;
            if (!newSize.empty() && cv::checkRange(camera) && cv::checkRange(distortion) && cv::checkRange(newCamera)) {
#if defined(_M_X64)
                constexpr int limit = (std::numeric_limits<short>::max)();
                if (packedResult && newSize == imageSize && newSize.width < limit && newSize.height < limit
                    && static_cast<std::size_t>(newSize.area()) >= 5'000'000) {
                    try {
                        auto compact = std::make_shared<PackedFixedMaps>(newSize);
                        if (buildFisheyeFixedMaps(adjusted, distortionCoefficients_, newCamera, newSize,
                                offsetX, offsetY, coordinates, interpolation, compact.get())) {
                            *packedResult = std::move(compact);
                            return;
                        }
                    }
                    catch (const std::bad_alloc&) {
                    }
                }
#endif
                buildFisheyeFixedMaps(adjusted, distortionCoefficients_, newCamera, newSize,
                    offsetX, offsetY, coordinates, interpolation);
                return;
            }

            cv::fisheye::initUndistortRectifyMap(
                camera,
                distortion,
                cv::Matx33d::eye(),
                newCamera,
                newSize,
                CV_32FC1,
                mapX,
                mapY);

            // Positive shifts move the valid rectangle's origin in the
            // translated image; rebase float maps to the cropped source view.
            mapX -= static_cast<float>((std::max)(0, offsetX));
            mapY -= static_cast<float>((std::max)(0, offsetY));
        }
        else {
            cv::Mat distortion(5, 1, CV_32FC1,
                const_cast<float*>(distortionCoefficients_.data()));
            const cv::Mat newCamera = cv::getOptimalNewCameraMatrix(
                camera,
                distortion,
                imageSize,
                alpha_,
                imageSize,
                nullptr);
            cv::initUndistortRectifyMap(
                camera,
                distortion,
                cv::Mat(),
                newCamera,
                imageSize,
                CV_32FC1,
                mapX,
                mapY);
        }

        constexpr std::size_t minimumPixelsForReuse = 5'000'000;
        constexpr int maximumRemapDimension = (std::numeric_limits<short>::max)();
        if (!useFisheye_ && !roi && imageSize.width < maximumRemapDimension
            && imageSize.height < maximumRemapDimension && mapX.total() >= minimumPixelsForReuse
            && mapX.isContinuous() && mapY.isContinuous()) {
            auto fixedCoordinates = mapX.reinterpret(CV_16SC2);
            if (fixedCoordinates.data == mapX.data) {
                cv::Mat indices(imageSize, CV_16UC1);
                // Full bands have a multiple of the flattened converter's SIMD lanes.
                constexpr int bandRows = PackedFixedMaps::bandRows;
                const int bandCount = 1 + (imageSize.height - 1) / bandRows;
                cv::Mat temporary(bandRows, imageSize.width, CV_16SC2);
                const auto convertBand = [&](int band, cv::Mat& scratch) {
                    const int first = band * bandRows;
                    const int rows = (std::min)(bandRows, imageSize.height - first);
                    auto fixedBand = scratch.rowRange(0, rows);
                    auto indexBand = indices.rowRange(first, first + rows);
                    cv::convertMaps(mapX.rowRange(first, first + rows), mapY.rowRange(first, first + rows),
                        fixedBand, indexBand, CV_16SC2);
                    // The conversion has consumed these float samples. Keep their
                    // allocation for the equally sized fixed coordinate pairs.
                    std::memcpy(fixedCoordinates.ptr(first), fixedBand.data, fixedBand.total() * fixedBand.elemSize());
                };
                std::vector<std::uint8_t> converted;
#if defined(_M_X64) && !defined(_M_ARM64EC)
                constexpr unsigned controlMask = 0xffc0U, defaultControls = 0x1f80U;
                if (cv::getNumThreads() >= 4 && (_mm_getcsr() & controlMask) == defaultControls) {
                    try {
                        converted.resize(bandCount);
                        constexpr int maximumWorkers = 8;
                        cv::parallel_for_(cv::Range(0, bandCount), [&](const cv::Range& range) {
                            if ((_mm_getcsr() & controlMask) != defaultControls) return;
                            cv::Mat workerScratch(bandRows, imageSize.width, CV_16SC2);
                            for (int band = range.start; band < range.end; ++band) {
                                convertBand(band, workerScratch);
                                converted[band] = 1;
                            }
                        }, (std::min)(maximumWorkers, cv::getNumThreads()));
                    }
                    catch (const std::bad_alloc&) {
                    }
                    catch (const cv::Exception& ex) {
                        if (ex.code != cv::Error::StsNoMem) throw;
                    }
                }
#endif
                // Bands left alone by the worker can still use the exact sequential conversion.
                for (int band = 0; band < bandCount; ++band) {
                    if (converted.empty() || !converted[band]) convertBand(band, temporary);
                }
                coordinates = std::move(fixedCoordinates);
                interpolation = std::move(indices);
                return;
            }
        }

        // Cache remap's fixed-point coordinates and interpolation indices once.
        cv::convertMaps(mapX, mapY, coordinates, interpolation, CV_16SC2);
    }

    int width_ = 0;
    int height_ = 0;
    int showWidth_ = 0;
    int showHeight_ = 0;
    int cameraCenterX_ = 0;
    int cameraCenterY_ = 0;
    double alpha_ = 0.0;
    bool useFisheye_ = false;
    std::array<float, 9> cameraMatrix_{};
    std::array<float, 5> distortionCoefficients_{};

    cv::Mat coordinates_;
    cv::Mat interpolation_;
    std::shared_ptr<const PackedFixedMaps> packed_;
    cv::Mat roiCoordinates_;
    cv::Mat roiInterpolation_;
    int roiX_ = -1;
    int roiY_ = -1;
    int roiWidth_ = -1;
    int roiHeight_ = -1;

#if defined(_M_X64)
    std::shared_ptr<SharedOpticalEdgePlan> sharedOpticalPlan_;
    bool opticalPlanAttempted_ = false;
    BgrNonzeroRows opticalPlanInput_{};
    std::array<std::uint32_t, 4> opticalPlanRoi_{};
    cv::Rect opticalPlanSourceRect_;
    cv::Size opticalPlanOutput_;
    std::shared_ptr<const std::vector<OpticalRowSpan>> opticalPlanRows_;
#endif
    cv::Mat fallbackScratch_;
};

struct PixelOffset {
    int x = 0;
    int y = 0;
};

bool readOffset(const json& value, PixelOffset& offset)
{
    if (!value.is_object() || !value.contains("X") || !value.contains("Y")
        || !value["X"].is_number() || !value["Y"].is_number()) {
        return false;
    }
    offset.x = static_cast<int>(value["X"].get<double>());
    offset.y = static_cast<int>(value["Y"].get<double>());
    return true;
}

class ColorShiftCalibration final : public CalibrationItem {
public:
    ColorShiftCalibration() = default;

    [[nodiscard]] CalibrationType type() const noexcept override
    {
        return CalibrationType::ColorShift;
    }

    [[nodiscard]] bool requiresDistinctOutput() const noexcept override
    {
        return true;
    }

    [[nodiscard]] std::unique_ptr<CalibrationItem> cloneForContext() const override
    {
        return std::unique_ptr<CalibrationItem>(new ColorShiftCalibration(*this));
    }

    bool load(const json& root, std::string& error)
    {
        fillOffset_ = root.value("fillOffset", false);
        const auto iterator = root.find("offset");
        if (iterator == root.end()) {
            error = "ColorShift is missing offset";
            return false;
        }

        if (iterator->is_array()) {
            if (iterator->size() != channelOffsets_.size()) {
                error = "ColorShift offset array must contain three entries";
                return false;
            }
            for (std::size_t index = 0; index < channelOffsets_.size(); ++index) {
                if (!readOffset((*iterator)[index], channelOffsets_[index])) {
                    error = "ColorShift contains an invalid channel offset";
                    return false;
                }
            }
            hasChannelOffsets_ = true;
            return true;
        }

        if (!readOffset(*iterator, commonOffset_)) {
            error = "ColorShift contains an invalid offset";
            return false;
        }
        return true;
    }

    bool apply(
        const ImageView& raw,
        float*,
        const ExecutionOptions& options,
        std::string& error) override
    {
        fallbackScratch_.create(
            static_cast<int>(raw.height),
            static_cast<int>(raw.width),
            imageType(raw));
        ImageView destination = raw;
        destination.data = fallbackScratch_.data;
        destination.dataLength = fallbackScratch_.total() * fallbackScratch_.elemSize();
        return applyOutOfPlace(raw, destination, options, error)
            && copyResultToRaw(fallbackScratch_, raw, error);
    }

    bool applyOutOfPlace(
        const ImageView& raw,
        const ImageView& destination,
        const ExecutionOptions& options,
        std::string& error) override
    {
        if (raw.channels != 3) {
            error = "ColorShift requires three channels";
            return false;
        }
        if (!validCvDimensions(raw, error)) {
            return false;
        }
        if (!validDistinctOutput(raw, destination, error)) {
            return false;
        }

        try {
            cv::Mat source(
                static_cast<int>(raw.height),
                static_cast<int>(raw.width),
                imageType(raw),
                raw.data);
            cv::Mat output(
                static_cast<int>(destination.height),
                static_cast<int>(destination.width),
                imageType(destination),
                destination.data);

            if (!hasChannelOffsets_) {
                applyCommonOffset(source, output, commonOffset_);
                return true;
            }

            if (options.interleavedBgr) {
                const PixelOffset first = channelOffsets_.front();
                const bool common = std::all_of(channelOffsets_.begin() + 1, channelOffsets_.end(), [first](const PixelOffset& offset) {
                    return first.x == offset.x && first.y == offset.y;
                });
                // The common copy is byte-based and does not need the gather's sample alignment.
                if (common && copyIntegerOffset(source, output, first)) return true;
                if (canGatherOffsets(source, output)) {
                    if (common) {
                        applyCommonOffset(source, output, first);
                    }
                    else if (raw.bitsPerChannel == 8) {
                        gatherInterleaved<std::uint8_t>(source, output);
                    }
                    else {
                        gatherInterleaved<std::uint16_t>(source, output);
                    }
                    return true;
                }
            }

            std::array<cv::Mat, 3> planarViews;
            const cv::Mat* sourcePlanes = planarViews.data();
            if (options.interleavedBgr) {
                cv::split(source, planes_);
                sourcePlanes = planes_.data();
            }
            else {
                // Borrow the caller's planar R/G/B only for this execution.
                // Keep the retained split outputs independent of the RAW buffer.
                const std::size_t planeBytes = static_cast<std::size_t>(raw.width)
                    * raw.height * (raw.bitsPerChannel / 8);
                const int planeType = CV_MAKETYPE(
                    raw.bitsPerChannel == 8 ? CV_8U : CV_16U,
                    1);
                planarViews[0] = cv::Mat(
                    static_cast<int>(raw.height),
                    static_cast<int>(raw.width),
                    planeType,
                    raw.data + planeBytes * 2);
                planarViews[1] = cv::Mat(
                    static_cast<int>(raw.height),
                    static_cast<int>(raw.width),
                    planeType,
                    raw.data + planeBytes);
                planarViews[2] = cv::Mat(
                    static_cast<int>(raw.height),
                    static_cast<int>(raw.width),
                    planeType,
                    raw.data);
                if (canGatherOffsets(source, output)
                    && (raw.bitsPerChannel == 8 ? gatherPlanar<std::uint8_t>(planarViews, output)
                                               : gatherPlanar<std::uint16_t>(planarViews, output))) {
                    return true;
                }
            }

            std::array<cv::Mat, 3> mergePlanes;
            for (std::size_t index = 0; index < mergePlanes.size(); ++index) {
                const auto& offset = channelOffsets_[index];
                if (offset.x == 0 && offset.y == 0) {
                    mergePlanes[index] = sourcePlanes[index];
                }
                else {
                    warp(sourcePlanes[index], warpedPlanes_[index], offset);
                    preserveLegacyFillBehavior(warpedPlanes_[index], offset);
                    mergePlanes[index] = warpedPlanes_[index];
                }
            }

            cv::merge(mergePlanes.data(), mergePlanes.size(), output);
            return true;
        }
        catch (const cv::Exception& exception) {
            error = "ColorShift calibration failed: " + std::string(exception.what());
            return false;
        }
    }

private:
    ColorShiftCalibration(const ColorShiftCalibration& source)
        : fillOffset_(source.fillOffset_)
        , hasChannelOffsets_(source.hasChannelOffsets_)
        , commonOffset_(source.commonOffset_)
        , channelOffsets_(source.channelOffsets_)
    {
    }

    void applyCommonOffset(const cv::Mat& source, cv::Mat& output, const PixelOffset& offset) const
    {
        if (offset.x == 0 && offset.y == 0) {
            source.copyTo(output);
            return;
        }
        if (copyIntegerOffset(source, output, offset)) return;
        warp(source, output, offset);
        preserveLegacyFillBehavior(output, offset);
    }

    bool copyIntegerOffset(const cv::Mat& source, cv::Mat& output, const PixelOffset& offset) const
    {
        constexpr int maximumDimension = (std::numeric_limits<short>::max)();
        if ((source.depth() != CV_8U && source.depth() != CV_16U)
            || source.cols >= maximumDimension || source.rows >= maximumDimension
            || offset.x <= -source.cols || offset.x >= source.cols
            || offset.y <= -source.rows || offset.y >= source.rows
            || (fillOffset_ && std::abs(offset.x) > source.cols / 2)) {
            return false;
        }
        // The exported RAW pipeline already keeps these buffers disjoint.
        // Retain the old warp behavior if another caller supplies overlapping views.
        if (reinterpret_cast<std::uintptr_t>(source.data) < reinterpret_cast<std::uintptr_t>(output.dataend)
            && reinterpret_cast<std::uintptr_t>(output.data) < reinterpret_cast<std::uintptr_t>(source.dataend)) {
            return false;
        }

        if (offset.x == 0 && offset.y == 0) {
            source.copyTo(output);
            return true;
        }

        const auto pixelBytes = source.elemSize();
        const auto rowBytes = static_cast<std::size_t>(source.cols) * pixelBytes;
        const auto leftBytes = static_cast<std::size_t>((std::max)(0, offset.x)) * pixelBytes;
        const auto rightBytes = static_cast<std::size_t>((std::max)(0, -offset.x)) * pixelBytes;
        const auto end = rowBytes - rightBytes;
        const auto copyBytes = end - leftBytes;
        cv::parallel_for_(cv::Range(0, source.rows), [&](const cv::Range& rows) {
            for (int row = rows.start; row < rows.end; ++row) {
                auto* destination = output.ptr(row);
                const int sourceRow = row - offset.y;
                if (static_cast<unsigned>(sourceRow) >= static_cast<unsigned>(source.rows)) {
                    std::memset(destination, 0, rowBytes);
                    continue;
                }

                const auto* input = source.ptr(sourceRow);
                std::memcpy(destination + leftBytes, input + rightBytes, copyBytes);
                // The legacy horizontal fill samples the unshifted X of the
                // same source row; its uncovered rows remain black.
                if (leftBytes != 0) {
                    if (fillOffset_) std::memcpy(destination, input, leftBytes);
                    else std::memset(destination, 0, leftBytes);
                }
                else if (rightBytes != 0) {
                    if (fillOffset_) std::memcpy(destination + end, input + end, rightBytes);
                    else std::memset(destination + end, 0, rightBytes);
                }
            }
        });
        return true;
    }

    bool canGatherOffsets(const cv::Mat& source, const cv::Mat& output) const
    {
        constexpr int maximumDimension = (std::numeric_limits<short>::max)();
        if (source.cols >= maximumDimension || source.rows >= maximumDimension) {
            return false;
        }
        if (source.depth() == CV_16U
            && (reinterpret_cast<std::uintptr_t>(source.data) % alignof(std::uint16_t) != 0
                || reinterpret_cast<std::uintptr_t>(output.data) % alignof(std::uint16_t) != 0)) {
            return false;
        }
        return std::all_of(channelOffsets_.begin(), channelOffsets_.end(), [&](const PixelOffset& offset) {
            return offset.x > -source.cols && offset.x < source.cols
                && offset.y > -source.rows && offset.y < source.rows
                // A wider filled strip fails the legacy OpenCV ROI operation.
                && (!fillOffset_ || std::abs(offset.x) <= source.cols / 2);
        });
    }

    template<typename Sample>
    bool gatherPlanar(const std::array<cv::Mat, 3>& source, cv::Mat& output) const
    {
        const int firstX = (std::max)({0, channelOffsets_[0].x, channelOffsets_[1].x, channelOffsets_[2].x});
        const int endX = output.cols + (std::min)({0, channelOffsets_[0].x, channelOffsets_[1].x, channelOffsets_[2].x});
        const int firstY = (std::max)({0, channelOffsets_[0].y, channelOffsets_[1].y, channelOffsets_[2].y});
        const int endY = output.rows + (std::min)({0, channelOffsets_[0].y, channelOffsets_[1].y, channelOffsets_[2].y});
        if (firstX >= endX || firstY >= endY) return false;
        const cv::Rect interior(firstX, firstY, endX - firstX, endY - firstY);
        // Use the whole-plane path when the shifted channels share little content.
        const std::size_t interiorPixels = static_cast<std::size_t>(interior.width) * interior.height;
        if (interiorPixels * 2 < output.total()) return false;

        std::array<cv::Mat, 3> shifted;
        for (std::size_t channel = 0; channel < shifted.size(); ++channel) {
            const auto offset = channelOffsets_[channel];
            shifted[channel] = source[channel](cv::Rect(firstX - offset.x, firstY - offset.y,
                interior.width, interior.height));
        }
        cv::Mat mergeTarget = output(interior);
        cv::merge(shifted.data(), shifted.size(), mergeTarget);
        if (interiorPixels == output.total()) return true;

        cv::parallel_for_(cv::Range(0, output.rows), [&](const cv::Range& rows) {
            for (int row = rows.start; row < rows.end; ++row) {
                std::array<const Sample*, 3> inputs{};
                for (std::size_t channel = 0; channel < inputs.size(); ++channel) {
                    const int inputRow = row - channelOffsets_[channel].y;
                    if (inputRow >= 0 && inputRow < output.rows)
                        inputs[channel] = source[channel].ptr<Sample>(inputRow);
                }

                auto* samples = output.ptr<Sample>(row);
                const auto write = [&](int start, int end) {
                    for (int column = start; column < end; ++column) {
                        auto* pixel = samples + column * 3;
                        for (std::size_t channel = 0; channel < inputs.size(); ++channel) {
                            int inputColumn = column - channelOffsets_[channel].x;
                            if (inputColumn < 0 || inputColumn >= output.cols)
                                inputColumn = fillOffset_ ? column : -1;
                            // Horizontal legacy fill uses the original X. Rows outside the source stay zero.
                            pixel[channel] = inputs[channel] && inputColumn >= 0 ? inputs[channel][inputColumn] : Sample{};
                        }
                    }
                };
                if (row >= firstY && row < endY) {
                    write(0, firstX);
                    write(endX, output.cols);
                }
                else write(0, output.cols);
            }
        });
        return true;
    }

    template<typename Sample>
    void gatherInterleaved(const cv::Mat& source, cv::Mat& output) const
    {
        const int firstInterior = (std::max)({0, channelOffsets_[0].x, channelOffsets_[1].x, channelOffsets_[2].x});
        const int endInterior = source.cols + (std::min)({0, channelOffsets_[0].x, channelOffsets_[1].x, channelOffsets_[2].x});
        cv::parallel_for_(cv::Range(0, source.rows), [&](const cv::Range& rows) {
            for (int row = rows.start; row < rows.end; ++row) {
                std::array<const Sample*, 3> shiftedRows{};
                for (std::size_t channel = 0; channel < shiftedRows.size(); ++channel) {
                    const int inputRow = row - channelOffsets_[channel].y;
                    if (inputRow >= 0 && inputRow < source.rows) {
                        shiftedRows[channel] = source.ptr<Sample>(inputRow);
                    }
                }
                auto* outputRow = output.ptr<Sample>(row);
                const auto writeEdge = [&](int column) {
                    auto* pixel = outputRow + column * 3;
                    for (std::size_t channel = 0; channel < shiftedRows.size(); ++channel) {
                        const auto* input = shiftedRows[channel];
                        int inputColumn = column - channelOffsets_[channel].x;
                        if (inputColumn < 0 || inputColumn >= source.cols) {
                            // Legacy filling copies the adjacent shifted strip, which samples
                            // the same original X. It leaves the vertical zero border intact.
                            inputColumn = fillOffset_ ? column : -1;
                        }
                        pixel[channel] = input && inputColumn >= 0 ? input[inputColumn * 3 + channel] : Sample{};
                    }
                };
                int column = 0;
                if (firstInterior < endInterior && shiftedRows[0] && shiftedRows[1] && shiftedRows[2]) {
                    for (; column < firstInterior; ++column) writeEdge(column);
                    const Sample* blue = shiftedRows[0] + (column - channelOffsets_[0].x) * 3;
                    const Sample* green = shiftedRows[1] + (column - channelOffsets_[1].x) * 3;
                    const Sample* red = shiftedRows[2] + (column - channelOffsets_[2].x) * 3;
                    Sample* destination = outputRow + column * 3;
                    const int samples = (endInterior - firstInterior) * 3;
                    for (int index = 0; index < samples; index += 3) {
                        destination[index] = blue[index];
                        destination[index + 1] = green[index + 1];
                        destination[index + 2] = red[index + 2];
                    }
                    column = endInterior;
                }
                for (; column < source.cols; ++column) writeEdge(column);
            }
        });
    }

    static void warp(const cv::Mat& source, cv::Mat& destination, const PixelOffset& offset)
    {
        const cv::Matx23f translation(
            1.0F, 0.0F, static_cast<float>(offset.x),
            0.0F, 1.0F, static_cast<float>(offset.y));
        cv::warpAffine(
            source,
            destination,
            translation,
            source.size(),
            cv::INTER_LINEAR,
            cv::BORDER_CONSTANT);
    }

    void preserveLegacyFillBehavior(cv::Mat& image, const PixelOffset& offset) const
    {
        if (!fillOffset_) {
            return;
        }

        // Preserve the historical implementation exactly: the horizontal
        // uncovered strip is filled from the adjacent shifted strip, while the
        // vertical strip is copied onto itself and therefore remains unchanged.
        const int width = std::abs(offset.x);
        if (width == 0) {
            return;
        }
        const int sourceX = offset.x < 0
            ? image.cols + offset.x * 2
            : offset.x;
        const int destinationX = offset.x < 0
            ? image.cols + offset.x
            : 0;
        const cv::Mat sourceStrip(image, cv::Rect(sourceX, 0, width, image.rows));
        sourceStrip.copyTo(image(cv::Rect(destinationX, 0, width, image.rows)));
    }

    bool fillOffset_ = false;
    bool hasChannelOffsets_ = false;
    PixelOffset commonOffset_{};
    std::array<PixelOffset, 3> channelOffsets_{};
    std::vector<cv::Mat> planes_;
    std::array<cv::Mat, 3> warpedPlanes_{};
    cv::Mat fallbackScratch_;
};

class ColorDiffCalibration final : public CalibrationItem {
public:
    ColorDiffCalibration() = default;

    [[nodiscard]] CalibrationType type() const noexcept override
    {
        return CalibrationType::ColorDiff;
    }

    [[nodiscard]] bool requiresDistinctOutput() const noexcept override
    {
        return true;
    }

    [[nodiscard]] std::unique_ptr<CalibrationItem> cloneForContext() const override
    {
        return std::unique_ptr<CalibrationItem>(new ColorDiffCalibration(*this));
    }

    [[nodiscard]] std::uint64_t cacheFootprintBytes() const noexcept override
    {
        return sizeof(*this)
            + static_cast<std::uint64_t>(coefficientsGr_.capacity()) * sizeof(double)
            + static_cast<std::uint64_t>(coefficientsGb_.capacity()) * sizeof(double)
            + static_cast<std::uint64_t>(mapGr_.total()) * mapGr_.elemSize()
            + static_cast<std::uint64_t>(mapGb_.total()) * mapGb_.elemSize()
            + (runs_ ? sizeof(JointRuns) + runs_->rowOffsets.capacity() * sizeof(std::uint32_t)
                + runs_->values.capacity() * sizeof(JointRun) : 0);
    }

    bool load(const json& root, std::string& error)
    {
        if (!readInt(root, "w", width_, error)
            || !readInt(root, "h", height_, error)
            || !readInt(root, "CenterCol", centerColumn_, error)
            || !readInt(root, "CenterRow", centerRow_, error)
            || !readDouble(root, "MeasDis", measurementDistance_, error)
            || !readDouble(root, "CalibDis", calibrationDistance_, error)
            || !readDoubleArray(root, "ColorDiffCoeffs_GR", coefficientsGr_, error)
            || !readDoubleArray(root, "ColorDiffCoeffs_GB", coefficientsGb_, error)) {
            return false;
        }

        std::vector<double> shiftGr;
        std::vector<double> shiftGb;
        if (!readDoubleArray(root, "ColRowCoeffs_GR", shiftGr, error)
            || !readDoubleArray(root, "ColRowCoeffs_GB", shiftGb, error)) {
            return false;
        }
        if (shiftGr.size() != 2 || shiftGb.size() != 2) {
            error = "ColorDiff ColRowCoeffs arrays must contain two values";
            return false;
        }
        shiftGr_ = { shiftGr[0], shiftGr[1] };
        shiftGb_ = { shiftGb[0], shiftGb[1] };

        if (width_ < 3 || height_ < 3
            || width_ > (std::numeric_limits<std::uint16_t>::max)()
            || height_ > (std::numeric_limits<std::uint16_t>::max)()) {
            error = "ColorDiff dimensions must be between 3 and 65535 pixels";
            return false;
        }
        if (coefficientsGr_.empty() || coefficientsGb_.empty()) {
            error = "ColorDiff coefficient arrays must not be empty";
            return false;
        }
        if (measurementDistance_ == 0.0) {
            error = "ColorDiff MeasDis must not be zero";
            return false;
        }

        try {
            buildMaps(
                width_, height_, centerColumn_, centerRow_,
                mapGr_, mapGb_, &runs_);
        }
        catch (const cv::Exception& exception) {
            error = "Unable to create ColorDiff maps: " + std::string(exception.what());
            return false;
        }
        return true;
    }

    bool apply(
        const ImageView& raw,
        float*,
        const ExecutionOptions& options,
        std::string& error) override
    {
        fallbackScratch_.create(
            static_cast<int>(raw.height),
            static_cast<int>(raw.width),
            imageType(raw));
        ImageView destination = raw;
        destination.data = fallbackScratch_.data;
        destination.dataLength = fallbackScratch_.total() * fallbackScratch_.elemSize();
        return applyOutOfPlace(raw, destination, options, error)
            && copyResultToRaw(fallbackScratch_, raw, error);
    }

    bool applyOutOfPlace(
        const ImageView& raw,
        const ImageView& destination,
        const ExecutionOptions& options,
        std::string& error) override
    {
        if (!validCvDimensions(raw, error)) {
            return false;
        }
        if (!validDistinctOutput(raw, destination, error)) {
            return false;
        }

        try {
            const cv::Mat* selectedGr = nullptr;
            const cv::Mat* selectedGb = nullptr;
            if (!selectMaps(raw, options, selectedGr, selectedGb, error)) {
                return false;
            }
            const JointRuns* runs = selectedGr == &mapGr_ ? runs_.get() : nullptr;
            if (runs) {
                return applyTyped<RunOffset>(raw, destination, options, *selectedGr, *selectedGb, error, runs);
            }
            return selectedGr->type() == CV_8UC1
                ? applyTyped<std::uint8_t>(raw, destination, options, *selectedGr, *selectedGb, error, nullptr)
                : applyTyped<MapEntry>(raw, destination, options, *selectedGr, *selectedGb, error, nullptr);
        }
        catch (const cv::Exception& exception) {
            error = "ColorDiff calibration failed: " + std::string(exception.what());
            return false;
        }
    }

private:
    ColorDiffCalibration(const ColorDiffCalibration& source)
        : width_(source.width_)
        , height_(source.height_)
        , centerColumn_(source.centerColumn_)
        , centerRow_(source.centerRow_)
        , measurementDistance_(source.measurementDistance_)
        , calibrationDistance_(source.calibrationDistance_)
        , coefficientsGr_(source.coefficientsGr_)
        , coefficientsGb_(source.coefficientsGb_)
        , shiftGr_(source.shiftGr_)
        , shiftGb_(source.shiftGb_)
        , mapGr_(source.mapGr_)
        , mapGb_(source.mapGb_)
        , runs_(source.runs_)
    {
    }

    using MapEntry = cv::Vec<std::uint16_t, 2>;
    using RunOffset = std::uint16_t;

    struct ChannelEntries {
        MapEntry red;
        MapEntry blue;
    };

    struct JointRun {
        std::uint16_t end;
        RunOffset red;
        RunOffset blue;
    };

    struct JointRuns {
        std::vector<std::uint32_t> rowOffsets;
        std::vector<JointRun> values;
    };

    template <typename Entry>
    static bool packOffsets(int row, int column, const MapEntry& red, const MapEntry& blue,
        Entry& packedRed, Entry& packedBlue)
    {
        // Dense entries use two biased four-bit offsets. Runs can use a
        // byte per axis while retaining less than one byte per image pixel.
        constexpr int axisBits = sizeof(Entry) * 4;
        constexpr int bias = 1 << (axisBits - 1);
        const auto redX = static_cast<unsigned>(red[0] - column + bias);
        const auto redY = static_cast<unsigned>(red[1] - row + bias);
        const auto blueX = static_cast<unsigned>(blue[0] - column + bias);
        const auto blueY = static_cast<unsigned>(blue[1] - row + bias);
        if ((redX | redY | blueX | blueY) >= (1u << axisBits)) return false;
        packedRed = static_cast<Entry>(redX | (redY << axisBits));
        packedBlue = static_cast<Entry>(blueX | (blueY << axisBits));
        return true;
    }

#if defined(_M_X64)
    static bool defaultColorDiffControls() noexcept
    {
#if !defined(_M_ARM64EC)
        return (_mm_getcsr() & 0xffc0U) == 0x1f80U;
#else
        return false;
#endif
    }

    template <typename ComputeRow>
    static std::shared_ptr<const JointRuns> buildRuns(int width, int height, int mirrorPairs,
        const ComputeRow& computeRow)
    {
        const auto maxEntries = static_cast<std::size_t>(width) * height / 8;
        std::atomic<std::size_t> entryCount = 0;
        std::atomic<bool> failed = false;
        std::vector<std::vector<JointRun>> rows(height);
        cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
            std::unique_ptr<ChannelEntries[]> mirrored;
            if (mirrorPairs != 0 && defaultColorDiffControls()) {
                mirrored.reset(new (std::nothrow) ChannelEntries[mirrorPairs]);
            }
            for (int row = range.start; row < range.end; ++row) {
                if (failed.load(std::memory_order_relaxed)) return;
                auto& output = rows[row];
                RunOffset previousRed = 0, previousBlue = 0;
                const bool complete = computeRow(row, [&](int column, const MapEntry& red, const MapEntry& blue) {
                    RunOffset packedRed, packedBlue;
                    if (!packOffsets(row, column, red, blue, packedRed, packedBlue)) return false;
                    if (packedRed != previousRed || packedBlue != previousBlue) {
                        if (column > 0) output.push_back({static_cast<std::uint16_t>(column), previousRed, previousBlue});
                        previousRed = packedRed;
                        previousBlue = packedBlue;
                    }
                    return true;
                }, mirrored.get());
                if (!complete) {
                    failed.store(true, std::memory_order_relaxed);
                    return;
                }
                output.push_back({static_cast<std::uint16_t>(width), previousRed, previousBlue});
                const auto previous = entryCount.fetch_add(output.size(), std::memory_order_relaxed);
                if (previous + output.size() > maxEntries) {
                    failed.store(true, std::memory_order_relaxed);
                    return;
                }
            }
        });
        if (failed.load(std::memory_order_relaxed)) return {};
        auto runs = std::make_shared<JointRuns>();
        runs->rowOffsets.reserve(static_cast<std::size_t>(height) + 1);
        runs->values.reserve(entryCount.load(std::memory_order_relaxed));
        for (const auto& row : rows) {
            runs->rowOffsets.push_back(static_cast<std::uint32_t>(runs->values.size()));
            runs->values.insert(runs->values.end(), row.begin(), row.end());
        }
        runs->rowOffsets.push_back(static_cast<std::uint32_t>(runs->values.size()));
        return runs;
    }
#endif

    // Other layouts reuse their original kernels with one exact map row per
    // worker. Full-size contexts never need to retain a second copy of the maps.
    template<typename Entry>
    class MapRow {
    public:
        MapRow(const cv::Mat& map, const JointRuns* runs, int width, bool red)
            : map_(map), runs_(runs), red_(red), row_(runs ? width : 0)
        {
        }

        const Entry* get(int row)
        {
            if constexpr (std::is_same_v<Entry, RunOffset>) {
                if (runs_) {
                    int begin = 0;
                    for (auto index = runs_->rowOffsets[row]; index < runs_->rowOffsets[row + 1]; ++index) {
                        const auto& run = runs_->values[index];
                        std::fill_n(row_.data() + begin, run.end - begin, red_ ? run.red : run.blue);
                        begin = run.end;
                    }
                    return row_.data();
                }
            }
            return map_.ptr<Entry>(row);
        }

    private:
        const cv::Mat& map_;
        const JointRuns* runs_;
        bool red_;
        std::vector<Entry> row_;
    };

    template<typename Entry>
    static std::size_t sourcePixel(const Entry& entry, std::size_t pixel, int width)
    {
        if constexpr (std::is_integral_v<Entry>) {
            constexpr int axisBits = sizeof(Entry) * 4;
            constexpr int bias = 1 << (axisBits - 1);
            const auto dx = static_cast<int>(entry & ((1u << axisBits) - 1)) - bias;
            const auto dy = static_cast<int>(entry >> axisBits) - bias;
            return static_cast<std::size_t>(static_cast<std::ptrdiff_t>(pixel)
                + static_cast<std::ptrdiff_t>(dy) * width + dx);
        }
        else {
            return static_cast<std::size_t>(entry[1]) * width + entry[0];
        }
    }

    template<typename Entry>
    bool applyTyped(
        const ImageView& raw,
        const ImageView& destination,
        const ExecutionOptions& options,
        const cv::Mat& mapGr,
        const cv::Mat& mapGb,
        std::string& error,
        const JointRuns* runs)
    {
        const bool flipRows = options.rawOutputFlip == 0;

        if (!options.interleavedBgr) {
            if (raw.channels != 3) {
                error = "Planar ColorDiff requires ImageView.channels == 3";
                return false;
            }
            return raw.bitsPerChannel == 8
                ? applyPlanar<std::uint8_t, Entry>(raw, destination, mapGr, mapGb, flipRows, runs)
                : applyPlanar<std::uint16_t, Entry>(raw, destination, mapGr, mapGb, flipRows, runs);
        }

        switch (options.rgbType) {
        case 0:
            if (raw.channels != 3) {
                error = "Combined ColorDiff requires a three-channel BGR image";
                return false;
            }
            if (options.rawOutputFlip == 1 || options.rawOutputFlip == -1) {
                const bool flipBothAxes = options.rawOutputFlip == -1;
                return raw.bitsPerChannel == 8
                    ? applyInterleavedHorizontal<std::uint8_t, Entry>(raw, destination, mapGr, mapGb, flipBothAxes, runs)
                    : applyInterleavedHorizontal<std::uint16_t, Entry>(raw, destination, mapGr, mapGb, flipBothAxes, runs);
            }
            return raw.bitsPerChannel == 8
                ? applyInterleaved<std::uint8_t, Entry>(raw, destination, mapGr, mapGb, flipRows, runs)
                : applyInterleaved<std::uint16_t, Entry>(raw, destination, mapGr, mapGb, flipRows, runs);
        case 1:
        case 2:
        case 3:
            if (raw.channels != 1) {
                error = "Single-channel ColorDiff requires ImageView.channels == 1";
                return false;
            }
            if (options.rgbType == 2) {
                if (!flipRows) {
                    std::memcpy(destination.data, raw.data, imageByteCount(raw));
                    return true;
                }
                const std::size_t rowBytes = imageByteCount(raw) / raw.height;
                cv::parallel_for_(cv::Range(0, raw.height), [&](const cv::Range& range) {
                    for (int row = range.start; row < range.end; ++row) {
                        const auto targetRow = raw.height - 1 - row;
                        std::memcpy(destination.data + targetRow * rowBytes, raw.data + row * rowBytes, rowBytes);
                    }
                });
                return true;
            }
            return raw.bitsPerChannel == 8
                ? applySingle<std::uint8_t, Entry>(
                    raw,
                    destination,
                    options.rgbType == 1 ? mapGr : mapGb, flipRows, runs, options.rgbType == 1)
                : applySingle<std::uint16_t, Entry>(
                    raw,
                    destination,
                    options.rgbType == 1 ? mapGr : mapGb, flipRows, runs, options.rgbType == 1);
        default:
            error = "ColorDiff rgbType must be 0 (BGR), 1 (R), 2 (G), or 3 (B)";
            return false;
        }
    }


    void buildMaps(
        int width,
        int height,
        int centerColumn,
        int centerRow,
        cv::Mat& destinationGr,
        cv::Mat& destinationGb,
        [[maybe_unused]] std::shared_ptr<const JointRuns>* destinationRuns = nullptr) const
    {
        const auto sharedTerms = (std::min)(coefficientsGr_.size(), coefficientsGb_.size());
        int pairedColumns = 0;
#if defined(_M_X64)
        if (destinationRuns && centerColumn > 0 && centerColumn < width - 1
            && centerRow >= 0 && centerRow < height && defaultColorDiffControls()
            && (std::max)(coefficientsGr_.size(), coefficientsGb_.size()) >= 3) {
            const int overlap = (std::min)(centerColumn, width - 1 - centerColumn);
            if (overlap >= width / 4) pairedColumns = overlap;
        }
#endif
        const auto computeRow = [&](int row, const auto& write, ChannelEntries* mirrored = nullptr) {
            const double deltaRow = static_cast<double>(row - centerRow);
            const double rowSquared = std::pow(deltaRow, 2.0);
            struct TargetRadii { double red; double blue; };
            const auto evaluate = [&](double deltaColumn, double radius,
                const TargetRadii* reusedRadii, TargetRadii* recordedRadii) -> ChannelEntries {
                const double angle = std::atan2(deltaColumn, deltaRow);
                const double angleSin = std::sin(angle);
                const double angleCos = std::cos(angle);
                const auto mapRadius = [&](double targetRadius, const std::array<double, 2>& columnRowShift) {
                    const double mappedRow = (radius - targetRadius) * angleCos
                        + centerRow - columnRowShift[1];
                    const double mappedColumn = (radius - targetRadius) * angleSin
                        + centerColumn - columnRowShift[0];
                    int sourceRow = static_cast<int>(mappedRow + 0.5);
                    int sourceColumn = static_cast<int>(mappedColumn + 0.5);
                    sourceRow = (std::max)(1, (std::min)(sourceRow, height - 2));
                    sourceColumn = (std::max)(1, (std::min)(sourceColumn, width - 2));
                    return MapEntry(static_cast<std::uint16_t>(sourceColumn),
                        static_cast<std::uint16_t>(sourceRow));
                };
                if (reusedRadii) {
                    return {mapRadius(reusedRadii->red, shiftGr_), mapRadius(reusedRadii->blue, shiftGb_)};
                }

                // The first two powers are exactly 1 and radius. Keep the
                // original accumulation order before rounding coordinates.
                double targetRadiusGr = 0.0 + coefficientsGr_.front();
                double targetRadiusGb = 0.0 + coefficientsGb_.front();
                if (sharedTerms > 1) {
                    targetRadiusGr += coefficientsGr_[1] * radius;
                    targetRadiusGb += coefficientsGb_[1] * radius;
                }
                for (std::size_t index = 2; index < sharedTerms; ++index) {
                    const double radiusPower = std::pow(radius, static_cast<int>(index));
                    targetRadiusGr += coefficientsGr_[index] * radiusPower;
                    targetRadiusGb += coefficientsGb_[index] * radiusPower;
                }

                const auto computeEntry = [&](double targetRadius, const std::vector<double>& coefficients,
                    const std::array<double, 2>& columnRowShift, double* recordedRadius) {
                    for (std::size_t index = sharedTerms; index < coefficients.size(); ++index) {
                        const double radiusPower = index == 1 ? radius : std::pow(radius, static_cast<int>(index));
                        targetRadius += coefficients[index] * radiusPower;
                    }
                    targetRadius = targetRadius / measurementDistance_ * calibrationDistance_;
                    if (recordedRadius) *recordedRadius = targetRadius;
                    return mapRadius(targetRadius, columnRowShift);
                };
                return {computeEntry(targetRadiusGr, coefficientsGr_, shiftGr_, recordedRadii ? &recordedRadii->red : nullptr),
                    computeEntry(targetRadiusGb, coefficientsGb_, shiftGb_, recordedRadii ? &recordedRadii->blue : nullptr)};
            };
            const auto writeEntries = [&](int column, const ChannelEntries& values) {
                return write(column, values.red, values.blue);
            };
            for (int column = 0; column < width; ++column) {
                if (mirrored && column > centerColumn && column <= centerColumn + pairedColumns) {
                    if (!writeEntries(column, mirrored[column - centerColumn - 1])) return false;
                    continue;
                }
                const double deltaColumn = static_cast<double>(column - centerColumn);
                const double columnSquared = std::pow(deltaColumn, 2.0);
                const double radius = std::sqrt(columnSquared + rowSquared);
                const bool paired = mirrored && column >= centerColumn - pairedColumns && column < centerColumn;
                TargetRadii radii;
                if (!writeEntries(column, evaluate(deltaColumn, radius, nullptr, paired ? &radii : nullptr))) return false;
                if (paired) {
                    const double opposedSquared = std::pow(-deltaColumn, 2.0);
                    // Share the original polynomial only for identical finite squared
                    // inputs. Evaluate the signed angle and coordinate rounding independently.
                    mirrored[centerColumn - column - 1] = columnSquared == opposedSquared
                        ? evaluate(-deltaColumn, radius, &radii, nullptr)
                        : evaluate(-deltaColumn, std::sqrt(opposedSquared + rowSquared), nullptr, nullptr);
                }
            }
            return true;
        };

#if defined(_M_X64)
        if (destinationRuns && static_cast<std::uint64_t>(width) * height * 6 >= 32ULL * 1024 * 1024) {
            // Full-frame maps with small smooth displacements compress before a dense allocation.
            // A large or irregular shift continues through the original compact/wide builder.
            try {
                if (auto runs = buildRuns(width, height, pairedColumns, computeRow)) {
                    *destinationRuns = std::move(runs);
                    return;
                }
            }
            catch (const std::bad_alloc&) {
            }
        }
#endif
        cv::Mat compactGr(height, width, CV_8UC1);
        cv::Mat compactGb(height, width, CV_8UC1);
        cv::Mat wideGr;
        cv::Mat wideGb;
        std::once_flag allocateWideMaps;
        std::vector<std::uint8_t> wideRows(height);
        const auto expandPrefix = [&](int row, int columns, MapEntry* red, MapEntry* blue) {
            const auto* compactRed = compactGr.ptr<std::uint8_t>(row);
            const auto* compactBlue = compactGb.ptr<std::uint8_t>(row);
            const auto expand = [row](std::uint8_t packed, int column) {
                return MapEntry(static_cast<std::uint16_t>(column + (packed & 15) - 8),
                    static_cast<std::uint16_t>(row + (packed >> 4) - 8));
            };
            for (int column = 0; column < columns; ++column) {
                red[column] = expand(compactRed[column], column);
                blue[column] = expand(compactBlue[column], column);
            }
        };
        cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
            for (int row = range.start; row < range.end; ++row) {
                auto* compactRed = compactGr.ptr<std::uint8_t>(row);
                auto* compactBlue = compactGb.ptr<std::uint8_t>(row);
                MapEntry* wideRed = nullptr;
                MapEntry* wideBlue = nullptr;
                computeRow(row, [&](int column, const MapEntry& red, const MapEntry& blue) {
                    if (wideRed == nullptr) {
                        if (packOffsets(row, column, red, blue, compactRed[column], compactBlue[column]))
                            return true;
                        // Expand the prefix and finish this row with absolute coordinates.
                        std::call_once(allocateWideMaps, [&] {
                            wideGr.create(height, width, CV_16UC2);
                            wideGb.create(height, width, CV_16UC2);
                        });
                        wideRed = wideGr.ptr<MapEntry>(row);
                        wideBlue = wideGb.ptr<MapEntry>(row);
                        expandPrefix(row, column, wideRed, wideBlue);
                        wideRows[row] = 1;
                    }
                    wideRed[column] = red;
                    wideBlue[column] = blue;
                    return true;
                });
            }
        });
        if (wideGr.empty()) {
            destinationGr = std::move(compactGr);
            destinationGb = std::move(compactGb);
            return;
        }

        // One out-of-range offset selects the wide layout for both maps.
        cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
            for (int row = range.start; row < range.end; ++row) {
                if (wideRows[row] == 0) {
                    expandPrefix(row, width, wideGr.ptr<MapEntry>(row), wideGb.ptr<MapEntry>(row));
                }
            }
        });
        destinationGr = std::move(wideGr);
        destinationGb = std::move(wideGb);
    }

    bool selectMaps(
        const ImageView& raw,
        const ExecutionOptions& options,
        const cv::Mat*& selectedGr,
        const cv::Mat*& selectedGb,
        std::string& error)
    {
        if (!validLegacyRoi(options, width_, height_)) {
            if (raw.width != static_cast<std::uint32_t>(width_)
                || raw.height != static_cast<std::uint32_t>(height_)) {
                error = "RAW dimensions do not match the ColorDiff calibration";
                return false;
            }
            selectedGr = &mapGr_;
            selectedGb = &mapGb_;
            return true;
        }

        const int roiX = static_cast<int>(options.roi[0]);
        const int roiY = static_cast<int>(options.roi[1]);
        const int roiWidth = static_cast<int>(options.roi[2]);
        const int roiHeight = static_cast<int>(options.roi[3]);
        if (roiWidth < 3 || roiHeight < 3) {
            error = "ColorDiff ROI dimensions must be at least 3 by 3";
            return false;
        }
        if (raw.width != static_cast<std::uint32_t>(roiWidth)
            || raw.height != static_cast<std::uint32_t>(roiHeight)) {
            error = "ColorDiff ROI dimensions do not match the RAW buffer";
            return false;
        }

        if (roiX_ != roiX || roiY_ != roiY
            || roiWidth_ != roiWidth || roiHeight_ != roiHeight
            || roiMapGr_.empty() || roiMapGb_.empty()) {
            buildMaps(
                roiWidth, roiHeight, centerColumn_ - roiX, centerRow_ - roiY,
                roiMapGr_, roiMapGb_);
            roiX_ = roiX;
            roiY_ = roiY;
            roiWidth_ = roiWidth;
            roiHeight_ = roiHeight;
        }

        selectedGr = &roiMapGr_;
        selectedGb = &roiMapGb_;
        return true;
    }

    template<typename Sample, typename Entry>
    bool applyInterleaved(
        const ImageView& raw,
        const ImageView& output,
        const cv::Mat& mapGr,
        const cv::Mat& mapGb,
        bool flipRows,
        const JointRuns* runs)
    {
#if defined(_M_X64)
        if constexpr (std::is_same_v<Sample, std::uint16_t> && std::is_integral_v<Entry>) {
            // Large outputs exceed the useful cache working set. Stream complete
            // blocks without fetching the old destination pixels into the cache.
            if (imageByteCount(raw) >= 32ULL * 1024 * 1024
                && (reinterpret_cast<std::uintptr_t>(output.data) & 1U) == 0) {
                return applyInterleavedStream16<std::is_same_v<Entry, RunOffset>>(
                    raw, output, mapGr, mapGb, flipRows, runs);
            }
        }
#endif
        const int width = static_cast<int>(raw.width);
        const int height = static_cast<int>(raw.height);
        const auto* source = reinterpret_cast<const Sample*>(raw.data);
        auto* destination = reinterpret_cast<Sample*>(output.data);

        cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
            MapRow<Entry> redRows(mapGr, runs, width, true);
            MapRow<Entry> blueRows(mapGb, runs, width, false);
            for (int row = range.start; row < range.end; ++row) {
                const auto* gr = redRows.get(row);
                const auto* gb = blueRows.get(row);
                const bool borderRow = row == 0 || row == height - 1;
                const int targetRow = flipRows ? height - 1 - row : row;
                for (int column = 0; column < width; ++column) {
                    const std::size_t pixel = static_cast<std::size_t>(row) * width + column;
                    const std::size_t destinationIndex = (static_cast<std::size_t>(targetRow) * width + column) * 3;
                    destination[destinationIndex + 1] = source[pixel * 3 + 1];
                    if (borderRow || column == 0 || column == width - 1) {
                        destination[destinationIndex] = 0;
                        destination[destinationIndex + 2] = 0;
                        continue;
                    }

                    const std::size_t sourceRed =
                        sourcePixel(gr[column], pixel, width) * 3 + 2;
                    const std::size_t sourceBlue =
                        sourcePixel(gb[column], pixel, width) * 3;
                    destination[destinationIndex + 2] = source[sourceRed];
                    destination[destinationIndex] = source[sourceBlue];
                }
            }
        });
        return true;
    }

#if defined(_M_X64)
    // The destination starts on a cache line and each run spans whole 32-pixel blocks.
    static __declspec(noinline) void streamColorRunAvx2(const std::uint16_t* original,
        const std::uint16_t* shiftedBlue, const std::uint16_t* shiftedRed, std::uint16_t* output, int samples)
    {
        if (original == shiftedBlue && original == shiftedRed) {
            for (int index = 0; index < samples; index += 16) {
                _mm256_stream_si256(reinterpret_cast<__m256i*>(output + index),
                    _mm256_loadu_si256(reinterpret_cast<const __m256i*>(original + index)));
            }
        }
        else {
            const auto blue = _mm256_setr_epi16(-1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1);
            const auto green = _mm256_setr_epi16(0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0);
            const auto red = _mm256_setr_epi16(0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0);
            const auto stream = [&](int index, __m256i blueMask, __m256i redMask) {
                const auto g = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(original + index));
                const auto b = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(shiftedBlue + index));
                const auto r = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(shiftedRed + index));
                const auto corrected = _mm256_blendv_epi8(_mm256_blendv_epi8(g, b, blueMask), r, redMask);
                _mm256_stream_si256(reinterpret_cast<__m256i*>(output + index), corrected);
            };
            // Advancing sixteen samples rotates the BGR lane masks by one.
            for (int index = 0; index < samples; index += 48) {
                stream(index, blue, red);
                stream(index + 16, red, green);
                stream(index + 32, green, blue);
            }
        }
        _mm256_zeroupper();
    }

    template<bool useRuns>
    bool applyInterleavedStream16(
        const ImageView& raw,
        const ImageView& output,
        const cv::Mat& mapGr,
        const cv::Mat& mapGb,
        bool flipRows,
        const JointRuns* runs)
    {
        using Entry = std::conditional_t<useRuns, RunOffset, std::uint8_t>;
        constexpr int blockPixels = 32;
        const int width = static_cast<int>(raw.width);
        const int height = static_cast<int>(raw.height);
        const auto* source = reinterpret_cast<const std::uint16_t*>(raw.data);
        auto* destination = reinterpret_cast<std::uint16_t*>(output.data);
        const bool useAvx2 = useRuns && cv::checkHardwareSupport(CV_CPU_AVX2);
        cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
            constexpr auto identity = static_cast<Entry>(useRuns ? 0x8080 : 0x88);
            const auto evenBlue = _mm_setr_epi16(-1, 0, 0, -1, 0, 0, -1, 0);
            const auto evenGreen = _mm_setr_epi16(0, -1, 0, 0, -1, 0, 0, -1);
            const auto evenRed = _mm_setr_epi16(0, 0, -1, 0, 0, -1, 0, 0);
            [[maybe_unused]] const auto isUniform = [](const std::uint8_t* map, std::uint8_t entry) {
                static_assert(blockPixels == 32);
                const auto code = _mm_set1_epi8(static_cast<char>(entry));
                const auto first = _mm_loadu_si128(reinterpret_cast<const __m128i*>(map));
                const auto second = _mm_loadu_si128(reinterpret_cast<const __m128i*>(map + 16));
                return _mm_movemask_epi8(_mm_and_si128(_mm_cmpeq_epi8(first, code), _mm_cmpeq_epi8(second, code))) == 0xFFFF;
            };
            alignas(16) std::uint16_t block[blockPixels * 3];
            for (int row = range.start; row < range.end; ++row) {
                const std::uint8_t* gr = nullptr;
                const std::uint8_t* gb = nullptr;
                const JointRun* run = nullptr;
                if constexpr (useRuns) {
                    run = runs->values.data() + runs->rowOffsets[row];
                }
                else {
                    gr = mapGr.ptr<std::uint8_t>(row);
                    gb = mapGb.ptr<std::uint8_t>(row);
                }
                [[maybe_unused]] const auto runAt = [&](int column) -> const JointRun& {
                    while (column >= run->end) ++run;
                    return *run;
                };
                const auto rowBase = static_cast<std::size_t>(row) * width;
                const int targetRow = flipRows ? height - 1 - row : row;
                auto* outputRow = destination + static_cast<std::size_t>(targetRow) * width * 3;
                const auto writePixel = [&](int column, std::uint16_t* pixel) {
                    const auto index = rowBase + column;
                    pixel[1] = source[index * 3 + 1];
                    if (row == 0 || row == height - 1 || column == 0 || column == width - 1) {
                        pixel[0] = pixel[2] = 0;
                        return;
                    }
                    if constexpr (useRuns) {
                        const auto& offsets = runAt(column);
                        pixel[0] = source[sourcePixel(offsets.blue, index, width) * 3];
                        pixel[2] = source[sourcePixel(offsets.red, index, width) * 3 + 2];
                    }
                    else {
                        pixel[0] = source[sourcePixel(gb[column], index, width) * 3];
                        pixel[2] = source[sourcePixel(gr[column], index, width) * 3 + 2];
                    }
                };
                const auto writePixels = [&](int first, int end, std::uint16_t* out) {
                    if constexpr (useRuns) {
                        if (row != 0 && row != height - 1) {
                            if (first == 0 && first < end) {
                                writePixel(first++, out);
                                out += 3;
                            }
                            const int interiorEnd = (std::min)(end, width - 1);
                            while (first < interiorEnd) {
                                const auto& offsets = runAt(first);
                                const auto pixel = rowBase + first;
                                const auto* blue = source + sourcePixel(offsets.blue, pixel, width) * 3;
                                const auto* red = source + sourcePixel(offsets.red, pixel, width) * 3 + 2;
                                const auto* green = source + pixel * 3 + 1;
                                const int runEnd = (std::min)(interiorEnd, static_cast<int>(offsets.end));
                                for (; first < runEnd; ++first, out += 3, blue += 3, green += 3, red += 3) {
                                    out[0] = *blue;
                                    out[1] = *green;
                                    out[2] = *red;
                                }
                            }
                        }
                    }
                    for (; first < end; ++first, out += 3) writePixel(first, out);
                };
                int column = 0;
                // Keep streamed cache lines separate from scalar heads/tails,
                // including cache lines shared by two adjacent image rows.
                while (column < width && (reinterpret_cast<std::uintptr_t>(outputRow + column * 3) & 63U) != 0)
                    ++column;
                writePixels(0, column, outputRow);
                for (; column + blockPixels <= width;) {
                    // With a constant map entry, the corrected channel comes
                    // from a contiguous run. Keep the sensor borders scalar.
                    if ((!flipRows || useRuns) && row != 0 && row != height - 1 && column > 0 && column + blockPixels < width) {
                        Entry red = 0;
                        Entry blue = 0;
                        int uniformEnd = column + blockPixels;
                        bool uniform = false;
                        if constexpr (useRuns) {
                            const auto& offsets = runAt(column);
                            red = offsets.red;
                            blue = offsets.blue;
                            const int available = (std::min)(static_cast<int>(offsets.end), width - 1) - column;
                            uniformEnd = column + available / blockPixels * blockPixels;
                            uniform = uniformEnd != column;
                        }
                        else {
                            red = gr[column];
                            blue = gb[column];
                            uniform = isUniform(gb + column, blue) && isUniform(gr + column, red);
                        }
                        if (uniform) {
                            const auto pixel = rowBase + column;
                            const auto* original = source + pixel * 3;
                            auto* out = outputRow + column * 3;
                            const int samples = (uniformEnd - column) * 3;
                            if (useAvx2) {
                                const auto* shiftedBlue = source + sourcePixel(blue, pixel, width) * 3;
                                const auto* shiftedRed = source + sourcePixel(red, pixel, width) * 3;
                                streamColorRunAvx2(original, shiftedBlue, shiftedRed, out, samples);
                            }
                            else if (red == identity && blue == identity) {
                                for (int index = 0; index < samples; index += 8) {
                                    _mm_stream_si128(reinterpret_cast<__m128i*>(out + index),
                                        _mm_loadu_si128(reinterpret_cast<const __m128i*>(original + index)));
                                }
                            }
                            else if (red == identity || blue == identity) {
                                const bool moveRed = red != identity;
                                const auto* shifted = source + sourcePixel(moveRed ? red : blue, pixel, width) * 3;
                                const auto firstMask = moveRed ? evenRed : evenBlue;
                                const auto secondMask = moveRed ? evenBlue : evenGreen;
                                const auto thirdMask = moveRed ? evenGreen : evenRed;
                                const auto writeBlend = [&](int index, __m128i mask) {
                                    const auto base = _mm_loadu_si128(reinterpret_cast<const __m128i*>(original + index));
                                    const auto moved = _mm_loadu_si128(reinterpret_cast<const __m128i*>(shifted + index));
                                    const auto corrected = _mm_or_si128(_mm_andnot_si128(mask, base), _mm_and_si128(mask, moved));
                                    _mm_stream_si128(reinterpret_cast<__m128i*>(out + index), corrected);
                                };
                                for (int index = 0; index < samples; index += 24) {
                                    writeBlend(index, firstMask);
                                    writeBlend(index + 8, secondMask);
                                    writeBlend(index + 16, thirdMask);
                                }
                            }
                            else {
                                // The clamped source coordinates and constant
                                // offsets keep these loads within their respective source rows.
                                const auto* shiftedBlue = source + sourcePixel(blue, pixel, width) * 3;
                                const auto* shiftedRed = source + sourcePixel(red, pixel, width) * 3;
                                const auto writeBlend = [&](int index, __m128i blueMask, __m128i greenMask, __m128i redMask) {
                                    const auto b = _mm_loadu_si128(reinterpret_cast<const __m128i*>(shiftedBlue + index));
                                    const auto g = _mm_loadu_si128(reinterpret_cast<const __m128i*>(original + index));
                                    const auto r = _mm_loadu_si128(reinterpret_cast<const __m128i*>(shiftedRed + index));
                                    const auto corrected = _mm_or_si128(_mm_and_si128(b, blueMask),
                                        _mm_or_si128(_mm_and_si128(g, greenMask), _mm_and_si128(r, redMask)));
                                    _mm_stream_si128(reinterpret_cast<__m128i*>(out + index), corrected);
                                };
                                for (int index = 0; index < samples; index += 24) {
                                    writeBlend(index, evenBlue, evenGreen, evenRed);
                                    writeBlend(index + 8, evenGreen, evenRed, evenBlue);
                                    writeBlend(index + 16, evenRed, evenBlue, evenGreen);
                                }
                            }
                            column = uniformEnd;
                            continue;
                        }
                    }
                    writePixels(column, column + blockPixels, block);
                    for (int index = 0; index < blockPixels * 3; index += 8) {
                        _mm_stream_si128(reinterpret_cast<__m128i*>(outputRow + column * 3 + index),
                            _mm_load_si128(reinterpret_cast<const __m128i*>(block + index)));
                    }
                    column += blockPixels;
                }
                writePixels(column, width, outputRow + column * 3);
            }
            // Fence on every worker before it publishes completion to parallel_for_.
            _mm_sfence();
        });
        return true;
    }
#endif

    template<typename Sample, typename Entry>
    bool applyInterleavedHorizontal(
        const ImageView& raw,
        const ImageView& output,
        const cv::Mat& mapGr,
        const cv::Mat& mapGb,
        bool flipRows,
        const JointRuns* runs)
    {
        const int width = static_cast<int>(raw.width);
        const int height = static_cast<int>(raw.height);
        const auto* source = reinterpret_cast<const Sample*>(raw.data);
        auto* destination = reinterpret_cast<Sample*>(output.data);
#if defined(_M_X64)
        constexpr bool canStream = std::is_same_v<Sample, std::uint16_t> && std::is_integral_v<Entry>;
        [[maybe_unused]] const bool streamOutput = canStream && imageByteCount(raw) >= 32ULL * 1024 * 1024;
#endif
        cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
            MapRow<Entry> redRows(mapGr, runs, width, true);
            MapRow<Entry> blueRows(mapGb, runs, width, false);
            for (int row = range.start; row < range.end; ++row) {
                const auto* gr = redRows.get(row);
                const auto* gb = blueRows.get(row);
                const auto rowBase = static_cast<std::size_t>(row) * width;
                const bool borderRow = row == 0 || row == height - 1;
                const int targetRow = flipRows ? height - 1 - row : row;
                auto* outputRow = destination + static_cast<std::size_t>(targetRow) * width * 3;
                const auto writePixel = [&](int targetColumn, Sample* pixel) {
                    // Resolve the map and border in sensor coordinates, then write the mirrored destination.
                    const int column = width - 1 - targetColumn;
                    const auto index = rowBase + column;
                    pixel[1] = source[index * 3 + 1];
                    if (borderRow || column == 0 || column == width - 1) {
                        pixel[0] = pixel[2] = 0;
                        return;
                    }
                    pixel[0] = source[sourcePixel(gb[column], index, width) * 3];
                    pixel[2] = source[sourcePixel(gr[column], index, width) * 3 + 2];
                };
                int column = 0;
#if defined(_M_X64)
                if constexpr (canStream) {
                    if (streamOutput) {
                        constexpr int blockPixels = 32;
                        alignas(16) std::uint16_t block[blockPixels * 3];
                        for (; column < width && (reinterpret_cast<std::uintptr_t>(outputRow + column * 3) & 63U) != 0; ++column)
                            writePixel(column, outputRow + column * 3);
                        for (; column + blockPixels <= width; column += blockPixels) {
                            // The first and last destination columns mirror the
                            // sensor edges. Interior blocks use only mapped taps.
                            if (!borderRow && column > 0 && column + blockPixels < width) {
                                const int firstSensorColumn = width - 1 - column;
                                for (int index = 0; index < blockPixels; ++index) {
                                    const int sensorColumn = firstSensorColumn - index;
                                    const auto sensorPixel = rowBase + sensorColumn;
                                    auto* pixel = block + index * 3;
                                    pixel[0] = source[sourcePixel(gb[sensorColumn], sensorPixel, width) * 3];
                                    pixel[1] = source[sensorPixel * 3 + 1];
                                    pixel[2] = source[sourcePixel(gr[sensorColumn], sensorPixel, width) * 3 + 2];
                                }
                            }
                            else {
                                for (int index = 0; index < blockPixels; ++index)
                                    writePixel(column + index, block + index * 3);
                            }
                            for (int index = 0; index < blockPixels * 3; index += 8) {
                                _mm_stream_si128(reinterpret_cast<__m128i*>(outputRow + column * 3 + index),
                                    _mm_load_si128(reinterpret_cast<const __m128i*>(block + index)));
                            }
                        }
                    }
                }
#endif
                for (; column < width; ++column) writePixel(column, outputRow + column * 3);
            }
#if defined(_M_X64)
            if constexpr (canStream) {
                if (streamOutput) _mm_sfence();
            }
#endif
        });
        return true;
    }

    template<typename Sample, typename Entry>
    bool applySingle(
        const ImageView& raw,
        const ImageView& output,
        const cv::Mat& map,
        bool flipRows,
        const JointRuns* runs,
        bool red)
    {
        const int width = static_cast<int>(raw.width);
        const int height = static_cast<int>(raw.height);
        const auto* source = reinterpret_cast<const Sample*>(raw.data);
        auto* destination = reinterpret_cast<Sample*>(output.data);

        cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
            MapRow<Entry> rows(map, runs, width, red);
            for (int row = range.start; row < range.end; ++row) {
                const auto* mapRow = rows.get(row);
                const bool borderRow = row == 0 || row == height - 1;
                const int targetRow = flipRows ? height - 1 - row : row;
                for (int column = 0; column < width; ++column) {
                    const std::size_t destinationIndex =
                        static_cast<std::size_t>(targetRow) * width + column;
                    if (borderRow || column == 0 || column == width - 1) {
                        destination[destinationIndex] = 0;
                    }
                    else {
                        const std::size_t sourceIndex =
                            sourcePixel(mapRow[column], static_cast<std::size_t>(row) * width + column, width);
                        destination[destinationIndex] = source[sourceIndex];
                    }
                }
            }
        });
        return true;
    }

    template<typename Sample, typename Entry>
    bool applyPlanar(
        const ImageView& raw,
        const ImageView& output,
        const cv::Mat& mapGr,
        const cv::Mat& mapGb,
        bool flipRows,
        const JointRuns* runs)
    {
        const int width = static_cast<int>(raw.width);
        const int height = static_cast<int>(raw.height);
        const std::size_t pixels = static_cast<std::size_t>(width) * height;
        const auto* source = reinterpret_cast<const Sample*>(raw.data);
        auto* destination = reinterpret_cast<Sample*>(output.data);

        cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
            MapRow<Entry> redRows(mapGr, runs, width, true);
            MapRow<Entry> blueRows(mapGb, runs, width, false);
            for (int row = range.start; row < range.end; ++row) {
                const auto* gr = redRows.get(row);
                const auto* gb = blueRows.get(row);
                const bool borderRow = row == 0 || row == height - 1;
                const int targetRow = flipRows ? height - 1 - row : row;
                for (int column = 0; column < width; ++column) {
                    const std::size_t pixel = static_cast<std::size_t>(row) * width + column;
                    const std::size_t destinationPixel = static_cast<std::size_t>(targetRow) * width + column;
                    destination[pixels + destinationPixel] = source[pixels + pixel];
                    if (borderRow || column == 0 || column == width - 1) {
                        destination[destinationPixel] = 0;
                        destination[pixels * 2 + destinationPixel] = 0;
                        continue;
                    }

                    const std::size_t sourceRed =
                        sourcePixel(gr[column], pixel, width);
                    const std::size_t sourceBlue =
                        sourcePixel(gb[column], pixel, width);
                    destination[destinationPixel] = source[sourceRed];
                    destination[pixels * 2 + destinationPixel] = source[pixels * 2 + sourceBlue];
                }
            }
        });
        return true;
    }

    int width_ = 0;
    int height_ = 0;
    int centerColumn_ = 0;
    int centerRow_ = 0;
    double measurementDistance_ = 0.0;
    double calibrationDistance_ = 0.0;
    std::vector<double> coefficientsGr_;
    std::vector<double> coefficientsGb_;
    std::array<double, 2> shiftGr_{};
    std::array<double, 2> shiftGb_{};

    cv::Mat mapGr_;
    cv::Mat mapGb_;
    std::shared_ptr<const JointRuns> runs_;
    cv::Mat roiMapGr_;
    cv::Mat roiMapGb_;
    int roiX_ = -1;
    int roiY_ = -1;
    int roiWidth_ = -1;
    int roiHeight_ = -1;

    cv::Mat fallbackScratch_;
};

class AngleShiftCalibration final : public CalibrationItem {
public:
    AngleShiftCalibration() = default;

    [[nodiscard]] CalibrationType type() const noexcept override
    {
        return CalibrationType::AngleShift;
    }

    [[nodiscard]] bool requiresDistinctOutput() const noexcept override
    {
        return true;
    }

    [[nodiscard]] std::unique_ptr<CalibrationItem> cloneForContext() const override
    {
        return std::unique_ptr<CalibrationItem>(new AngleShiftCalibration(*this));
    }

    bool load(const json& root, std::string& error)
    {
        if (!readDouble(root, "optical_center_x", opticalCenterX_, error)
            || !readDouble(root, "optical_center_y", opticalCenterY_, error)
            || !readDouble(root, "interpolate_ratio", interpolationRatio_, error)
            || !readInt(root, "coefficient_order", coefficientOrder_, error)
            || !readInt(root, "target_row", targetRows_, error)
            || !readInt(root, "target_col", targetColumns_, error)
            || !readDoubleArray(root, "coeff_r", coefficientsRed_, error)
            || !readDoubleArray(root, "coeff_g", coefficientsGreen_, error)
            || !readDoubleArray(root, "coeff_b", coefficientsBlue_, error)
            || !readDoubleArray(root, "rowColShift", rowColumnShift_, error)) {
            return false;
        }

        if (coefficientOrder_ < 0) {
            error = "AngleShift coefficient_order must not be negative";
            return false;
        }
        const std::size_t expectedCount = static_cast<std::size_t>(coefficientOrder_) + 1;
        if (coefficientsRed_.size() != expectedCount
            || coefficientsGreen_.size() != expectedCount
            || coefficientsBlue_.size() != expectedCount) {
            error = "AngleShift coefficient array length does not match coefficient_order";
            return false;
        }
        if (rowColumnShift_.size() != 2) {
            error = "AngleShift rowColShift must contain two values";
            return false;
        }
        if (interpolationRatio_ <= 0.0) {
            error = "AngleShift interpolate_ratio must be positive";
            return false;
        }
        if (targetRows_ <= 0 || targetColumns_ <= 0) {
            error = "AngleShift target dimensions must be positive";
            return false;
        }
        return true;
    }

    bool apply(
        const ImageView& raw,
        float*,
        const ExecutionOptions& options,
        std::string& error) override
    {
        fallbackScratch_.create(
            static_cast<int>(raw.height),
            static_cast<int>(raw.width),
            imageType(raw));
        ImageView destination = raw;
        destination.data = fallbackScratch_.data;
        destination.dataLength = fallbackScratch_.total() * fallbackScratch_.elemSize();
        return applyOutOfPlace(raw, destination, options, error)
            && copyResultToRaw(fallbackScratch_, raw, error);
    }

    bool applyOutOfPlace(
        const ImageView& raw,
        const ImageView& destination,
        const ExecutionOptions&,
        std::string& error) override
    {
        if (raw.channels != 3) {
            error = "AngleShift requires a three-channel image";
            return false;
        }
        if (!validCvDimensions(raw, error)) {
            return false;
        }
        if (!validDistinctOutput(raw, destination, error)) {
            return false;
        }
        if (raw.width != static_cast<std::uint32_t>(targetColumns_)
            || raw.height != static_cast<std::uint32_t>(targetRows_)) {
            error = "AngleShift target dimensions do not match the RAW buffer";
            return false;
        }

        try {
            // Integer enlargement keeps the cubic phase unchanged when the
            // source origin moves by whole pixels. The vendored IPP 16-bit
            // resize has matching rounding for these scales; other backends,
            // bit depths and fractional scales retain the full-frame path.
            const bool allowTiles = raw.bitsPerChannel == 16 && cv::ipp::useIPP()
                && interpolationRatio_ >= 2.0 && interpolationRatio_ <= 4.0
                && interpolationRatio_ == std::floor(interpolationRatio_);
            if (!ensureMaps(
                    static_cast<int>(raw.width),
                    static_cast<int>(raw.height),
                    allowTiles,
                    error)) {
                return false;
            }

            cv::Mat source(
                static_cast<int>(raw.height),
                static_cast<int>(raw.width),
                imageType(raw),
                raw.data);

            if (!tiles_.empty()) {
                renderTiles(source, destination);
                return true;
            }

            // OpenCV copies the entire input when the rounded size is unchanged.
            // The gather can read those pixels directly from its distinct source.
            const cv::Mat* samples = &source;
            if (source.cols != resizedColumns_ || source.rows != resizedRows_) {
                cv::resize(source, resized_, cv::Size(resizedColumns_, resizedRows_), 0.0, 0.0, cv::INTER_CUBIC);
                samples = &resized_;
            }
            if (raw.bitsPerChannel == 8) {
                render<std::uint8_t>(*samples, destination);
            }
            else {
                render<std::uint16_t>(*samples, destination);
            }
            return true;
        }
        catch (const cv::Exception& exception) {
            error = "AngleShift calibration failed: " + std::string(exception.what());
            return false;
        }
    }

private:
    AngleShiftCalibration(const AngleShiftCalibration& source)
        : opticalCenterX_(source.opticalCenterX_)
        , opticalCenterY_(source.opticalCenterY_)
        , interpolationRatio_(source.interpolationRatio_)
        , coefficientOrder_(source.coefficientOrder_)
        , targetRows_(source.targetRows_)
        , targetColumns_(source.targetColumns_)
        , coefficientsRed_(source.coefficientsRed_)
        , coefficientsGreen_(source.coefficientsGreen_)
        , coefficientsBlue_(source.coefficientsBlue_)
        , rowColumnShift_(source.rowColumnShift_)
    {
    }

    using IndexEntry = std::array<std::int32_t, 3>;

    struct SourceCoordinate {
        int x = -1;
        int y = -1;

        bool valid() const noexcept { return x >= 0; }
        int index(int width) const noexcept { return valid() ? y * width + x : -1; }
    };

    struct CoordinateOffset {
        std::int8_t x;
        std::int8_t y;
    };

    struct CompactIndexEntry {
        std::int32_t anchor;
        CoordinateOffset blue;
        CoordinateOffset red;
    };
    static_assert(sizeof(CompactIndexEntry) == 8);
    static constexpr auto invalidOffset = (std::numeric_limits<std::int8_t>::min)();

    struct IndexRow {
        int first = 0;
        int end = 0;
        std::size_t offset = 0;
    };

    bool compactSampleIndices(const SourceCoordinate& blue, const SourceCoordinate& green,
        const SourceCoordinate& red, CompactIndexEntry& compact) const noexcept
    {
        const auto& anchor = green.valid() ? green : blue.valid() ? blue : red;
        const auto encode = [&](const SourceCoordinate& sample, CoordinateOffset& offset) {
            if (!sample.valid()) {
                offset = {invalidOffset, 0};
                return true;
            }
            const int x = sample.x - anchor.x;
            const int y = sample.y - anchor.y;
            if (x < -127 || x > 127 || y < -127 || y > 127) return false;
            offset = {static_cast<std::int8_t>(x), static_cast<std::int8_t>(y)};
            return true;
        };
        const int base = anchor.valid() ? anchor.index(resizedColumns_) : 0;
        // A complemented anchor records that green is outside the source.
        compact.anchor = green.valid() ? base : ~base;
        return encode(blue, compact.blue) && encode(red, compact.red);
    }

    IndexEntry expandSampleIndices(const CompactIndexEntry& compact) const noexcept
    {
        const bool validGreen = compact.anchor >= 0;
        const int base = validGreen ? compact.anchor : ~compact.anchor;
        const auto decode = [&](CoordinateOffset offset) {
            return offset.x == invalidOffset ? -1 : base + (offset.y * resizedColumns_ + offset.x);
        };
        return {decode(compact.blue), validGreen ? base : -1, decode(compact.red)};
    }

    struct ResizeTile {
        cv::Rect source;
        cv::Rect output;
    };

    bool ensureMaps(int inputColumns, int inputRows, bool allowTiles, std::string& error)
    {
        if (inputColumns_ == inputColumns && inputRows_ == inputRows
            && mapsAllowTiles_ == allowTiles
            && !indexRows_.empty()) {
            return true;
        }

        const double scaledColumns = inputColumns * interpolationRatio_;
        const double scaledRows = inputRows * interpolationRatio_;
        if (!std::isfinite(scaledColumns) || !std::isfinite(scaledRows)
            || scaledColumns < 1.0 || scaledRows < 1.0
            || scaledColumns > (std::numeric_limits<std::uint16_t>::max)()
            || scaledRows > (std::numeric_limits<std::uint16_t>::max)()) {
            error = "AngleShift resized dimensions exceed the legacy ushort range";
            return false;
        }

        // The old implementation explicitly casts these sizes to ushort.
        resizedColumns_ = static_cast<std::uint16_t>(scaledColumns);
        resizedRows_ = static_cast<std::uint16_t>(scaledRows);
        const std::uint64_t resizedPixels =
            static_cast<std::uint64_t>(resizedColumns_) * resizedRows_;
        if (resizedPixels > static_cast<std::uint64_t>((std::numeric_limits<std::int32_t>::max)())) {
            error = "AngleShift resized image is too large for cached source indices";
            return false;
        }

        const double opticalColumn = opticalCenterX_ * interpolationRatio_;
        const double opticalRow = opticalCenterY_ * interpolationRatio_;
        inputColumns_ = inputRows_ = -1;
        tiles_.clear();
        tileScratch_.clear();
        resized_.release();
        compactSourceIndices_.reset();
        sourceIndices_.reset();
        indexRows_.resize(targetRows_);

        const double maxRadius = static_cast<double>((std::min)(resizedRows_, resizedColumns_)) / 2.0;
        cv::parallel_for_(cv::Range(0, targetRows_), [&](const cv::Range& range) {
            for (int row = range.start; row < range.end; ++row) {
                const double deltaRow = row * interpolationRatio_ - opticalRow;
                const auto deltaAt = [&](int column) {
                    return column * interpolationRatio_ - opticalColumn;
                };
                const auto radiusAt = [&](double deltaColumn) {
                    return std::sqrt(deltaRow * deltaRow + deltaColumn * deltaColumn);
                };
                const auto boundary = [&](int first, const auto& before) {
                    int end = targetColumns_;
                    while (first < end) {
                        const int middle = first + (end - first) / 2;
                        if (before(deltaAt(middle))) {
                            first = middle + 1;
                        }
                        else {
                            end = middle;
                        }
                    }
                    return first;
                };

                // The legacy radius grows monotonically away from the optical center.
                // Use the same radius calculation at the two row boundaries, including
                // samples exactly on the radius and fractional optical centers.
                auto& indices = indexRows_[row];
                indices.first = boundary(0, [&](double deltaColumn) {
                    return deltaColumn < 0.0 && radiusAt(deltaColumn) > maxRadius;
                });
                indices.end = boundary(indices.first, [&](double deltaColumn) {
                    return !(deltaColumn >= 0.0 && radiusAt(deltaColumn) > maxRadius);
                });
            }
        });

        std::size_t entries = 0;
        for (auto& row : indexRows_) {
            row.offset = entries;
            entries += static_cast<std::size_t>(row.end - row.first);
        }
        // Most calibrated color shifts are small. Very wide maps go directly
        // to the full representation to avoid building an unusable compact map.
        const auto compactCandidate = [maxRadius](const std::vector<double>& coefficients) {
            double bound = 0.0;
            double power = 1.0;
            for (double coefficient : coefficients) {
                bound += std::abs(coefficient) * power;
                if (!(bound <= 48.0)) return false;
                power *= maxRadius;
            }
            return true;
        };
        const bool tryCompact = !allowTiles && entries >= 512U * 1024U
            && compactCandidate(coefficientsBlue_) && compactCandidate(coefficientsGreen_) && compactCandidate(coefficientsRed_);
        std::atomic<bool> compactFailed{false};
        const auto buildRows = [&]<typename Entry>(const cv::Range& range, Entry* storage) {
            for (int row = range.start; row < range.end; ++row) {
                if constexpr (std::is_same_v<Entry, CompactIndexEntry>) {
                    if (compactFailed.load(std::memory_order_relaxed)) return;
                }
                const auto& indices = indexRows_[row];
                auto* entry = storage + indices.offset;
                const double deltaRow = row * interpolationRatio_ - opticalRow;
                for (int column = indices.first; column < indices.end; ++column, ++entry) {
                    const double deltaColumn = column * interpolationRatio_ - opticalColumn;
                    const double radius = std::sqrt(deltaRow * deltaRow + deltaColumn * deltaColumn);
                    const double denominator = radius + 1.0e-12;
                    const double angleCos = deltaColumn / denominator;
                    const double angleSin = deltaRow / denominator;

                    const auto blue = correctedCoordinate(coefficientsBlue_, radius, angleCos, angleSin, opticalColumn, opticalRow);
                    const auto green = correctedCoordinate(coefficientsGreen_, radius, angleCos, angleSin, opticalColumn, opticalRow);
                    const auto red = correctedCoordinate(coefficientsRed_, radius, angleCos, angleSin, opticalColumn, opticalRow);
                    if constexpr (std::is_same_v<Entry, CompactIndexEntry>) {
                        if (!compactSampleIndices(blue, green, red, *entry)) {
                            compactFailed.store(true, std::memory_order_relaxed);
                            return;
                        }
                    }
                    else {
                        *entry = {blue.index(resizedColumns_), green.index(resizedColumns_), red.index(resizedColumns_)};
                    }
                }
            }
        };
        const cv::Range rows(0, targetRows_);
        if (tryCompact) {
            compactSourceIndices_ = std::make_unique_for_overwrite<CompactIndexEntry[]>(entries);
            cv::parallel_for_(rows, [&](const cv::Range& range) { buildRows(range, compactSourceIndices_.get()); });
            if (compactFailed.load(std::memory_order_relaxed)) compactSourceIndices_.reset();
        }
        if (!compactSourceIndices_) {
            sourceIndices_ = std::make_unique_for_overwrite<IndexEntry[]>(entries);
            cv::parallel_for_(rows, [&](const cv::Range& range) { buildRows(range, sourceIndices_.get()); });
        }

        if (allowTiles) {
            prepareTiles(inputColumns, inputRows);
        }
        inputColumns_ = inputColumns;
        inputRows_ = inputRows;
        mapsAllowTiles_ = allowTiles;
        return true;
    }

    void prepareTiles(int inputColumns, int inputRows)
    {
        constexpr int tileSize = 128;
        const int scale = static_cast<int>(interpolationRatio_);
        const int columns = (targetColumns_ + tileSize - 1) / tileSize;
        const int rows = (targetRows_ + tileSize - 1) / tileSize;
        std::vector<ResizeTile> tiles(static_cast<std::size_t>(columns) * rows);
        cv::parallel_for_(cv::Range(0, static_cast<int>(tiles.size())), [&](const cv::Range& range) {
            for (int index = range.start; index < range.end; ++index) {
                auto& tile = tiles[index];
                const int x = index % columns * tileSize;
                const int y = index / columns * tileSize;
                tile.output = cv::Rect(x, y, (std::min)(tileSize, targetColumns_ - x), (std::min)(tileSize, targetRows_ - y));
                int left = resizedColumns_, top = resizedRows_, right = -1, bottom = -1;
                for (int row = y; row < y + tile.output.height; ++row) {
                    const auto& indices = indexRows_[row];
                    const int first = (std::max)(indices.first, x);
                    const int end = (std::min)(indices.end, x + tile.output.width);
                    for (int column = first; column < end; ++column) {
                        for (const int pixel : sourceIndices_[indices.offset + column - indices.first]) {
                            if (pixel < 0) continue;
                            const int sourceColumn = pixel % resizedColumns_;
                            const int sourceRow = pixel / resizedColumns_;
                            left = (std::min)(left, sourceColumn);
                            right = (std::max)(right, sourceColumn);
                            top = (std::min)(top, sourceRow);
                            bottom = (std::max)(bottom, sourceRow);
                        }
                    }
                }
                if (right >= 0) {
                    // Include the entire four-tap cubic footprint. Only true
                    // image edges may use OpenCV's replicated border pixels.
                    const int sourceX = (std::max)(0, left / scale - 2);
                    const int sourceY = (std::max)(0, top / scale - 2);
                    tile.source = cv::Rect(sourceX, sourceY,
                        (std::min)(inputColumns, right / scale + 3) - sourceX,
                        (std::min)(inputRows, bottom / scale + 3) - sourceY);
                }
            }
        });

        cv::Size scratchSize;
        std::uint64_t totalPixels = 0;
        for (const auto& tile : tiles) {
            scratchSize.width = (std::max)(scratchSize.width, tile.source.width * scale);
            scratchSize.height = (std::max)(scratchSize.height, tile.source.height * scale);
            totalPixels += static_cast<std::uint64_t>(tile.source.width) * tile.source.height * scale * scale;
        }
        // Extreme/nonlocal maps can make a tile span nearly the whole input.
        // Keep the original path when tiling would increase work or require
        // large per-worker intermediates. Do not mutate global indices yet.
        const auto scratchPixels = static_cast<std::uint64_t>(scratchSize.width) * scratchSize.height;
        if (scratchPixels > 1024 * 1024
            || totalPixels >= static_cast<std::uint64_t>(resizedColumns_) * resizedRows_) {
            return;
        }

        cv::parallel_for_(cv::Range(0, static_cast<int>(tiles.size())), [&](const cv::Range& range) {
            for (int index = range.start; index < range.end; ++index) {
                const auto& tile = tiles[index];
                for (int row = tile.output.y; row < tile.output.y + tile.output.height; ++row) {
                    auto& indices = indexRows_[row];
                    const int first = (std::max)(indices.first, tile.output.x);
                    const int end = (std::min)(indices.end, tile.output.x + tile.output.width);
                    for (int column = first; column < end; ++column) {
                        for (int& pixel : sourceIndices_[indices.offset + column - indices.first]) {
                            if (pixel >= 0) {
                                pixel = (pixel / resizedColumns_ - tile.source.y * scale) * scratchSize.width
                                    + pixel % resizedColumns_ - tile.source.x * scale;
                            }
                        }
                    }
                }
            }
        });
        tileScratchSize_ = scratchSize;
        tiles_ = std::move(tiles);
    }

    void renderTiles(const cv::Mat& source, const ImageView& output)
    {
        cv::Mat destination(targetRows_, targetColumns_, source.type(), output.data);
        if (tileScratchSize_.empty()) {
            destination.setTo(0);
            return;
        }
        constexpr std::size_t scratchBudgetBytes = 64 * 1024 * 1024;
        const std::size_t workerBytes = static_cast<std::size_t>(tileScratchSize_.area()) * source.elemSize();
        const int workers = (std::min)({ (std::max)(1, cv::getNumThreads()),
            static_cast<int>(tiles_.size()), static_cast<int>(scratchBudgetBytes / workerBytes) });
        tileScratch_.resize(workers);
        const int scale = static_cast<int>(interpolationRatio_);
        cv::parallel_for_(cv::Range(0, workers), [&](const cv::Range& range) {
            for (int worker = range.start; worker < range.end; ++worker) {
                auto& buffer = tileScratch_[worker];
                buffer.create(tileScratchSize_, source.type());
                const auto* samples = buffer.ptr<std::uint16_t>();
                for (std::size_t index = worker; index < tiles_.size(); index += workers) {
                    const auto& tile = tiles_[index];
                    if (tile.source.empty()) {
                        destination(tile.output).setTo(0);
                        continue;
                    }
                    cv::Mat resized = buffer(cv::Rect(0, 0, tile.source.width * scale, tile.source.height * scale));
                    cv::resize(source(tile.source), resized, resized.size(), 0.0, 0.0, cv::INTER_CUBIC);
                    const int tileEnd = tile.output.x + tile.output.width;
                    for (int row = tile.output.y; row < tile.output.y + tile.output.height; ++row) {
                        const auto& indices = indexRows_[row];
                        const int first = std::clamp(indices.first, tile.output.x, tileEnd);
                        const int end = std::clamp(indices.end, first, tileEnd);
                        auto* values = destination.ptr<std::uint16_t>(row);
                        auto* output = values + first * 3;
                        if (first > tile.output.x) {
                            std::fill(values + tile.output.x * 3, output, std::uint16_t{0});
                        }
                        if (end < tileEnd) {
                            std::fill(values + end * 3, values + tileEnd * 3, std::uint16_t{0});
                        }
                        if (first == end) continue;
                        const auto* entry = sourceIndices_.get() + indices.offset + (first - indices.first);
                        for (int column = first; column < end; ++column, ++entry, output += 3) {
                            for (int channel = 0; channel < 3; ++channel) {
                                const int pixel = (*entry)[channel];
                                output[channel] = pixel < 0 ? 0
                                    : samples[static_cast<std::size_t>(pixel) * 3 + channel];
                            }
                        }
                    }
                }
            }
        });
    }

    SourceCoordinate correctedCoordinate(
        const std::vector<double>& coefficients,
        double radius,
        double angleCos,
        double angleSin,
        double opticalColumn,
        double opticalRow) const
    {
        double correctedRadius = 0.0;
        double radiusPower = 1.0;
        for (const double coefficient : coefficients) {
            correctedRadius += coefficient * radiusPower;
            radiusPower *= radius;
        }

        const double sourceColumnValue = (radius - correctedRadius) * angleCos
            + opticalColumn - rowColumnShift_[1];
        const double sourceRowValue = (radius - correctedRadius) * angleSin
            + opticalRow - rowColumnShift_[0];
        const int sourceColumn = static_cast<int>(sourceColumnValue);
        const int sourceRow = static_cast<int>(sourceRowValue);

        if (sourceColumn < 0 || sourceColumn >= resizedColumns_
            || sourceRow < 0 || sourceRow >= resizedRows_) {
            return {};
        }
        return {sourceColumn, sourceRow};
    }

    template<typename Sample>
    void render(const cv::Mat& samples, const ImageView& output)
    {
        const auto* source = samples.ptr<Sample>();
        auto* destination = reinterpret_cast<Sample*>(output.data);
        cv::parallel_for_(cv::Range(0, targetRows_), [&](const cv::Range& range) {
            for (int row = range.start; row < range.end; ++row) {
                const auto& indices = indexRows_[row];
                auto* outputRow = destination + static_cast<std::size_t>(row) * targetColumns_ * 3;
                auto* values = outputRow + static_cast<std::size_t>(indices.first) * 3;
                std::fill(outputRow, values, Sample{0});
                std::fill(outputRow + static_cast<std::size_t>(indices.end) * 3,
                    outputRow + static_cast<std::size_t>(targetColumns_) * 3, Sample{0});
                const int count = indices.end - indices.first;
                if (count == 0) continue;
                const auto renderEntries = [&]<typename Entry>(const Entry* entries) {
                    for (int index = 0; index < count; ++index) {
                        const auto entry = [&] {
                            if constexpr (std::is_same_v<Entry, CompactIndexEntry>) return expandSampleIndices(entries[index]);
                            else return entries[index];
                        }();
                        for (int channel = 0; channel < 3; ++channel) {
                            const auto sourcePixel = entry[channel];
                            values[channel] = sourcePixel < 0 ? Sample{0}
                                : source[static_cast<std::size_t>(sourcePixel) * 3 + channel];
                        }
                        values += 3;
                    }
                };
                if (compactSourceIndices_) renderEntries(compactSourceIndices_.get() + indices.offset);
                else renderEntries(sourceIndices_.get() + indices.offset);
            }
        });
    }

    double opticalCenterX_ = 0.0;
    double opticalCenterY_ = 0.0;
    double interpolationRatio_ = 0.0;
    int coefficientOrder_ = 0;
    int targetRows_ = 0;
    int targetColumns_ = 0;
    std::vector<double> coefficientsRed_;
    std::vector<double> coefficientsGreen_;
    std::vector<double> coefficientsBlue_;
    std::vector<double> rowColumnShift_;

    int inputColumns_ = -1;
    int inputRows_ = -1;
    int resizedColumns_ = 0;
    int resizedRows_ = 0;
    bool mapsAllowTiles_ = false;
    std::vector<ResizeTile> tiles_;
    cv::Size tileScratchSize_;
    std::vector<cv::Mat> tileScratch_;
    std::vector<IndexRow> indexRows_;
    std::unique_ptr<IndexEntry[]> sourceIndices_;
    std::unique_ptr<CompactIndexEntry[]> compactSourceIndices_;
    cv::Mat resized_;
    cv::Mat fallbackScratch_;
};

} // namespace

std::unique_ptr<CalibrationItem> loadGeometricCalibration(
    CalibrationType type,
    const std::filesystem::path& file,
    std::string& error)
{
    if (type != CalibrationType::Distortion
        && type != CalibrationType::ColorShift
        && type != CalibrationType::ColorDiff
        && type != CalibrationType::AngleShift) {
        return nullptr;
    }

    error.clear();
    json root;
    if (!readJson(file, root, error)) {
        return nullptr;
    }

    try {
        switch (type) {
        case CalibrationType::Distortion: {
            auto item = std::make_unique<DistortionCalibration>();
            if (!item->load(root, error)) {
                return nullptr;
            }
            return item;
        }
        case CalibrationType::ColorShift: {
            auto item = std::make_unique<ColorShiftCalibration>();
            if (!item->load(root, error)) {
                return nullptr;
            }
            return item;
        }
        case CalibrationType::ColorDiff: {
            auto item = std::make_unique<ColorDiffCalibration>();
            if (!item->load(root, error)) {
                return nullptr;
            }
            return item;
        }
        case CalibrationType::AngleShift: {
            auto item = std::make_unique<AngleShiftCalibration>();
            if (!item->load(root, error)) {
                return nullptr;
            }
            return item;
        }
        default:
            break;
        }
    }
    catch (const json::exception& exception) {
        error = "Invalid calibration JSON value: " + std::string(exception.what());
        return nullptr;
    }
    catch (const std::exception& exception) {
        error = "Unable to load geometric calibration: " + std::string(exception.what());
        return nullptr;
    }

    error = "Unsupported geometric calibration type";
    return nullptr;
}

} // namespace cvcore::calibration
