// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "calibration_core.h"

#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#include <bcrypt.h>
#include <io.h>
#include <nlohmann/json.hpp>
#include <opencv2/core/utility.hpp>
#include <share.h>
#include <zlib.h>

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <immintrin.h>
#endif

#include <algorithm>
#include <atomic>
#include <array>
#include <bit>
#include <charconv>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <exception>
#include <fstream>
#include <limits>
#include <optional>
#include <semaphore>
#include <stdexcept>
#include <string_view>
#include <system_error>
#include <thread>
#include <type_traits>
#include <utility>
#include <vector>

#pragma comment(lib, "bcrypt.lib")

namespace cvcore::calibration {
namespace {

constexpr std::uint64_t kLegacyMapHeaderBytes = 8;
constexpr std::uint64_t kCurrentMapHeaderBytes = 20;
constexpr std::uint32_t kMinimumParallelRows = 8;

template <typename T>
bool checkedMultiply(T left, T right, T& result)
{
    if (left != 0 && right > (std::numeric_limits<T>::max)() / left) {
        return false;
    }
    result = left * right;
    return true;
}

bool validDistinctRawOutput(
    const ImageView& source,
    const ImageView& destination,
    std::size_t& sampleCount,
    std::size_t& byteCount,
    std::string& error)
{
    if (source.data == nullptr || destination.data == nullptr
        || source.data == destination.data
        || source.width != destination.width
        || source.height != destination.height
        || source.bitsPerChannel != destination.bitsPerChannel
        || source.channels != destination.channels) {
        error = "Calibration source and destination layouts do not match";
        return false;
    }

    if (!checkedMultiply<std::size_t>(source.width, source.height, sampleCount)
        || !checkedMultiply<std::size_t>(sampleCount, source.channels, sampleCount)
        || !checkedMultiply<std::size_t>(
            sampleCount, source.bitsPerChannel / 8, byteCount)
        || source.dataLength < byteCount
        || destination.dataLength < byteCount) {
        error = "Calibration source or destination buffer is too small";
        return false;
    }
    return true;
}

bool checkedAdd(std::uint64_t left, std::uint64_t right, std::uint64_t& result)
{
    if (right > (std::numeric_limits<std::uint64_t>::max)() - left) {
        return false;
    }
    result = left + right;
    return true;
}

struct CloseBinaryFile {
    void operator()(std::FILE* file) const noexcept { std::fclose(file); }
};
using BinaryFile = std::unique_ptr<std::FILE, CloseBinaryFile>;

bool seekAndRead(
    const BinaryFile& stream,
    std::uint64_t offset,
    void* destination,
    std::uint64_t byteCount,
    std::string& error)
{
    if (offset > static_cast<std::uint64_t>((std::numeric_limits<std::int64_t>::max)())
        || byteCount > static_cast<std::uint64_t>((std::numeric_limits<std::ptrdiff_t>::max)())) {
        error = "Calibration file is too large for the native stream API";
        return false;
    }

    if (_fseeki64(stream.get(), static_cast<std::int64_t>(offset), SEEK_SET) != 0) {
        error = "Unable to seek in calibration file";
        return false;
    }

    // The MSVC binary file stream splits bulk reads into roughly 4 KiB calls.
    constexpr std::size_t blockBytes = 32 * 1024 * 1024;
    auto* bytes = static_cast<std::uint8_t*>(destination);
    for (auto remaining = static_cast<std::size_t>(byteCount); remaining != 0;) {
        const auto count = (std::min)(remaining, blockBytes);
        if (std::fread(bytes, 1, count, stream.get()) != count) {
            error = "Calibration file ended before all data was read";
            return false;
        }
        bytes += count;
        remaining -= count;
    }
    return true;
}

template <typename T>
bool readPod(const BinaryFile& stream, T& value, std::string& error)
{
    if (std::fread(&value, 1, sizeof(value), stream.get()) != sizeof(value)) {
        error = "Calibration file header is incomplete";
        return false;
    }
    return true;
}

bool openBinary(
    const std::filesystem::path& file,
    BinaryFile& stream,
    std::uint64_t& size,
    std::string& error,
    int sharing = _SH_DENYNO)
{
    stream.reset(_wfsopen(file.c_str(), L"rb", sharing));
    if (!stream) {
        error = "Unable to open calibration file";
        return false;
    }
    const auto handle = reinterpret_cast<HANDLE>(_get_osfhandle(_fileno(stream.get())));
    LARGE_INTEGER fileLength{};
    if (!GetFileSizeEx(handle, &fileLength)) {
        const auto code = GetLastError();
        error = "Unable to read calibration file size: " + std::system_category().message(static_cast<int>(code));
        return false;
    }
    size = static_cast<std::uint64_t>(fileLength.QuadPart);
    return true;
}

template <typename TAction>
void parallelRows(std::uint32_t rowCount, const TAction& action)
{
    if (rowCount == 0) {
        return;
    }
    if (rowCount < kMinimumParallelRows
        || rowCount > static_cast<std::uint32_t>((std::numeric_limits<int>::max)())) {
        action(0, rowCount);
        return;
    }

    cv::parallel_for_(cv::Range(0, static_cast<int>(rowCount)),
        [&action](const cv::Range& range) {
            action(static_cast<std::uint32_t>(range.start), static_cast<std::uint32_t>(range.end));
        });
}

bool hasLegacyRoi(
    const ExecutionOptions& options,
    std::uint32_t mapWidth,
    std::uint32_t mapHeight)
{
    const auto x = options.roi[0];
    const auto y = options.roi[1];
    const auto width = options.roi[2];
    const auto height = options.roi[3];

    // Keep the legacy strict comparison. An ROI ending exactly on the map's
    // right or bottom edge was not treated as an ROI by cvCamera.
    return width != 0 && height != 0
        && static_cast<std::uint64_t>(x) + width < mapWidth
        && static_cast<std::uint64_t>(y) + height < mapHeight;
}

template <typename T>
bool validateSpan(
    std::size_t totalCount,
    std::size_t base,
    std::size_t rowStride,
    std::size_t rowCount,
    std::size_t rowWidth,
    std::size_t elementStride,
    std::string_view name,
    std::string& error)
{
    static_assert(!std::is_void_v<T>);
    if (rowCount == 0 || rowWidth == 0) {
        return true;
    }
    if (base >= totalCount) {
        error = std::string(name) + " starts outside its buffer";
        return false;
    }

    std::size_t rowOffset = 0;
    std::size_t elementOffset = 0;
    if (!checkedMultiply(rowCount - 1, rowStride, rowOffset)
        || !checkedMultiply(rowWidth - 1, elementStride, elementOffset)) {
        error = std::string(name) + " span overflows address arithmetic";
        return false;
    }
    if (rowOffset > (std::numeric_limits<std::size_t>::max)() - base
        || elementOffset > (std::numeric_limits<std::size_t>::max)() - base - rowOffset) {
        error = std::string(name) + " span overflows address arithmetic";
        return false;
    }
    const auto last = base + rowOffset + elementOffset;
    if (last >= totalCount) {
        error = std::string(name) + " is smaller than the requested image/ROI";
        return false;
    }
    return true;
}

struct DsnuOperation {
    template <typename TPixel, typename TCorrection>
    static void apply(
        const TPixel* sourcePixels,
        TPixel* destinationPixels,
        std::size_t count,
        const TCorrection* __restrict correction,
        std::size_t correctionStride)
    {
        if (correctionStride == 1) {
            for (std::size_t index = 0; index < count; ++index) {
                const auto source = sourcePixels[index];
                const auto offset = correction[index];
                destinationPixels[index] = source < offset ? TPixel{} : static_cast<TPixel>(source - offset);
            }
            return;
        }
        for (std::size_t index = 0; index < count; ++index) {
            const auto source = sourcePixels[index];
            const auto offset = correction[index * correctionStride];
            destinationPixels[index] = source < offset ? TPixel{} : static_cast<TPixel>(source - offset);
        }
    }
};

class SparseDsnu {
public:
    static std::unique_ptr<SparseDsnu> create(const std::vector<std::uint16_t>& values)
    {
        auto result = begin(values.size(), [&](std::size_t index, std::uint16_t& value) {
            value = values[index];
            return true;
        });
        if (!result || !result->append(values, 0)) return nullptr;
        return result;
    }

    template<typename ReadSample>
    static std::unique_ptr<SparseDsnu> begin(std::size_t count, const ReadSample& read)
    {
        constexpr std::size_t minimumSamples = 4 * 1024 * 1024;
        constexpr std::size_t probeCount = 64;
        if (count < minimumSamples || count > UINT32_MAX) return nullptr;

        std::array<std::uint16_t, probeCount> probes;
        const auto probeStep = count / probes.size();
        for (std::size_t i = 0; i < probes.size(); ++i) {
            if (!read(i * probeStep + probeStep / 2, probes[i])) return nullptr;
        }
        auto middle = probes.begin() + probes.size() / 2;
        std::nth_element(probes.begin(), middle, probes.end());
        const auto common = *middle;
        const auto matchingProbes = static_cast<std::size_t>(std::count(probes.begin(), probes.end(), common));
        if (matchingProbes < probeCount * 3 / 4) return nullptr;

        auto result = std::make_unique<SparseDsnu>();
        result->common_ = common;
        result->count_ = count;
        return result;
    }

    bool append(std::span<const std::uint16_t> values, std::size_t first)
    {
        const auto maxExceptions = count_ / 128;
        const auto appendException = [&](std::size_t index) {
            if (exceptions_.size() == maxExceptions) return false;
            exceptions_.push_back({static_cast<std::uint32_t>(first + index), values[index]});
            return true;
        };
        std::size_t i = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        const auto expected = _mm_set1_epi16(std::bit_cast<std::int16_t>(common_));
        for (; values.size() - i >= 16; i += 16) {
            const auto firstSamples = _mm_cmpeq_epi16(expected,
                _mm_loadu_si128(reinterpret_cast<const __m128i*>(values.data() + i)));
            const auto secondSamples = _mm_cmpeq_epi16(expected,
                _mm_loadu_si128(reinterpret_cast<const __m128i*>(values.data() + i + 8)));
            if (_mm_movemask_epi8(_mm_and_si128(firstSamples, secondSamples)) == 0xFFFF) continue;

            // Keep one bit per changed 16-bit lane across the two vectors.
            auto changed = static_cast<unsigned>(~_mm_movemask_epi8(firstSamples)) & 0x5555U;
            changed |= (static_cast<unsigned>(~_mm_movemask_epi8(secondSamples)) & 0x5555U) << 16;
            for (; changed != 0; changed &= changed - 1) {
                if (!appendException(i + std::countr_zero(changed) / 2)) return false;
            }
        }
#endif
        for (; i < values.size(); ++i) {
            if (values[i] != common_ && !appendException(i)) return false;
        }
        return true;
    }

    bool prefixFitsByte(std::size_t count) const noexcept
    {
        return common_ <= UINT8_MAX && std::all_of(exceptions_.cbegin(), find(count),
            [](const Exception& entry) { return entry.value <= UINT8_MAX; });
    }

    template<typename Offset = std::uint16_t>
    std::vector<Offset> expandPrefix(std::size_t count) const
    {
        std::vector<Offset> destination(count_, static_cast<Offset>(common_));
        for (const auto& entry : exceptions_) {
            if (entry.index >= count) break;
            destination[entry.index] = static_cast<Offset>(entry.value);
        }
        return destination;
    }

    std::size_t size() const noexcept { return count_; }

    std::uint64_t footprintBytes() const noexcept
    {
        return sizeof(*this) + static_cast<std::uint64_t>(exceptions_.capacity()) * sizeof(Exception);
    }

    template<typename Pixel>
    void apply(const Pixel* source, Pixel* destination, std::size_t count,
        std::size_t first, std::size_t stride) const noexcept
    {
        if (count == 0) return;
        const auto last = first + (count - 1) * stride;
        std::size_t done = 0;
        for (auto entry = find(first); entry != exceptions_.end() && entry->index <= last; ++entry) {
            const auto relative = entry->index - first;
            if (relative % stride != 0) continue;
            const auto index = relative / stride;
            applyCommon(source + done, destination + done, index - done);
            const auto sample = source[index];
            destination[index] = sample < entry->value ? Pixel{} : static_cast<Pixel>(sample - entry->value);
            done = index + 1;
        }
        applyCommon(source + done, destination + done, count - done);
    }

    bool matches(const std::uint16_t* source, std::size_t first, std::size_t count) const noexcept
    {
        const auto end = first + count;
        std::size_t done = 0;
        for (auto entry = find(first); entry != exceptions_.end() && entry->index < end; ++entry) {
            const auto index = entry->index - first;
            if (!matchesCommon(source + done, index - done) || source[index] != entry->value) return false;
            done = index + 1;
        }
        return matchesCommon(source + done, count - done);
    }

private:
    struct Exception {
        std::uint32_t index;
        std::uint16_t value;
    };

    std::vector<Exception>::const_iterator find(std::size_t index) const noexcept
    {
        return std::lower_bound(exceptions_.cbegin(), exceptions_.cend(), index,
            [](const Exception& entry, std::size_t target) { return entry.index < target; });
    }

    template<typename Pixel>
    void applyCommon(const Pixel* source, Pixel* destination, std::size_t count) const noexcept
    {
        if (count == 0) return;
        if (common_ == 0) {
            if (source != destination) std::memcpy(destination, source, count * sizeof(Pixel));
            return;
        }
        std::size_t i = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        constexpr auto maximum = (std::numeric_limits<Pixel>::max)();
        const auto correction = static_cast<Pixel>((std::min)(common_, static_cast<std::uint16_t>(maximum)));
        constexpr auto lanes = sizeof(__m128i) / sizeof(Pixel);
        for (; count - i >= lanes; i += lanes) {
            const auto samples = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source + i));
            __m128i corrected;
            if constexpr (std::is_same_v<Pixel, std::uint8_t>) {
                corrected = _mm_subs_epu8(samples, _mm_set1_epi8(std::bit_cast<char>(correction)));
            }
            else {
                corrected = _mm_subs_epu16(samples, _mm_set1_epi16(std::bit_cast<std::int16_t>(correction)));
            }
            _mm_storeu_si128(reinterpret_cast<__m128i*>(destination + i), corrected);
        }
#endif
        for (; i < count; ++i) {
            const auto sample = source[i];
            destination[i] = sample < common_ ? Pixel{} : static_cast<Pixel>(sample - common_);
        }
    }

    bool matchesCommon(const std::uint16_t* source, std::size_t count) const noexcept
    {
        std::size_t i = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        const auto common = _mm_set1_epi16(std::bit_cast<std::int16_t>(common_));
        for (; count - i >= 8; i += 8) {
            const auto values = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source + i));
            if (_mm_movemask_epi8(_mm_cmpeq_epi16(values, common)) != 0xFFFF) return false;
        }
#endif
        return std::all_of(source + i, source + count, [this](auto value) { return value == common_; });
    }

    std::uint16_t common_ = 0;
    std::size_t count_ = 0;
    std::vector<Exception> exceptions_;
};

bool hasFiniteNonnegativeGains(const std::vector<float>& gains)
{
    std::size_t index = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    const auto sign = _mm_set1_epi32(std::bit_cast<std::int32_t>(-0.0F));
    const auto maxFinite = _mm_set1_epi32(std::bit_cast<std::int32_t>((std::numeric_limits<float>::max)()));
    const auto limit = _mm_xor_si128(maxFinite, sign);
    for (; gains.size() - index >= 4; index += 4) {
        auto bits = _mm_loadu_si128(reinterpret_cast<const __m128i*>(gains.data() + index));
        // Treat -0 as +0, then compare the IEEE bits as unsigned integers.
        bits = _mm_andnot_si128(_mm_cmpeq_epi32(bits, sign), bits);
        const auto invalid = _mm_cmpgt_epi32(_mm_xor_si128(bits, sign), limit);
        if (_mm_movemask_epi8(invalid) != 0) return false;
    }
#endif
    return std::all_of(gains.cbegin() + index, gains.cend(), [](float gain) {
        return std::isfinite(gain) && gain >= 0.0F;
    });
}

struct UniformityOperation {
    template <typename TPixel>
    static void apply(
        const TPixel* sourcePixels,
        TPixel* destinationPixels,
        std::size_t count,
        const float* __restrict correction,
        std::size_t correctionStride)
    {
        constexpr auto maximum = (std::numeric_limits<TPixel>::max)();
        if (correctionStride == 1) {
            for (std::size_t index = 0; index < count; ++index) {
                const float corrected = correction[index] * sourcePixels[index];
                destinationPixels[index] = corrected > static_cast<float>(maximum)
                    ? maximum
                    : static_cast<TPixel>(corrected);
            }
            return;
        }
        for (std::size_t index = 0; index < count; ++index) {
            const float corrected = correction[index * correctionStride] * sourcePixels[index];
            destinationPixels[index] = corrected > static_cast<float>(maximum)
                ? maximum
                : static_cast<TPixel>(corrected);
        }
    }
};

#if defined(_M_X64) && !defined(_M_ARM64EC)
__m128i darkCorrectEight(const std::uint16_t* source, const std::uint8_t* offsets)
{
    const auto raw = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source));
    const auto dark = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(offsets));
    return _mm_subs_epu16(raw, _mm_unpacklo_epi8(dark, _mm_setzero_si128()));
}

bool hasSparseDarkCorrection(const std::uint16_t* source, const std::uint8_t* offsets, std::size_t count)
{
    constexpr std::size_t probes = 64;
    const auto step = (count - 8) / (probes - 1);
    std::size_t misses = 0;
    for (std::size_t probe = 0; probe < probes; ++probe) {
        const auto index = probe * step;
        const auto dark = darkCorrectEight(source + index, offsets + index);
        if (_mm_movemask_epi8(_mm_cmpeq_epi16(dark, _mm_setzero_si128())) != 0xFFFF
            && ++misses > probes / 4) {
            return false;
        }
    }
    return true;
}

bool hasSparseCroppedDarkCorrection(const std::uint16_t* source, const std::uint8_t* offsets,
    std::size_t rawRowSamples, std::size_t mapRowSamples, std::uint32_t rows)
{
    constexpr std::size_t probes = 64;
    constexpr std::size_t lanes = 8;
    const auto count = rawRowSamples * rows;
    // Keep the probe small compared with the crop and never cross a map row.
    if (rawRowSamples < lanes || count < probes * lanes * 8) return false;
    const auto step = (count - lanes) / (probes - 1);
    std::size_t misses = 0;
    for (std::size_t probe = 0; probe < probes; ++probe) {
        const auto index = probe * step;
        const auto row = index / rawRowSamples;
        const auto column = (std::min)(index % rawRowSamples, rawRowSamples - lanes);
        const auto dark = darkCorrectEight(source + row * rawRowSamples + column,
            offsets + row * mapRowSamples + column);
        if (_mm_movemask_epi8(_mm_cmpeq_epi16(dark, _mm_setzero_si128())) != 0xFFFF
            && ++misses > probes / 4) {
            return false;
        }
    }
    return true;
}
#endif

// Store exact IEEE float bits as 20- or 24-bit deltas within small blocks.
// Wider blocks retain their original 32-bit samples.
class PackedUniformity {
    static constexpr std::size_t blockSize = 256;
    static_assert(blockSize % 4 == 0);
    static constexpr std::uint32_t narrowDeltaMask = 0xFFFFFU;
    static constexpr std::uint32_t narrowFlag = 1U;

    struct Block {
        std::uint32_t base;
        // Only the last block can be partial. Every block starts at an even byte
        // offset, leaving the low bit available for the 20-bit layout.
        std::uint32_t location;
        constexpr std::uint32_t byteOffset() const noexcept { return location & ~narrowFlag; }
        constexpr bool narrow() const noexcept { return (location & narrowFlag) != 0; }
    };
    static_assert(sizeof(Block) == 2 * sizeof(std::uint32_t));

public:
    static constexpr std::size_t streamSamples = 4 * 1024 * 1024 / sizeof(float);

    static std::unique_ptr<PackedUniformity> create(const std::vector<float>& values)
    {
        if (!eligible(values.size())) return nullptr;
        auto result = std::make_unique<PackedUniformity>();
        result->count_ = values.size();
        result->blocks_.resize((values.size() + blockSize - 1) / blockSize);
        result->allowNarrow_ = supportsNarrowBlocks();
        const auto measured = measureBlocks(values, result->blocks_, result->allowNarrow_);
        // This path holds the full float table while packing. Retain the
        // prior eligibility rule so a formerly dense load does not peak higher.
        if (!worthPacking(values.size(), measured.legacyBytes, result->blocks_.size())) return nullptr;
        const auto bytes = measured.encodedBytes;
        result->byteCount_ = bytes + sizeof(std::uint32_t);
        if (cv::getNumThreads() >= 4) {
            // Parallel packing writes every payload byte. Initialize just the
            // padding for the last packed sample's unaligned 32-bit read.
            result->bytes_ = std::make_unique_for_overwrite<std::uint8_t[]>(result->byteCount_);
            std::memset(result->bytes_.get() + bytes, 0, sizeof(std::uint32_t));
        }
        else {
            // With few workers, pre-initializing pages is faster than making
            // those workers fault in the pages while packing.
            result->bytes_ = std::make_unique<std::uint8_t[]>(result->byteCount_);
        }
        encodeBlocks(values, result->blocks_, result->bytes_.get());
        return result;
    }

    template<typename ReadBlock>
    static std::unique_ptr<PackedUniformity> beginStream(std::size_t count, const ReadBlock& read)
    {
        if (!eligible(count)) return nullptr;
        const auto blocks = (count + blockSize - 1) / blockSize;
        constexpr std::uint64_t probes = 64;
        const auto step = blocks / probes;
        std::array<float, blockSize> sample;
        const bool allowNarrow = supportsNarrowBlocks();
        const std::uint64_t minimumBits = allowNarrow ? 20 : 24;
        std::uint64_t estimatedBits = probes * minimumBits;
        // Estimate each unprobed block at the smallest supported width.
        // Actual encoded bytes are checked as the file is processed.
        for (std::size_t probe = 0; probe < probes; ++probe) {
            const auto first = (probe * step + step / 2) * blockSize;
            if (!read(first, std::span(sample))) return nullptr;
            const auto block = describeBlock(sample.data(), sample.size(), false, allowNarrow);
            estimatedBits += blockBitWidth(block) - minimumBits;
            const auto estimate = static_cast<std::uint64_t>(count) * estimatedBits / (probes * 8);
            if (!worthPacking(count, static_cast<std::size_t>(estimate), blocks)) return nullptr;
        }
        auto result = std::make_unique<PackedUniformity>();
        result->count_ = count;
        result->allowNarrow_ = allowNarrow;
        result->blocks_.resize(blocks);
        result->chunks_.reserve((count + streamSamples - 1) / streamSamples);
        return result;
    }

    bool append(std::span<const float> values)
    {
        const auto start = chunks_.size() * streamSamples;
        const auto firstBlock = start / blockSize;
        const auto blockCount = (values.size() + blockSize - 1) / blockSize;
        auto blocks = std::span(blocks_).subspan(firstBlock, blockCount);
        const auto packedBytes = measureBlocks(values, blocks, allowNarrow_).encodedBytes;
        constexpr std::size_t padding = sizeof(std::uint32_t);
        const auto remaining = count_ - start - values.size();
        const auto remainingBytes = allowNarrow_ ? (remaining * 5 + 1) / 2 : remaining * 3;
        const auto minimumBytes = byteCount_ - chunks_.size() * padding + packedBytes + remainingBytes;
        if (!worthPacking(count_, minimumBytes, blocks_.size())) return false;

        auto buffer = std::make_unique_for_overwrite<std::uint8_t[]>(packedBytes + padding);
        std::memset(buffer.get() + packedBytes, 0, padding);
        encodeBlocks(values, blocks, buffer.get());
        byteCount_ += packedBytes + padding;
        chunks_.push_back(std::move(buffer));
        return true;
    }

    std::size_t size() const noexcept { return count_; }
    std::uint64_t footprintBytes() const noexcept
    {
        return sizeof(*this) + byteCount_ + static_cast<std::uint64_t>(blocks_.capacity()) * sizeof(Block)
            + chunks_.capacity() * sizeof(std::unique_ptr<std::uint8_t[]>);
    }

    float at(std::size_t index) const noexcept
    {
        const auto block = index / blockSize;
        const auto header = blocks_[block];
        const auto* data = blockData(block) + header.byteOffset();
        const auto item = index % blockSize;
        if (header.narrow()) return std::bit_cast<float>(header.base + readNarrowDelta(data, item));
        const bool packed = header.base != UINT32_MAX;
        std::uint32_t bits;
        std::memcpy(&bits, data + item * (packed ? 3 : 4), sizeof(bits));
        if (packed) bits = (bits & 0xFFFFFFU) + header.base;
        return std::bit_cast<float>(bits);
    }

    bool matches(const float* source, std::size_t first, std::size_t count) const noexcept
    {
#if defined(_M_X64) && !defined(_M_ARM64EC)
        const bool useSsse3 = cv::checkHardwareSupport(CV_CPU_SSSE3);
        const bool useAvx2 = cv::checkHardwareSupport(CV_CPU_AVX2);
        const auto unpack = _mm_setr_epi8(0, 1, 2, -1, 3, 4, 5, -1, 6, 7, 8, -1, 9, 10, 11, -1);
#endif
        for (std::size_t done = 0; done < count;) {
            const auto index = first + done;
            const auto blockIndex = index / blockSize;
            const auto block = blocks_[blockIndex];
            const auto* data = blockData(blockIndex) + block.byteOffset();
            const auto offset = index % blockSize;
            const auto length = (std::min)(blockSize - offset, count - done);
            const auto* input = source + done;
            if (block.narrow()) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
                if (useAvx2) {
                    if (!matchesNarrowBlock(input, data, offset, length, block.base)) return false;
                    done += length;
                    continue;
                }
#endif
                for (std::size_t item = 0; item < length; ++item) {
                    if (std::bit_cast<std::uint32_t>(input[item]) != block.base + readNarrowDelta(data, offset + item))
                        return false;
                }
            }
            else if (block.base == UINT32_MAX) {
                const auto* stored = data + offset * sizeof(float);
                if (std::memcmp(input, stored, length * sizeof(float)) != 0) return false;
            }
            else {
                const auto* stored = data + offset * 3;
                std::size_t item = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
                if (useSsse3) {
                    const auto base = _mm_set1_epi32(std::bit_cast<std::int32_t>(block.base));
                    // Four gains use 12 bytes. Require six remaining samples so
                    // a 16-byte load stays inside this compared block segment.
                    for (; length - item >= 6; item += 4) {
                        const auto packed = _mm_loadu_si128(reinterpret_cast<const __m128i*>(stored + item * 3));
                        const auto expected = _mm_add_epi32(_mm_shuffle_epi8(packed, unpack), base);
                        const auto actual = _mm_loadu_si128(reinterpret_cast<const __m128i*>(input + item));
                        if (_mm_movemask_epi8(_mm_cmpeq_epi32(actual, expected)) != 0xFFFF) return false;
                    }
                }
#endif
                for (; item + 1 < length; ++item) {
                    std::uint32_t delta;
                    std::memcpy(&delta, stored + item * 3, sizeof(delta));
                    if (std::bit_cast<std::uint32_t>(input[item]) != block.base + (delta & 0xFFFFFFU)) return false;
                }
                std::uint32_t lastDelta = 0;
                std::memcpy(&lastDelta, stored + item * 3, 3);
                if (std::bit_cast<std::uint32_t>(input[item]) != block.base + lastDelta) return false;
            }
            done += length;
        }
        return true;
    }

    template<bool Fused, bool SkipDarkZeros = false, typename Pixel, typename Offset = std::uint8_t>
    void apply(const Pixel* source, Pixel* destination, std::size_t count, std::size_t first,
        std::size_t stride, const Offset* offsets = nullptr) const
    {
        if (stride != 1) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
            if constexpr (!Fused && std::is_same_v<Pixel, std::uint16_t>) {
                if (stride == 3 && allowNarrow_ && cv::checkHardwareSupport(CV_CPU_AVX2)) {
                    applyStrided16(source, destination, count, first);
                    return;
                }
            }
#endif
            constexpr auto maximum = (std::numeric_limits<Pixel>::max)();
            for (std::size_t index = 0; index < count; ++index) {
                auto value = source[index];
                if constexpr (Fused) value = value < offsets[index] ? Pixel{} : static_cast<Pixel>(value - offsets[index]);
                const float corrected = at(first + index * stride) * value;
                destination[index] = corrected > static_cast<float>(maximum) ? maximum : static_cast<Pixel>(corrected);
            }
            return;
        }
#if defined(_M_X64) && !defined(_M_ARM64EC)
        const bool useSsse3 = std::is_same_v<Pixel, std::uint16_t> && cv::checkHardwareSupport(CV_CPU_SSSE3);
        const bool useAvx2 = useSsse3 && cv::checkHardwareSupport(CV_CPU_AVX2);
#endif
        for (std::size_t done = 0; done < count;) {
            const auto index = first + done;
            const auto block = index / blockSize;
            const auto header = blocks_[block];
            const auto* data = blockData(block) + header.byteOffset();
            const auto offset = index % blockSize;
            const auto length = (std::min)(blockSize - offset, count - done);
            const auto* dark = offsets;
            if constexpr (Fused) dark += done;
            if (header.narrow()) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
                if constexpr (std::is_same_v<Pixel, std::uint16_t>) {
                    constexpr auto maximumGainBits = std::bit_cast<std::uint32_t>((std::numeric_limits<float>::max)());
                    if (useAvx2 && header.base <= maximumGainBits - narrowDeltaMask) {
                        applyNarrow16Block<Fused, SkipDarkZeros>(
                            source + done, destination + done, length, data, header.base, dark, offset);
                        done += length;
                        continue;
                    }
                }
#endif
                applyBlock<Fused, true, true>(source + done, destination + done, length, data, header.base, dark, offset);
            }
            else if (header.base == UINT32_MAX) {
                applyBlock<Fused, false>(source + done, destination + done, length,
                    data + offset * 4, 0, dark);
            }
            else {
                const auto* factors = data + offset * 3;
#if defined(_M_X64) && !defined(_M_ARM64EC)
                if constexpr (std::is_same_v<Pixel, std::uint16_t>) {
                    // The full packed range must represent finite nonnegative floats.
                    constexpr auto maximumGainBits = std::bit_cast<std::uint32_t>((std::numeric_limits<float>::max)());
                    if (header.base <= maximumGainBits - 0xFFFFFFU) {
                        if (useSsse3) {
                            applyPacked16Block<Fused, SkipDarkZeros, true>(
                                source + done, destination + done, length, factors, header.base, dark);
                            done += length;
                            continue;
                        }
                        if constexpr (SkipDarkZeros) {
                            applyPacked16Block<true, true, false>(
                                source + done, destination + done, length, factors, header.base, dark);
                            done += length;
                            continue;
                        }
                    }
                }
#endif
                applyBlock<Fused, true>(source + done, destination + done, length, factors, header.base, dark);
            }
            done += length;
        }
    }

    template<bool Fused, typename Offset = std::uint8_t>
    void applyVertical(const ImageView& raw, const Offset* offsets = nullptr) const
    {
        auto* pixels = reinterpret_cast<std::uint16_t*>(raw.data);
        const auto rowSamples = static_cast<std::size_t>(raw.width) * raw.channels;
        parallelRows(raw.height / 2 + raw.height % 2, [&](std::uint32_t first, std::uint32_t end) {
            std::uint16_t topValues[blockSize];
            for (auto row = first; row < end; ++row) {
                const auto top = static_cast<std::size_t>(row) * rowSamples;
                const auto bottom = static_cast<std::size_t>(raw.height - 1 - row) * rowSamples;
                for (std::size_t column = 0; column < rowSamples; column += blockSize) {
                    const auto count = (std::min)(blockSize, rowSamples - column);
                    const auto* topOffsets = offsets;
                    const auto* bottomOffsets = offsets;
                    if constexpr (Fused) {
                        topOffsets += top + column;
                        bottomOffsets += bottom + column;
                    }
                    // Decode contiguous blocks once, preserving the top samples
                    // until the bottom samples have been corrected into their place.
                    apply<Fused>(pixels + top + column, topValues, count, top + column, 1, topOffsets);
                    if (top != bottom)
                        apply<Fused>(pixels + bottom + column, pixels + top + column, count, bottom + column, 1, bottomOffsets);
                    std::memcpy(pixels + bottom + column, topValues, count * sizeof(std::uint16_t));
                }
            }
        });
    }

private:
    static bool supportsNarrowBlocks()
    {
#if defined(_M_X64) && !defined(_M_ARM64EC)
        return cv::checkHardwareSupport(CV_CPU_AVX2);
#else
        return false;
#endif
    }

    static constexpr std::uint64_t blockBitWidth(const Block& block) noexcept
    {
        if (block.narrow()) return 20;
        return block.base == UINT32_MAX ? 32 : 24;
    }

    struct EncodedSize {
        std::size_t encodedBytes = 0;
        std::size_t legacyBytes = 0;
    };

    static EncodedSize measureBlocks(std::span<const float> values, std::span<Block> blocks, bool allowNarrow)
    {
#if defined(_M_X64) && !defined(_M_ARM64EC)
        const bool useSse41 = cv::checkHardwareSupport(CV_CPU_SSE4_1);
#else
        constexpr bool useSse41 = false;
#endif
        parallelRows(static_cast<std::uint32_t>(blocks.size()), [&](std::uint32_t first, std::uint32_t end) {
            for (auto block = first; block < end; ++block) {
                const auto begin = static_cast<std::size_t>(block) * blockSize;
                const auto count = (std::min)(blockSize, values.size() - begin);
                blocks[block] = describeBlock(values.data() + begin, count, useSse41, allowNarrow);
            }
        });
        EncodedSize size;
        for (std::size_t block = 0; block < blocks.size(); ++block) {
            auto& header = blocks[block];
            header.location |= static_cast<std::uint32_t>(size.encodedBytes);
            const auto count = (std::min)(blockSize, values.size() - block * blockSize);
            const auto legacyBytes = count * (header.base == UINT32_MAX ? 4 : 3);
            size.encodedBytes += header.narrow() ? (count * 5 + 1) / 2 : legacyBytes;
            size.legacyBytes += legacyBytes;
        }
        return size;
    }

    static void encodeBlocks(std::span<const float> values, std::span<const Block> blocks, std::uint8_t* bytes)
    {
#if defined(_M_X64) && !defined(_M_ARM64EC)
        const bool useSsse3 = cv::checkHardwareSupport(CV_CPU_SSSE3);
#else
        constexpr bool useSsse3 = false;
#endif
        parallelRows(static_cast<std::uint32_t>(blocks.size()), [&](std::uint32_t first, std::uint32_t end) {
            for (auto block = first; block < end; ++block) {
                const auto header = blocks[block];
                const auto begin = static_cast<std::size_t>(block) * blockSize;
                const auto count = (std::min)(blockSize, values.size() - begin);
                auto* destination = bytes + header.byteOffset();
                if (header.narrow()) {
                    writeNarrowDeltas(values.data() + begin, count, header.base, destination);
                }
                else if (header.base == UINT32_MAX) {
                    std::memcpy(destination, values.data() + begin, count * sizeof(float));
                }
                else {
                    writeDeltas(values.data() + begin, count, header.base, destination, useSsse3);
                }
            }
        });
    }

    static bool eligible(std::size_t count) noexcept
    {
        return count >= 16ULL * 1024 * 1024
            && count <= (UINT32_MAX - sizeof(std::uint32_t)) / sizeof(float);
    }

    static bool worthPacking(std::size_t count, std::size_t payload, std::size_t blocks) noexcept
    {
        const auto original = count * sizeof(float);
        // Limit decoding to large maps with at least 20% less table traffic.
        return static_cast<std::uint64_t>(payload) + blocks * sizeof(Block) <= original - original / 5;
    }

    const std::uint8_t* blockData(std::size_t block) const noexcept
    {
        return bytes_ ? bytes_.get() : chunks_[block / (streamSamples / blockSize)].get();
    }

    static Block describeBlock(const float* values, std::size_t count,
        [[maybe_unused]] bool useSse41, bool allowNarrow) noexcept
    {
        std::uint32_t low = UINT32_MAX, high = 0;
        std::size_t index = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        if (useSse41) {
            auto lows = _mm_set1_epi32(-1);
            auto highs = _mm_setzero_si128();
            for (; count - index >= 4; index += 4) {
                const auto bits = _mm_loadu_si128(reinterpret_cast<const __m128i*>(values + index));
                lows = _mm_min_epu32(lows, bits);
                highs = _mm_max_epu32(highs, bits);
            }
            lows = _mm_min_epu32(lows, _mm_shuffle_epi32(lows, _MM_SHUFFLE(1, 0, 3, 2)));
            highs = _mm_max_epu32(highs, _mm_shuffle_epi32(highs, _MM_SHUFFLE(1, 0, 3, 2)));
            low = static_cast<std::uint32_t>(_mm_cvtsi128_si32(
                _mm_min_epu32(lows, _mm_shuffle_epi32(lows, _MM_SHUFFLE(2, 3, 0, 1)))));
            high = static_cast<std::uint32_t>(_mm_cvtsi128_si32(
                _mm_max_epu32(highs, _mm_shuffle_epi32(highs, _MM_SHUFFLE(2, 3, 0, 1)))));
        }
#endif
        // The unsigned ordering includes every float bit pattern, even special gains.
        for (; index < count; ++index) {
            const auto bits = std::bit_cast<std::uint32_t>(values[index]);
            low = (std::min)(low, bits);
            high = (std::max)(high, bits);
        }
        const auto spread = high - low;
        if (spread > 0xFFFFFFU || low == UINT32_MAX) return {UINT32_MAX, 0};
        return {low, allowNarrow && spread <= narrowDeltaMask ? narrowFlag : 0U};
    }

    static std::uint32_t readNarrowDelta(const std::uint8_t* data, std::size_t index) noexcept
    {
        // Each chunk includes padding for the unaligned read at its end.
        std::uint32_t pair;
        std::memcpy(&pair, data + index * 5 / 2, sizeof(pair));
        return (pair >> ((index % 2) * 4)) & narrowDeltaMask;
    }

    static void writeNarrowDeltas(const float* values, std::size_t count, std::uint32_t base,
        std::uint8_t* destination) noexcept
    {
        std::size_t index = 0;
        for (; index + 1 < count; index += 2) {
            const auto low = std::bit_cast<std::uint32_t>(values[index]) - base;
            const auto high = std::bit_cast<std::uint32_t>(values[index + 1]) - base;
            const auto pair = static_cast<std::uint64_t>(low) | (static_cast<std::uint64_t>(high) << 20);
            std::memcpy(destination + index * 5 / 2, &pair, 5);
        }
        if (index < count) {
            const auto last = std::bit_cast<std::uint32_t>(values[index]) - base;
            std::memcpy(destination + index * 5 / 2, &last, 3);
        }
    }

#if defined(_M_X64) && !defined(_M_ARM64EC)
    static __m256i unpackNarrow8(const std::uint8_t* bytes) noexcept
    {
        // The two 16-byte loads span exactly eight 20-bit deltas.
        const auto head = _mm_loadu_si128(reinterpret_cast<const __m128i*>(bytes));
        const auto tail = _mm_loadu_si128(reinterpret_cast<const __m128i*>(bytes + 4));
        const auto packed = _mm256_inserti128_si256(_mm256_castsi128_si256(head), tail, 1);
        const auto select = _mm256_setr_epi8(
            0, 1, 2, -1, 2, 3, 4, -1, 5, 6, 7, -1, 7, 8, 9, -1,
            6, 7, 8, -1, 8, 9, 10, -1, 11, 12, 13, -1, 13, 14, 15, -1);
        const auto shift = _mm256_setr_epi32(0, 4, 0, 4, 0, 4, 0, 4);
        return _mm256_and_si256(_mm256_srlv_epi32(_mm256_shuffle_epi8(packed, select), shift),
            _mm256_set1_epi32(narrowDeltaMask));
    }

    static void storeNarrow8(__m128i samples, __m256i deltas, __m256i base, std::uint16_t* output)
    {
        const auto gains = _mm256_castsi256_ps(_mm256_add_epi32(deltas, base));
        const auto numeric = _mm256_cvtepi32_ps(_mm256_cvtepu16_epi32(samples));
        const auto corrected = _mm256_mul_ps(numeric, gains);
        const auto scaled = _mm256_cvttps_epi32(_mm256_min_ps(corrected, _mm256_set1_ps(65535.0F)));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(output),
            _mm_packus_epi32(_mm256_castsi256_si128(scaled), _mm256_extracti128_si256(scaled, 1)));
    }

    static void applyNarrowStride3(const std::uint16_t* source, std::uint16_t* destination,
        std::size_t length, const std::uint8_t* data, std::size_t offset, std::uint32_t base)
    {
        const bool odd = offset % 2 != 0;
        // Every third sample advances by alternating 7 and 8 packed bytes.
        const auto offsets = odd ? _mm256_setr_epi32(0, 8, 15, 23, 30, 38, 45, 53)
                                 : _mm256_setr_epi32(0, 7, 15, 22, 30, 37, 45, 52);
        const auto shift = _mm256_xor_si256(_mm256_setr_epi32(0, 4, 0, 4, 0, 4, 0, 4),
            _mm256_set1_epi32(odd ? 4 : 0));
        const auto bases = _mm256_set1_epi32(std::bit_cast<std::int32_t>(base));
        const auto mask = _mm256_set1_epi32(narrowDeltaMask);
        std::size_t item = 0;
        for (; length - item >= 8; item += 8) {
            const auto* factor = data + (offset + item * 3) * 5 / 2;
            const auto packed = _mm256_i32gather_epi32(reinterpret_cast<const int*>(factor), offsets, 1);
            const auto deltas = _mm256_and_si256(_mm256_srlv_epi32(packed, shift), mask);
            storeNarrow8(_mm_loadu_si128(reinterpret_cast<const __m128i*>(source + item)), deltas, bases,
                destination + item);
        }
        for (; item < length; ++item) {
            const auto gain = std::bit_cast<float>(base + readNarrowDelta(data, offset + item * 3));
            const float value = source[item] * gain;
            destination[item] = value > 65535.0F ? std::uint16_t{65535} : static_cast<std::uint16_t>(value);
        }
    }

    __declspec(noinline) void applyStrided16(const std::uint16_t* source, std::uint16_t* destination,
        std::size_t count, std::size_t first) const
    {
        constexpr auto maximumGainBits = std::bit_cast<std::uint32_t>((std::numeric_limits<float>::max)());
        for (std::size_t done = 0; done < count;) {
            const auto sample = first + done * 3;
            const auto block = sample / blockSize;
            const auto offset = sample % blockSize;
            const auto length = (std::min)(count - done, 1 + (blockSize - 1 - offset) / 3);
            const auto header = blocks_[block];
            if (header.narrow() && header.base <= maximumGainBits - narrowDeltaMask) {
                applyNarrowStride3(source + done, destination + done, length,
                    blockData(block) + header.byteOffset(), offset, header.base);
            }
            else {
                for (std::size_t item = 0; item < length; ++item) {
                    const float value = source[done + item] * at(sample + item * 3);
                    destination[done + item] = value > 65535.0F
                        ? std::uint16_t{65535} : static_cast<std::uint16_t>(value);
                }
            }
            done += length;
        }
    }

    __declspec(noinline) static bool matchesNarrowBlock(const float* input, const std::uint8_t* data,
        std::size_t offset, std::size_t length, std::uint32_t base) noexcept
    {
        std::size_t item = 0;
        const auto equal = [&](std::size_t i) {
            return std::bit_cast<std::uint32_t>(input[i]) == base + readNarrowDelta(data, offset + i);
        };
        if (offset % 2 != 0) {
            if (!equal(item)) return false;
            ++item;
        }
        const auto packedBase = _mm256_set1_epi32(std::bit_cast<std::int32_t>(base));
        for (; length - item >= 8; item += 8) {
            const auto expected = _mm256_add_epi32(unpackNarrow8(data + (offset + item) / 2 * 5), packedBase);
            const auto actual = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(input + item));
            if (_mm256_movemask_epi8(_mm256_cmpeq_epi32(expected, actual)) != -1) return false;
        }
        for (; item < length; ++item) {
            if (!equal(item)) return false;
        }
        return true;
    }
#endif

    static void writeDeltas(const float* values, std::size_t count, std::uint32_t base,
        std::uint8_t* destination, [[maybe_unused]] bool useSsse3) noexcept
    {
        std::size_t index = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        if (useSsse3) {
            const auto bases = _mm_set1_epi32(std::bit_cast<std::int32_t>(base));
            const auto byteMask = _mm_setr_epi8(0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, -1, -1, -1, -1);
            const auto packFour = [&](const float* source) {
                const auto bits = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source));
                return _mm_shuffle_epi8(_mm_sub_epi32(bits, bases), byteMask);
            };
            for (; count - index >= 16; index += 16) {
                const auto first = packFour(values + index);
                const auto second = packFour(values + index + 4);
                const auto third = packFour(values + index + 8);
                const auto fourth = packFour(values + index + 12);
                auto* output = destination + index * 3;
                // Emit exactly 48 bytes. Blocks can be written by different workers.
                _mm_storeu_si128(reinterpret_cast<__m128i*>(output), _mm_or_si128(first, _mm_slli_si128(second, 12)));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(output + 16),
                    _mm_or_si128(_mm_srli_si128(second, 4), _mm_slli_si128(third, 8)));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(output + 32),
                    _mm_or_si128(_mm_srli_si128(third, 8), _mm_slli_si128(fourth, 4)));
            }
        }
#endif
        for (; index < count; ++index) {
            const auto delta = std::bit_cast<std::uint32_t>(values[index]) - base;
            std::memcpy(destination + index * 3, &delta, 3);
        }
    }

    template<bool Fused, bool Packed, bool Narrow = false, typename Pixel, typename Offset>
    static void applyBlock(const Pixel* source, Pixel* destination, std::size_t count,
        const std::uint8_t* factors, std::uint32_t base, const Offset* offsets, std::size_t factorStart = 0)
    {
        constexpr auto maximum = (std::numeric_limits<Pixel>::max)();
        const auto store = [&](std::size_t index, std::uint32_t bits) {
            auto value = source[index];
            if constexpr (Fused) value = value < offsets[index] ? Pixel{} : static_cast<Pixel>(value - offsets[index]);
            const float corrected = std::bit_cast<float>(bits) * value;
            destination[index] = corrected > static_cast<float>(maximum) ? maximum : static_cast<Pixel>(corrected);
        };
        std::size_t index = 0;
        if constexpr (Narrow) {
            if (count != 0 && factorStart % 2 != 0) {
                store(index++, base + readNarrowDelta(factors, factorStart));
            }
            for (; count - index >= 2; index += 2) {
                // Read both 20-bit values in one word. The chunk padding
                // permits the final three bytes of this unaligned load.
                std::uint64_t pair;
                std::memcpy(&pair, factors + (factorStart + index) / 2 * 5, sizeof(pair));
                store(index, base + (static_cast<std::uint32_t>(pair) & narrowDeltaMask));
                store(index + 1, base + (static_cast<std::uint32_t>(pair >> 20) & narrowDeltaMask));
            }
            if (index < count) store(index, base + readNarrowDelta(factors, factorStart + index));
        }
        else {
            for (; index < count; ++index) {
                std::uint32_t bits;
                std::memcpy(&bits, factors + index * (Packed ? 3 : 4), sizeof(bits));
                if constexpr (Packed) bits = (bits & 0xFFFFFFU) + base;
                store(index, bits);
            }
        }
    }

#if defined(_M_X64) && !defined(_M_ARM64EC)
    template<bool Fused, bool SkipDarkZeros, bool UseSsse3, bool Narrow = false, typename Offset>
    static void applyPacked16Block(const std::uint16_t* source, std::uint16_t* destination, std::size_t count,
        const std::uint8_t* factors, std::uint32_t base, const Offset* offsets, std::size_t factorStart = 0)
    {
        static_assert(!SkipDarkZeros || (Fused && std::is_same_v<Offset, std::uint8_t>));
        const auto zero = _mm_setzero_si128();
        const auto lowBytes = _mm_setr_epi8(0, 1, 2, -1, 3, 4, 5, -1, 6, 7, 8, -1, 9, 10, 11, -1);
        const auto highBytes = _mm_setr_epi8(4, 5, 6, -1, 7, 8, 9, -1, 10, 11, 12, -1, 13, 14, 15, -1);
        const auto baseBits = _mm_set1_epi32(std::bit_cast<std::int32_t>(base));
        const auto maximum = _mm_set1_ps(65535.0F);
        const auto bias = _mm_set1_epi32(32768);
        const auto sign = _mm_set1_epi16(-32768);
        const auto scale = [&](const __m128i samples, const __m128i deltas) {
            const auto bits = _mm_add_epi32(deltas, baseBits);
            const auto corrected = _mm_mul_ps(_mm_cvtepi32_ps(samples), _mm_castsi128_ps(bits));
            return _mm_sub_epi32(_mm_cvttps_epi32(_mm_min_ps(corrected, maximum)), bias);
        };
        std::size_t index = 0;
        if constexpr (Narrow) {
            if (factorStart % 2 != 0) {
                applyBlock<Fused, true, true>(source, destination, 1, factors, base, offsets, factorStart);
                ++index;
            }
        }
        for (; count - index >= 8; index += 8) {
            auto values = _mm_loadu_si128(reinterpret_cast<const __m128i*>(source + index));
            if constexpr (Fused) {
                if constexpr (std::is_same_v<Offset, std::uint8_t>) {
                    const auto dark = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(offsets + index));
                    values = _mm_subs_epu16(values, _mm_unpacklo_epi8(dark, zero));
                }
                else {
                    const auto dark = _mm_loadu_si128(reinterpret_cast<const __m128i*>(offsets + index));
                    values = _mm_subs_epu16(values, dark);
                }
            }

            auto* output = destination + index;
            if constexpr (SkipDarkZeros) {
                // Select one bit per nonzero 16-bit lane.
                auto active = static_cast<unsigned>(~_mm_movemask_epi8(_mm_cmpeq_epi16(values, zero))) & 0x5555U;
                if (active == 0) {
                    _mm_storeu_si128(reinterpret_cast<__m128i*>(output), zero);
                    continue;
                }
                const auto afterFirstLane = active & (active - 1);
                if ((afterFirstLane & (afterFirstLane - 1)) == 0) {
                    _mm_storeu_si128(reinterpret_cast<__m128i*>(output), zero);
                    alignas(16) std::uint16_t darkSamples[8];
                    _mm_store_si128(reinterpret_cast<__m128i*>(darkSamples), values);
                    for (; active != 0; active &= active - 1) {
                        const auto lane = std::countr_zero(active) / 2;
                        const auto sample = index + lane;
                        if constexpr (Narrow) {
                            applyBlock<false, true, true>(darkSamples + lane, destination + sample, 1,
                                factors, base, offsets + sample, factorStart + sample);
                        }
                        else {
                            applyBlock<false, true>(darkSamples + lane, destination + sample, 1,
                                factors + sample * 3, base, offsets + sample);
                        }
                    }
                    continue;
                }
            }

            if constexpr (Narrow) {
                const auto* packed = factors + (factorStart + index) / 2 * 5;
                storeNarrow8(values, unpackNarrow8(packed),
                    _mm256_set1_epi32(std::bit_cast<std::int32_t>(base)), output);
            }
            else if constexpr (UseSsse3) {
                const auto* packed = factors + index * 3;
                // The two 16-byte loads cover exactly the group's 24 bytes.
                const auto low = scale(_mm_unpacklo_epi16(values, zero),
                    _mm_shuffle_epi8(_mm_loadu_si128(reinterpret_cast<const __m128i*>(packed)), lowBytes));
                const auto high = scale(_mm_unpackhi_epi16(values, zero),
                    _mm_shuffle_epi8(_mm_loadu_si128(reinterpret_cast<const __m128i*>(packed + 8)), highBytes));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(output), _mm_xor_si128(_mm_packs_epi32(low, high), sign));
            }
            else {
                applyBlock<Fused, true>(source + index, output, 8, factors + index * 3, base, offsets + index);
            }
        }
        if constexpr (Narrow) {
            applyBlock<Fused, true, true>(source + index, destination + index, count - index, factors, base,
                Fused ? offsets + index : nullptr, factorStart + index);
        }
        else {
            applyBlock<Fused, true>(source + index, destination + index, count - index, factors + index * 3, base,
                Fused ? offsets + index : nullptr);
        }
    }

    template<bool Fused, bool SkipDarkZeros, typename Offset>
    __declspec(noinline) static void applyNarrow16Block(const std::uint16_t* source, std::uint16_t* destination,
        std::size_t count, const std::uint8_t* factors, std::uint32_t base,
        const Offset* offsets, std::size_t factorStart)
    {
        applyPacked16Block<Fused, SkipDarkZeros, true, true>(
            source, destination, count, factors, base, offsets, factorStart);
    }
#endif

    std::size_t count_ = 0;
    std::vector<Block> blocks_;
    std::unique_ptr<std::uint8_t[]> bytes_;
    std::vector<std::unique_ptr<std::uint8_t[]>> chunks_;
    std::size_t byteCount_ = 0;
    bool allowNarrow_ = false;
};

template <typename TCorrection, typename TOperation, typename TPixel>
bool applyRows(
    const TPixel* sourcePixels,
    TPixel* destinationPixels,
    std::size_t pixelCount,
    std::size_t pixelBase,
    std::size_t pixelRowStride,
    std::uint32_t rows,
    std::size_t rowWidth,
    const std::vector<TCorrection>& correction,
    std::size_t correctionBase,
    std::size_t correctionRowStride,
    std::size_t correctionElementStride,
    const PackedUniformity* packed,
    const SparseDsnu* sparseDsnu,
    std::string& error)
{
    const auto correctionCount = packed ? packed->size() : (sparseDsnu ? sparseDsnu->size() : correction.size());
    if (!validateSpan<TPixel>(
            pixelCount, pixelBase, pixelRowStride, rows, rowWidth, 1, "RAW source buffer", error)
        || !validateSpan<TPixel>(
            pixelCount, pixelBase, pixelRowStride, rows, rowWidth, 1, "RAW destination buffer", error)
        || !validateSpan<TCorrection>(
            correctionCount, correctionBase, correctionRowStride, rows, rowWidth,
            correctionElementStride, "Calibration map", error)) {
        return false;
    }

    parallelRows(rows, [&](std::uint32_t startRow, std::uint32_t endRow) {
        for (auto row = startRow; row < endRow; ++row) {
            const auto* sourceRow = sourcePixels + pixelBase + static_cast<std::size_t>(row) * pixelRowStride;
            auto* destinationRow = destinationPixels + pixelBase + static_cast<std::size_t>(row) * pixelRowStride;
            const auto correctionIndex = correctionBase + static_cast<std::size_t>(row) * correctionRowStride;
            if (packed) packed->apply<false>(sourceRow, destinationRow, rowWidth, correctionIndex, correctionElementStride);
            else if (sparseDsnu) sparseDsnu->apply(sourceRow, destinationRow, rowWidth, correctionIndex, correctionElementStride);
            else TOperation::apply(sourceRow, destinationRow, rowWidth, correction.data() + correctionIndex, correctionElementStride);
        }
    });
    return true;
}

struct MapHeader {
    int version = -1;
    std::uint32_t height = 0;
    std::uint32_t width = 0;
    std::uint32_t sourceBitsPerChannel = 0;
    std::uint32_t channels = 0;

    bool operator==(const MapHeader&) const noexcept = default;
};

struct MapFileLayout {
    MapHeader header;
    std::array<std::uint32_t, 5> originalPrefix{};
    std::uint64_t dataOffset = 0;
    std::size_t valueCount = 0;
    std::uint64_t byteCount = 0;
};

class OpenedMapSource;

// Each worker owns a pair of rows. Read both corrected values before swapping
// them, including the middle row of an odd-height image. No scratch RAW is needed.
template <typename TCorrect>
void applyVerticalMapFlip(const ImageView& raw, const TCorrect& correct)
{
    auto* pixels = reinterpret_cast<std::uint16_t*>(raw.data);
    const auto rowSamples = static_cast<std::size_t>(raw.width) * raw.channels;
    parallelRows(raw.height / 2 + raw.height % 2, [&](std::uint32_t first, std::uint32_t end) {
        for (auto row = first; row < end; ++row) {
            const auto top = static_cast<std::size_t>(row) * rowSamples;
            const auto bottom = static_cast<std::size_t>(raw.height - 1 - row) * rowSamples;
            for (std::size_t column = 0; column < rowSamples; ++column) {
                const auto topValue = correct(top + column);
                const auto bottomValue = correct(bottom + column);
                pixels[top + column] = bottomValue;
                pixels[bottom + column] = topValue;
            }
        }
    });
}

bool readMapLayout(
    const BinaryFile& stream,
    std::uint64_t length,
    std::uint64_t elementBytes,
    MapFileLayout& layout,
    std::string& error)
{
    if (length <= 16) {
        error = "Calibration map is too short";
        return false;
    }

    auto& [height, width, dataBits, channels, sourceBits] = layout.originalPrefix;
    auto& header = layout.header;
    if (!readPod(stream, height, error) || !readPod(stream, width, error)
        || !readPod(stream, dataBits, error) || !readPod(stream, channels, error)
        || !readPod(stream, sourceBits, error)) {
        return false;
    }
    if (height == 0 || width == 0) {
        error = "Calibration map dimensions must be positive";
        return false;
    }

    std::uint64_t pixelCount = 0;
    std::uint64_t legacyBytes = 0;
    if (!checkedMultiply<std::uint64_t>(height, width, pixelCount)
        || !checkedMultiply<std::uint64_t>(pixelCount, elementBytes, legacyBytes)) {
        error = "Calibration map dimensions overflow";
        return false;
    }

    std::uint64_t legacyLength = 0;
    if (!checkedAdd(legacyBytes, kLegacyMapHeaderBytes, legacyLength)) {
        error = "Calibration map size overflows";
        return false;
    }

    std::uint64_t currentValueCount = 0;
    std::uint64_t currentBytes = 0;
    std::uint64_t currentLength = 0;
    const bool currentSizeValid = checkedMultiply<std::uint64_t>(pixelCount, channels, currentValueCount)
        && checkedMultiply<std::uint64_t>(currentValueCount, elementBytes, currentBytes)
        && checkedAdd(currentBytes, kCurrentMapHeaderBytes, currentLength);

    std::uint64_t valueCount = 0;
    if (length == legacyLength) {
        header.version = 0;
        header.height = height;
        header.width = width;
        header.channels = 1;
        header.sourceBitsPerChannel = 0;
        layout.dataOffset = kLegacyMapHeaderBytes;
        valueCount = pixelCount;
    }
    else if (currentSizeValid && length == currentLength && dataBits == elementBytes * 8) {
        if (channels == 0 || (sourceBits != 8 && sourceBits != 16)) {
            error = "Calibration map has invalid channel count or source bit depth";
            return false;
        }
        header.version = 1;
        header.height = height;
        header.width = width;
        header.channels = channels;
        header.sourceBitsPerChannel = sourceBits;
        layout.dataOffset = kCurrentMapHeaderBytes;
        valueCount = currentValueCount;
    }
    else {
        error = "Calibration map length/header does not match V0 or V1 format";
        return false;
    }

    if (valueCount > static_cast<std::uint64_t>((std::numeric_limits<std::size_t>::max)())) {
        error = "Calibration map is too large for this process";
        return false;
    }
    layout.valueCount = static_cast<std::size_t>(valueCount);
    if (!checkedMultiply<std::uint64_t>(valueCount, elementBytes, layout.byteCount)) {
        error = "Calibration map byte count overflows";
        return false;
    }
    return true;
}

template <typename TCorrection>
bool loadMap(
    const BinaryFile& stream,
    const MapFileLayout& layout,
    std::vector<TCorrection>& values,
    std::string& error)
{
    values.resize(layout.valueCount);
    return seekAndRead(stream, layout.dataOffset, values.data(), layout.byteCount, error);
}

template <typename TCorrection>
bool loadMap(
    const std::filesystem::path& file,
    MapHeader& header,
    std::vector<TCorrection>& values,
    std::string& error)
{
    BinaryFile stream;
    std::uint64_t length = 0;
    MapFileLayout layout;
    if (!openBinary(file, stream, length, error)
        || !readMapLayout(stream, length, sizeof(TCorrection), layout, error)
        || !loadMap(stream, layout, values, error)) {
        return false;
    }
    header = layout.header;
    return true;
}

void extendUniformitySpans(std::span<const float> gains, std::size_t firstGain, std::size_t rowSamples,
    std::span<NonzeroSampleSpan> spans)
{
    for (std::size_t done = 0; done < gains.size();) {
        const auto index = firstGain + done;
        const auto column = index % rowSamples;
        const auto count = (std::min)(rowSamples - column, gains.size() - done);
        const auto* row = gains.data() + done;
        auto& span = spans[index / rowSamples];
        done += count;
        std::size_t first = 0, end = count;
        if (span.first == rowSamples) {
            while (first < end && row[first] == 0.0F) ++first;
            if (first == end) continue;
            span.first = column + first;
        }
        while (end > first && row[end - 1] == 0.0F) --end;
        if (end > first) span.end = column + end;
    }
}

template <typename TCorrection, typename TOperation>
class MapCalibration final : public CalibrationItem {
public:
    MapCalibration(CalibrationType type, MapHeader header, std::vector<TCorrection> correction,
        std::unique_ptr<SparseDsnu> sparseDsnu = {},
        std::unique_ptr<PackedUniformity> packedUniformity = {},
        std::vector<NonzeroSampleSpan> spans = {})
        : type_(type)
        , header_(header)
        , correction_(std::move(correction))
        , packedUniformity_(std::move(packedUniformity))
        , sparseDsnu_(std::move(sparseDsnu))
    {
        if constexpr (std::is_same_v<TOperation, UniformityOperation>) {
            bool validateGains = header_.sourceBitsPerChannel == 8 && header_.channels == 3;
#if defined(_M_X64) && !defined(_M_ARM64EC)
            validateGains = validateGains || (header_.sourceBitsPerChannel == 16 && header_.channels == 1);
#endif
            if (header_.version == 1 && validateGains) {
                // Legacy maps can contain unusual gains. Keep their original execution path.
                hasSafeGains_ = hasFiniteNonnegativeGains(correction_);
            }
            if (header_.version == 1 && header_.sourceBitsPerChannel == 16 && header_.channels == 3) {
                // Zero gains at the optical field's edges always produce zero,
                // including after DSNU. Find their bounds once, not per frame.
                const auto rowSamples = static_cast<std::size_t>(header_.width) * header_.channels;
                if (!packedUniformity_) {
                    spans.resize(header_.height, NonzeroSpan{rowSamples, rowSamples});
                    extendUniformitySpans(correction_, 0, rowSamples, spans);
                }
                if (std::any_of(spans.begin(), spans.end(), [&](const NonzeroSpan& span) {
                    return span.first != 0 || span.end != rowSamples;
                })) {
                    nonzeroSpans_ = std::move(spans);
                }
                if (!packedUniformity_) packedUniformity_ = PackedUniformity::create(correction_);
                if (packedUniformity_) std::vector<TCorrection>().swap(correction_);
            }
        }
    }

    [[nodiscard]] CalibrationType type() const noexcept override { return type_; }
    [[nodiscard]] std::optional<std::int32_t> requiredInputDepth() const noexcept override
    {
        if (header_.version == 0) return std::nullopt;
        return static_cast<std::int32_t>(header_.sourceBitsPerChannel);
    }
    [[nodiscard]] bool supportsDistinctOutput() const noexcept override { return true; }
    [[nodiscard]] bool shareInstanceAcrossContexts() const noexcept override { return true; }
    [[nodiscard]] std::uint64_t cacheFootprintBytes() const noexcept override
    {
        return sizeof(*this)
            + static_cast<std::uint64_t>(correction_.capacity()) * sizeof(TCorrection)
            + static_cast<std::uint64_t>(nonzeroSpans_.capacity()) * sizeof(NonzeroSpan)
            + (packedUniformity_ ? packedUniformity_->footprintBytes() : 0)
            + (sparseDsnu_ ? sparseDsnu_->footprintBytes() : 0);
    }

    bool tryApplyWithNext(
        const CalibrationItem& next,
        const ImageView& raw,
        const ExecutionOptions& options) const override;

    bool tryApplyWithNextTo(const CalibrationItem& next, const ImageView& raw,
        const ImageView& destination, const ExecutionOptions& options) const override;

    bool tryApplyWithDefectsTo(const CalibrationItem& defects, const CalibrationItem& uniformity,
        const ImageView& source, const ImageView& destination, const ExecutionOptions& options) const override;

    BgrNonzeroRows nonzeroBgrRows(const ImageView& raw, const ExecutionOptions& options) const noexcept override
    {
        if constexpr (std::is_same_v<TOperation, UniformityOperation>) {
            if (nonzeroSpans_.empty() || options.rawOutputFlip != -99) return {};
            const std::span<const NonzeroSampleSpan> rows(nonzeroSpans_);
            if (matchesFullBgr16(raw, options)) return {rows, 0};
            if (raw.bitsPerChannel == 16 && raw.channels == 3 && options.interleavedBgr && options.rgbType == 0
                && raw.width == options.roi[2] && raw.height == options.roi[3]
                && hasLegacyRoi(options, header_.width, header_.height)) {
                return {rows.subspan(options.roi[1], raw.height), static_cast<std::size_t>(options.roi[0]) * 3};
            }
        }
        return {};
    }

    bool tryApplyWithFlip(const ImageView& raw, const ExecutionOptions& options) const override
    {
        if (options.rawOutputFlip != 0 || !matchesFullBgr16(raw, options)) return false;
        if (sparseDsnu_) {
            applySparseVertical16(raw, nullptr);
            return true;
        }
        const auto* pixels = reinterpret_cast<const std::uint16_t*>(raw.data);
        if (packedUniformity_) {
            packedUniformity_->applyVertical<false>(raw);
            return true;
        }
        applyVerticalMapFlip(raw, [&](std::size_t index) {
            std::uint16_t corrected;
            TOperation::apply(pixels + index, &corrected, 1, correction_.data() + index, 1);
            return corrected;
        });
        return true;
    }

    bool apply(
        const ImageView& raw,
        float*,
        const ExecutionOptions& options,
        std::string& error) override
    {
        if (options.interleavedBgr
            && header_.version == 1
            && header_.sourceBitsPerChannel != raw.bitsPerChannel) {
            error = type_ == CalibrationType::Dsnu
                ? "DSNU source bit depth does not match its map"
                : "Uniformity source bit depth does not match its map";
            return false;
        }
        if (raw.bitsPerChannel == 8) {
            auto* pixels = reinterpret_cast<std::uint8_t*>(raw.data);
            return applyTyped(pixels, pixels, raw, options, error);
        }
        auto* pixels = reinterpret_cast<std::uint16_t*>(raw.data);
        return applyTyped(pixels, pixels, raw, options, error);
    }

    bool applyOutOfPlace(
        const ImageView& source,
        const ImageView& destination,
        const ExecutionOptions& options,
        std::string& error) override
    {
        if (source.data == nullptr || destination.data == nullptr
            || source.width != destination.width
            || source.height != destination.height
            || source.bitsPerChannel != destination.bitsPerChannel
            || source.channels != destination.channels) {
            error = "Map calibration source and destination layouts do not match";
            return false;
        }
        if (options.interleavedBgr
            && header_.version == 1
            && header_.sourceBitsPerChannel != source.bitsPerChannel) {
            error = type_ == CalibrationType::Dsnu
                ? "DSNU source bit depth does not match its map"
                : "Uniformity source bit depth does not match its map";
            return false;
        }

        std::size_t sampleCount = 0;
        std::size_t requiredBytes = 0;
        if (!checkedMultiply<std::size_t>(source.width, source.height, sampleCount)
            || !checkedMultiply<std::size_t>(sampleCount, source.channels, sampleCount)
            || !checkedMultiply<std::size_t>(sampleCount, source.bitsPerChannel / 8, requiredBytes)
            || source.dataLength < requiredBytes
            || destination.dataLength < requiredBytes) {
            error = "Map calibration source or destination buffer is too small";
            return false;
        }

        // A V1 map matching an already-cropped mono or packed BGR buffer writes every sample.
        // Legacy layouts or larger buffers may leave samples untouched.
        const bool writesEntireCrop = header_.version == 1 && options.interleavedBgr && options.rgbType == 0
            && source.channels == header_.channels && source.width == options.roi[2] && source.height == options.roi[3];
        if (!writesEntireCrop && hasLegacyRoi(options, header_.width, header_.height)) {
            std::memcpy(destination.data, source.data, requiredBytes);
        }
        if (source.bitsPerChannel == 8) {
            return applyTyped(
                reinterpret_cast<const std::uint8_t*>(source.data),
                reinterpret_cast<std::uint8_t*>(destination.data), source, options, error);
        }
        return applyTyped(
            reinterpret_cast<const std::uint16_t*>(source.data),
            reinterpret_cast<std::uint16_t*>(destination.data), source, options, error);
    }

private:
    template <typename, typename> friend class MapCalibration;
    friend class OpenedMapSource;

    template<bool distinctOutput>
    void applyFusedMapRows16(const ImageView& raw,
        const MapCalibration<float, UniformityOperation>& uniformity, std::uint16_t* pixels) const;

    void applySparseFused16(const MapCalibration<float, UniformityOperation>& uniformity,
        const std::uint16_t* source, std::uint16_t* destination, std::size_t first, std::size_t count) const;

    void applySparseVertical16(const ImageView& raw,
        const MapCalibration<float, UniformityOperation>* uniformity) const;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    void applySparseMirrored16(const ImageView& raw,
        const MapCalibration<float, UniformityOperation>& uniformity, bool flipRows) const;
#endif

    template<bool distinctOutput>
    bool tryApplyCroppedBgr16(
        const MapCalibration<float, UniformityOperation>& uniformity,
        const ImageView& raw, std::uint16_t* pixels,
        const ExecutionOptions& options) const;

    bool matchesFullBgr8(const ImageView& raw, const ExecutionOptions& options) const
    {
        const bool fullFrame = options.roi == std::array<std::uint32_t, 4>{}
            || options.roi == std::array<std::uint32_t, 4>{0, 0, raw.width, raw.height};
        return raw.bitsPerChannel == 8 && raw.channels == 3
            && options.interleavedBgr && options.rgbType == 0 && fullFrame
            && header_.version == 1 && header_.sourceBitsPerChannel == 8 && header_.channels == 3
            && header_.width == raw.width && header_.height == raw.height;
    }

    bool matchesFullMap16(const ImageView& raw, const ExecutionOptions& options) const
    {
        // A configured ROI covering this entire map uses the full-frame path.
        const bool fullFrame = options.roi == std::array<std::uint32_t, 4>{}
            || options.roi == std::array<std::uint32_t, 4>{0, 0, raw.width, raw.height};
        return raw.bitsPerChannel == 16 && (raw.channels == 1 || raw.channels == 3)
            && options.interleavedBgr && options.rgbType == 0 && fullFrame
            && header_.version == 1 && header_.sourceBitsPerChannel == 16
            && header_.channels == raw.channels
            && header_.width == raw.width && header_.height == raw.height;
    }

    bool matchesFullBgr16(const ImageView& raw, const ExecutionOptions& options) const
    {
        return raw.channels == 3 && matchesFullMap16(raw, options);
    }

    template <typename TPixel>
    bool applyTyped(
        const TPixel* sourcePixels,
        TPixel* destinationPixels,
        const ImageView& raw,
        const ExecutionOptions& options,
        std::string& error)
    {
        std::size_t pixelCount = 0;
        std::size_t pixelsPerPlane = 0;
        if (!checkedMultiply<std::size_t>(raw.width, raw.height, pixelsPerPlane)
            || !checkedMultiply<std::size_t>(pixelsPerPlane, raw.channels, pixelCount)) {
            error = "RAW dimensions overflow";
            return false;
        }

        const bool roi = hasLegacyRoi(options, header_.width, header_.height);
        if (options.interleavedBgr) {
            if (header_.version == 0) {
                if (raw.channels != 1) {
                    error = "V0 scalar calibration maps require one-channel RAW data";
                    return false;
                }
                return applyScalar(sourcePixels, destinationPixels, pixelCount, raw, options, roi, error);
            }

            switch (options.rgbType) {
            case 0:
                if (raw.channels == 1
                    && (type_ == CalibrationType::Dsnu || header_.channels == 1)) {
                    return applyScalar(sourcePixels, destinationPixels, pixelCount, raw, options, roi, error);
                }
                return applyInterleaved(sourcePixels, destinationPixels, pixelCount, raw, options, roi, error);
            case 1:
            case 2:
            case 3:
                if (raw.channels != 1) {
                    error = "Single R/G/B calibration mode requires one-channel RAW data";
                    return false;
                }
                return applySingleColor(
                    sourcePixels, destinationPixels, pixelCount, raw, options, roi, options.rgbType, error);
            default:
                error = "RGB calibration type must be 0, 1, 2, or 3";
                return false;
            }
        }

        if (raw.channels != 3) {
            error = "Planar calibration requires three RAW planes";
            return false;
        }
        return applyPlanar(sourcePixels, destinationPixels, pixelCount, pixelsPerPlane, raw, options, roi, error);
    }

    template <typename TPixel>
    bool applyScalar(
        const TPixel* sourcePixels,
        TPixel* destinationPixels,
        std::size_t pixelCount,
        const ImageView& raw,
        const ExecutionOptions& options,
        bool roi,
        std::string& error)
    {
        if (!roi && (raw.width != header_.width || raw.height != header_.height)) {
            error = "RAW dimensions do not match the scalar calibration map";
            return false;
        }

        // DSNU V0/V1 used roi_w/roi_h here; Uniformity historically used the
        // actual input width/height. Preserve that difference for byte parity.
        const bool dsnu = type_ == CalibrationType::Dsnu;
        const auto rows = roi && dsnu ? options.roi[3] : raw.height;
        const auto rowWidth = static_cast<std::size_t>(roi && dsnu ? options.roi[2] : raw.width);
        const auto pixelRowStride = rowWidth;
        const auto correctionBase = roi
            ? static_cast<std::size_t>(options.roi[1]) * header_.width + options.roi[0]
            : 0;

        return applyRows<TCorrection, TOperation>(
            sourcePixels, destinationPixels, pixelCount, 0, pixelRowStride, rows, rowWidth, correction_,
            correctionBase, header_.width, 1, packedUniformity_.get(), sparseDsnu_.get(), error);
    }

    template <typename TPixel>
    bool applyInterleaved(
        const TPixel* sourcePixels,
        TPixel* destinationPixels,
        std::size_t pixelCount,
        const ImageView& raw,
        const ExecutionOptions& options,
        bool roi,
        std::string& error)
    {
        if (!roi && (raw.width != header_.width || raw.height != header_.height)) {
            error = "RAW dimensions do not match the calibration map";
            return false;
        }

        const auto rowWidth = static_cast<std::size_t>(raw.width) * raw.channels;
        const auto correctionRowStride = static_cast<std::size_t>(header_.width) * raw.channels;
        const auto correctionBase = roi
            ? static_cast<std::size_t>(options.roi[1]) * correctionRowStride
                + static_cast<std::size_t>(options.roi[0]) * raw.channels
            : 0;

        if constexpr (std::is_same_v<TOperation, UniformityOperation> && std::is_same_v<TPixel, std::uint16_t>) {
            if (matchesFullBgr16(raw, options) && !nonzeroSpans_.empty()) {
                parallelRows(raw.height, [&](std::uint32_t first, std::uint32_t end) {
                    for (auto row = first; row < end; ++row) {
                        const auto base = static_cast<std::size_t>(row) * rowWidth;
                        const auto span = nonzeroSpans_[row];
                        auto* destination = destinationPixels + base;
                        std::memset(destination, 0, span.first * sizeof(TPixel));
                        std::memset(destination + span.end, 0, (rowWidth - span.end) * sizeof(TPixel));
                        if (packedUniformity_) {
                            packedUniformity_->apply<false>(sourcePixels + base + span.first, destination + span.first,
                                span.end - span.first, base + span.first, 1);
                        }
                        else {
                            TOperation::apply(sourcePixels + base + span.first, destination + span.first,
                                span.end - span.first, correction_.data() + base + span.first, 1);
                        }
                    }
                });
                return true;
            }
        }

        return applyRows<TCorrection, TOperation>(
            sourcePixels, destinationPixels, pixelCount, 0, rowWidth, raw.height, rowWidth, correction_,
            correctionBase, correctionRowStride, 1, packedUniformity_.get(), sparseDsnu_.get(), error);
    }

    template <typename TPixel>
    bool applySingleColor(
        const TPixel* sourcePixels,
        TPixel* destinationPixels,
        std::size_t pixelCount,
        const ImageView& raw,
        const ExecutionOptions& options,
        bool roi,
        std::int32_t rgbType,
        std::string& error)
    {
        if (!roi && (raw.width != header_.width || raw.height != header_.height)) {
            error = "RAW dimensions do not match the calibration map";
            return false;
        }

        const auto rows = roi ? options.roi[3] : raw.height;
        const auto rowWidth = static_cast<std::size_t>(roi ? options.roi[2] : raw.width);
        const auto correctionRowStride = static_cast<std::size_t>(header_.width) * 3;
        const auto channelOffset = static_cast<std::size_t>(3 - rgbType); // map is B, G, R
        const auto correctionBase = (roi
            ? static_cast<std::size_t>(options.roi[1]) * header_.width + options.roi[0]
            : 0) * 3 + channelOffset;

        return applyRows<TCorrection, TOperation>(
            sourcePixels, destinationPixels, pixelCount, 0, rowWidth, rows, rowWidth, correction_,
            correctionBase, correctionRowStride, 3, packedUniformity_.get(), sparseDsnu_.get(), error);
    }

    template <typename TPixel>
    bool applyPlanar(
        const TPixel* sourcePixels,
        TPixel* destinationPixels,
        std::size_t pixelCount,
        std::size_t pixelsPerPlane,
        const ImageView& raw,
        const ExecutionOptions& options,
        bool roi,
        std::string& error)
    {
        if (!roi && (raw.width != header_.width || raw.height != header_.height)) {
            error = "RAW dimensions do not match the calibration map";
            return false;
        }

        const auto rows = roi ? options.roi[3] : raw.height;
        const auto rowWidth = static_cast<std::size_t>(roi ? options.roi[2] : raw.width);
        const auto correctionRowStride = static_cast<std::size_t>(header_.width) * 3;
        const auto correctionPixelBase = (roi
            ? static_cast<std::size_t>(options.roi[1]) * header_.width + options.roi[0]
            : 0) * 3;

        // Legacy planar memory is R, G, B while the calibration map is B, G, R.
        for (std::size_t plane = 0; plane < 3; ++plane) {
            const auto correctionChannel = 2 - plane;
            if (!applyRows<TCorrection, TOperation>(
                    sourcePixels, destinationPixels, pixelCount, plane * pixelsPerPlane, rowWidth, rows, rowWidth,
                    correction_, correctionPixelBase + correctionChannel,
                    correctionRowStride, 3, packedUniformity_.get(), sparseDsnu_.get(), error)) {
                return false;
            }
        }
        return true;
    }

    CalibrationType type_;
    MapHeader header_;
    std::vector<TCorrection> correction_;
    using NonzeroSpan = NonzeroSampleSpan;
    std::vector<NonzeroSpan> nonzeroSpans_;
    std::unique_ptr<PackedUniformity> packedUniformity_;
    std::unique_ptr<SparseDsnu> sparseDsnu_;
    bool hasSafeGains_ = false;
    static constexpr std::size_t sparseBlockSamples = 2048;
};

template <typename TCorrection>
void applyFusedBgr8(
    std::uint8_t* pixels,
    const TCorrection* __restrict offsets,
    const float* __restrict factors,
    std::size_t count)
{
    static_assert(std::is_same_v<TCorrection, std::uint8_t> || std::is_same_v<TCorrection, std::uint16_t>);
    std::size_t index = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    const auto zero = _mm_setzero_si128();
    const auto maximum = _mm_set1_ps(255.0F);
    const auto applyGains = [maximum](const __m128i samples, const float* gains) {
        const auto scaled = _mm_mul_ps(_mm_cvtepi32_ps(samples), _mm_loadu_ps(gains));
        // Clamp before truncation, including when a finite gain overflows to +infinity.
        return _mm_cvttps_epi32(_mm_min_ps(scaled, maximum));
    };
    const auto correctEight = [&](const __m128i samples, const float* gains) {
        return _mm_packs_epi32(
            applyGains(_mm_unpacklo_epi16(samples, zero), gains),
            applyGains(_mm_unpackhi_epi16(samples, zero), gains + 4));
    };
    for (; count - index >= 16; index += 16) {
        const auto raw = _mm_loadu_si128(reinterpret_cast<const __m128i*>(pixels + index));
        __m128i low;
        __m128i high;
        if constexpr (std::is_same_v<TCorrection, std::uint8_t>) {
            const auto dark = _mm_subs_epu8(raw,
                _mm_loadu_si128(reinterpret_cast<const __m128i*>(offsets + index)));
            low = _mm_unpacklo_epi8(dark, zero);
            high = _mm_unpackhi_epi8(dark, zero);
        }
        else {
            low = _mm_subs_epu16(_mm_unpacklo_epi8(raw, zero),
                _mm_loadu_si128(reinterpret_cast<const __m128i*>(offsets + index)));
            high = _mm_subs_epu16(_mm_unpackhi_epi8(raw, zero),
                _mm_loadu_si128(reinterpret_cast<const __m128i*>(offsets + index + 8)));
        }
        const auto corrected = _mm_packus_epi16(
            correctEight(low, factors + index), correctEight(high, factors + index + 8));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(pixels + index), corrected);
    }
#endif
    for (; index < count; ++index) {
        const int darkCorrected = (std::max)(0, static_cast<int>(pixels[index]) - offsets[index]);
        const float corrected = factors[index] * static_cast<float>(darkCorrected);
        pixels[index] = static_cast<std::uint8_t>((std::min)(255.0F, corrected));
    }
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
template <typename TOffset>
void applyFusedMono16(const ImageView& raw, const TOffset* offsets, const float* gains, bool vertical)
{
    auto* pixels = reinterpret_cast<std::uint16_t*>(raw.data);
    const auto width = static_cast<std::size_t>(raw.width);
    const auto zero = _mm_setzero_si128();
    const auto maximum = _mm_set1_ps(65535.0F);
    const auto bias = _mm_set1_epi32(32768);
    const auto sign = _mm_set1_epi16(-32768);
    const auto scale = [&](__m128i samples, const float* factors) {
        const auto scaled = _mm_mul_ps(_mm_cvtepi32_ps(samples), _mm_loadu_ps(factors));
        // Bias into the signed range for the SSE2 pack, then restore the unsigned bits.
        return _mm_sub_epi32(_mm_cvttps_epi32(_mm_min_ps(scaled, maximum)), bias);
    };
    const auto correctEight = [&](std::size_t index) {
        __m128i dark;
        if constexpr (std::is_same_v<TOffset, std::uint8_t>) {
            dark = darkCorrectEight(pixels + index, offsets + index);
        }
        else {
            dark = _mm_subs_epu16(_mm_loadu_si128(reinterpret_cast<const __m128i*>(pixels + index)),
                _mm_loadu_si128(reinterpret_cast<const __m128i*>(offsets + index)));
        }
        const auto low = scale(_mm_unpacklo_epi16(dark, zero), gains + index);
        const auto high = scale(_mm_unpackhi_epi16(dark, zero), gains + index + 4);
        return _mm_xor_si128(_mm_packs_epi32(low, high), sign);
    };
    const auto correctOne = [&](std::size_t index) {
        const int dark = (std::max)(0, static_cast<int>(pixels[index]) - offsets[index]);
        return static_cast<std::uint16_t>((std::min)(65535.0F, gains[index] * dark));
    };
    const auto correctRun = [&](std::size_t index, std::size_t end) {
        for (; end - index >= 8; index += 8)
            _mm_storeu_si128(reinterpret_cast<__m128i*>(pixels + index), correctEight(index));
        for (; index < end; ++index) pixels[index] = correctOne(index);
    };

    if (!vertical) {
        parallelRows(raw.height, [&](std::uint32_t first, std::uint32_t end) {
            correctRun(first * width, end * width);
        });
        return;
    }

    parallelRows(raw.height / 2 + raw.height % 2, [&](std::uint32_t first, std::uint32_t end) {
        for (auto row = first; row < end; ++row) {
            const auto top = row * width;
            const auto bottom = (raw.height - 1 - row) * width;
            if (top == bottom) {
                correctRun(top, top + width);
                continue;
            }
            // Read both original row segments before writing either result.
            std::size_t column = 0;
            for (; width - column >= 8; column += 8) {
                const auto topValue = correctEight(top + column);
                const auto bottomValue = correctEight(bottom + column);
                _mm_storeu_si128(reinterpret_cast<__m128i*>(pixels + top + column), bottomValue);
                _mm_storeu_si128(reinterpret_cast<__m128i*>(pixels + bottom + column), topValue);
            }
            for (; column < width; ++column) {
                const auto topValue = correctOne(top + column);
                pixels[top + column] = correctOne(bottom + column);
                pixels[bottom + column] = topValue;
            }
        }
    });
}
#endif

template <typename TCorrection, typename TOperation>
void MapCalibration<TCorrection, TOperation>::applySparseFused16(
    const MapCalibration<float, UniformityOperation>& uniformity,
    const std::uint16_t* source, std::uint16_t* destination, std::size_t first, std::size_t count) const
{
    const auto* packed = uniformity.packedUniformity_.get();
    for (std::size_t done = 0; done < count;) {
        const auto length = (std::min)(sparseBlockSamples, count - done);
        auto* block = destination + done;
        // Finish both stages while the corrected samples are in the CPU cache.
        sparseDsnu_->apply(source + done, block, length, first + done, 1);
        if (packed) packed->apply<false>(block, block, length, first + done, 1);
        else UniformityOperation::apply(block, block, length, uniformity.correction_.data() + first + done, 1);
        done += length;
    }
}

template <typename TCorrection, typename TOperation>
void MapCalibration<TCorrection, TOperation>::applySparseVertical16(const ImageView& raw,
    const MapCalibration<float, UniformityOperation>* uniformity) const
{
    auto* pixels = reinterpret_cast<std::uint16_t*>(raw.data);
    const auto rowSamples = static_cast<std::size_t>(raw.width) * raw.channels;
    const auto apply = [&](const std::uint16_t* source, std::uint16_t* destination,
        std::size_t first, std::size_t count) {
        if (uniformity) applySparseFused16(*uniformity, source, destination, first, count);
        else sparseDsnu_->apply(source, destination, count, first, 1);
    };
    parallelRows(raw.height / 2 + raw.height % 2, [&](std::uint32_t first, std::uint32_t end) {
        std::array<std::uint16_t, sparseBlockSamples> topValues;
        for (auto row = first; row < end; ++row) {
            const auto top = static_cast<std::size_t>(row) * rowSamples;
            const auto bottom = static_cast<std::size_t>(raw.height - 1 - row) * rowSamples;
            if (top == bottom) {
                apply(pixels + top, pixels + top, top, rowSamples);
                continue;
            }
            for (std::size_t column = 0; column < rowSamples; column += topValues.size()) {
                const auto count = (std::min)(topValues.size(), rowSamples - column);
                // Save corrected top samples before writing the corrected bottom samples in their place.
                apply(pixels + top + column, topValues.data(), top + column, count);
                apply(pixels + bottom + column, pixels + top + column, bottom + column, count);
                std::memcpy(pixels + bottom + column, topValues.data(), count * sizeof(std::uint16_t));
            }
        }
    });
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
void reverseBgr16(const std::uint16_t* source, std::uint16_t* destination, std::size_t pixels)
{
    // Eight BGR48 pixels occupy exactly three vectors. Reverse whole
    // six-byte pixels inside the block, preserving their three channels.
    static constexpr auto masks = [] {
        std::array<std::array<std::array<std::int8_t, 16>, 3>, 3> table{};
        for (auto& output : table)
            for (auto& input : output) input.fill(-1);
        for (int byte = 0; byte < 48; ++byte) {
            const int input = (7 - byte / 6) * 6 + byte % 6;
            table[byte / 16][input / 16][byte % 16] = static_cast<std::int8_t>(input % 16);
        }
        return table;
    }();
    const auto select = [](const __m128i data, int out, int in) {
        return _mm_shuffle_epi8(data,
            _mm_loadu_si128(reinterpret_cast<const __m128i*>(masks[out][in].data())));
    };
    std::size_t i = 0;
    for (; pixels - i >= 8; i += 8) {
        const auto* input = reinterpret_cast<const __m128i*>(source + i * 3);
        auto* output = reinterpret_cast<__m128i*>(destination + (pixels - i - 8) * 3);
        const auto low = _mm_loadu_si128(input);
        const auto middle = _mm_loadu_si128(input + 1);
        const auto high = _mm_loadu_si128(input + 2);
        _mm_storeu_si128(output, _mm_or_si128(select(middle, 0, 1), select(high, 0, 2)));
        _mm_storeu_si128(output + 1, _mm_or_si128(_mm_or_si128(select(low, 1, 0), select(middle, 1, 1)),
            select(high, 1, 2)));
        _mm_storeu_si128(output + 2, _mm_or_si128(select(low, 2, 0), select(middle, 2, 1)));
    }
    for (; i < pixels; ++i) {
        std::memcpy(destination + (pixels - i - 1) * 3, source + i * 3, 3 * sizeof(std::uint16_t));
    }
}

template <typename TCorrection, typename TOperation>
void MapCalibration<TCorrection, TOperation>::applySparseMirrored16(const ImageView& raw,
    const MapCalibration<float, UniformityOperation>& uniformity, bool flipRows) const
{
    constexpr std::size_t blockPixels = 512;
    const auto width = static_cast<std::size_t>(raw.width);
    const auto rowSamples = width * 3;
    auto* pixels = reinterpret_cast<std::uint16_t*>(raw.data);
    const auto rowCount = flipRows ? raw.height / 2 + raw.height % 2 : raw.height;
    parallelRows(rowCount, [&](std::uint32_t first, std::uint32_t end) {
        std::array<std::uint16_t, blockPixels * 3> left, right;
        for (auto row = first; row < end; ++row) {
            const auto paired = flipRows ? raw.height - 1 - row : row;
            const auto firstRow = static_cast<std::size_t>(row) * rowSamples;
            const auto secondRow = static_cast<std::size_t>(paired) * rowSamples;
            const auto columns = row == paired ? width / 2 : width;
            for (std::size_t column = 0; column < columns;) {
                const auto count = (std::min)(blockPixels, columns - column);
                const auto a = firstRow + 3 * column;
                const auto b = secondRow + 3 * (width - column - count);
                applySparseFused16(uniformity, pixels + a, left.data(), a, count * 3);
                applySparseFused16(uniformity, pixels + b, right.data(), b, count * 3);
                reverseBgr16(left.data(), pixels + b, count);
                reverseBgr16(right.data(), pixels + a, count);
                column += count;
            }
            if (row == paired && width % 2 != 0) {
                const auto center = firstRow + columns * 3;
                applySparseFused16(uniformity, pixels + center, pixels + center, center, 3);
            }
        }
    });
}
#endif

template <typename TCorrection, typename TOperation>
template<bool distinctOutput>
bool MapCalibration<TCorrection, TOperation>::tryApplyCroppedBgr16(
    const MapCalibration<float, UniformityOperation>& uniformity,
    const ImageView& raw, std::uint16_t* pixels,
    const ExecutionOptions& options) const
{
    if (raw.bitsPerChannel != 16 || raw.channels != 3 || !options.interleavedBgr
        || options.rgbType != 0 || options.rawOutputFlip != -99
        || raw.width != options.roi[2] || raw.height != options.roi[3]
        || header_.version != 1 || header_.sourceBitsPerChannel != 16 || header_.channels != 3
        || uniformity.header_.version != 1 || uniformity.header_.sourceBitsPerChannel != 16
        || uniformity.header_.channels != 3
        || header_.width != uniformity.header_.width || header_.height != uniformity.header_.height
        || !hasLegacyRoi(options, header_.width, header_.height)) {
        return false;
    }

    const auto rawRowSamples = static_cast<std::size_t>(raw.width) * raw.channels;
    const auto mapRowSamples = static_cast<std::size_t>(header_.width) * raw.channels;
    const auto cropStart = static_cast<std::size_t>(options.roi[0]) * raw.channels;
    const auto cropEnd = cropStart + rawRowSamples;
    const auto* input = distinctOutput ? reinterpret_cast<const std::uint16_t*>(raw.data) : pixels;
    const auto* offsets = correction_.data();
    const auto* factors = uniformity.correction_.data();
    const auto* packed = uniformity.packedUniformity_.get();
    const auto& spans = uniformity.nonzeroSpans_;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    bool skipDarkZeros = false;
    if constexpr (std::is_same_v<TCorrection, std::uint8_t>) {
        if (packed) {
            const auto firstMapSample = static_cast<std::size_t>(options.roi[1]) * mapRowSamples + cropStart;
            skipDarkZeros = hasSparseCroppedDarkCorrection(input, offsets + firstMapSample,
                rawRowSamples, mapRowSamples, raw.height);
        }
    }
#endif

    parallelRows(raw.height, [&](std::uint32_t first, std::uint32_t end) {
        for (auto row = first; row < end; ++row) {
            const auto mapRow = static_cast<std::size_t>(options.roi[1]) + row;
            const auto mapBase = mapRow * mapRowSamples + cropStart;
            const auto rawBase = row * rawRowSamples;
            const auto* rowInput = input + rawBase;
            auto* rowPixels = pixels + rawBase;
            std::size_t start = 0, limit = rawRowSamples;
            if (!spans.empty()) {
                // Intersect the full map's nonzero span with the crop in sample coordinates.
                const auto span = spans[mapRow];
                start = std::clamp(span.first, cropStart, cropEnd) - cropStart;
                limit = std::clamp(span.end, cropStart, cropEnd) - cropStart;
                std::memset(rowPixels, 0, start * sizeof(std::uint16_t));
                std::memset(rowPixels + limit, 0, (rawRowSamples - limit) * sizeof(std::uint16_t));
            }
            if (start == limit) continue;
            if (sparseDsnu_) {
                applySparseFused16(uniformity, rowInput + start, rowPixels + start, mapBase + start, limit - start);
                continue;
            }
            if (packed) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
                if constexpr (std::is_same_v<TCorrection, std::uint8_t>) {
                    if (skipDarkZeros) {
                        packed->apply<true, true>(rowInput + start, rowPixels + start, limit - start,
                            mapBase + start, 1, offsets + mapBase + start);
                        continue;
                    }
                }
#endif
                packed->apply<true>(rowInput + start, rowPixels + start, limit - start,
                    mapBase + start, 1, offsets + mapBase + start);
                continue;
            }
            const auto* rowOffsets = offsets + mapBase;
            const auto* rowFactors = factors + mapBase;
            for (auto column = start; column < limit; ++column) {
                const auto pixel = rowInput[column];
                const auto offset = rowOffsets[column];
                const auto darkCorrected = pixel < offset ? std::uint16_t{0} : static_cast<std::uint16_t>(pixel - offset);
                const float corrected = rowFactors[column] * darkCorrected;
                rowPixels[column] = corrected > 65535.0F
                    ? std::uint16_t{65535} : static_cast<std::uint16_t>(corrected);
            }
        }
    });
    return true;
}

template <typename TCorrection, typename TOperation>
bool MapCalibration<TCorrection, TOperation>::tryApplyWithNext(
    const CalibrationItem& next,
    const ImageView& raw,
    const ExecutionOptions& options) const
{
    if constexpr (!std::is_same_v<TOperation, DsnuOperation>) {
        return false;
    }
    else {
        const auto* uniformity = dynamic_cast<const MapCalibration<float, UniformityOperation>*>(&next);
        if (raw.bitsPerChannel == 8) {
            if (uniformity == nullptr || options.rawOutputFlip != -99
                || !matchesFullBgr8(raw, options) || !uniformity->matchesFullBgr8(raw, options)
                || !uniformity->hasSafeGains_) {
                return false;
            }

            const auto rowSamples = static_cast<std::size_t>(raw.width) * raw.channels;
            auto* pixels = reinterpret_cast<std::uint8_t*>(raw.data);
            const auto* __restrict offsets = correction_.data();
            const auto* __restrict factors = uniformity->correction_.data();
            parallelRows(raw.height, [&](std::uint32_t first, std::uint32_t end) {
                const auto start = first * rowSamples;
                applyFusedBgr8(pixels + start, offsets + start, factors + start, (end - first) * rowSamples);
            });
            return true;
        }

        if (uniformity == nullptr) return false;
        if (!matchesFullMap16(raw, options) || !uniformity->matchesFullMap16(raw, options)) {
            return tryApplyCroppedBgr16<false>(*uniformity, raw,
                reinterpret_cast<std::uint16_t*>(raw.data), options);
        }
        if (options.rawOutputFlip != -99 && options.rawOutputFlip != 0) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
            if ((options.rawOutputFlip == 1 || options.rawOutputFlip == -1)
                && sparseDsnu_ && uniformity->packedUniformity_ && raw.channels == 3
                && uniformity->nonzeroSpans_.empty()
                && reinterpret_cast<std::uintptr_t>(raw.data) % alignof(std::uint16_t) == 0
                && cv::checkHardwareSupport(CV_CPU_SSSE3)) {
                applySparseMirrored16(raw, *uniformity, options.rawOutputFlip == -1);
                return true;
            }
#endif
            return false;
        }
        if (raw.channels == 1) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
            if (uniformity->hasSafeGains_) {
                applyFusedMono16(raw, correction_.data(), uniformity->correction_.data(), options.rawOutputFlip == 0);
                return true;
            }
#endif
            // The fused scalar loop saves memory traffic on large frames, but
            // the independent passes vectorize better with fewer workers.
            constexpr std::uint64_t minimumMonoPixels = 5'000'000;
            constexpr int minimumMonoThreads = 8;
            const auto rowCount = options.rawOutputFlip == 0 ? raw.height / 2 + raw.height % 2 : raw.height;
            if (static_cast<std::uint64_t>(raw.width) * raw.height < minimumMonoPixels
                || rowCount < kMinimumParallelRows || cv::getNumThreads() < minimumMonoThreads) {
                return false;
            }
        }

        auto* pixels = reinterpret_cast<std::uint16_t*>(raw.data);
        if (options.rawOutputFlip == 0) {
            if (sparseDsnu_) {
                applySparseVertical16(raw, uniformity);
                return true;
            }
            const auto* offsets = correction_.data();
            const auto* factors = uniformity->correction_.data();
            const auto* packed = uniformity->packedUniformity_.get();
            if (packed) {
                packed->applyVertical<true>(raw, offsets);
                return true;
            }
            applyVerticalMapFlip(raw, [&](std::size_t index) {
                const auto source = pixels[index];
                const auto offset = offsets[index];
                const std::uint16_t darkCorrected = source < offset
                    ? 0 : static_cast<std::uint16_t>(source - offset);
                const float corrected = factors[index] * darkCorrected;
                return corrected > 65535.0F ? std::uint16_t{65535} : static_cast<std::uint16_t>(corrected);
            });
            return true;
        }
        applyFusedMapRows16<false>(raw, *uniformity, pixels);
        return true;
    }
}

template <typename TCorrection, typename TOperation>
bool MapCalibration<TCorrection, TOperation>::tryApplyWithNextTo(
    const CalibrationItem& next, const ImageView& raw, const ImageView& destination,
    const ExecutionOptions& options) const
{
    if constexpr (!std::is_same_v<TOperation, DsnuOperation>) {
        return false;
    }
    else {
        const auto* uniformity = dynamic_cast<const MapCalibration<float, UniformityOperation>*>(&next);
        if (uniformity == nullptr || options.rawOutputFlip != -99
            || reinterpret_cast<std::uintptr_t>(raw.data) % alignof(std::uint16_t) != 0) {
            return false;
        }

        auto* pixels = reinterpret_cast<std::uint16_t*>(destination.data);
        if (!matchesFullBgr16(raw, options) || !uniformity->matchesFullBgr16(raw, options)) {
            return tryApplyCroppedBgr16<true>(*uniformity, raw, pixels, options);
        }
        applyFusedMapRows16<true>(raw, *uniformity, pixels);
        return true;
    }
}

template <typename TCorrection, typename TOperation>
template<bool distinctOutput>
void MapCalibration<TCorrection, TOperation>::applyFusedMapRows16(
    const ImageView& raw, const MapCalibration<float, UniformityOperation>& uniformity,
    std::uint16_t* pixels) const
{
    const auto* input = distinctOutput ? reinterpret_cast<const std::uint16_t*>(raw.data) : pixels;
    const std::size_t rowSamples = static_cast<std::size_t>(raw.width) * raw.channels;
    const auto* offsets = correction_.data();
    const auto* factors = uniformity.correction_.data();
    const auto* packed = uniformity.packedUniformity_.get();
#if defined(_M_X64) && !defined(_M_ARM64EC)
    bool skipDarkZeros = false;
    if constexpr (std::is_same_v<TCorrection, std::uint8_t>) {
        skipDarkZeros = packed && hasSparseDarkCorrection(input, offsets, raw.height * rowSamples);
    }
#endif
    // Keep the zero clamp, float multiply, saturation, and truncation in order.
    parallelRows(raw.height, [&](std::uint32_t first, std::uint32_t end) {
        for (auto row = first; row < end; ++row) {
            const auto base = static_cast<std::size_t>(row) * rowSamples;
            const auto span = uniformity.nonzeroSpans_.empty()
                ? MapCalibration<float, UniformityOperation>::NonzeroSpan{0, rowSamples}
                : uniformity.nonzeroSpans_[row];
            std::memset(pixels + base, 0, span.first * sizeof(std::uint16_t));
            std::memset(pixels + base + span.end, 0, (rowSamples - span.end) * sizeof(std::uint16_t));
            if (sparseDsnu_) {
                applySparseFused16(uniformity, input + base + span.first, pixels + base + span.first,
                    base + span.first, span.end - span.first);
                continue;
            }
            if (packed) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
                if constexpr (std::is_same_v<TCorrection, std::uint8_t>) {
                    if (skipDarkZeros) {
                        packed->apply<true, true>(input + base + span.first, pixels + base + span.first,
                            span.end - span.first, base + span.first, 1, offsets + base + span.first);
                        continue;
                    }
                }
#endif
                packed->apply<true>(input + base + span.first, pixels + base + span.first,
                    span.end - span.first, base + span.first, 1, offsets + base + span.first);
                continue;
            }
            for (std::size_t column = span.first; column < span.end; ++column) {
                const auto index = base + column;
                const auto source = input[index];
                const auto offset = offsets[index];
                const std::uint16_t darkCorrected = source < offset
                    ? 0 : static_cast<std::uint16_t>(source - offset);
                const float corrected = factors[index] * darkCorrected;
                pixels[index] = corrected > 65535.0F
                    ? 65535 : static_cast<std::uint16_t>(corrected);
            }
        }
    });
}

class DarkNoiseCalibration final : public CalibrationItem {
public:
    explicit DarkNoiseCalibration(float ratio)
        : ratio_(ratio)
    {
    }

    [[nodiscard]] CalibrationType type() const noexcept override
    {
        return CalibrationType::DarkNoise;
    }

    [[nodiscard]] bool shareInstanceAcrossContexts() const noexcept override { return true; }
    [[nodiscard]] bool supportsDistinctOutput() const noexcept override { return true; }

    bool apply(
        const ImageView& raw,
        float*,
        const ExecutionOptions&,
        std::string&) override
    {
        correct(raw, raw);
        return true;
    }

    bool applyOutOfPlace(
        const ImageView& source,
        const ImageView& destination,
        const ExecutionOptions&,
        std::string& error) override
    {
        std::size_t sampleCount = 0;
        std::size_t byteCount = 0;
        if (!validDistinctRawOutput(
                source, destination, sampleCount, byteCount, error)) {
            return false;
        }
        correct(source, destination);
        return true;
    }

private:
    void correct(const ImageView& source, const ImageView& destination) const
    {
        const auto bytes = static_cast<std::size_t>(source.width) * source.height * source.channels
            * (source.bitsPerChannel / 8);
        if (ratio_ == 1.0F) {
            if (source.data != destination.data) std::memcpy(destination.data, source.data, bytes);
            return;
        }
        if (ratio_ <= 0.0F) {
            std::memset(destination.data, 0, bytes);
            return;
        }
        if (source.bitsPerChannel == 8) correctSamples<std::uint8_t>(source, destination);
        else correctSamples<std::uint16_t>(source, destination);
    }

    template <typename TPixel>
    void correctSamples(const ImageView& source, const ImageView& destination) const
    {
        const auto* input = reinterpret_cast<const TPixel*>(source.data);
        auto* output = reinterpret_cast<TPixel*>(destination.data);
        constexpr float maximum = static_cast<float>((std::numeric_limits<TPixel>::max)());
        const float gain = ratio_;
        // A sensor ROI already arrives as a cropped buffer. The same gain applies to every stored sample.
        const std::size_t samplesPerRow = static_cast<std::size_t>(source.width) * source.channels;
        parallelRows(source.height, [&](std::uint32_t first, std::uint32_t end) {
            const std::size_t limit = end * samplesPerRow;
#ifdef _MSC_VER
            // Source and destination are either identical or disjoint; successive samples are independent.
#pragma loop(ivdep)
#endif
            for (std::size_t i = first * samplesPerRow; i < limit; ++i) {
                output[i] = static_cast<TPixel>((std::min)(input[i] * gain, maximum));
            }
        });
    }

    float ratio_;
};

struct DefectPoint {
    std::uint32_t row = 0;
    std::uint32_t column = 0;
};

template<typename Sample>
Sample defectMedian(std::span<Sample> neighborhood)
{
    std::sort(neighborhood.begin(), neighborhood.end());
    const auto middle = neighborhood.size() / 2;
    return neighborhood.size() % 2 == 0
        ? static_cast<Sample>((static_cast<unsigned int>(neighborhood[middle - 1]) + neighborhood[middle]) / 2)
        : neighborhood[middle];
}

class DefectPointCalibration final : public CalibrationItem {
public:
    DefectPointCalibration(CalibrationType type, std::vector<DefectPoint> points)
        : type_(type)
        , points_(std::move(points))
    {
    }

    [[nodiscard]] CalibrationType type() const noexcept override { return type_; }

    [[nodiscard]] bool shareInstanceAcrossContexts() const noexcept override { return true; }
    [[nodiscard]] bool supportsDistinctOutput() const noexcept override { return true; }

    [[nodiscard]] std::uint64_t cacheFootprintBytes() const noexcept override
    {
        return sizeof(*this)
            + static_cast<std::uint64_t>(points_.capacity()) * sizeof(DefectPoint);
    }

    bool apply(
        const ImageView& raw,
        float*,
        const ExecutionOptions& options,
        std::string&) override
    {
        if (raw.bitsPerChannel == 8) {
            correct(reinterpret_cast<std::uint8_t*>(raw.data), raw, options);
        }
        else {
            correct(reinterpret_cast<std::uint16_t*>(raw.data), raw, options);
        }
        return true;
    }

    bool applyOutOfPlace(
        const ImageView& source,
        const ImageView& destination,
        const ExecutionOptions& options,
        std::string& error) override
    {
        std::size_t sampleCount = 0;
        std::size_t byteCount = 0;
        if (!validDistinctRawOutput(
                source, destination, sampleCount, byteCount, error)) {
            return false;
        }

        // Defect points are sparse, while their neighborhoods may overlap and
        // therefore intentionally observe earlier corrections. A complete
        // source copy is required before running the unchanged in-place logic.
        std::memcpy(destination.data, source.data, byteCount);
        return apply(destination, nullptr, options, error);
    }

    struct Window {
        std::uint32_t x1, y1, x2, y2;
        std::size_t firstSample;
    };

    std::size_t pointCount() const noexcept { return points_.size(); }

    template<typename Visit>
    void visitWindows(const ImageView& raw, const ExecutionOptions& options, const Visit& visit) const
    {
        for (const auto& point : points_) {
            // Unlike the legacy object, use a local coordinate. cvCamera
            // subtracted ROI offsets from its stored point on every call,
            // causing repeated non-zero-ROI executions to drift.
            const auto row = static_cast<std::int64_t>(point.row) - options.roi[1];
            const auto column = static_cast<std::int64_t>(point.column) - options.roi[0];
            if (row < 0 || column < 0
                || row >= raw.height || column >= raw.width) {
                continue;
            }

            const auto y1 = static_cast<std::uint32_t>((std::max<std::int64_t>)(0, row - 3));
            const auto x1 = static_cast<std::uint32_t>((std::max<std::int64_t>)(0, column - 3));
            const auto y2 = static_cast<std::uint32_t>((std::min<std::int64_t>)(raw.height - 1, row + 3));
            const auto x2 = static_cast<std::uint32_t>((std::min<std::int64_t>)(raw.width - 1, column + 3));

            const auto destinationPixel =
                (static_cast<std::size_t>(row) * raw.width + static_cast<std::size_t>(column))
                * raw.channels;
            visit(Window{x1, y1, x2, y2, destinationPixel});
        }
    }

private:
    template <typename TPixel>
    void correct(TPixel* data, const ImageView& raw, const ExecutionOptions& options)
    {
        std::vector<TPixel> neighborhood;
        neighborhood.reserve(49);
        visitWindows(raw, options, [&](const Window& window) {
            for (std::uint32_t channel = 0; channel < raw.channels; ++channel) {
                neighborhood.clear();
                for (auto y = window.y1; y <= window.y2; ++y) {
                    for (auto x = window.x1; x <= window.x2; ++x) {
                        const auto index = (static_cast<std::size_t>(y) * raw.width + x)
                            * raw.channels + channel;
                        neighborhood.push_back(data[index]);
                    }
                }
                data[window.firstSample + channel] = defectMedian(std::span(neighborhood));
            }
        });
    }

    CalibrationType type_;
    std::vector<DefectPoint> points_;
};

template<typename TCorrection, typename TOperation>
bool MapCalibration<TCorrection, TOperation>::tryApplyWithDefectsTo(const CalibrationItem& defectItem,
    const CalibrationItem& uniformityItem, const ImageView& raw, const ImageView& destination,
    const ExecutionOptions& options) const
{
#if defined(_M_X64) && !defined(_M_ARM64EC)
    if constexpr (!std::is_same_v<TOperation, DsnuOperation>) {
        return false;
    }
    else {
        constexpr std::size_t maximumRepairs = 512;
        constexpr unsigned controlBits = 0xffc0U, defaultControls = 0x1f80U;
        // The final sparse gain writes run on the caller instead of the row workers.
        if ((_mm_getcsr() & controlBits) != defaultControls) return false;
        const auto* defects = dynamic_cast<const DefectPointCalibration*>(&defectItem);
        const auto* uniformity = dynamic_cast<const MapCalibration<float, UniformityOperation>*>(&uniformityItem);
        if (!sparseDsnu_ || !defects || defects->pointCount() > maximumRepairs || !uniformity
            || !uniformity->packedUniformity_ || options.rawOutputFlip != -99
            || !matchesFullBgr16(raw, options) || !uniformity->matchesFullBgr16(raw, options)) {
            return false;
        }

        struct Repair {
            std::size_t sample;
            std::array<std::uint16_t, 3> values;
        };
        std::array<Repair, maximumRepairs> repairs;
        auto end = repairs.begin();
        const auto find = [&](std::size_t sample) {
            return std::lower_bound(repairs.begin(), end, sample,
                [](const Repair& repair, std::size_t key) { return repair.sample < key; });
        };
        const auto* input = reinterpret_cast<const std::uint16_t*>(raw.data);
        // Resolve only the DSNU-corrected samples used by the ordered repairs.
        // A later window must see any earlier replacement within its footprint.
        defects->visitWindows(raw, options, [&](const DefectPointCalibration::Window& window) {
            std::array<std::uint16_t, 49 * 3> neighborhood;
            const std::size_t rowSamples = (window.x2 - window.x1 + 1) * 3;
            std::size_t samples = 0;
            for (auto row = window.y1; row <= window.y2; ++row) {
                const auto first = (static_cast<std::size_t>(row) * raw.width + window.x1) * 3;
                auto* corrected = neighborhood.data() + samples;
                sparseDsnu_->apply(input + first, corrected, rowSamples, first, 1);
                for (auto earlier = find(first); earlier != end && earlier->sample < first + rowSamples; ++earlier) {
                    std::copy(earlier->values.begin(), earlier->values.end(), corrected + (earlier->sample - first));
                }
                samples += rowSamples;
            }
            Repair replacement{window.firstSample, {}};
            std::array<std::uint16_t, 49> channelSamples;
            for (std::size_t channel = 0; channel < 3; ++channel) {
                for (std::size_t i = 0; i < samples / 3; ++i) {
                    channelSamples[i] = neighborhood[3 * i + channel];
                }
                replacement.values[channel] = defectMedian(std::span(channelSamples.data(), samples / 3));
            }
            auto slot = find(replacement.sample);
            if (slot == end || slot->sample != replacement.sample) {
                std::move_backward(slot, end, end + 1);
                ++end;
            }
            *slot = replacement;
        });

        auto* output = reinterpret_cast<std::uint16_t*>(destination.data);
        applyFusedMapRows16<true>(raw, *uniformity, output);
        for (auto repair = repairs.begin(); repair != end; ++repair) {
            uniformity->packedUniformity_->template apply<false>(
                repair->values.data(), output + repair->sample, repair->values.size(), repair->sample, 1);
        }
        return true;
    }
#else
    return false;
#endif
}

class LutCalibration final : public CalibrationItem {
public:
    [[nodiscard]] CalibrationType type() const noexcept override { return CalibrationType::Lut; }
    [[nodiscard]] bool shareInstanceAcrossContexts() const noexcept override { return true; }
    [[nodiscard]] bool supportsDistinctOutput() const noexcept override { return true; }
    [[nodiscard]] std::uint64_t cacheFootprintBytes() const noexcept override { return sizeof(*this); }

    static std::unique_ptr<CalibrationItem> load(const std::filesystem::path& file, std::string& error)
    {
        auto item = std::make_unique<LutCalibration>();
        const bool loaded = _wcsicmp(file.extension().c_str(), L".csv") == 0
            ? item->readCsv(file, error) : item->readBinary(file, error);
        if (!loaded) return nullptr;

        // Replicate each byte into both halves of a 16-bit sample, then round back to 8 bits.
        for (std::size_t i = 0; i < item->lut8_.size(); ++i) {
            item->lut8_[i] = static_cast<std::uint8_t>((item->lut16_[i * 257] + 128u) / 257u);
        }
        return item;
    }

    bool apply(const ImageView& raw, float*, const ExecutionOptions&, std::string&) override
    {
        mapSamples(raw, raw);
        return true;
    }

    bool applyOutOfPlace(const ImageView& source, const ImageView& destination,
        const ExecutionOptions&, std::string& error) override
    {
        std::size_t samples = 0, bytes = 0;
        if (!validDistinctRawOutput(source, destination, samples, bytes, error)) return false;
        mapSamples(source, destination);
        return true;
    }

private:
    std::array<std::uint16_t, 65536> lut16_;
    std::array<std::uint8_t, 256> lut8_;

    bool readBinary(const std::filesystem::path& file, std::string& error)
    {
        static_assert(std::endian::native == std::endian::little);
        BinaryFile stream;
        std::uint64_t size = 0;
        if (!openBinary(file, stream, size, error)) return false;
        std::array<std::uint32_t, 5> header{};
        if (size != sizeof(header) + sizeof(lut16_)) {
            error = "LUT1 file must contain a 20-byte header and 65536 16-bit entries";
            return false;
        }
        if (!readPod(stream, header, error)) return false;
        if (std::memcmp(header.data(), "LUT1", 4) != 0 || header[1] != 1
            || header[2] != 16 || header[3] != lut16_.size()) {
            error = "Invalid LUT1 magic, version, bit depth or entry count";
            return false;
        }
        if (!seekAndRead(stream, sizeof(header), lut16_.data(), sizeof(lut16_), error)) return false;
        if (crc32(0, reinterpret_cast<const Bytef*>(lut16_.data()), sizeof(lut16_)) != header[4]) {
            error = "LUT1 payload CRC32 mismatch";
            return false;
        }
        return true;
    }

    bool readCsv(const std::filesystem::path& file, std::string& error)
    {
        std::ifstream input(file, std::ios::binary);
        if (!input) {
            error = "Unable to open LUT CSV";
            return false;
        }
        std::size_t count = 0, lineNumber = 0;
        const auto appendEntry = [&](std::string_view field) {
            ++lineNumber;
            if (lineNumber == 1 && field.starts_with("\xEF\xBB\xBF")) field.remove_prefix(3);
            const auto first = field.find_first_not_of(" \t");
            if (first == std::string_view::npos) return true;
            if (count == lut16_.size()) {
                error = "LUT CSV has more than 65536 entries";
                return false;
            }
            const auto end = field.data() + field.find_last_not_of(" \t") + 1;
            const auto result = std::from_chars(field.data() + first, end, lut16_[count]);
            if (result.ec != std::errc{} || result.ptr != end) {
                error = "LUT CSV expects one integer in [0, 65535] on line " + std::to_string(lineNumber);
                return false;
            }
            ++count;
            return true;
        };

        // The legacy reader treats CR, LF and CRLF as record separators.
        std::string line;
        while (std::getline(input, line)) {
            std::string_view rest(line);
            while (true) {
                const auto cr = rest.find('\r');
                if (!appendEntry(rest.substr(0, cr))) return false;
                if (cr == std::string_view::npos || cr + 1 == rest.size()) break;
                rest.remove_prefix(cr + 1);
            }
        }
        if (input.bad() || !input.eof() || count != lut16_.size()) {
            error = "Unable to read exactly 65536 LUT CSV entries";
            return false;
        }
        return true;
    }

    void mapSamples(const ImageView& source, const ImageView& destination) const
    {
        // The context validates dimensions and depth. Layout does not affect a pointwise transform.
        const auto stride = static_cast<std::size_t>(source.width) * source.channels;
        parallelRows(source.height, [&](std::uint32_t start, std::uint32_t end) {
            const auto limit = stride * end;
            if (source.bitsPerChannel == 8) {
                for (auto i = stride * start; i < limit; ++i) destination.data[i] = lut8_[source.data[i]];
            }
            else {
                const auto* src = reinterpret_cast<const std::uint16_t*>(source.data);
                auto* dst = reinterpret_cast<std::uint16_t*>(destination.data);
                for (auto i = stride * start; i < limit; ++i) dst[i] = lut16_[src[i]];
            }
        });
    }
};

class LineArityCalibration final : public CalibrationItem {
public:
    [[nodiscard]] std::optional<std::int32_t> requiredInputDepth() const noexcept override { return 16; }

    explicit LineArityCalibration(std::vector<float> factors)
        : factors_(std::move(factors))
    {
    }

    [[nodiscard]] CalibrationType type() const noexcept override
    {
        return CalibrationType::LineArity;
    }

    [[nodiscard]] bool shareInstanceAcrossContexts() const noexcept override { return true; }
    [[nodiscard]] bool supportsDistinctOutput() const noexcept override { return true; }

    [[nodiscard]] std::uint64_t cacheFootprintBytes() const noexcept override
    {
        return sizeof(*this)
            + static_cast<std::uint64_t>(factors_.capacity()) * sizeof(float);
    }

    bool apply(
        const ImageView& raw,
        float*,
        const ExecutionOptions&,
        std::string& error) override
    {
        if (raw.bitsPerChannel != 16) {
            error = "LineArity supports only 16-bit RAW data";
            return false;
        }

        std::size_t count = 0;
        if (!checkedMultiply<std::size_t>(raw.width, raw.height, count)) {
            error = "LineArity RAW dimensions overflow";
            return false;
        }
        if (factors_.size() < count) {
            error = "LineArity table is smaller than the RAW image";
            return false;
        }

        // cvCamera intentionally processed width*height values and ignored
        // channels. Keep that first-plane behavior, but parallelize by row.
        auto* data = reinterpret_cast<std::uint16_t*>(raw.data);
        parallelRows(raw.height, [&](std::uint32_t startRow, std::uint32_t endRow) {
            for (auto row = startRow; row < endRow; ++row) {
                const auto base = static_cast<std::size_t>(row) * raw.width;
                for (std::uint32_t column = 0; column < raw.width; ++column) {
                    const auto index = base + column;
                    data[index] = static_cast<std::uint16_t>(data[index] * factors_[index]);
                }
            }
        });
        return true;
    }

    bool applyOutOfPlace(
        const ImageView& source,
        const ImageView& destination,
        const ExecutionOptions&,
        std::string& error) override
    {
        if (source.bitsPerChannel != 16) {
            error = "LineArity supports only 16-bit RAW data";
            return false;
        }

        std::size_t sampleCount = 0;
        std::size_t byteCount = 0;
        if (!validDistinctRawOutput(
                source, destination, sampleCount, byteCount, error)) {
            return false;
        }

        std::size_t count = 0;
        if (!checkedMultiply<std::size_t>(source.width, source.height, count)) {
            error = "LineArity RAW dimensions overflow";
            return false;
        }
        if (factors_.size() < count || sampleCount < count) {
            error = "LineArity table is smaller than the RAW image";
            return false;
        }

        const auto* sourceData = reinterpret_cast<const std::uint16_t*>(source.data);
        auto* destinationData = reinterpret_cast<std::uint16_t*>(destination.data);
        parallelRows(source.height, [&](std::uint32_t startRow, std::uint32_t endRow) {
            for (auto row = startRow; row < endRow; ++row) {
                const auto base = static_cast<std::size_t>(row) * source.width;
                for (std::uint32_t column = 0; column < source.width; ++column) {
                    const auto index = base + column;
                    destinationData[index] = static_cast<std::uint16_t>(
                        sourceData[index] * factors_[index]);
                }
            }
        });

        // The legacy algorithm changes only width*height values even for a
        // multi-channel buffer. Preserve the untouched tail without first
        // copying values that the correction overwrites.
        std::memcpy(
            destinationData + count,
            sourceData + count,
            (sampleCount - count) * sizeof(std::uint16_t));
        return true;
    }

private:
    std::vector<float> factors_;
};

std::unique_ptr<CalibrationItem> loadDarkNoise(
    const std::filesystem::path& file,
    std::string& error)
{
    std::ifstream input(file, std::ios::binary);
    if (!input) {
        error = "Unable to open DarkNoise calibration file";
        return nullptr;
    }
    const auto config = nlohmann::json::parse(input, nullptr, false, true);
    const auto ratio = config.find("DarkNoiseRatio");
    if (!config.is_object() || ratio == config.end() || !ratio->is_number()) {
        error = "DarkNoise calibration requires a numeric DarkNoiseRatio";
        return nullptr;
    }
    const double value = ratio->get<double>();
    if (!std::isfinite(value) || std::abs(value) > (std::numeric_limits<float>::max)()) {
        error = "DarkNoiseRatio is outside the finite float range";
        return nullptr;
    }
    return std::make_unique<DarkNoiseCalibration>(static_cast<float>(value));
}

std::unique_ptr<CalibrationItem> loadDefectPoints(
    CalibrationType type,
    const std::filesystem::path& file,
    std::string& error)
{
    BinaryFile stream;
    std::uint64_t length = 0;
    if (!openBinary(file, stream, length, error)) {
        return nullptr;
    }
    if (length < sizeof(std::uint32_t)) {
        error = "Defect-point file is too short";
        return nullptr;
    }

    std::uint32_t count = 0;
    if (!readPod(stream, count, error)) {
        return nullptr;
    }
    std::uint64_t pointBytes = 0;
    std::uint64_t requiredLength = 0;
    if (!checkedMultiply<std::uint64_t>(count, sizeof(std::uint32_t) * 2, pointBytes)
        || !checkedAdd(sizeof(std::uint32_t), pointBytes, requiredLength)
        || requiredLength > length) {
        error = "Defect-point count exceeds the calibration file length";
        return nullptr;
    }

    std::vector<DefectPoint> points;
    points.reserve(count);
    for (std::uint32_t index = 0; index < count; ++index) {
        DefectPoint point;
        if (!readPod(stream, point.row, error) || !readPod(stream, point.column, error)) {
            return nullptr;
        }
        points.push_back(point);
    }
    // The file loader historically tolerated trailing bytes; retain that V0
    // compatibility rather than requiring exact length equality.
    return std::make_unique<DefectPointCalibration>(type, std::move(points));
}

bool offsetsFitByte(std::span<const std::uint16_t> values)
{
    std::size_t index = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    const auto highBytes = _mm_set1_epi16(-256);
    const auto zero = _mm_setzero_si128();
    for (; values.size() - index >= 32; index += 32) {
        const auto* samples = values.data() + index;
        const auto first = _mm_or_si128(
            _mm_loadu_si128(reinterpret_cast<const __m128i*>(samples)),
            _mm_loadu_si128(reinterpret_cast<const __m128i*>(samples + 8)));
        const auto second = _mm_or_si128(
            _mm_loadu_si128(reinterpret_cast<const __m128i*>(samples + 16)),
            _mm_loadu_si128(reinterpret_cast<const __m128i*>(samples + 24)));
        // Values above 255 have at least one bit set in their high byte.
        const auto high = _mm_and_si128(_mm_or_si128(first, second), highBytes);
        if (_mm_movemask_epi8(_mm_cmpeq_epi8(high, zero)) != 0xFFFF) return false;
    }
#endif
    return std::all_of(values.begin() + index, values.end(), [](auto value) { return value <= UINT8_MAX; });
}

void packByteOffsets(std::span<const std::uint16_t> values, std::uint8_t* destination)
{
    std::size_t index = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    for (; values.size() - index >= 16; index += 16) {
        const auto* offsets = values.data() + index;
        const auto low = _mm_loadu_si128(reinterpret_cast<const __m128i*>(offsets));
        const auto high = _mm_loadu_si128(reinterpret_cast<const __m128i*>(offsets + 8));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(destination + index), _mm_packus_epi16(low, high));
    }
#endif
    std::transform(values.begin() + index, values.end(), destination + index, [](auto value) {
        return static_cast<std::uint8_t>(value);
    });
}

std::unique_ptr<CalibrationItem> makeDenseDsnu(const MapHeader& header, std::vector<std::uint16_t> values)
{
    // Small dark offsets need only one byte in the shared cache and in the per-frame memory stream.
    if (offsetsFitByte(values)) {
        std::vector<std::uint8_t> compact(values.size());
        packByteOffsets(values, compact.data());
        return std::make_unique<MapCalibration<std::uint8_t, DsnuOperation>>(
            CalibrationType::Dsnu, header, std::move(compact));
    }
    return std::make_unique<MapCalibration<std::uint16_t, DsnuOperation>>(
        CalibrationType::Dsnu, header, std::move(values));
}

std::unique_ptr<CalibrationItem> makeDsnu(const MapHeader& header, std::vector<std::uint16_t> values)
{
    if (header.version == 1 && header.sourceBitsPerChannel == 16 && header.channels == 3) {
        std::unique_ptr<SparseDsnu> sparse;
        try {
            sparse = SparseDsnu::create(values);
        }
        catch (const std::bad_alloc&) {
            // The original dense map is still available.
        }
        if (sparse) {
            return std::make_unique<MapCalibration<std::uint16_t, DsnuOperation>>(
                CalibrationType::Dsnu, header, std::vector<std::uint16_t>{}, std::move(sparse));
        }
    }
    return makeDenseDsnu(header, std::move(values));
}

std::unique_ptr<CalibrationItem> loadDsnu(
    const std::filesystem::path& file,
    std::string& error)
{
    MapHeader header;
    std::vector<std::uint16_t> values;
    if (!loadMap(file, header, values, error)) return nullptr;
    return makeDsnu(header, std::move(values));
}

std::unique_ptr<CalibrationItem> loadUniformity(
    const std::filesystem::path& file,
    std::string& error)
{
    MapHeader header;
    std::vector<float> values;
    if (!loadMap(file, header, values, error)) {
        return nullptr;
    }
    return std::make_unique<MapCalibration<float, UniformityOperation>>(
        CalibrationType::Uniformity, header, std::move(values));
}

class MapSourceHash {
public:
    bool begin(const MapFileLayout& layout, std::string& error)
    {
        BCRYPT_ALG_HANDLE provider = nullptr;
        if (BCryptOpenAlgorithmProvider(&provider, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) {
            error = "Unable to open calibration SHA-256 provider";
            return false;
        }
        algorithm_.reset(provider);
        BCRYPT_HASH_HANDLE hash = nullptr;
        if (BCryptCreateHash(provider, &hash, nullptr, 0, nullptr, 0, 0) != 0) {
            error = "Unable to initialize calibration SHA-256";
            return false;
        }
        hash_.reset(hash);
        if (!feed(layout.originalPrefix.data(), static_cast<ULONG>(layout.dataOffset))) {
            error = "Unable to hash calibration file header";
            return false;
        }
        return true;
    }

    bool update(const void* bytes, ULONG count, std::string& error)
    {
        if (feed(bytes, count)) return true;
        error = "Unable to hash calibration file payload";
        return false;
    }

    bool finish(CalibrationFileDigest& digest, std::string& error)
    {
        if (BCryptFinishHash(hash_.get(), digest.data(), static_cast<ULONG>(digest.size()), 0) == 0)
            return true;
        error = "Unable to finish calibration SHA-256";
        return false;
    }

private:
    bool feed(const void* bytes, ULONG count) const
    {
        auto* data = const_cast<std::uint8_t*>(static_cast<const std::uint8_t*>(bytes));
        return BCryptHashData(hash_.get(), data, count, 0) == 0;
    }

    std::unique_ptr<void, decltype([](void* handle) { BCryptCloseAlgorithmProvider(handle, 0); })> algorithm_;
    std::unique_ptr<void, decltype([](void* handle) { BCryptDestroyHash(handle); })> hash_;
};

bool hashMapSource(
    const MapFileLayout& layout,
    const void* values,
    CalibrationFileDigest& digest,
    std::string& error)
{
    MapSourceHash hash;
    if (!hash.begin(layout, error)) return false;
    constexpr std::uint64_t chunkBytes = 32 * 1024 * 1024;
    const auto* bytes = static_cast<const std::uint8_t*>(values);
    for (std::uint64_t remaining = layout.byteCount; remaining != 0;) {
        const auto count = static_cast<ULONG>((std::min)(remaining, chunkBytes));
        if (!hash.update(bytes, count, error)) return false;
        bytes += count;
        remaining -= count;
    }
    return hash.finish(digest, error);
}

class OpenedMapSource final : public VerifiedMapSource {
public:
    OpenedMapSource(CalibrationType type, BinaryFile stream, MapFileLayout layout)
        : type_(type), stream_(std::move(stream)), layout_(layout)
    {
    }

    MapSourceMatch compare(const CalibrationItem& item, std::string& error) override
    {
        error.clear();
        try {
            if (type_ == CalibrationType::Dsnu) {
                if (const auto* compact = dynamic_cast<const MapCalibration<std::uint8_t, DsnuOperation>*>(&item)) {
                    return comparePayload<std::uint16_t>(*compact, error);
                }
                if (const auto* wide = dynamic_cast<const MapCalibration<std::uint16_t, DsnuOperation>*>(&item)) {
                    return comparePayload<std::uint16_t>(*wide, error);
                }
            }
            else if (const auto* uniformity = dynamic_cast<const MapCalibration<float, UniformityOperation>*>(&item)) {
                return comparePayload<float>(*uniformity, error);
            }
            return MapSourceMatch::Different;
        }
        catch (const std::bad_alloc&) {
            error = "Not enough memory to compare calibration data";
        }
        catch (const std::exception& exception) {
            error = "Unable to compare calibration file: " + std::string(exception.what());
        }
        return MapSourceMatch::Error;
    }

    std::unique_ptr<CalibrationItem> load(CalibrationFileDigest& digest, std::string& error) override
    {
        error.clear();
        try {
            if (type_ == CalibrationType::Dsnu) {
                if (layout_.header.version == 1 && layout_.header.sourceBitsPerChannel == 16
                    && layout_.header.channels == 3) {
                    try {
                        if (auto item = tryLoadSparseDsnu(digest, error)) return item;
                    }
                    catch (const std::bad_alloc&) {
                        // The dense loader can still use the original representation.
                    }
                    if (!error.empty()) return nullptr;
                }
                std::vector<std::uint16_t> values;
                CalibrationFileDigest current{};
                if (!loadAndHash(values, current, error)) return nullptr;
                auto item = makeDsnu(layout_.header, std::move(values));
                digest = current;
                return item;
            }

            if (layout_.header.version == 1 && layout_.header.sourceBitsPerChannel == 16
                && layout_.header.channels == 3) {
                try {
                    if (auto item = tryLoadPackedUniformity(digest, error)) return item;
                }
                catch (const std::bad_alloc&) {
                }
                if (!error.empty()) return nullptr;
            }
            std::vector<float> values;
            CalibrationFileDigest current{};
            if (!loadAndHash(values, current, error)) return nullptr;
            auto item = std::make_unique<MapCalibration<float, UniformityOperation>>(
                CalibrationType::Uniformity, layout_.header, std::move(values));
            digest = current;
            return item;
        }
        catch (const std::bad_alloc&) {
            error = "Not enough memory to load calibration data";
        }
        catch (const std::exception& exception) {
            error = "Unable to load calibration: " + std::string(exception.what());
        }
        return nullptr;
    }

private:
    std::unique_ptr<CalibrationItem> tryLoadPackedUniformity(CalibrationFileDigest& digest, std::string& error)
    {
        if (layout_.byteCount > static_cast<std::uint64_t>((std::numeric_limits<std::ptrdiff_t>::max)())) return nullptr;
        auto packed = PackedUniformity::beginStream(layout_.valueCount,
            [&](std::size_t first, std::span<float> sample) {
                return seekAndRead(stream_, layout_.dataOffset + first * sizeof(float),
                    sample.data(), sample.size_bytes(), error);
            });
        if (!packed) return nullptr;
        if (_fseeki64(stream_.get(), static_cast<std::int64_t>(layout_.dataOffset), SEEK_SET) != 0) {
            error = "Unable to seek in calibration file";
            return nullptr;
        }

        const auto rowSamples = static_cast<std::size_t>(layout_.header.width) * layout_.header.channels;
        std::vector<NonzeroSampleSpan> spans(layout_.header.height, {rowSamples, rowSamples});
        CalibrationFileDigest current{};
        std::optional<bool> streamed;
        constexpr std::uint64_t minimumConcurrentHashBytes = 128ULL * 1024 * 1024;
        if (layout_.byteCount >= minimumConcurrentHashBytes && cv::getNumThreads() >= 4) {
            streamed = packAndHashConcurrently(*packed, spans, rowSamples, current, error);
        }
        if (!streamed.has_value()) {
            streamed = packAndHash(*packed, spans, rowSamples, current, error);
        }
        if (!*streamed) return nullptr;

        auto item = std::make_unique<MapCalibration<float, UniformityOperation>>(
            CalibrationType::Uniformity, layout_.header, std::vector<float>{}, nullptr, std::move(packed), std::move(spans));
        digest = current;
        return item;
    }

    bool readUniformityChunk(float* destination, std::size_t bytes, std::string& error)
    {
        if (std::fread(destination, 1, bytes, stream_.get()) == bytes) return true;
        error = "Calibration file ended before all data was read";
        return false;
    }

    bool checkUniformityEnd(std::string& error)
    {
        const auto end = checkEnd(error);
        if (end == MapSourceMatch::Different) {
            error = "Calibration map length/header does not match V0 or V1 format";
        }
        return end == MapSourceMatch::Equal;
    }

    bool packAndHash(PackedUniformity& packed, std::span<NonzeroSampleSpan> spans,
        std::size_t rowSamples, CalibrationFileDigest& digest, std::string& error)
    {
        constexpr auto capacity = PackedUniformity::streamSamples;
        auto scratch = std::make_unique_for_overwrite<float[]>(capacity);
        MapSourceHash hash;
        if (!hash.begin(layout_, error)) return false;
        for (std::size_t first = 0; first < layout_.valueCount;) {
            const auto count = (std::min)(capacity, layout_.valueCount - first);
            const std::span<const float> block(scratch.get(), count);
            if (!readUniformityChunk(scratch.get(), block.size_bytes(), error)
                || !packed.append(block)) return false;
            extendUniformitySpans(block, first, rowSamples, spans);
            if (!hash.update(block.data(), static_cast<ULONG>(block.size_bytes()), error)) return false;
            first += count;
        }
        return checkUniformityEnd(error) && hash.finish(digest, error);
    }

    // Each published buffer stays immutable until the SHA-256 worker releases it.
    // The caller keeps ownership of the stream and packs the same bytes in order.
    std::optional<bool> packAndHashConcurrently(PackedUniformity& packed, std::span<NonzeroSampleSpan> spans,
        std::size_t rowSamples, CalibrationFileDigest& digest, std::string& error)
    {
        constexpr auto capacity = PackedUniformity::streamSamples;
        std::array<std::unique_ptr<float[]>, 2> buffers;
        // An extra token permits the stop/error wake even when both slots are free.
        std::counting_semaphore<3> ready(0), released(2);
        std::atomic<bool> hashFailed = false;
        std::string hashError;
        std::exception_ptr hashException;
        std::jthread worker;
        try {
            for (auto& buffer : buffers) buffer = std::make_unique_for_overwrite<float[]>(capacity);
            worker = std::jthread([&](std::stop_token stop) {
                const std::stop_callback wakeOnStop(stop, [&] { ready.release(); });
                try {
                    MapSourceHash hash;
                    if (hash.begin(layout_, hashError)) {
                        for (std::size_t first = 0, slot = 0; first < layout_.valueCount; slot ^= 1) {
                            ready.acquire();
                            if (stop.stop_requested()) return;
                            const auto count = (std::min)(capacity, layout_.valueCount - first);
                            const auto bytes = static_cast<ULONG>(count * sizeof(float));
                            if (!hash.update(buffers[slot].get(), bytes, hashError)) break;
                            first += count;
                            released.release();
                        }
                        if (hashError.empty() && hash.finish(digest, hashError)) return;
                    }
                }
                catch (...) {
                    hashException = std::current_exception();
                }
                hashFailed.store(true, std::memory_order_release);
                released.release();
            });
        }
        catch (const std::bad_alloc&) {
            return std::nullopt;
        }
        catch (const std::system_error&) {
            return std::nullopt;
        }

        for (std::size_t first = 0, slot = 0; first < layout_.valueCount; slot ^= 1) {
            released.acquire();
            if (hashFailed.load(std::memory_order_acquire)) break;
            const auto count = (std::min)(capacity, layout_.valueCount - first);
            const std::span<const float> block(buffers[slot].get(), count);
            if (!readUniformityChunk(buffers[slot].get(), block.size_bytes(), error)) return false;
            ready.release();
            if (!packed.append(block)) return false;
            extendUniformitySpans(block, first, rowSamples, spans);
            first += count;
        }

        worker.join();
        if (hashException) std::rethrow_exception(hashException);
        if (!hashError.empty()) {
            error = std::move(hashError);
            return false;
        }
        return checkUniformityEnd(error);
    }

    std::unique_ptr<CalibrationItem> tryLoadSparseDsnu(CalibrationFileDigest& digest, std::string& error)
    {
        if (layout_.byteCount > static_cast<std::uint64_t>((std::numeric_limits<std::ptrdiff_t>::max)())) return nullptr;
        constexpr std::size_t sampleBytes = sizeof(std::uint16_t);
        auto sparse = SparseDsnu::begin(layout_.valueCount, [&](std::size_t index, std::uint16_t& value) {
            return seekAndRead(stream_, layout_.dataOffset + index * sampleBytes, &value, sampleBytes, error);
        });
        if (!sparse) return nullptr;
        if (_fseeki64(stream_.get(), static_cast<std::int64_t>(layout_.dataOffset), SEEK_SET) != 0) {
            error = "Unable to seek in calibration file";
            return nullptr;
        }

        // Build the exceptions and hash the original bytes from one reusable buffer.
        constexpr std::size_t chunkBytes = 4 * 1024 * 1024;
        const auto capacity = (std::min)(layout_.valueCount, chunkBytes / sampleBytes);
        auto scratch = std::make_unique_for_overwrite<std::uint16_t[]>(capacity);
        MapSourceHash hash;
        if (!hash.begin(layout_, error)) return nullptr;
        std::vector<std::uint16_t> dense;
        std::vector<std::uint8_t> compact;
        for (std::size_t first = 0; first < layout_.valueCount;) {
            const auto count = (std::min)(capacity, layout_.valueCount - first);
            const auto bytes = count * sampleBytes;
            auto* chunk = sparse ? scratch.get() : dense.data() + first;
            if (std::fread(chunk, 1, bytes, stream_.get()) != bytes) {
                error = "Calibration file ended before all data was read";
                return nullptr;
            }
            if (sparse && !sparse->append({chunk, count}, first)) {
                // At the last chunk the full range is known, so a byte map can
                // be completed directly without a temporary 16-bit map.
                if (count == layout_.valueCount - first && sparse->prefixFitsByte(first)
                    && offsetsFitByte({chunk, count})) {
                    compact = sparse->expandPrefix<std::uint8_t>(first);
                    packByteOffsets({chunk, count}, compact.data() + first);
                }
                else {
                    dense = sparse->expandPrefix(first);
                    std::memcpy(dense.data() + first, chunk, bytes);
                    chunk = dense.data() + first;
                    scratch.reset();
                }
                sparse.reset();
            }
            if (!hash.update(chunk, static_cast<ULONG>(bytes), error)) return nullptr;
            first += count;
        }
        const auto end = checkEnd(error);
        if (end == MapSourceMatch::Different) {
            error = "Calibration map length/header does not match V0 or V1 format";
        }
        CalibrationFileDigest current{};
        if (end != MapSourceMatch::Equal || !hash.finish(current, error)) return nullptr;

        std::unique_ptr<CalibrationItem> item;
        if (!compact.empty()) {
            item = std::make_unique<MapCalibration<std::uint8_t, DsnuOperation>>(
                CalibrationType::Dsnu, layout_.header, std::move(compact));
        }
        else if (sparse) {
            item = std::make_unique<MapCalibration<std::uint16_t, DsnuOperation>>(
                CalibrationType::Dsnu, layout_.header, std::vector<std::uint16_t>{}, std::move(sparse));
        }
        else {
            item = makeDenseDsnu(layout_.header, std::move(dense));
        }
        digest = current;
        return item;
    }

    MapSourceMatch checkEnd(std::string& error) const
    {
        if (std::fgetc(stream_.get()) != EOF) return MapSourceMatch::Different;
        if (!std::ferror(stream_.get())) return MapSourceMatch::Equal;
        error = "Unable to read the end of calibration file";
        return MapSourceMatch::Error;
    }

    template <typename TValue>
    bool loadAndHash(std::vector<TValue>& values, CalibrationFileDigest& digest, std::string& error)
    {
        if (!loadMap(stream_, layout_, values, error)) return false;
        const auto end = checkEnd(error);
        if (end == MapSourceMatch::Error) return false;
        if (end == MapSourceMatch::Different) {
            error = "Calibration map length/header does not match V0 or V1 format";
            return false;
        }
        return hashMapSource(layout_, values.data(), digest, error);
    }

    template <typename TSource, typename TCorrection, typename TOperation>
    MapSourceMatch comparePayload(const MapCalibration<TCorrection, TOperation>& item, std::string& error)
    {
        // Accepted V0 prefixes consist of the two dimensions. V1 has those
        // dimensions, the fixed element width, channel count and source depth.
        if (item.header_ != layout_.header) return MapSourceMatch::Different;
        const auto* packed = item.packedUniformity_.get();
        const auto* sparseDsnu = item.sparseDsnu_.get();
        const auto count = packed ? packed->size() : (sparseDsnu ? sparseDsnu->size() : item.correction_.size());
        if (count != layout_.valueCount) return MapSourceMatch::Different;
        if (_fseeki64(stream_.get(), static_cast<std::int64_t>(layout_.dataOffset), SEEK_SET) != 0) {
            error = "Unable to seek in calibration file";
            return MapSourceMatch::Error;
        }

        constexpr std::size_t chunkBytes = 4 * 1024 * 1024;
        const auto capacity = (std::min)(count, chunkBytes / sizeof(TSource));
        auto scratch = std::make_unique_for_overwrite<TSource[]>(capacity);
        for (std::size_t first = 0; first < count;) {
            const auto length = (std::min)(capacity, count - first);
            const auto bytes = length * sizeof(TSource);
            const auto* input = scratch.get();
            if (std::fread(scratch.get(), 1, bytes, stream_.get()) != bytes) {
                error = "Calibration file ended before all data was read";
                return MapSourceMatch::Error;
            }
            if constexpr (std::is_same_v<TSource, TCorrection>) {
                bool matches;
                if constexpr (std::is_same_v<TSource, float>) {
                    matches = packed != nullptr
                        ? packed->matches(input, first, length)
                        : std::memcmp(input, item.correction_.data() + first, bytes) == 0;
                }
                else {
                    matches = sparseDsnu != nullptr
                        ? sparseDsnu->matches(input, first, length)
                        : std::memcmp(input, item.correction_.data() + first, bytes) == 0;
                }
                if (!matches) return MapSourceMatch::Different;
            }
            else {
                // Test 16-bit source offsets against widened cached bytes.
                const auto* cached = item.correction_.data() + first;
                std::size_t sample = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
                const auto zero = _mm_setzero_si128();
                for (; length - sample >= 16; sample += 16) {
                    const auto compact = _mm_loadu_si128(reinterpret_cast<const __m128i*>(cached + sample));
                    const auto low = _mm_loadu_si128(reinterpret_cast<const __m128i*>(input + sample));
                    const auto high = _mm_loadu_si128(reinterpret_cast<const __m128i*>(input + sample + 8));
                    const auto lowEqual = _mm_cmpeq_epi16(low, _mm_unpacklo_epi8(compact, zero));
                    const auto highEqual = _mm_cmpeq_epi16(high, _mm_unpackhi_epi8(compact, zero));
                    if (_mm_movemask_epi8(_mm_and_si128(lowEqual, highEqual)) != 0xFFFF)
                        return MapSourceMatch::Different;
                }
#endif
                if (!std::equal(input + sample, input + length, cached + sample)) return MapSourceMatch::Different;
            }
            first += length;
        }
        return checkEnd(error);
    }

    CalibrationType type_;
    BinaryFile stream_;
    MapFileLayout layout_;
};

std::unique_ptr<CalibrationItem> loadLineArity(
    const std::filesystem::path& file,
    std::string& error)
{
    BinaryFile stream;
    std::uint64_t length = 0;
    if (!openBinary(file, stream, length, error)) {
        return nullptr;
    }
    if (length <= 16) {
        error = "LineArity calibration is too short";
        return nullptr;
    }

    std::uint32_t count = 0;
    if (!readPod(stream, count, error)) {
        return nullptr;
    }
    std::uint64_t dataBytes = 0;
    std::uint64_t expectedLength = 0;
    if (!checkedMultiply<std::uint64_t>(count, sizeof(float), dataBytes)
        || !checkedAdd(sizeof(std::uint32_t), dataBytes, expectedLength)
        || expectedLength != length) {
        error = "LineArity file length does not match its element count";
        return nullptr;
    }

    std::vector<float> factors(count);
    if (!seekAndRead(stream, sizeof(std::uint32_t), factors.data(), dataBytes, error)) {
        return nullptr;
    }
    return std::make_unique<LineArityCalibration>(std::move(factors));
}

} // namespace

std::unique_ptr<VerifiedMapSource> openVerifiedMapSource(
    CalibrationType type,
    const std::filesystem::path& file,
    std::string& error)
{
    error.clear();
    if (type != CalibrationType::Dsnu && type != CalibrationType::Uniformity) return nullptr;
    try {
        BinaryFile stream;
        std::uint64_t length = 0;
        MapFileLayout layout;
        const auto elementBytes = type == CalibrationType::Dsnu ? sizeof(std::uint16_t) : sizeof(float);
        if (!openBinary(file, stream, length, error, _SH_DENYWR)
            || !readMapLayout(stream, length, elementBytes, layout, error)) {
            return nullptr;
        }
        return std::make_unique<OpenedMapSource>(type, std::move(stream), layout);
    }
    catch (const std::bad_alloc&) {
        error = "Not enough memory to open calibration data";
    }
    catch (const std::exception& exception) {
        error = "Unable to open calibration file: " + std::string(exception.what());
    }
    return nullptr;
}

std::unique_ptr<CalibrationItem> loadBasicCalibration(
    CalibrationType type,
    const std::filesystem::path& file,
    std::string& error)
{
    error.clear();
    try {
        switch (type) {
        case CalibrationType::DarkNoise:
            return loadDarkNoise(file, error);
        case CalibrationType::DefectWPoint:
        case CalibrationType::DefectBPoint:
        case CalibrationType::DefectPoint:
            return loadDefectPoints(type, file, error);
        case CalibrationType::Dsnu:
            return loadDsnu(file, error);
        case CalibrationType::Uniformity:
            return loadUniformity(file, error);
        case CalibrationType::LineArity:
            return loadLineArity(file, error);
        case CalibrationType::Lut:
            return LutCalibration::load(file, error);
        default:
            return nullptr;
        }
    }
    catch (const std::bad_alloc&) {
        error = "Not enough memory to load calibration data";
    }
    catch (const std::exception& exception) {
        error = "Unable to load calibration: " + std::string(exception.what());
    }
    return nullptr;
}

} // namespace cvcore::calibration
