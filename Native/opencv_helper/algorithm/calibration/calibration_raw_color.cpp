// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "../../../include/opencv_media_export.h"
#include "../poi/poi_batch.h"
#include "../../native_log.h"
#include <opencv2/core.hpp>
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <iterator>
#include <limits>
#include <type_traits>

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <xmmintrin.h>
#endif

#pragma float_control(precise, on)
#pragma fp_contract(off)

#include "calibration_color_eval.h"

namespace {
namespace color = cvcore::calibration::color;

template<class Action> int guard(const char* operation, Action action) noexcept
{
    try { return action() ? M_POI_OK : M_POI_INVALID_ARGUMENT; }
    catch (const std::exception& ex) { cvnative::LogException("raw.color", operation, M_POI_INTERNAL_ERROR, "std::exception", ex.what()); }
    catch (...) { cvnative::LogException("raw.color", operation, M_POI_INTERNAL_ERROR, "unknown"); }
    return M_POI_INTERNAL_ERROR;
}

bool valid(int width, int height, int bpp, const void* raw, std::uint64_t bytes, const MRawColorTransformV1* t)
{
    if (width <= 0 || height <= 0 || (bpp != 8 && bpp != 16) || raw == nullptr || t == nullptr
        || t->structSize < sizeof(*t) || t->reserved != 0 || t->kind < 0 || t->kind > 2
        || (t->kind == 2 ? t->channels != 1 : t->channels != 3)
        || (t->interleavedBgr != 0 && t->interleavedBgr != 1)) return false;
    const auto pixels = static_cast<std::uint64_t>(width) * height;
    const auto stride = static_cast<std::uint64_t>(t->channels) * (bpp / 8);
    if (pixels > (std::numeric_limits<std::size_t>::max)() / stride || bytes < pixels * stride) return false;
    for (double coefficient : t->coefficients) if (!std::isfinite(coefficient)) return false;
    return true;
}

template<class Source> struct Reader {
    const Source* raw;
    const MRawColorTransformV1& transform;
    std::size_t pixels;
};

template<class Action> void transformRows(int width, int height, const Action& action)
{
    cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
        const auto first = static_cast<std::size_t>(range.start) * width;
        const auto last = static_cast<std::size_t>(range.end) * width;
        action(first, last);
    });
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
template<bool Streaming>
__declspec(noinline) void scaleMono16Blocks(const std::uint16_t* input, float* output,
    std::size_t count, double factor)
{
    const auto multiplier = _mm256_set1_pd(factor);
    for (std::size_t i = 0; i < count; i += 8) {
        const auto packed = _mm_loadu_si128(reinterpret_cast<const __m128i*>(input + i));
        const auto samples = _mm256_cvtepu16_epi32(packed);
        const auto low = _mm256_cvtepi32_pd(_mm256_castsi256_si128(samples));
        const auto high = _mm256_cvtepi32_pd(_mm256_extracti128_si256(samples, 1));
        const auto lowValues = _mm256_cvtpd_ps(_mm256_mul_pd(multiplier, low));
        const auto highValues = _mm256_cvtpd_ps(_mm256_mul_pd(multiplier, high));
        const auto values = _mm256_insertf128_ps(_mm256_castps128_ps256(lowValues), highValues, 1);
        if constexpr (Streaming) _mm256_stream_ps(output + i, values);
        else _mm256_storeu_ps(output + i, values);
    }
    if constexpr (Streaming) _mm_sfence();
    _mm256_zeroupper();
}
#endif

template<int Stride, class Source>
void transformScaled(int width, int height, const Source* raw, double factor, float* output)
{
    if constexpr (Stride == 1 && std::is_same_v<Source, std::uint16_t>) {
        if (color::tryScaleMono16(raw, output, static_cast<std::size_t>(width) * height, factor)) return;
    }
    transformRows(width, height, [=](std::size_t first, std::size_t last) {
        for (auto i = first; i < last; ++i) output[i] = color::scale(factor, raw[i * Stride]);
    });
}

bool disjoint(
    const void* first, std::size_t firstBytes, const void* second, std::size_t secondBytes) noexcept
{
    const auto a = reinterpret_cast<std::uintptr_t>(first);
    const auto b = reinterpret_cast<std::uintptr_t>(second);
    if (firstBytes > UINTPTR_MAX - a || secondBytes > UINTPTR_MAX - b) return false;
    return a <= b ? b - a >= firstBytes : a - b >= secondBytes;
}

template<bool Interleaved, bool OneColor, class Source>
void transformColor(int width, int height, const Source* raw, const double* coefficients, int channel, float* output)
{
    const auto pixels = static_cast<std::size_t>(width) * height;
    const auto rgbAt = [=](std::size_t i) -> std::array<double, 3> {
        if constexpr (Interleaved) {
            const Source* bgr = raw + i * 3;
            return { static_cast<double>(bgr[2]), static_cast<double>(bgr[1]), static_cast<double>(bgr[0]) };
        }
        return { static_cast<double>(raw[i]), static_cast<double>(raw[pixels + i]), static_cast<double>(raw[pixels * 2 + i]) };
    };
    const auto firstPlane = [](const double* m, double red, double green, double blue) {
        if constexpr (OneColor) return color::oneColorX(m, red, blue);
        return color::matrixPlane(m, red, green, blue);
    };

#if defined(_M_X64) && !defined(_M_ARM64EC)
    constexpr bool isRgbMatrix = !OneColor;
    constexpr unsigned maskedExceptions = 0x1f80U;
    const auto canUseVectors = [=](const double* factors, std::size_t planeCount) {
        if constexpr (isRgbMatrix) {
            if constexpr (std::is_same_v<Source, std::uint8_t>) {
                if (!color::defaultMatrixControls()) return false;
            }
            constexpr std::size_t minimumPixels = 256;
            const auto factorCount = planeCount * 3;
            return pixels >= minimumPixels
                && disjoint(output, pixels * planeCount * sizeof(float), factors, factorCount * sizeof(double))
                && cv::checkHardwareSupport(CV_CPU_AVX2) && cv::checkHardwareSupport(CV_CPU_SSSE3)
                && std::all_of(factors, factors + factorCount,
                    [](double factor) { return std::abs(factor) <= color::BgrMatrixFactorLimit; });
        }
        return false;
    };
    const auto allowVectorWorker = [] {
        if constexpr (std::is_same_v<Source, std::uint8_t>) return color::defaultMatrixControls();
        else return (_mm_getcsr() & maskedExceptions) == maskedExceptions;
    };
#endif

    if (channel >= 0) {
        const double* m = coefficients + channel * 3;
#if defined(_M_X64) && !defined(_M_ARM64EC)
        const bool useVectors = canUseVectors(m, 1);
        constexpr std::size_t streamingMinimumPixels = 8'000'000;
        const bool preferStreaming = useVectors && pixels >= streamingMinimumPixels
            && reinterpret_cast<std::uintptr_t>(output) % alignof(float) == 0;
#endif
        transformRows(width, height, [=](std::size_t first, std::size_t last) {
            const auto scalar = [&](std::size_t count) {
                for (const auto end = first + count; first < end; ++first) {
                    const auto [red, green, blue] = rgbAt(first);
                    output[first] = firstPlane(m, red, green, blue);
                }
            };
#if defined(_M_X64) && !defined(_M_ARM64EC)
            if constexpr (isRgbMatrix) {
                // Preserve scalar processing order when the caller unmasks FP traps.
                if (useVectors && allowVectorWorker()) {
                    if (preferStreaming) {
                        // Keep partial cache lines out of streaming stores, including
                        // the lines at the edges of each worker's row range.
                        constexpr std::size_t lineBytes = 64;
                        constexpr std::size_t linePixels = lineBytes / sizeof(float);
                        const auto address = reinterpret_cast<std::uintptr_t>(output + first);
                        const auto prefix = (lineBytes - address % lineBytes) % lineBytes / sizeof(float);
                        if (last - first >= prefix + linePixels) {
                            scalar(prefix);
                            const auto pixelsToStream = (last - first) / linePixels * linePixels;
                            if constexpr (Interleaved) {
                                color::matrixBgrBlocks<true, true>(raw + first * 3,
                                    output + first, nullptr, nullptr, pixelsToStream, m);
                            }
                            else {
                                color::matrixPlanarBlocks<true, true>(raw + first,
                                    output + first, nullptr, nullptr, pixelsToStream, m, pixels);
                            }
                            first += pixelsToStream;
                            scalar(last - first);
                            return;
                        }
                    }

                    const auto vectorPixels = (last - first) / 4 * 4;
                    if (vectorPixels != 0) {
                        if constexpr (Interleaved) {
                            color::matrixBgrBlocks<false, true>(raw + first * 3,
                                output + first, nullptr, nullptr, vectorPixels, m);
                        }
                        else {
                            color::matrixPlanarBlocks<false, true>(raw + first,
                                output + first, nullptr, nullptr, vectorPixels, m, pixels);
                        }
                        first += vectorPixels;
                    }
                }
            }
#endif
            scalar(last - first);
        });
        return;
    }

    // Load and convert RGB once for the three planar results. Keep each
    // expression in double precision, in the original operand order.
    float* const outY = output + pixels;
    float* const outZ = outY + pixels;
    const double* m = coefficients;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    const bool useVectors = canUseVectors(m, 3);
    if constexpr (!Interleaved && isRgbMatrix && std::is_same_v<Source, std::uint16_t>) {
        if (useVectors && reinterpret_cast<std::uintptr_t>(output) % alignof(float) == 0
            && color::tryStreamPlanar16Matrix(raw, output, pixels, m)) {
            return;
        }
    }
    if constexpr (Interleaved && isRgbMatrix && std::is_same_v<Source, std::uint8_t>) {
        constexpr std::size_t streamingMinimumPixels = 8'000'000;
        if (useVectors && pixels >= streamingMinimumPixels
            && reinterpret_cast<std::uintptr_t>(output) % alignof(float) == 0
            && color::tryStreamBgr24Matrix(raw, output, pixels, m)) {
            return;
        }
    }
#endif
    transformRows(width, height, [=](std::size_t first, std::size_t last) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
        if constexpr (isRgbMatrix) {
            const auto vectorPixels = (last - first) / 4 * 4;
            // Retain the original processing order when the caller unmasks FP traps.
            if (useVectors && vectorPixels != 0 && allowVectorWorker()) {
                // Replay consumers use these samples immediately, so retain the output in cache.
                if constexpr (Interleaved) {
                    color::matrixBgrBlocks<false>(raw + first * 3,
                        output + first, outY + first, outZ + first, vectorPixels, m);
                }
                else {
                    color::matrixPlanarBlocks<false, false>(raw + first,
                        output + first, outY + first, outZ + first, vectorPixels, m, pixels);
                }
                first += vectorPixels;
            }
        }
#endif
        for (auto i = first; i < last; ++i) {
            const auto [red, green, blue] = rgbAt(i);
            output[i] = firstPlane(m, red, green, blue);
            if constexpr (OneColor) {
                outY[i] = color::scale(m[1], green);
                outZ[i] = color::scale(m[2], blue);
            }
            else {
                outY[i] = firstPlane(m + 3, red, green, blue);
                outZ[i] = firstPlane(m + 6, red, green, blue);
            }
        }
    });
}

template<class Source> bool transformTyped(int width, int height, const void* raw, const MRawColorTransformV1& t, int channel, float* output)
{
    const auto* input = static_cast<const Source*>(raw);
    if (t.kind == 2) {
        transformScaled<1>(width, height, input, t.coefficients[0], output);
    }
    else if (t.kind == 1 && channel > 0) {
        if (t.interleavedBgr) transformScaled<3>(width, height, input + 2 - channel, t.coefficients[channel], output);
        else {
            const auto plane = static_cast<std::size_t>(width) * height * channel;
            transformScaled<1>(width, height, input + plane, t.coefficients[channel], output);
        }
    }
    else if (t.interleavedBgr) {
        if (t.kind == 1) transformColor<true, true>(width, height, input, t.coefficients, channel, output);
        else transformColor<true, false>(width, height, input, t.coefficients, channel, output);
    }
    else {
        if (t.kind == 1) transformColor<false, true>(width, height, input, t.coefficients, channel, output);
        else transformColor<false, false>(width, height, input, t.coefficients, channel, output);
    }
    return true;
}

template<bool Interleaved, class Source>
bool tryTransformMatrixXZ(int width, int height, const Source* raw, const double* m, float* x, float* z)
{
#if defined(_M_X64) && !defined(_M_ARM64EC)
    const auto pixels = static_cast<std::size_t>(width) * height;
    const auto safeFactor = [](double factor) { return std::abs(factor) <= color::BgrMatrixFactorLimit; };
    if (pixels < 256 || !color::defaultMatrixControls()
        || !cv::checkHardwareSupport(CV_CPU_AVX2) || !cv::checkHardwareSupport(CV_CPU_SSSE3)
        || !std::all_of(m, m + 3, safeFactor) || !std::all_of(m + 6, m + 9, safeFactor)) return false;
    constexpr std::size_t lineBytes = 64, linePixels = lineBytes / sizeof(float);
    const auto xAddress = reinterpret_cast<std::uintptr_t>(x);
    const auto zAddress = reinterpret_cast<std::uintptr_t>(z);
    const bool stream = pixels >= 8'000'000 && xAddress % alignof(float) == 0 && xAddress % lineBytes == zAddress % lineBytes;
    std::atomic<bool> incompatibleWorker{false};
    transformRows(width, height, [&](std::size_t first, std::size_t last) {
        if (!color::defaultMatrixControls()) {
            incompatibleWorker.store(true, std::memory_order_relaxed);
            return;
        }
        const auto scalar = [&](std::size_t count) {
            for (const auto end = first + count; first < end; ++first) {
                double red, green, blue;
                if constexpr (Interleaved) {
                    const Source* bgr = raw + first * 3;
                    red = bgr[2]; green = bgr[1]; blue = bgr[0];
                }
                else {
                    red = raw[first]; green = raw[pixels + first]; blue = raw[pixels * 2 + first];
                }
                x[first] = color::matrixPlane(m, red, green, blue);
                z[first] = color::matrixPlane(m + 6, red, green, blue);
            }
        };
        const auto vectors = [&]<bool Streaming>(std::size_t count) {
            if constexpr (Interleaved)
                color::matrixBgrBlocks<Streaming, false, true>(raw + first * 3, x + first, nullptr, z + first, count, m);
            else
                color::matrixPlanarBlocks<Streaming, false, true>(raw + first, x + first, nullptr, z + first, count, m, pixels);
            first += count;
        };
        if (stream) {
            const auto address = reinterpret_cast<std::uintptr_t>(x + first);
            const auto prefix = (lineBytes - address % lineBytes) % lineBytes / sizeof(float);
            if (last - first >= prefix + linePixels) {
                scalar(prefix);
                vectors.template operator()<true>((last - first) / linePixels * linePixels);
                scalar(last - first);
                return;
            }
        }
        const auto count = (last - first) / 4 * 4;
        if (count != 0) vectors.template operator()<false>(count);
        scalar(last - first);
    });
    return !incompatibleWorker.load(std::memory_order_relaxed);
#else
    return false;
#endif
}

template<class Source> bool transformXZTyped(int width, int height, const void* raw, const MRawColorTransformV1& t,
    float* x, float* z)
{
    const auto* input = static_cast<const Source*>(raw);
    if (t.kind == 0) {
        const bool shared = t.interleavedBgr
            ? tryTransformMatrixXZ<true>(width, height, input, t.coefficients, x, z)
            : tryTransformMatrixXZ<false>(width, height, input, t.coefficients, x, z);
        if (shared) return true;
    }
    return transformTyped<Source>(width, height, raw, t, 0, x) && transformTyped<Source>(width, height, raw, t, 2, z);
}

struct Sum {
    std::array<double, 3> values{};
    std::uint64_t count = 0;
    template<class Source> void add(const Reader<Source>& reader, std::size_t i)
    {
        // Load RGB once per pixel. Calling the single-channel accessor three times
        // repeatedly branches on layout/kind and doubles the cost of large POIs.
        const double* m = reader.transform.coefficients;
        if (reader.transform.kind == 2) values[0] += color::scale(m[0], reader.raw[i]);
        else {
            double r, g, b;
            if (reader.transform.interleavedBgr) {
                const Source* p = reader.raw + i * 3;
                r = p[2]; g = p[1]; b = p[0];
            }
            else { r = reader.raw[i]; g = reader.raw[reader.pixels + i]; b = reader.raw[reader.pixels * 2 + i]; }
            if (reader.transform.kind == 1) {
                values[0] += color::oneColorX(m, r, b);
                values[1] += color::scale(m[1], g);
                values[2] += color::scale(m[2], b);
            }
            else {
                values[0] += color::matrixPlane(m, r, g, b);
                values[1] += color::matrixPlane(m + 3, r, g, b);
                values[2] += color::matrixPlane(m + 6, r, g, b);
            }
        }
        ++count;
    }
    bool finish(int channels, const MPoiOptionsV2* options, MPoiResultV1* result) const
    {
        if (count == 0) return false;
        float average[3]{};
        for (int c = 0; c < channels; ++c) average[c] = static_cast<float>(values[c] / count);
        cvcore::poi::RequestV1 point{0, 0, 0, 1, 1};
        return cvcore::poi::calculateBatchV2(1, 1, 32, channels, average, channels, &point, 1,
            reinterpret_cast<const cvcore::poi::OptionsV2*>(options), reinterpret_cast<cvcore::poi::ResultV1*>(result));
    }
};

template<class Sample>
bool rawColorValuesAreFinite(const Sample* samples, std::size_t pixels, const MRawColorTransformV1& transform)
{
    Reader<Sample> reader{samples, transform, pixels};
    for (std::size_t i = 0; i < pixels; ++i) {
        Sum pixel;
        pixel.add(reader, i);
        if (!std::all_of(pixel.values.begin(), pixel.values.end(), [](double v) { return std::isfinite(v); }))
            return false;
    }
    return true;
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
bool canParallelizeRawPoi(
    int width, int height, const void* raw, const MRawColorTransformV1& transform,
    const MPoiRequestV1* requests, std::uint32_t count, const MPoiOptionsV2* options, MPoiResultV1* results)
{
    constexpr std::uint64_t minimumEstimatedArea = 262'144;
    if (transform.kind != 0 || transform.interleavedBgr != 1
        || count > static_cast<std::uint32_t>((std::numeric_limits<int>::max)())
        || cv::getNumThreads() <= 1) return false;

    std::uint64_t area = 0;
    for (std::uint32_t index = 0; index < count && area < minimumEstimatedArea; ++index) {
        const auto& request = requests[index];
        if (request.type == 0) continue;
        // The rectangle scanner includes both ends of each integer half-size.
        const bool rectangle = request.type == 2;
        const auto columns = rectangle ? request.width / 2 * 2 + 1 : request.width;
        const auto rows = rectangle ? request.height / 2 * 2 + 1 : request.width;
        area += static_cast<std::uint64_t>((std::min)(width, columns)) * (std::min)(height, rows);
    }
    if (area < minimumEstimatedArea) return false;

    // The C export does not reject overlap. Retain sequential behavior for such callers.
    const auto resultBytes = static_cast<std::size_t>(count) * sizeof(*results);
    const auto rawBytes = static_cast<std::size_t>(width) * height * 3 * sizeof(std::uint16_t);
    return disjoint(results, resultBytes, raw, rawBytes)
        && disjoint(results, resultBytes, requests, static_cast<std::size_t>(count) * sizeof(*requests))
        && disjoint(results, resultBytes, &transform, sizeof(transform))
        && disjoint(results, resultBytes, options, sizeof(*options));
}
#endif

template<class Source> bool poiTyped(int width, int height, const void* raw, const MRawColorTransformV1& t,
    const MPoiRequestV1* requests, std::uint32_t count, const MPoiOptionsV2* options, MPoiResultV1* results)
{
    Reader<Source> reader{static_cast<const Source*>(raw), t, static_cast<std::size_t>(width) * height};
    const auto calculate = [&](std::uint32_t k) {
        const auto& q = requests[k];
        Sum sum;
        if (q.type == 0) sum.add(reader, static_cast<std::size_t>(q.y) * width + q.x);
        else {
            const double rx = q.width / 2.0;
            // The legacy unfiltered rectangle intentionally uses integer half sizes and +0.5.
            const int firstY = static_cast<int>((std::max)(0.0, q.y - (q.type == 2 ? q.height / 2 : rx) + (q.type == 2 ? 0.5 : 0)));
            const int lastY = static_cast<int>((std::min)(static_cast<double>(height - 1), q.y + (q.type == 2 ? q.height / 2 : rx)));
            const int firstX = static_cast<int>((std::max)(0.0, q.x - (q.type == 2 ? q.width / 2 : rx) + (q.type == 2 ? 0.5 : 0)));
            const int lastX = static_cast<int>((std::min)(static_cast<double>(width - 1), q.x + (q.type == 2 ? q.width / 2 : rx)));
            // With these diameters the legacy double squared distances are exact,
            // including any half-pixel boundary, so integer scanlines select the same pixels.
            constexpr int maxExactCircleDiameter = 1 << 26;
            // One-color transforms are quicker with the existing loop.
            if (q.type == 1 && q.width <= maxExactCircleDiameter && t.kind != 1) {
                cvcore::poi::detail::forEachCircleSpan(q.x, q.y, q.width, {firstY, lastY, firstX, lastX}, false,
                    [&](int row, int first, int last) {
                        const auto rowStart = static_cast<std::size_t>(row) * width;
                        if (t.kind == 2) {
                            const Source* const samples = reader.raw + rowStart + first;
                            const int length = last - first + 1;
                            const double factor = t.coefficients[0];
                            double total = sum.values[0];
                            for (int i = 0; i < length; ++i) {
                                total += color::scale(factor, samples[i]);
                            }
                            sum.values[0] = total;
                            sum.count += length;
                        }
                        else {
                            for (int column = first; column <= last; ++column) {
                                sum.add(reader, rowStart + column);
                            }
                        }
                    });
            }
            else {
                for (int y = firstY; y <= lastY; ++y) for (int x = firstX; x <= lastX; ++x) {
                    const double dx = static_cast<double>(x) - q.x, dy = static_cast<double>(y) - q.y;
                    if (q.type == 2 || dx * dx + dy * dy < rx * rx) sum.add(reader, static_cast<std::size_t>(y) * width + x);
                }
            }
            if (sum.count == 0) sum.add(reader, static_cast<std::size_t>(q.y) * width + q.x);
        }
        return sum.finish(t.channels, options, results + k);
    };
#if defined(_M_X64) && !defined(_M_ARM64EC)
    if constexpr (std::is_same_v<Source, std::uint16_t>) {
        constexpr unsigned exceptionMask = 0x3fU;
        constexpr unsigned controlMask = 0xffc0U;
        constexpr unsigned defaultControls = 0x1f80U;
        constexpr unsigned retrySerial = 0x40U;
        const unsigned callerState = _mm_getcsr();
        if (count >= 12 && (callerState & controlMask) == defaultControls
            && canParallelizeRawPoi(width, height, raw, t, requests, count, options, results)) {
            std::atomic<unsigned> outcome{0};
            cv::parallel_for_(cv::Range(0, static_cast<int>(count)), [&](const cv::Range& range) {
                const unsigned workerState = _mm_getcsr();
                if ((workerState & controlMask) != defaultControls) {
                    outcome.fetch_or(retrySerial, std::memory_order_relaxed);
                    return;
                }

                // Forward the exception flags to the caller without modifying
                // the incoming floating point state of an OpenCV worker.
                _mm_setcsr(workerState & ~exceptionMask);
                unsigned retry = 0;
                try {
                    for (int index = range.start; index < range.end; ++index) {
                        if (!calculate(static_cast<std::uint32_t>(index))) {
                            retry = retrySerial;
                            break;
                        }
                    }
                }
                catch (...) {
                    _mm_setcsr(workerState);
                    throw;
                }
                const unsigned raised = _mm_getcsr() & exceptionMask;
                _mm_setcsr(workerState);
                outcome.fetch_or(raised | retry, std::memory_order_relaxed);
            }, count);
            const unsigned status = outcome.load(std::memory_order_relaxed);
            if ((status & retrySerial) == 0) {
                _mm_setcsr(callerState | status);
                return true;
            }
            // All requests use the same options. Run the original loop on an
            // invalid batch or a worker with a different floating point mode.
            _mm_setcsr(callerState);
        }
    }
#endif
    for (std::uint32_t k = 0; k < count; ++k) {
        if (!calculate(k)) return false;
    }
    return true;
}

template<class Source> bool regionTyped(int width, int height, const void* raw, const MRawColorTransformV1& t,
    const MRawPixelRunV1* runs, std::uint32_t count, const MPoiOptionsV2* options, MPoiResultV1* result)
{
    Reader<Source> reader{static_cast<const Source*>(raw), t, static_cast<std::size_t>(width) * height};
    Sum sum;
#if defined(_M_X64) && !defined(_M_ARM64EC)
    if constexpr (std::is_same_v<Source, std::uint16_t>) {
        constexpr int minimumVectorRun = 64;
        const bool useVectors = count >= 16 && t.kind == 0 && t.interleavedBgr == 1 && color::defaultMatrixControls()
            && cv::checkHardwareSupport(CV_CPU_AVX2) && cv::checkHardwareSupport(CV_CPU_SSSE3)
            && std::all_of(std::begin(t.coefficients), std::end(t.coefficients),
                [](double factor) { return std::abs(factor) <= color::BgrMatrixFactorLimit; });
        if (useVectors) {
            constexpr int blockPixels = 128;
            float xSamples[blockPixels], ySamples[blockPixels], zSamples[blockPixels];
            for (std::uint32_t k = 0; k < count; ++k) {
                const auto rowStart = static_cast<std::size_t>(runs[k].y) * width;
                int column = runs[k].startX;
                const int end = runs[k].endX;
                if (end - column >= minimumVectorRun) {
                    const int vectorEnd = column + (end - column) / 4 * 4;
                    for (; column < vectorEnd;) {
                        const int size = (std::min)(blockPixels, vectorEnd - column);
                        color::matrixBgrBlocks<false>(reader.raw + (rowStart + column) * 3,
                            xSamples, ySamples, zSamples, size, t.coefficients);
                        // Keep the scalar Float32 rounding and Float64 addition order in each plane.
                        double x = sum.values[0], y = sum.values[1], z = sum.values[2];
                        for (int i = 0; i < size; ++i) {
                            x += xSamples[i];
                            y += ySamples[i];
                            z += zSamples[i];
                        }
                        sum.values = {x, y, z};
                        sum.count += size;
                        column += size;
                    }
                }
                for (; column < end; ++column) sum.add(reader, rowStart + column);
            }
            return sum.finish(t.channels, options, result);
        }
    }
#endif
    for (std::uint32_t k = 0; k < count; ++k)
        for (int x = runs[k].startX; x < runs[k].endX; ++x) sum.add(reader, static_cast<std::size_t>(runs[k].y) * width + x);
    return sum.finish(t.channels, options, result);
}
}

bool cvcore::calibration::color::tryScaleMono16(const std::uint16_t* source, float* destination,
    std::size_t pixels, double factor)
{
#if defined(_M_X64) && !defined(_M_ARM64EC)
    constexpr std::size_t lineBytes = 64, linePixels = lineBytes / sizeof(float);
    constexpr std::size_t minimumPixels = 65'536, streamingMinimumPixels = 8'000'000;
    constexpr unsigned controlBits = 0xffc0U, defaultControls = 0x1f80U;
    constexpr double factorLimit = (std::numeric_limits<float>::max)() / 65536.0;
    const auto address = reinterpret_cast<std::uintptr_t>(destination);
    if (pixels < minimumPixels || pixels / 8 > static_cast<std::size_t>((std::numeric_limits<int>::max)())
        || address % alignof(float) != 0
        || reinterpret_cast<std::uintptr_t>(source) % alignof(std::uint16_t) != 0
        || !(std::abs(factor) <= factorLimit) || !cv::checkHardwareSupport(CV_CPU_AVX2)
        // This path changes how pixels are partitioned among workers.
        // Nondefault caller controls keep the original row execution.
        || (_mm_getcsr() & controlBits) != defaultControls) {
        return false;
    }

    const bool streaming = pixels >= streamingMinimumPixels;
    const std::size_t blockPixels = streaming ? linePixels : 8;
    const std::size_t prefix = streaming ? (lineBytes - address % lineBytes) % lineBytes / sizeof(float) : 0;
    const auto blocks = static_cast<int>((pixels - prefix) / blockPixels);
    const auto scalar = [&](std::size_t first, std::size_t count) {
        for (auto i = first; i < first + count; ++i) destination[i] = scale(factor, source[i]);
    };
    scalar(0, prefix);
    cv::parallel_for_(cv::Range(0, blocks), [&](const cv::Range& range) {
        const auto first = prefix + static_cast<std::size_t>(range.start) * blockPixels;
        const auto count = static_cast<std::size_t>(range.size()) * blockPixels;
        if ((_mm_getcsr() & controlBits) != defaultControls) {
            scalar(first, count);
        }
        else if (streaming) {
            scaleMono16Blocks<true>(source + first, destination + first, count, factor);
        }
        else {
            scaleMono16Blocks<false>(source + first, destination + first, count, factor);
        }
    }, 4.0 * cv::getNumThreads());
    const auto tail = prefix + static_cast<std::size_t>(blocks) * blockPixels;
    scalar(tail, pixels - tail);
    return true;
#else
    return false;
#endif
}

bool cvcore::calibration::color::frameValuesAreFinite(const void* raw, std::size_t pixels,
    std::uint32_t bitsPerChannel, const MRawColorTransformV1& transform, const float* cie)
{
    // Each output has at most three scaled terms. Leave headroom for rounding.
    const double maxSample = bitsPerChannel == 8 ? 255.0 : 65535.0;
    const double safeFactor = (std::numeric_limits<float>::max)() / (4.0 * maxSample);
    if (std::all_of(std::begin(transform.coefficients), std::end(transform.coefficients),
            [safeFactor](double factor) { return std::abs(factor) <= safeFactor; })) return true;

    // Large factors can still produce valid results on dark or cancelling pixels.
    if (cie != nullptr) {
        return std::all_of(cie, cie + pixels * transform.channels, [](float value) { return std::isfinite(value); });
    }
    return bitsPerChannel == 8
        ? rawColorValuesAreFinite(static_cast<const std::uint8_t*>(raw), pixels, transform)
        : rawColorValuesAreFinite(static_cast<const std::uint16_t*>(raw), pixels, transform);
}

extern "C" COLORVISIONCORE_API int __cdecl M_TransformRawColorV1(int width, int height, int bpp,
    const void* raw, std::uint64_t rawBytes, const MRawColorTransformV1* t, int channel, float* output, std::uint64_t floats)
{
    return guard(__func__, [&] {
        if (!valid(width, height, bpp, raw, rawBytes, t) || output == nullptr || channel < -1 || channel >= t->channels) return false;
        const std::uint64_t required = static_cast<std::uint64_t>(width) * height * (channel < 0 ? t->channels : 1);
        if (required > (std::numeric_limits<std::size_t>::max)() / sizeof(float) || floats < required) return false;
        const auto a = reinterpret_cast<std::uintptr_t>(raw), b = reinterpret_cast<std::uintptr_t>(output);
        const auto rawLength = static_cast<std::uint64_t>(width) * height * t->channels * (bpp / 8);
        const auto outputLength = required * sizeof(float);
        if (a > UINTPTR_MAX - rawLength || b > UINTPTR_MAX - outputLength || (a < b + outputLength && b < a + rawLength)) return false;
        return bpp == 8 ? transformTyped<std::uint8_t>(width, height, raw, *t, channel, output)
            : transformTyped<std::uint16_t>(width, height, raw, *t, channel, output);
    });
}

extern "C" COLORVISIONCORE_API int __cdecl M_TransformRawColorXZV1(int width, int height, int bpp,
    const void* raw, std::uint64_t rawBytes, const MRawColorTransformV1* t, float* x, float* z, std::uint64_t planeFloats)
{
    return guard(__func__, [&] {
        if (!valid(width, height, bpp, raw, rawBytes, t) || t->channels != 3 || x == nullptr || z == nullptr) return false;
        const auto required = static_cast<std::uint64_t>(width) * height;
        if (required > (std::numeric_limits<std::size_t>::max)() / sizeof(float) || planeFloats < required) return false;
        const auto planeBytes = static_cast<std::size_t>(required) * sizeof(float);
        // valid() already bounds the three-channel RAW byte count to size_t.
        const auto rawLength = static_cast<std::size_t>(required) * 3 * (bpp / 8);
        if (!disjoint(raw, rawLength, x, planeBytes) || !disjoint(raw, rawLength, z, planeBytes)
            || !disjoint(x, planeBytes, z, planeBytes)
            || !disjoint(t, sizeof(*t), x, planeBytes) || !disjoint(t, sizeof(*t), z, planeBytes)) return false;
        return bpp == 8 ? transformXZTyped<std::uint8_t>(width, height, raw, *t, x, z)
            : transformXZTyped<std::uint16_t>(width, height, raw, *t, x, z);
    });
}

extern "C" COLORVISIONCORE_API int __cdecl M_CalculateRawPoiBatchV1(int width, int height, int bpp,
    const void* raw, std::uint64_t rawBytes, const MRawColorTransformV1* t,
    const MPoiRequestV1* requests, std::uint32_t count, const MPoiOptionsV2* options, MPoiResultV1* results)
{
    return guard(__func__, [&] {
        if (!valid(width, height, bpp, raw, rawBytes, t) || requests == nullptr || count == 0 || results == nullptr
            || options == nullptr || options->structSize < sizeof(*options) || options->filterMode != 0) return false;
        for (std::uint32_t k = 0; k < count; ++k) {
            const auto& q = requests[k];
            if (q.type < 0 || q.type > 2 || q.width <= 0 || q.height <= 0 || q.x < 0 || q.x >= width || q.y < 0 || q.y >= height) return false;
        }
        return bpp == 8 ? poiTyped<std::uint8_t>(width, height, raw, *t, requests, count, options, results)
            : poiTyped<std::uint16_t>(width, height, raw, *t, requests, count, options, results);
    });
}

extern "C" COLORVISIONCORE_API int __cdecl M_CalculateRawRegionV1(int width, int height, int bpp,
    const void* raw, std::uint64_t rawBytes, const MRawColorTransformV1* t,
    const MRawPixelRunV1* runs, std::uint32_t count, const MPoiOptionsV2* options, MPoiResultV1* result)
{
    return guard(__func__, [&] {
        if (!valid(width, height, bpp, raw, rawBytes, t) || runs == nullptr || count == 0 || result == nullptr
            || options == nullptr || options->structSize < sizeof(*options) || options->filterMode != 0) return false;
        for (std::uint32_t k = 0; k < count; ++k)
            if (runs[k].y < 0 || runs[k].y >= height || runs[k].startX < 0 || runs[k].endX > width || runs[k].endX <= runs[k].startX) return false;
        return bpp == 8 ? regionTyped<std::uint8_t>(width, height, raw, *t, runs, count, options, result)
            : regionTyped<std::uint16_t>(width, height, raw, *t, runs, count, options, result);
    });
}
