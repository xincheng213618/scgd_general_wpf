#include "../../Native/include/opencv_media_export.h"

#include <Windows.h>
#include <bcrypt.h>

#include <opencv2/calib3d.hpp>
#include <opencv2/core.hpp>
#include <opencv2/imgproc.hpp>
#include <nlohmann/json.hpp>

#include <array>
#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <xmmintrin.h>
#endif
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstring>
#include <cwctype>
#include <exception>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <limits>
#include <memory>
#include <mutex>
#include <sstream>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <type_traits>
#include <utility>
#include <vector>

#pragma comment(lib, "bcrypt.lib")

namespace {

struct ContextDeleter {
    void operator()(void* value) const noexcept
    {
        if (value != nullptr) {
            M_CalibrationDestroy(value);
        }
    }
};

using Context = std::unique_ptr<void, ContextDeleter>;

struct RawImage {
    std::uint32_t width = 0;
    std::uint32_t height = 0;
    std::uint32_t bitsPerChannel = 0;
    std::uint32_t channels = 0;
    std::array<float, 3> exposure{};
    std::vector<std::uint8_t> data;
};

struct CalibrationFile {
    std::int32_t type;
    const char* name;
    std::filesystem::path path;
    const char* expectedHash;
};

struct TemporaryDirectory {
    explicit TemporaryDirectory(std::filesystem::path value)
        : path(std::move(value))
    {
        std::filesystem::create_directories(path);
    }

    ~TemporaryDirectory()
    {
        std::error_code error;
        std::filesystem::remove_all(path, error);
    }

    std::filesystem::path path;
};

std::string nativeError(void* context)
{
    const int required = M_CalibrationGetLastError(context, nullptr, 0);
    if (required <= 1) return {};
    std::vector<char> buffer(static_cast<std::size_t>(required));
    M_CalibrationGetLastError(context, buffer.data(), static_cast<std::uint32_t>(buffer.size()));
    return buffer.data();
}

void requireResult(int result, void* context, const std::string& operation)
{
    if (result == M_CALIBRATION_OK) return;
    throw std::runtime_error(operation + " failed (" + std::to_string(result) + "): " + nativeError(context));
}

Context createContext()
{
    void* value = nullptr;
    requireResult(M_CalibrationCreate(&value), nullptr, "M_CalibrationCreate");
    if (value == nullptr) throw std::runtime_error("M_CalibrationCreate returned a null context");
    return Context(value);
}

template<typename T>
T readValue(std::ifstream& stream)
{
    T value{};
    stream.read(reinterpret_cast<char*>(&value), sizeof(value));
    if (!stream) throw std::runtime_error("Unexpected end of CVRAW header");
    return value;
}

RawImage readCvRaw(const std::filesystem::path& path)
{
    std::ifstream stream(path, std::ios::binary);
    if (!stream) throw std::runtime_error("Unable to open CVRAW: " + path.string());

    std::array<char, 5> magic{};
    stream.read(magic.data(), magic.size());
    if (std::string_view(magic.data(), magic.size()) != "CVCIE") {
        throw std::runtime_error("Invalid CVRAW magic");
    }

    const auto version = readValue<std::uint32_t>(stream);
    const auto fileNameLength = readValue<std::int32_t>(stream);
    if (fileNameLength < 0) throw std::runtime_error("Invalid CVRAW embedded filename length");
    stream.seekg(fileNameLength, std::ios::cur);
    if (version == 3) {
        readValue<std::int32_t>(stream);
    }
    else if (version != 1 && version != 2) {
        throw std::runtime_error("Unsupported CVRAW version");
    }

    readValue<float>(stream); // gain
    const auto channelCount = readValue<std::int32_t>(stream);
    if (channelCount <= 0 || channelCount > 16) throw std::runtime_error("Invalid CVRAW channel count");

    RawImage result;
    result.channels = static_cast<std::uint32_t>(channelCount);
    for (int index = 0; index < channelCount; ++index) {
        const float value = readValue<float>(stream);
        result.exposure[static_cast<std::size_t>((std::min)(index, 2))] = value;
    }
    if (channelCount == 1) {
        result.exposure[1] = result.exposure[0];
        result.exposure[2] = result.exposure[0];
    }
    else if (channelCount == 2) {
        result.exposure[2] = result.exposure[1];
    }

    result.width = readValue<std::uint32_t>(stream);
    result.height = readValue<std::uint32_t>(stream);
    result.bitsPerChannel = readValue<std::uint32_t>(stream);
    const auto byteCount64 = static_cast<std::uint64_t>(result.width) * result.height
        * result.channels * (result.bitsPerChannel / 8);
    if (byteCount64 > (std::numeric_limits<std::size_t>::max)()) {
        throw std::runtime_error("CVRAW is too large for this process");
    }
    const std::uint64_t declaredLength = version == 2
        ? static_cast<std::uint64_t>(readValue<std::int64_t>(stream))
        : readValue<std::uint32_t>(stream);
    if (declaredLength != byteCount64) throw std::runtime_error("CVRAW payload length mismatch");

    result.data.resize(static_cast<std::size_t>(byteCount64));
    stream.read(reinterpret_cast<char*>(result.data.data()), static_cast<std::streamsize>(result.data.size()));
    if (!stream) throw std::runtime_error("Unable to read the complete CVRAW payload");
    return result;
}

std::string sha256(const void* data, std::size_t length)
{
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    DWORD objectLength = 0;
    DWORD hashLength = 0;
    DWORD copied = 0;
    std::vector<std::uint8_t> object;
    std::vector<std::uint8_t> digest;

    auto check = [](NTSTATUS status, const char* operation) {
        if (status < 0) throw std::runtime_error(std::string(operation) + " failed");
    };

    check(BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0), "BCryptOpenAlgorithmProvider");
    try {
        check(BCryptGetProperty(algorithm, BCRYPT_OBJECT_LENGTH,
            reinterpret_cast<PUCHAR>(&objectLength), sizeof(objectLength), &copied, 0), "BCryptGetProperty object");
        check(BCryptGetProperty(algorithm, BCRYPT_HASH_LENGTH,
            reinterpret_cast<PUCHAR>(&hashLength), sizeof(hashLength), &copied, 0), "BCryptGetProperty hash");
        object.resize(objectLength);
        digest.resize(hashLength);
        check(BCryptCreateHash(algorithm, &hash, object.data(), objectLength, nullptr, 0, 0), "BCryptCreateHash");

        auto* bytes = static_cast<const std::uint8_t*>(data);
        while (length != 0) {
            const auto chunk = static_cast<ULONG>((std::min)(length, static_cast<std::size_t>((std::numeric_limits<ULONG>::max)())));
            check(BCryptHashData(hash, const_cast<PUCHAR>(bytes), chunk, 0), "BCryptHashData");
            bytes += chunk;
            length -= chunk;
        }
        check(BCryptFinishHash(hash, digest.data(), hashLength, 0), "BCryptFinishHash");
    }
    catch (...) {
        if (hash != nullptr) BCryptDestroyHash(hash);
        BCryptCloseAlgorithmProvider(algorithm, 0);
        throw;
    }
    BCryptDestroyHash(hash);
    BCryptCloseAlgorithmProvider(algorithm, 0);

    std::ostringstream output;
    output << std::hex << std::uppercase << std::setfill('0');
    for (const auto value : digest) output << std::setw(2) << static_cast<int>(value);
    return output.str();
}

MCalibrationExecutionOptionsV1 optionsFor(const RawImage& raw)
{
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    options.exposureX = raw.exposure[0];
    options.exposureY = raw.exposure[1];
    options.exposureZ = raw.exposure[2];
    return options;
}

void execute(
    void* context,
    const RawImage& raw,
    std::vector<std::uint8_t>& working,
    std::vector<float>* cie = nullptr)
{
    auto options = optionsFor(raw);
    requireResult(M_CalibrationExecute(
        context,
        raw.width,
        raw.height,
        raw.bitsPerChannel,
        raw.channels,
        working.data(),
        working.size(),
        cie == nullptr ? nullptr : cie->data(),
        cie == nullptr ? 0 : cie->size(),
        &options), context, "M_CalibrationExecute");
}

void executeTo(
    void* context,
    const RawImage& raw,
    const std::vector<std::uint8_t>& source,
    std::vector<std::uint8_t>* correctedRaw,
    std::vector<float>* cie)
{
    auto options = optionsFor(raw);
    requireResult(M_CalibrationExecuteToV1(
        context,
        raw.width,
        raw.height,
        raw.bitsPerChannel,
        raw.channels,
        source.data(),
        source.size(),
        correctedRaw == nullptr ? nullptr : correctedRaw->data(),
        correctedRaw == nullptr ? 0 : correctedRaw->size(),
        cie == nullptr ? nullptr : cie->data(),
        cie == nullptr ? 0 : cie->size(),
        &options), context, "M_CalibrationExecuteToV1");
}

void requireHash(const char* stage, const std::string& actual, const char* expected)
{
    std::cout << "calibration_hash," << stage << ',' << actual << std::endl;
    if (actual != expected) {
        throw std::runtime_error(std::string(stage) + " hash mismatch; expected " + expected);
    }
}

void writeText(const std::filesystem::path& path, std::string_view value)
{
    std::ofstream output(path, std::ios::binary);
    output.write(value.data(), static_cast<std::streamsize>(value.size()));
    if (!output) throw std::runtime_error("Unable to write synthetic calibration file");
}

std::vector<std::uint8_t> referenceDistortion(
    const std::vector<std::uint8_t>& sourceBytes,
    int width,
    int height,
    int cameraCenterX,
    int cameraCenterY,
    int bits,
    int channels,
    bool fisheye,
    int roiX,
    int roiY,
    float focalLength = 10.0F)
{
    std::array<float, 9> cameraValues{
        focalLength, 0.0F, static_cast<float>(fisheye ? width / 2 : cameraCenterX - roiX),
        0.0F, focalLength, static_cast<float>(fisheye ? height / 2 : cameraCenterY - roiY),
        0.0F, 0.0F, 1.0F
    };
    std::array<float, 5> distortionValues{ 0.01F, -0.003F, 0.0001F, 0.0002F, 0.0F };
    cv::Mat camera(3, 3, CV_32FC1, cameraValues.data());
    cv::Mat distortion(fisheye ? 4 : 5, 1, CV_32FC1, distortionValues.data());
    const cv::Size size(width, height);
    cv::Mat mapX;
    cv::Mat mapY;
    cv::Mat source(height, width, CV_MAKETYPE(bits == 8 ? CV_8U : CV_16U, channels),
        const_cast<std::uint8_t*>(sourceBytes.data()));
    cv::Mat translated;
    if (fisheye) {
        cv::Mat newCamera;
        cv::fisheye::estimateNewCameraMatrixForUndistortRectify(
            camera, distortion, size, cv::Matx33d::eye(), newCamera, 0.0, size);
        cv::fisheye::initUndistortRectifyMap(
            camera, distortion, cv::Matx33d::eye(), newCamera, size,
            CV_32FC1, mapX, mapY);
        const cv::Matx23f translation(
            1.0F, 0.0F, static_cast<float>(width / 2 - cameraCenterX + roiX),
            0.0F, 1.0F, static_cast<float>(height / 2 - cameraCenterY + roiY));
        cv::warpAffine(source, translated, translation, size, cv::INTER_LINEAR, cv::BORDER_CONSTANT);
    }
    else {
        translated = source;
        const cv::Mat newCamera = cv::getOptimalNewCameraMatrix(camera, distortion, size, 0.0, size);
        cv::initUndistortRectifyMap(camera, distortion, cv::Mat(), newCamera, size, CV_32FC1, mapX, mapY);
    }
    cv::Mat result;
    // Retain legacy quantized interpolation and the materialized fisheye
    // translation. OpenCV 5's floating-map remap uses different precision,
    // so it is no longer an oracle for the fixed-map compatibility contract.
    cv::Mat coordinates;
    cv::Mat interpolation;
    cv::convertMaps(mapX, mapY, coordinates, interpolation, CV_16SC2);
    cv::remap(
        translated, result, coordinates, interpolation,
        cv::INTER_LINEAR, cv::BORDER_CONSTANT);

    std::vector<std::uint8_t> bytes(result.total() * result.elemSize());
    std::memcpy(bytes.data(), result.data, bytes.size());
    return bytes;
}

void verifyColorShiftInterleaved(const std::filesystem::path& directory)
{
    constexpr int width = 13;
    constexpr int height = 7;
    struct ShiftCase {
        std::array<std::pair<int, int>, 3> shifts;
        bool singleOffset;
    };
    const std::array<ShiftCase, 4> variants{{
        {{{{2, -1}, {0, 0}, {-3, -2}}}, false},
        {{{{2, 1}, {2, 1}, {2, 1}}}, false},
        {{{{6, 0}, {0, 0}, {-6, 0}}}, false},
        {{{{-6, -2}, {-6, -2}, {-6, -2}}}, true},
    }};
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    int caseNumber = 0;
    for (const auto& [shifts, singleOffset] : variants) {
        for (bool fill : {false, true}) {
            const auto path = directory / ("color_shift_interleaved_" + std::to_string(caseNumber++) + ".json");
            auto offsets = nlohmann::json::array();
            for (const auto& [x, y] : shifts) offsets.push_back({{"X", x}, {"Y", y}});
            writeText(path, nlohmann::json{{"fillOffset", fill}, {"offset", singleOffset ? offsets[0] : offsets}}.dump());
            Context context = createContext();
            requireResult(M_CalibrationLoadFileW(context.get(), 12, path.c_str()), context.get(), "load interleaved ColorShift");
            for (std::uint32_t bits : {8U, 16U}) {
                const std::size_t bytesPerSample = bits / 8;
                std::vector<std::uint8_t> input(width * height * 3 * bytesPerSample);
                for (std::size_t i = 0; i < input.size(); ++i) input[i] = static_cast<std::uint8_t>(13 + 23 * i);
                const auto before = input;
                std::vector<std::uint8_t> expected(input.size());
                for (int row = 0; row < height; ++row) {
                    for (int column = 0; column < width; ++column) {
                        for (int channel = 0; channel < 3; ++channel) {
                            const auto [dx, dy] = shifts[channel];
                            const int sourceRow = row - dy;
                            int sourceColumn = column - dx;
                            if (fill && (sourceColumn < 0 || sourceColumn >= width)) sourceColumn = column;
                            if (sourceRow >= 0 && sourceRow < height && sourceColumn >= 0 && sourceColumn < width) {
                                const auto sourceSample = (sourceRow * width + sourceColumn) * 3 + channel;
                                const auto outputSample = (row * width + column) * 3 + channel;
                                std::memcpy(expected.data() + outputSample * bytesPerSample,
                                    input.data() + sourceSample * bytesPerSample, bytesPerSample);
                            }
                        }
                    }
                }
                std::vector<std::uint8_t> actual(input.size() + 4, 0xA5);
                requireResult(M_CalibrationExecuteToV1(context.get(), width, height, bits, 3, input.data(), input.size(),
                    actual.data() + 2, input.size(), nullptr, 0, &options), context.get(), "apply interleaved ColorShift");
                if (input != before || !std::equal(expected.begin(), expected.end(), actual.begin() + 2)
                    || actual[0] != 0xA5 || actual[1] != 0xA5
                    || actual[actual.size() - 2] != 0xA5 || actual.back() != 0xA5) {
                    throw std::runtime_error("Interleaved ColorShift changed samples, source, or output guards");
                }

                if (singleOffset) {
                    auto mutableRaw = input;
                    requireResult(M_CalibrationExecute(context.get(), width, height, bits, 3,
                        mutableRaw.data(), mutableRaw.size(), nullptr, 0, &options), context.get(), "apply common ColorShift in place");
                    if (mutableRaw != expected) throw std::runtime_error("Common ColorShift changed in-place samples");
                    continue;
                }

                if (bits == 16) {
                    constexpr std::size_t pixelCount = width * height;
                    std::vector<std::uint8_t> planar(input.size());
                    for (std::size_t pixel = 0; pixel < pixelCount; ++pixel) {
                        for (std::size_t channel = 0; channel < 3; ++channel) {
                            const auto planarSample = (2 - channel) * pixelCount + pixel;
                            const auto interleavedSample = pixel * 3 + channel;
                            std::memcpy(planar.data() + planarSample * bytesPerSample,
                                input.data() + interleavedSample * bytesPerSample, bytesPerSample);
                        }
                    }
                    const auto planarBefore = planar;
                    auto planarOptions = options;
                    planarOptions.interleavedBgr = 0;
                    requireResult(M_CalibrationExecuteToV1(context.get(), width, height, bits, 3, planar.data(), planar.size(),
                        actual.data() + 2, input.size(), nullptr, 0, &planarOptions), context.get(), "apply planar ColorShift");
                    if (planar != planarBefore || !std::equal(expected.begin(), expected.end(), actual.begin() + 2)) {
                        throw std::runtime_error("Planar ColorShift changed source or output samples");
                    }

                    // Reuse the old planar input as caller-owned memory. An
                    // odd output address prevents the typed channel gather.
                    std::fill(planar.begin(), planar.end(), 0x5A);
                    std::fill(actual.begin(), actual.end(), 0xA5);
                    requireResult(M_CalibrationExecuteToV1(context.get(), width, height, bits, 3, input.data(), input.size(),
                        actual.data() + 1, input.size(), nullptr, 0, &options), context.get(), "apply BGR ColorShift after planar");
                    if (!std::all_of(planar.begin(), planar.end(), [](std::uint8_t value) { return value == 0x5A; })
                        || input != before || !std::equal(expected.begin(), expected.end(), actual.begin() + 1)
                        || actual.front() != 0xA5 || actual[actual.size() - 3] != 0xA5
                        || actual[actual.size() - 2] != 0xA5 || actual.back() != 0xA5) {
                        throw std::runtime_error("BGR ColorShift reused a previous planar input");
                    }
                }
            }
        }
    }

    const auto invalidFill = directory / "color_shift_invalid_fill.json";
    writeText(invalidFill, R"({"fillOffset":true,"offset":[{"X":7,"Y":0},{"X":0,"Y":0},{"X":0,"Y":0}]})");
    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), 12, invalidFill.c_str()), context.get(), "load invalid-fill ColorShift");
    std::array<std::uint8_t, width * height * 3> input{};
    std::array<std::uint8_t, width * height * 3> output{};
    if (M_CalibrationExecuteToV1(context.get(), width, height, 8, 3, input.data(), input.size(),
        output.data(), output.size(), nullptr, 0, &options) != M_CALIBRATION_EXECUTE_FAILED) {
        throw std::runtime_error("ColorShift accepted an invalid filled strip");
    }
}

template<typename T>
void writeBinaryValue(std::ofstream& output, const T& value)
{
    output.write(reinterpret_cast<const char*>(&value), sizeof(value));
}

template<typename T>
void writeMap(
    const std::filesystem::path& path,
    std::uint32_t dataBits,
    std::uint32_t typeBits,
    const std::vector<T>& values,
    std::uint32_t channels = 1,
    std::uint32_t width = 4,
    std::uint32_t height = 4)
{
    std::ofstream output(path, std::ios::binary);
    writeBinaryValue(output, height);
    writeBinaryValue(output, width);
    writeBinaryValue(output, dataBits);
    writeBinaryValue(output, channels);
    writeBinaryValue(output, typeBits);
    output.write(reinterpret_cast<const char*>(values.data()),
        static_cast<std::streamsize>(values.size() * sizeof(T)));
    if (!output) throw std::runtime_error("Unable to write synthetic map calibration");
}

void verifyLargeDistortion(const std::filesystem::path& directory)
{
    constexpr int width = 2503;
    constexpr int height = 2001;
    constexpr int centerX = 1251;
    constexpr int centerY = 1000;
    constexpr float focalLength = 1400.0F;
    const auto path = directory / "large_distortion.json";
    writeText(path, R"({"alpha":0,"cameraMatrix":[1400,0,1251,0,1400,1000,0,0,1],"distCoeffs":[0.01,-0.003,0.0001,0.0002,0],"w":2503,"h":2001,"useFisheye":false})");
    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), 11, path.c_str()), context.get(), "load large distortion");

    std::vector<std::uint8_t> source(static_cast<std::size_t>(width) * height * 6);
    std::uint32_t generator = 42;
    for (std::size_t i = 0; i < source.size(); i += sizeof(std::uint16_t)) {
        generator = 1664525U * generator + 1013904223U;
        const auto value = i % 26 == 0 ? std::uint16_t{0}
            : i % 34 == 0 ? std::uint16_t{65535} : static_cast<std::uint16_t>(generator >> 16);
        std::memcpy(source.data() + i, &value, sizeof(value));
    }
    const auto expected = referenceDistortion(source, width, height, centerX, centerY, 16, 3,
        false, 0, 0, focalLength);
    auto actual = source;

    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    requireResult(M_CalibrationExecuteToV1(context.get(), width, height, 16, 3,
        source.data(), source.size(), actual.data(), actual.size(), nullptr, 0, &options),
        context.get(), "execute large distortion");
    if (actual != expected) throw std::runtime_error("Large 16-bit distortion changed fixed-map interpolation");

#if defined(_M_X64) && !defined(_M_ARM64EC)
    if (cv::getNumThreads() >= 4 && cv::checkHardwareSupport(CV_CPU_AVX2) && cv::getVersionString() == "5.0.0") {
        std::uint64_t retainedBytes = 0;
        requireResult(M_CalibrationGetItemEstimatedBytesV1(context.get(), 0, &retainedBytes),
            context.get(), "measure large pinhole map");
        if (retainedBytes >= static_cast<std::uint64_t>(width) * height * 3)
            throw std::runtime_error("Large pinhole map did not retain its regular coordinate runs");
    }
#endif
    for (const auto& [bits, channels] : std::array{std::pair{8, 1}, std::pair{8, 3}, std::pair{16, 1}}) {
        const auto byteCount = static_cast<std::size_t>(width) * height * channels * (bits / 8);
        const std::vector<std::uint8_t> input(source.begin(), source.begin() + byteCount);
        const auto reference = referenceDistortion(input, width, height, centerX, centerY, bits, channels,
            false, 0, 0, focalLength);
        std::vector<std::uint8_t> output(byteCount);
        requireResult(M_CalibrationExecuteToV1(context.get(), width, height, bits, channels,
            input.data(), input.size(), output.data(), output.size(), nullptr, 0, &options),
            context.get(), "execute large pinhole format");
        if (output != reference) throw std::runtime_error("Large pinhole format changed fixed-map interpolation");
    }
    std::cout << "calibration_pinhole_run_exact_layouts,4" << std::endl;

    const auto dsnu = directory / "large_distortion_dsnu.dat";
    const auto uniformity = directory / "large_distortion_uniformity.dat";
    const std::size_t samples = source.size() / sizeof(std::uint16_t);
    writeMap(dsnu, 16, 16, std::vector<std::uint16_t>(samples, 0), 3, width, height);
    writeMap(uniformity, 32, 16, std::vector<float>(samples, 1.0F), 3, width, height);
    requireResult(M_CalibrationClear(context.get()), context.get(), "clear large distortion");
    requireResult(M_CalibrationLoadFileW(context.get(), 4, dsnu.c_str()), context.get(), "load large distortion DSNU");
    requireResult(M_CalibrationLoadFileW(context.get(), 5, uniformity.c_str()), context.get(), "load large distortion Uniformity");
    requireResult(M_CalibrationLoadFileW(context.get(), 11, path.c_str()), context.get(), "load large seeded distortion");

    options.roiWidth = width;
    options.roiHeight = height;
    for (int flip : {0, 1, -1}) {
        auto mirrored = expected;
        cv::Mat reference(height, width, CV_16UC3, mirrored.data());
        cv::flip(reference, reference, flip);
        actual = source;
        requireResult(M_CalibrationExecuteRawWithFlipV1(context.get(), width, height, 16, 3,
            actual.data(), actual.size(), &options, flip), context.get(), "execute large seeded distortion mirror");
        if (actual != mirrored) throw std::runtime_error("Large distortion mirror changed fixed-map pixels");
    }
}

void verifyLargeFisheyeMap(const std::filesystem::path& directory)
{
    constexpr int width = 2503, height = 2001;
    constexpr int centerX = 1251, centerY = 1000;
    constexpr float focalLength = 1400.0F;
    const auto path = directory / "large_fisheye.json";
    writeText(path, R"({"alpha":0,"cameraMatrix":[1400,0,1251,0,1400,1000,0,0,1],"distCoeffs":[0.01,-0.003,0.0001,0.0002,0],"w":2503,"h":2001,"useFisheye":true})");
    const Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), 11, path.c_str()), context.get(), "load large fisheye");
#if defined(_M_X64)
    if (cv::checkHardwareSupport(CV_CPU_AVX2)) {
        std::uint64_t retainedBytes = 0;
        requireResult(M_CalibrationGetItemEstimatedBytesV1(context.get(), 0, &retainedBytes),
            context.get(), "measure large fisheye map");
        if (retainedBytes >= static_cast<std::uint64_t>(width) * height * sizeof(std::uint32_t))
            throw std::runtime_error("Large fisheye retained a wide map for narrow coordinates");
    }
#endif
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;

    // Reuse one full-frame map for both the direct BGR48 and Mono16 remap paths.
    for (int channels : {3, 1}) {
        std::vector<std::uint8_t> source(static_cast<std::size_t>(width) * height * channels * sizeof(std::uint16_t));
        std::uint32_t generator = 1837;
        for (std::size_t offset = 0; offset < source.size(); offset += sizeof(std::uint16_t)) {
            generator = 1664525U * generator + 1013904223U;
            const auto sample = static_cast<std::uint16_t>(generator >> 16);
            std::memcpy(source.data() + offset, &sample, sizeof(sample));
        }
        auto expected = referenceDistortion(source, width, height, centerX, centerY, 16, channels,
            true, 0, 0, focalLength);
        std::vector<std::uint8_t> actual(source.size());
        requireResult(M_CalibrationExecuteToV1(context.get(), width, height, 16, channels,
            source.data(), source.size(), actual.data(), actual.size(), nullptr, 0, &options),
            context.get(), "execute large fisheye");
        if (actual != expected) throw std::runtime_error("Large fisheye map changed fixed-point interpolation");
        if (channels == 3) {
            actual = source;
            requireResult(M_CalibrationExecuteRawWithFlipV1(context.get(), width, height, 16, channels,
                actual.data(), actual.size(), &options, -1), context.get(), "execute mirrored large fisheye");
            cv::Mat mirror(height, width, CV_16UC3, expected.data());
            cv::flip(mirror, mirror, -1);
            if (actual != expected) throw std::runtime_error("Large fisheye changed mirrored pixels or the odd centre");
        }
    }
}

template<typename Worker>
void runTwoWorkersConcurrently(Worker worker);

void verifyDistortionOpticalEdgesAtTrueRoi(const std::filesystem::path& directory)
{
    constexpr std::uint32_t sensorWidth = 2505, sensorHeight = 2003;
    constexpr std::uint32_t cropWidth = 2503, cropHeight = 2001, channels = 3;
    constexpr std::size_t rowSamples = sensorWidth * channels;
    constexpr std::size_t samples = rowSamples * sensorHeight;
    constexpr std::size_t leftZeroSamples = 301 * channels + 1;
    constexpr std::size_t rightZeroSamples = 350 * channels + 2;
    constexpr std::uint32_t emptyRow = 1004;
    const auto dsnu = directory / "optical_edge_dsnu.dat";
    const auto uniformity = directory / "optical_edge_uniformity.dat";
    const auto shiftedUniformity = directory / "optical_edge_shifted_uniformity.dat";
    const auto distortion = directory / "optical_edge_fisheye.json";
    writeMap(dsnu, 16, 16, std::vector<std::uint16_t>(samples, 7), channels, sensorWidth, sensorHeight);

    std::vector<float> gains(samples, 1.0F);
    for (std::uint32_t row = 0; row < sensorHeight; ++row) {
        auto first = gains.begin() + row * rowSamples;
        // Leave nonzero channels in the first and last active pixels.
        std::fill_n(first, leftZeroSamples, 0.0F);
        std::fill_n(first + rowSamples - rightZeroSamples, rightZeroSamples, 0.0F);
        if (row == emptyRow) std::fill_n(first, rowSamples, 0.0F);
    }
    writeMap(uniformity, 32, 16, gains, channels, sensorWidth, sensorHeight);
    // Move both edges without changing any row's active sample count.
    constexpr std::size_t shift = 220 * channels;
    for (std::uint32_t row = 0; row < sensorHeight; ++row) {
        if (row == emptyRow) continue;
        auto first = gains.begin() + row * rowSamples;
        std::fill_n(first + leftZeroSamples - shift, shift, 1.0F);
        std::fill_n(first + rowSamples - rightZeroSamples - shift, shift, 0.0F);
    }
    writeMap(shiftedUniformity, 32, 16, gains, channels, sensorWidth, sensorHeight);
    writeText(distortion, R"({"alpha":0,"cameraMatrix":[1400,0,1257,0,1400,1006,0,0,1],"distCoeffs":[0.17,0.04,-0.02,0.02,0],"w":2505,"h":2003,"useFisheye":true})");

    const auto load = [](void* context, int type, const std::filesystem::path& path) {
        requireResult(M_CalibrationLoadFileW(context, type, path.c_str()), context, "load optical-edge calibration");
    };
    const auto loadChain = [&](const std::filesystem::path& gainFile) {
        Context context = createContext();
        load(context.get(), 4, dsnu);
        load(context.get(), 5, gainFile);
        load(context.get(), 11, distortion);
        return context;
    };
    const Context combined = loadChain(uniformity);
    std::array<Context, 3> individual{createContext(), createContext(), createContext()};
    const std::array paths{dsnu, uniformity, distortion};
    const std::array types{4, 5, 11};
    for (std::size_t index = 0; index < types.size(); ++index) {
        load(individual[index].get(), types[index], paths[index]);
    }
    for (bool crop : {true, false}) {
        const auto width = crop ? cropWidth : sensorWidth;
        const auto height = crop ? cropHeight : sensorHeight;
        MCalibrationExecutionOptionsV1 options{};
        options.structSize = sizeof(options);
        options.interleavedBgr = 1;
        options.roiX = options.roiY = crop ? 1 : 0;
        options.roiWidth = width;
        options.roiHeight = height;
        std::vector<std::uint16_t> pixels(static_cast<std::size_t>(width) * height * channels);
        const auto resetPixels = [&] {
            for (std::size_t index = 0; index < pixels.size(); ++index) {
                pixels[index] = static_cast<std::uint16_t>(100 + index % 4093);
            }
        };
        resetPixels();
        auto expected = pixels;
        const auto execute = [&](void* context, std::vector<std::uint16_t>& raw) {
            requireResult(M_CalibrationExecute(context, width, height, 16, channels,
                reinterpret_cast<std::uint8_t*>(raw.data()), raw.size() * sizeof(raw.front()),
                nullptr, 0, &options), context, "execute optical-edge geometry");
        };
        const auto compare = [&](const Context& context, const auto& reference, const char* error) {
            resetPixels();
            execute(context.get(), pixels);
            if (pixels != reference) throw std::runtime_error(error);
        };
        for (const auto& context : individual) execute(context.get(), expected);
        compare(combined, expected, "Optical zero edges changed cropped or full fixed-map pixels");
        if (crop) {
            // This call warmed the cropped fisheye maps. Subsequent mirrors
            // can use the fixed-map kernel over a strided source view.
            const cv::Mat corrected(height, width, CV_16UC3, expected.data());
            cv::Mat mirrored;
            const auto rawBytes = pixels.size() * sizeof(pixels.front());
            for (int flip : {0, 1, -1}) {
                resetPixels();
                cv::flip(corrected, mirrored, flip);
                requireResult(M_CalibrationExecuteRawWithFlipV1(combined.get(), width, height, 16, channels,
                    reinterpret_cast<std::uint8_t*>(pixels.data()), rawBytes, &options, flip),
                    combined.get(), "execute mirrored cropped fisheye calibration");
                if (std::memcmp(pixels.data(), mirrored.data, rawBytes) != 0)
                    throw std::runtime_error("Mirrored cropped fisheye calibration differs from separately mirrored pixels");
            }
            continue;
        }

        const std::array<Context, 2> fullContexts{loadChain(uniformity), loadChain(uniformity)};
        resetPixels();
        runTwoWorkersConcurrently([&](std::size_t index) {
            auto corrected = pixels;
            execute(fullContexts[index].get(), corrected);
            if (corrected != expected)
                throw std::runtime_error("Concurrent full-frame Distortion contexts produced different optical edge pixels");
        });

        options.roiWidth = options.roiHeight = 0;
        const Context inherited = loadChain(uniformity);
        compare(inherited, expected, "Explicit and implicit full-frame optical edges differ across contexts");

        const Context shiftedGain = createContext();
        load(shiftedGain.get(), 5, shiftedUniformity);
        resetPixels();
        auto shiftedExpected = pixels;
        execute(individual[0].get(), shiftedExpected);
        execute(shiftedGain.get(), shiftedExpected);
        execute(individual[2].get(), shiftedExpected);
        const auto newlyActive = std::mismatch(expected.begin(), expected.end(), shiftedExpected.begin(),
            [](std::uint16_t original, std::uint16_t shifted) { return original != 0 || shifted == 0; });
        if (newlyActive.first == expected.end())
            throw std::runtime_error("Shifted optical-edge fixture did not expose a previously zero output pixel");
        const Context shifted = loadChain(shiftedUniformity);
        compare(shifted, shiftedExpected, "A different Uniformity edge span reused the wrong Distortion plan");
        compare(inherited, expected, "A different Uniformity edge span changed the original Distortion output");
    }
}

void runOne(
    std::int32_t type,
    const std::filesystem::path& file,
    std::uint32_t width,
    std::uint32_t height,
    std::uint32_t bitsPerChannel,
    std::uint32_t channels,
    std::vector<std::uint8_t>& raw,
    std::vector<float>* cie = nullptr,
    bool interleavedBgr = true)
{
    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), type, file.c_str()), context.get(), "load synthetic calibration");
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = interleavedBgr ? 1 : 0;
    options.exposureX = 1.0F;
    options.exposureY = 1.0F;
    options.exposureZ = 1.0F;
    requireResult(M_CalibrationExecute(
        context.get(), width, height, bitsPerChannel, channels, raw.data(),
        raw.size(), cie == nullptr ? nullptr : cie->data(), cie == nullptr ? 0 : cie->size(),
        &options), context.get(), "execute synthetic calibration");
}

void verifyReadOnlySingle(
    std::int32_t type,
    const std::filesystem::path& file,
    std::uint32_t width,
    std::uint32_t height,
    std::uint32_t bitsPerChannel,
    std::uint32_t channels,
    const std::vector<std::uint8_t>& source,
    bool interleavedBgr = true)
{
    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), type, file.c_str()), context.get(), "load read-only single calibration");
    RawImage image;
    image.width = width;
    image.height = height;
    image.bitsPerChannel = bitsPerChannel;
    image.channels = channels;
    image.exposure = { 1.0F, 1.0F, 1.0F };
    std::vector<std::uint8_t> mutableResult = source;
    MCalibrationExecutionOptionsV1 options = optionsFor(image);
    options.interleavedBgr = interleavedBgr ? 1 : 0;
    requireResult(M_CalibrationExecute(context.get(), width, height, bitsPerChannel, channels,
        mutableResult.data(), mutableResult.size(), nullptr, 0, &options), context.get(), "execute mutable single calibration");

    const std::vector<std::uint8_t> sourceBefore = source;
    std::vector<std::uint8_t> readOnlyResult(source.size(), 0xA5);
    requireResult(M_CalibrationExecuteToV1(context.get(), width, height, bitsPerChannel, channels,
        source.data(), source.size(), readOnlyResult.data(), readOnlyResult.size(), nullptr, 0, &options),
        context.get(), "execute read-only single calibration");
    if (source != sourceBefore) throw std::runtime_error("Single read-only calibration modified its source");
    if (readOnlyResult != mutableResult) throw std::runtime_error("Single read-only calibration differs from mutable output");
}

std::vector<std::uint16_t> executeSyntheticSharedMap(void* context)
{
    std::vector<std::uint16_t> pixels(16, 10);
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    options.exposureX = 1.0F;
    options.exposureY = 1.0F;
    options.exposureZ = 1.0F;
    requireResult(M_CalibrationExecute(
        context, 4, 4, 16, 1,
        reinterpret_cast<std::uint8_t*>(pixels.data()), pixels.size() * sizeof(std::uint16_t),
        nullptr, 0, &options), context, "execute shared-map calibration");
    return pixels;
}

void requireUniformPixels(
    const std::vector<std::uint16_t>& pixels,
    std::uint16_t expected,
    const std::string& operation)
{
    if (!std::all_of(pixels.begin(), pixels.end(), [expected](auto value) { return value == expected; })) {
        throw std::runtime_error(operation + " produced an unexpected value");
    }
}

template<typename Worker>
void runTwoWorkersConcurrently(Worker worker)
{
    std::mutex startMutex;
    std::condition_variable startCondition;
    std::size_t waiting = 0;
    bool start = false;
    std::array<std::exception_ptr, 2> failures{};

    auto run = [&](std::size_t index) {
        {
            std::unique_lock lock(startMutex);
            ++waiting;
            startCondition.notify_all();
            startCondition.wait(lock, [&] { return start; });
        }
        try {
            worker(index);
        }
        catch (...) {
            failures[index] = std::current_exception();
        }
    };

    std::thread first(run, 0);
    std::thread second(run, 1);
    {
        std::unique_lock lock(startMutex);
        startCondition.wait(lock, [&] { return waiting == 2; });
        start = true;
    }
    startCondition.notify_all();
    first.join();
    second.join();

    for (const auto& failure : failures) {
        if (failure != nullptr) std::rethrow_exception(failure);
    }
}

void verifyConcurrentSharedMapLoad(const std::filesystem::path& directory)
{
    constexpr std::uint32_t width = 2048;
    constexpr std::uint32_t height = 2048;
    const std::size_t pixelCount = static_cast<std::size_t>(width) * height;
    const auto file = directory / "concurrent_dsnu.dat";
    writeMap(file, 16, 16, std::vector<std::uint16_t>(pixelCount, 1), 1, width, height);

    std::array<std::vector<std::uint16_t>, 2> outputs;
    runTwoWorkersConcurrently([&](std::size_t index) {
        Context context = createContext();
        requireResult(M_CalibrationLoadFileW(context.get(), 4, file.c_str()), context.get(),
            "concurrent first shared-map load");

        outputs[index].assign(pixelCount, 10);
        MCalibrationExecutionOptionsV1 options{};
        options.structSize = sizeof(options);
        options.interleavedBgr = 1;
        requireResult(M_CalibrationExecute(
            context.get(), width, height, 16, 1,
            reinterpret_cast<std::uint8_t*>(outputs[index].data()),
            outputs[index].size() * sizeof(std::uint16_t), nullptr, 0, &options),
            context.get(), "concurrent shared-map execute");
    });

    requireUniformPixels(outputs[0], 9, "first concurrent shared-map context");
    requireUniformPixels(outputs[1], 9, "second concurrent shared-map context");
    if (outputs[0] != outputs[1]) {
        throw std::runtime_error("Concurrent shared-map contexts produced different output");
    }

    // A failed producer must wake every waiter and must not poison this key.
    const auto invalidFile = directory / "concurrent_invalid_dsnu.dat";
    writeText(invalidFile, "truncated");
    std::array<int, 2> loadResults{};
    std::array<std::string, 2> loadErrors{};
    runTwoWorkersConcurrently([&](std::size_t index) {
        Context context = createContext();
        loadResults[index] = M_CalibrationLoadFileW(context.get(), 4, invalidFile.c_str());
        loadErrors[index] = nativeError(context.get());
    });
    for (std::size_t index = 0; index < loadResults.size(); ++index) {
        if (loadResults[index] != M_CALIBRATION_LOAD_FAILED || loadErrors[index].empty()) {
            throw std::runtime_error("Concurrent invalid shared-map load did not fail cleanly");
        }
    }

    const auto invalidWriteTime = std::filesystem::last_write_time(invalidFile);
    writeMap(invalidFile, 16, 16, std::vector<std::uint16_t>(16, 1));
    std::filesystem::last_write_time(invalidFile, invalidWriteTime + std::chrono::seconds(2));
    Context recovered = createContext();
    requireResult(M_CalibrationLoadFileW(recovered.get(), 4, invalidFile.c_str()), recovered.get(),
        "recover shared-map cache after concurrent load failure");
    requireUniformPixels(executeSyntheticSharedMap(recovered.get()), 9,
        "shared-map cache recovered after concurrent load failure");
}

template<typename RewriteFile>
void verifySharedMapContextLifecycle(
    std::int32_t type,
    const std::filesystem::path& file,
    std::uint16_t initialExpected,
    std::uint16_t changedExpected,
    RewriteFile rewriteFile)
{
    Context first = createContext();
    Context second = createContext();
    requireResult(M_CalibrationLoadFileW(first.get(), type, file.c_str()), first.get(), "load first shared-map context");
    requireResult(M_CalibrationLoadFileW(second.get(), type, file.c_str()), second.get(), "load second shared-map context");
    requireUniformPixels(executeSyntheticSharedMap(first.get()), initialExpected, "first shared-map context");
    requireUniformPixels(executeSyntheticSharedMap(second.get()), initialExpected, "second shared-map context");

    // Releasing one owner must not invalidate the shared immutable item held by
    // the other template/context.
    first.reset();
    requireUniformPixels(executeSyntheticSharedMap(second.get()), initialExpected, "surviving shared-map context");

    const auto previousWriteTime = std::filesystem::last_write_time(file);
    rewriteFile();
    // An installer can replace the map while preserving its public timestamp and length.
    std::filesystem::last_write_time(file, previousWriteTime);

    // A metadata change creates a new cached generation. Existing contexts must
    // continue to own their old generation while a new context sees new data.
    Context changed = createContext();
    requireResult(M_CalibrationLoadFileW(changed.get(), type, file.c_str()), changed.get(), "load changed shared-map context");
    requireUniformPixels(executeSyntheticSharedMap(changed.get()), changedExpected, "changed shared-map context");
    requireUniformPixels(executeSyntheticSharedMap(second.get()), initialExpected, "old shared-map generation");

    requireResult(M_CalibrationClear(second.get()), second.get(), "clear old shared-map context");
    second.reset();
    requireUniformPixels(executeSyntheticSharedMap(changed.get()), changedExpected, "shared-map context after old owner release");

    changed.reset();
    Context reloaded = createContext();
    requireResult(M_CalibrationLoadFileW(reloaded.get(), type, file.c_str()), reloaded.get(), "reload shared map after last owner release");
    requireUniformPixels(executeSyntheticSharedMap(reloaded.get()), changedExpected, "reloaded shared-map context");
}

MCalibrationCacheStatsV1 readCalibrationCacheStats()
{
    MCalibrationCacheStatsV1 stats{};
    stats.structSize = sizeof(stats);
    requireResult(M_CalibrationCacheGetStatsV1(&stats), nullptr,
        "read calibration file cache stats");
    return stats;
}

MCalibrationCacheReleaseResultV1 releaseCalibrationCache()
{
    MCalibrationCacheReleaseResultV1 result{};
    result.structSize = sizeof(result);
    requireResult(M_CalibrationCacheReleaseV1(&result), nullptr,
        "release calibration file cache");
    return result;
}

void verifyRuntimeCacheBudget(const std::filesystem::path& directory)
{
    releaseCalibrationCache();
    struct RestoreBudget {
        std::uint64_t bytes;
        ~RestoreBudget() { M_CalibrationCacheSetBudgetV1(bytes); }
    } original{ readCalibrationCacheStats().budgetBytes };
    const auto setBudget = [](std::uint64_t bytes) {
        requireResult(M_CalibrationCacheSetBudgetV1(bytes), nullptr, "set runtime cache budget");
        if (readCalibrationCacheStats().budgetBytes != bytes) throw std::runtime_error("Stale runtime cache budget");
    };
    const auto load = [](const std::filesystem::path& file) {
        auto context = createContext();
        requireResult(M_CalibrationLoadFileW(context.get(), 0, file.c_str()), context.get(), "load budget test gain");
        return context;
    };
    const auto itemBytes = [](const Context& context) {
        std::uint64_t bytes = 0;
        requireResult(M_CalibrationGetItemEstimatedBytesV1(context.get(), 0, &bytes), context.get(), "read item size");
        return bytes;
    };
    setBudget(1ULL << 33);
    const auto a = directory / "runtime_gain_a.json";
    const auto b = directory / "runtime_gain_b.json";
    const auto c = directory / "runtime_gain_c.json";
    for (const auto& path : { a, b, c }) writeText(path, R"({"DarkNoiseRatio":2})");
    auto active = load(a);
    const auto bytes = itemBytes(active);
    if (bytes == 0 || bytes != readCalibrationCacheStats().estimatedMemoryBytes)
        throw std::runtime_error("Loaded item size differs from shared cache accounting");
    std::uint64_t unused = 0;
    if (M_CalibrationGetItemEstimatedBytesV1(active.get(), 1, &unused) != M_CALIBRATION_INVALID_ARGUMENT
        || M_CalibrationGetItemEstimatedBytesV1(active.get(), 0, nullptr) != M_CALIBRATION_INVALID_ARGUMENT)
        throw std::runtime_error("Invalid calibration item size request succeeded");

    load(b);
    load(c);
    setBudget(2 * bytes);
    auto trimmed = readCalibrationCacheStats();
    if (trimmed.entryCount != 2 || trimmed.estimatedMemoryBytes != 2 * bytes)
        throw std::runtime_error("Lowering the budget did not immediately release an idle item");
    load(c);
    if (readCalibrationCacheStats().hitCount != trimmed.hitCount + 1)
        throw std::runtime_error("Lowering the budget evicted the most recently accessed idle item");

    setBudget(1);
    if (readCalibrationCacheStats().estimatedMemoryBytes != bytes)
        throw std::runtime_error("Positive budget discarded a live context's shared asset");
    const auto generation = readCalibrationCacheStats().generation;
    setBudget(1);
    if (readCalibrationCacheStats().generation != generation)
        throw std::runtime_error("Reapplying the same budget invalidated an enumeration");
    setBudget(0);
    if (readCalibrationCacheStats().entryCount != 0 || readCalibrationCacheStats().estimatedMemoryBytes != 0)
        throw std::runtime_error("Zero budget retained existing calibration assets");
    requireUniformPixels(executeSyntheticSharedMap(active.get()), 20, "live context after disabling retention");

    writeText(a, std::string(4096, ' ') + R"({"DarkNoiseRatio":3})");
    auto unretained = load(a);
    const auto replacementBytes = itemBytes(unretained);
    if (replacementBytes <= bytes || readCalibrationCacheStats().entryCount != 0)
        throw std::runtime_error("New file generation under zero budget was retained or misreported");
    setBudget(1ULL << 20);
    auto replacement = load(a);
    if (readCalibrationCacheStats().estimatedMemoryBytes != replacementBytes
        || itemBytes(replacement) != replacementBytes || itemBytes(active) != bytes)
        throw std::runtime_error("A context reported the size of a different file generation");
    requireUniformPixels(executeSyntheticSharedMap(replacement.get()), 30, "new generation after restoring retention");
    releaseCalibrationCache();
}

void verifyReleaseLinearizesWithInFlightLoad(const std::filesystem::path& directory, bool verified)
{
    releaseCalibrationCache();
    constexpr std::uint32_t width = 4096;
    constexpr std::uint32_t height = 4096;
    const auto file = directory / "release_inflight_dsnu.dat";
    {
        const std::size_t pixels = static_cast<std::size_t>(width) * height;
        writeMap(file, 16, 16, std::vector<std::uint16_t>(pixels, 1), 1, width, height);
    }

    Context context = createContext();
    std::atomic<int> loadResult{ 0 };
    std::string loadError;
    std::thread loader([&] {
        std::array<std::uint8_t, 32> digest{};
        const int result = verified
            ? M_CalibrationLoadMapWithSha256V1W(context.get(), 4, file.c_str(), digest.data(),
                static_cast<std::uint32_t>(digest.size()))
            : M_CalibrationLoadFileW(context.get(), 4, file.c_str());
        if (result != M_CALIBRATION_OK) {
            loadError = nativeError(context.get());
        }
        loadResult.store(result, std::memory_order_release);
    });

    // Wait until the call is represented in the cache. It may still be loading
    // or may already have published its reserved owner; release must linearize
    // correctly in either state.
    bool observed = false;
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(10);
    while (std::chrono::steady_clock::now() < deadline) {
        const MCalibrationCacheStatsV1 stats = readCalibrationCacheStats();
        if (stats.entryCount != 0) {
            observed = true;
            break;
        }
        std::this_thread::yield();
    }
    if (!observed) {
        loader.join();
        throw std::runtime_error("In-flight calibration load never appeared in cache stats");
    }

    const MCalibrationCacheReleaseResultV1 released = releaseCalibrationCache();
    loader.join();
    const int result = loadResult.load(std::memory_order_acquire);
    if (released.releasedEntryCount != 1
        || released.activeEntryCount != 1
        || released.activeEstimatedMemoryBytes == 0) {
        throw std::runtime_error("Concurrent cache release did not report deferred load memory");
    }
    if (result == M_CALIBRATION_OK) {
        if (released.activeOwnerCount != 1 || M_CalibrationGetItemCount(context.get()) != 1) {
            throw std::runtime_error("Published load was not reserved before concurrent release");
        }
    }
    else if (result == M_CALIBRATION_LOAD_FAILED) {
        if (released.activeOwnerCount != 0
            || loadError.find("canceled by cache release") == std::string::npos
            || M_CalibrationGetItemCount(context.get()) != 0) {
            throw std::runtime_error("In-flight load was not canceled at the release epoch");
        }
    }
    else {
        throw std::runtime_error("Concurrent cache release returned an unexpected load result");
    }
    if (readCalibrationCacheStats().entryCount != 0) {
        throw std::runtime_error("Concurrent release allowed an old producer to repopulate the cache");
    }
}

void verifyProcessFileCacheAcrossGroups(const std::filesystem::path& directory)
{
    releaseCalibrationCache();
    const MCalibrationCacheStatsV1 baseline = readCalibrationCacheStats();

    const auto dsnu = directory / "group_common_dsnu.dat";
    const auto uniformity = directory / "group_common_uniformity.dat";
    writeMap(dsnu, 16, 16, std::vector<std::uint16_t>(16, 1));
    writeMap(uniformity, 32, 16, std::vector<float>(16, 2.0F));

    std::array<std::filesystem::path, 3> identityFiles;
    for (std::size_t index = 0; index < identityFiles.size(); ++index) {
        identityFiles[index] = directory / ("group_identity_" + std::to_string(index) + ".json");
        writeText(identityFiles[index], R"({"bpp":16,"Texp_x":1.0,"DarkNoiseRatio":1.0})");
    }

    auto runGroup = [&](const std::filesystem::path& identity, const std::filesystem::path& dsnuPath) {
        Context context = createContext();
        requireResult(M_CalibrationLoadFileW(context.get(), 0, identity.c_str()), context.get(),
            "load group identity calibration");
        requireResult(M_CalibrationLoadFileW(context.get(), 4, dsnuPath.c_str()), context.get(),
            "load group shared DSNU");
        requireResult(M_CalibrationLoadFileW(context.get(), 5, uniformity.c_str()), context.get(),
            "load group shared Uniformity");
        std::vector<std::uint16_t> output = executeSyntheticSharedMap(context.get());
        return std::pair<Context, std::vector<std::uint16_t>>(
            std::move(context), std::move(output));
    };

    // A, B, and C have distinct ordered file groups. Every context is
    // destroyed before the next is created, so common-file hits prove that
    // retention is process-wide rather than a consequence of overlapping
    // context lifetimes.
    std::vector<std::uint16_t> reference;
    for (const auto& identity : identityFiles) {
        auto [context, output] = runGroup(identity, dsnu);
        requireUniformPixels(output, 18, "per-file cache group output");
        if (reference.empty()) reference = output;
        else if (output != reference) throw std::runtime_error("A/B/C cached group output differs");
    }

    const MCalibrationCacheStatsV1 afterGroups = readCalibrationCacheStats();
    if (afterGroups.entryCount != 5
        || afterGroups.hitCount < baseline.hitCount + 4
        || afterGroups.missCount < baseline.missCount + 5
        || afterGroups.estimatedMemoryBytes == 0
        || afterGroups.budgetBytes == 0) {
        throw std::runtime_error("Per-file cache A/B/C hit accounting is invalid");
    }

    bool sawDsnu = false;
    bool sawUniformity = false;
    for (std::uint32_t index = 0; index < afterGroups.entryCount; ++index) {
        MCalibrationCacheEntryV1 entry{};
        entry.structSize = sizeof(entry);
        requireResult(M_CalibrationCacheGetEntryV1(index, &entry, nullptr, 0), nullptr,
            "query calibration cache entry size");
        if (entry.generation != afterGroups.generation
            || entry.pathCharacterCount == 0
            || entry.estimatedMemoryBytes == 0
            || entry.activeOwnerCount != 0) {
            throw std::runtime_error("Calibration cache entry metadata is invalid");
        }
        std::vector<wchar_t> path(entry.pathCharacterCount);
        entry.structSize = sizeof(entry);
        requireResult(M_CalibrationCacheGetEntryV1(
            index, &entry, path.data(), static_cast<std::uint32_t>(path.size())), nullptr,
            "query calibration cache entry path");
        if (path.back() != L'\0') throw std::runtime_error("Calibration cache path is not terminated");
        if (entry.calibrationType == 4) {
            sawDsnu = true;
            if (entry.hitCount != 2) throw std::runtime_error("DSNU cache did not hit in groups B and C");
        }
        if (entry.calibrationType == 5) {
            sawUniformity = true;
            if (entry.hitCount != 2) throw std::runtime_error("Uniformity cache did not hit in groups B and C");
        }
    }
    if (!sawDsnu || !sawUniformity) throw std::runtime_error("Common cache entries are missing");

    // Windows path identity is case-insensitive. Loading the same file through
    // an upper-cased spelling must hit the existing per-file entry.
    std::wstring upperDsnu = dsnu.native();
    std::transform(upperDsnu.begin(), upperDsnu.end(), upperDsnu.begin(), [](wchar_t value) {
        return static_cast<wchar_t>(std::towupper(static_cast<std::wint_t>(value)));
    });
    {
        Context caseContext = createContext();
        requireResult(M_CalibrationLoadFileW(caseContext.get(), 4, upperDsnu.c_str()), caseContext.get(),
            "load case-variant DSNU path");
        requireUniformPixels(executeSyntheticSharedMap(caseContext.get()), 9,
            "case-variant DSNU output");
    }
    const MCalibrationCacheStatsV1 afterCaseVariant = readCalibrationCacheStats();
    if (afterCaseVariant.entryCount != afterGroups.entryCount
        || afterCaseVariant.hitCount != afterGroups.hitCount + 1) {
        throw std::runtime_error("Case-variant path created a duplicate cache entry");
    }

    // A real metadata change must create a new generation while leaving other
    // common files hot.
    const auto oldWriteTime = std::filesystem::last_write_time(dsnu);
    writeMap(dsnu, 16, 16, std::vector<std::uint16_t>(16, 2));
    std::filesystem::last_write_time(dsnu, oldWriteTime + std::chrono::seconds(2));
    auto [changedContext, changedOutput] = runGroup(identityFiles[0], dsnu);
    requireUniformPixels(changedOutput, 16, "metadata-invalidated group output");

    const MCalibrationCacheReleaseResultV1 released = releaseCalibrationCache();
    if (released.releasedEntryCount == 0
        || released.releasedEstimatedMemoryBytes == 0
        || released.activeEntryCount != 3
        || released.activeOwnerCount != 3
        || released.activeEstimatedMemoryBytes == 0) {
        throw std::runtime_error("Calibration cache release accounting is invalid");
    }
    if (readCalibrationCacheStats().entryCount != 0) {
        throw std::runtime_error("Calibration cache release left indexed entries behind");
    }
    requireUniformPixels(executeSyntheticSharedMap(changedContext.get()), 16,
        "active context after cache release");
}

std::array<std::uint8_t, 32> loadMapAndCheckDigest(
    void* context, int type, const std::filesystem::path& file)
{
    std::array<std::uint8_t, 32> digest{};
    requireResult(M_CalibrationLoadMapWithSha256V1W(context, type, file.c_str(), digest.data(),
        static_cast<std::uint32_t>(digest.size())), context, "load map with SHA-256");
    std::ifstream input(file, std::ios::binary);
    if (!input) throw std::runtime_error("Unable to open map for SHA-256 verification");
    std::string bytes(static_cast<std::size_t>(std::filesystem::file_size(file)), '\0');
    if (!input.read(bytes.data(), static_cast<std::streamsize>(bytes.size())))
        throw std::runtime_error("Unable to read map for SHA-256 verification");
    std::ostringstream actual;
    actual << std::hex << std::uppercase << std::setfill('0');
    for (const auto value : digest) actual << std::setw(2) << static_cast<int>(value);
    const auto expected = sha256(bytes.data(), bytes.size());
    requireHash("verified calibration file", actual.str(), expected.c_str());
    return digest;
}

void verifyExactMapSourceVersions(const std::filesystem::path& directory)
{
    const auto dsnu = directory / "verified_dsnu.dat";
    const auto uniformity = directory / "verified_uniformity.dat";
    std::vector<std::uint16_t> offsets(16, 1);
    writeMap(dsnu, 16, 16, offsets);
    Context legacy = createContext();
    requireResult(M_CalibrationLoadFileW(legacy.get(), 4, dsnu.c_str()), legacy.get(), "load legacy DSNU");

    const auto dsnuTime = std::filesystem::last_write_time(dsnu);
    std::fill(offsets.begin(), offsets.end(), 2);
    writeMap(dsnu, 16, 16, offsets);
    std::filesystem::last_write_time(dsnu, dsnuTime);
    Context original = createContext();
    const auto oldDigest = loadMapAndCheckDigest(original.get(), 4, dsnu);
    requireUniformPixels(executeSyntheticSharedMap(legacy.get()), 9, "legacy DSNU generation");
    requireUniformPixels(executeSyntheticSharedMap(original.get()), 8, "verified DSNU replacing unverified cache");

    const auto beforeHit = readCalibrationCacheStats();
    Context repeated = createContext();
    if (loadMapAndCheckDigest(repeated.get(), 4, dsnu) != oldDigest
        || readCalibrationCacheStats().hitCount != beforeHit.hitCount + 1) {
        throw std::runtime_error("Verified DSNU did not reuse the identical cached source");
    }

    offsets.back() = 256;
    writeMap(dsnu, 16, 16, offsets);
    std::filesystem::last_write_time(dsnu, dsnuTime);
    if (std::filesystem::last_write_time(dsnu) != dsnuTime)
        throw std::runtime_error("DSNU fixture failed to restore LastWriteTime");
    const auto beforeReplacement = readCalibrationCacheStats();
    runTwoWorkersConcurrently([&](std::size_t) {
        Context changed = createContext();
        if (loadMapAndCheckDigest(changed.get(), 4, dsnu) == oldDigest)
            throw std::runtime_error("Same-timestamp DSNU mutation retained its old SHA-256");
        const auto changedPixels = executeSyntheticSharedMap(changed.get());
        if (changedPixels.back() != 0 || changedPixels.front() != 8)
            throw std::runtime_error("Verified DSNU did not apply the changed wide offset");
    });
    if (readCalibrationCacheStats().missCount != beforeReplacement.missCount + 1)
        throw std::runtime_error("Concurrent verified loaders published duplicate replacements");
    requireUniformPixels(executeSyntheticSharedMap(original.get()), 8, "retained DSNU generation");

    std::vector<float> gains(16, 1.0F);
    gains.back() = 0.0F;
    writeMap(uniformity, 32, 16, gains);
    const auto uniformityTime = std::filesystem::last_write_time(uniformity);
    Context positiveZero = createContext(), negativeZero = createContext();
    const auto positiveDigest = loadMapAndCheckDigest(positiveZero.get(), 5, uniformity);
    gains.back() = -0.0F;
    writeMap(uniformity, 32, 16, gains);
    std::filesystem::last_write_time(uniformity, uniformityTime);
    if (loadMapAndCheckDigest(negativeZero.get(), 5, uniformity) == positiveDigest
        || executeSyntheticSharedMap(negativeZero.get()) != executeSyntheticSharedMap(positiveZero.get())) {
        throw std::runtime_error("Verified gain source must compare exact bits even when pixels match");
    }

    std::array<std::uint8_t, 32> unchanged;
    unchanged.fill(0xA5);
    std::filesystem::resize_file(uniformity, std::filesystem::file_size(uniformity) - 1);
    const int failed = M_CalibrationLoadMapWithSha256V1W(negativeZero.get(), 5, uniformity.c_str(),
        unchanged.data(), static_cast<std::uint32_t>(unchanged.size()));
    if (failed != M_CALIBRATION_LOAD_FAILED || M_CalibrationGetItemCount(negativeZero.get()) != 1
        || !std::all_of(unchanged.begin(), unchanged.end(), [](auto value) { return value == 0xA5; })) {
        throw std::runtime_error("A failed verified load published a map or a digest");
    }
}

void runSmallBudgetCacheCoverage(bool verified)
{
    TemporaryDirectory directory(
        std::filesystem::temp_directory_path()
        / ("colorvision_calibration_small_cache_" + std::to_string(GetCurrentProcessId())));
    releaseCalibrationCache();
    const MCalibrationCacheStatsV1 baseline = readCalibrationCacheStats();
    if (baseline.budgetBytes != 1024ULL * 1024) {
        throw std::runtime_error("Small-cache test requires COLORVISION_CALIBRATION_CACHE_MB=1");
    }

    constexpr std::uint32_t width = 1024;
    constexpr std::uint32_t height = 1024;
    const std::size_t pixels = static_cast<std::size_t>(width) * height;
    const auto firstFile = directory.path / "active_A_dsnu.dat";
    const auto secondFile = directory.path / "active_B_dsnu.dat";
    writeMap(firstFile, 16, 16, std::vector<std::uint16_t>(pixels, 1), 1, width, height);
    writeMap(secondFile, 16, 16, std::vector<std::uint16_t>(pixels, 2), 1, width, height);

    const auto load = [verified](const Context& context, const std::filesystem::path& file) {
        if (verified) {
            loadMapAndCheckDigest(context.get(), 4, file);
        }
        else {
            requireResult(M_CalibrationLoadFileW(context.get(), 4, file.c_str()), context.get(),
                "load active cache entry");
        }
    };
    Context first = createContext();
    Context second = createContext();
    load(first, firstFile);
    load(second, secondFile);
    const MCalibrationCacheStatsV1 overBudget = readCalibrationCacheStats();
    if (overBudget.entryCount != 2 || overBudget.estimatedMemoryBytes <= overBudget.budgetBytes) {
        throw std::runtime_error("Active cache assets were incorrectly forced under the soft budget");
    }

    Context third = createContext();
    load(third, firstFile);
    const MCalibrationCacheStatsV1 afterHit = readCalibrationCacheStats();
    if (afterHit.hitCount != overBudget.hitCount + 1 || afterHit.entryCount != 2) {
        throw std::runtime_error("Active LRU entry was evicted and reloaded under budget pressure");
    }

    // The soft budget may be exceeded while the only candidates are active,
    // but it must converge immediately as their final context leases end.
    first.reset();
    third.reset();
    const MCalibrationCacheStatsV1 afterFirstOwners = readCalibrationCacheStats();
    if (afterFirstOwners.entryCount != 1
        || afterFirstOwners.estimatedMemoryBytes <= afterFirstOwners.budgetBytes) {
        throw std::runtime_error("Cache did not trim the first inactive over-budget entry");
    }
    second.reset();
    const MCalibrationCacheStatsV1 afterAllOwners = readCalibrationCacheStats();
    if (afterAllOwners.entryCount != 0 || afterAllOwners.estimatedMemoryBytes != 0) {
        throw std::runtime_error("Cache remained over budget after all active owners ended");
    }

    constexpr std::uint32_t compactWidth = 768;
    const auto compactFile = directory.path / "compact_dsnu.dat";
    writeMap(compactFile, 16, 16, std::vector<std::uint16_t>(compactWidth * height, 1), 1, compactWidth, height);
    Context compact = createContext();
    load(compact, compactFile);
    compact.reset();
    const auto retained = readCalibrationCacheStats();
    if (std::filesystem::file_size(compactFile) <= retained.budgetBytes || retained.entryCount != 1
        || retained.estimatedMemoryBytes < compactWidth * height || retained.estimatedMemoryBytes > retained.budgetBytes) {
        throw std::runtime_error("A compact DSNU map that fits in memory was evicted at its source file size");
    }
    Context reopened = createContext();
    load(reopened, compactFile);
    const auto compactHit = readCalibrationCacheStats();
    if (compactHit.hitCount != retained.hitCount + 1 || compactHit.missCount != retained.missCount) {
        throw std::runtime_error("Reopening a retained compact DSNU map reloaded it");
    }
    reopened.reset();
    releaseCalibrationCache();
}

void verifyAdjacentMapEquivalence(const std::filesystem::path& directory, bool compactDsnu)
{
    constexpr std::uint32_t width = 17, height = 11, channels = 3;
    const std::array<std::uint16_t, 10> levels{ 0, 1, 100, 101, 255, 256, 32767, 32768, 65534, 65535 };
    const std::array<float, 8> gains{ 0.0F, 0.125F, 0.9999F, 1.0F, 1.0001F, 1.5F, 2.0F, 100.0F };
    std::vector<std::uint16_t> offsets(width * height * channels);
    std::vector<float> factors(offsets.size());
    for (std::size_t i = 0; i < offsets.size(); ++i) {
        offsets[i] = levels[(i / levels.size()) % levels.size()] & (compactDsnu ? 255 : 65535);
        factors[i] = gains[(i / (levels.size() * levels.size())) % gains.size()];
    }
    // Exact zero edges may end within a BGR pixel. Keep tiny nonzero gains,
    // negative zero, empty rows and rows without zero edges in the same fixture.
    std::fill_n(factors.begin(), width * channels, 0.0F);
    factors[width * channels] = -0.0F;
    factors[width * channels + 1] = 0.0F;
    factors[width * channels + 2] = (std::numeric_limits<float>::min)();
    factors[width * channels * 2 - 1] = -0.0F;
    std::fill_n(factors.begin() + width * channels * 2, width * channels, 1.5F);
    const auto cropRow = factors.begin() + width * channels * 3;
    std::fill_n(cropRow, 3 * channels + 1, 0.0F);
    std::fill(cropRow + 6 * channels + 2, cropRow + width * channels, 0.0F);
    const auto dsnu = directory / (compactDsnu ? "adjacent_dsnu_8.dat" : "adjacent_dsnu_16.dat");
    const auto uniformity = directory / "adjacent_uniformity.dat";
    writeMap(dsnu, 16, 16, offsets, channels, width, height);
    writeMap(uniformity, 32, 16, factors, channels, width, height);
    Context first = createContext(), second = createContext(), combined = createContext();
    requireResult(M_CalibrationLoadFileW(first.get(), 4, dsnu.c_str()), first.get(), "load adjacent DSNU");
    requireResult(M_CalibrationLoadFileW(second.get(), 5, uniformity.c_str()), second.get(), "load adjacent Uniformity");

    const auto distortion = directory / "adjacent_distortion.json";
    writeText(distortion, R"({"alpha":0,"cameraMatrix":[14,0,8,0,13,5,0,0,1],"distCoeffs":[0.07,-0.004,0.003,0.001,0],"w":17,"h":11,"useFisheye":false})");
    const auto colorDiff = directory / "adjacent_color_diff.json";
    writeText(colorDiff, R"({"CalibDis":1,"MeasDis":1,"CenterCol":8,"CenterRow":5,"ColRowCoeffs_GB":[-1,1],"ColRowCoeffs_GR":[1,-1],"ColorDiffCoeffs_GB":[0],"ColorDiffCoeffs_GR":[0],"h":11,"w":17})");
    const auto mismatchedDistortion = directory / "adjacent_invalid_distortion.json";
    // This map also excludes the cropped fixture's right edge.
    writeText(mismatchedDistortion, R"({"alpha":0,"cameraMatrix":[14,0,3,0,13,5,0,0,1],"distCoeffs":[0.07,-0.004,0.003,0.001,0],"w":6,"h":11,"useFisheye":false})");
    const auto mismatchedColorDiff = directory / "adjacent_invalid_color_diff.json";
    writeText(mismatchedColorDiff, R"({"CalibDis":1,"MeasDis":1,"CenterCol":3,"CenterRow":5,"ColRowCoeffs_GB":[-1,1],"ColRowCoeffs_GR":[1,-1],"ColorDiffCoeffs_GB":[0],"ColorDiffCoeffs_GR":[0],"h":11,"w":6})");
    const auto darkNoise = directory / "adjacent_dark_noise.json";
    writeText(darkNoise, R"({"bpp":16,"Texp_x":1.0,"DarkNoiseRatio":2.0})");
    constexpr std::uint32_t defectX = 4, defectY = 4;
    const auto defect = directory / "adjacent_defect.dat";
    {
        std::ofstream output(defect, std::ios::binary);
        writeBinaryValue(output, std::uint32_t{1});
        writeBinaryValue(output, defectY);
        writeBinaryValue(output, defectX);
    }
    // Preserve a sample changed by DarkNoise through the otherwise zero first row.
    const auto prefixedUniformity = directory / "adjacent_prefixed_uniformity.dat";
    auto prefixedFactors = factors;
    prefixedFactors[2] = 1.5F;
    writeMap(prefixedUniformity, 32, 16, prefixedFactors, channels, width, height);
    const auto loadDarkNoise = [&](void* context) {
        requireResult(M_CalibrationLoadFileW(context, 0, darkNoise.c_str()), context, "load adjacent DarkNoise");
    };
    const auto loadDefect = [&](void* context) {
        requireResult(M_CalibrationLoadFileW(context, 3, defect.c_str()), context, "load adjacent DefectPoint");
    };
    const auto loadGeometry = [](void* context, int type, const std::filesystem::path& file) {
        requireResult(M_CalibrationLoadFileW(context, type, file.c_str()), context, "load adjacent geometry");
    };
    const auto loadOddChain = [&](int type, const std::filesystem::path& file, bool withPrefix = false) {
        Context context = createContext();
        if (withPrefix) {
            loadDarkNoise(context.get());
            loadDefect(context.get());
        }
        requireResult(M_CalibrationLoadFileW(context.get(), 4, dsnu.c_str()), context.get(), "load odd chain DSNU");
        const auto& gainFile = withPrefix ? prefixedUniformity : uniformity;
        requireResult(M_CalibrationLoadFileW(context.get(), 5, gainFile.c_str()), context.get(), "load odd chain Uniformity");
        loadGeometry(context.get(), type, file);
        return context;
    };
    std::array<Context, 2> geometry{createContext(), createContext()};
    loadGeometry(geometry[0].get(), 11, distortion);
    loadGeometry(geometry[1].get(), 14, colorDiff);
    const std::array<Context, 2> oddChains{loadOddChain(11, distortion), loadOddChain(14, colorDiff)};
    const Context badChain = loadOddChain(11, mismatchedDistortion);
    const std::array<Context, 2> prefixedChains{
        loadOddChain(11, distortion, true), loadOddChain(14, colorDiff, true)};
    const std::array<Context, 2> badPrefixedChains{
        loadOddChain(11, mismatchedDistortion, true), loadOddChain(14, mismatchedColorDiff, true)};
    const Context dark = createContext(), defects = createContext(), prefixedGain = createContext();
    loadDarkNoise(dark.get());
    loadDefect(defects.get());
    requireResult(M_CalibrationLoadFileW(prefixedGain.get(), 5, prefixedUniformity.c_str()),
        prefixedGain.get(), "load adjacent prefixed Uniformity");
    const auto loadSeparatedChain = [&](const std::filesystem::path& geometryFile) {
        Context context = createContext();
        requireResult(M_CalibrationLoadFileW(context.get(), 4, dsnu.c_str()), context.get(), "load separated DSNU");
        loadDefect(context.get());
        requireResult(M_CalibrationLoadFileW(context.get(), 5, prefixedUniformity.c_str()),
            context.get(), "load separated Uniformity");
        loadGeometry(context.get(), 11, geometryFile);
        return context;
    };
    const Context separated = loadSeparatedChain(distortion);
    const Context badSeparated = loadSeparatedChain(mismatchedDistortion);

    // The same ordered stages must be byte-identical both when combined and
    // when executed independently, including zero clamp, fractions and saturation.
    // Exercise planar BGR and both whole-frame and cropped interleaved BGR.
    for (bool reverse : { false, true }) {
        requireResult(M_CalibrationClear(combined.get()), combined.get(), "clear adjacent maps");
        requireResult(M_CalibrationLoadFileW(combined.get(), reverse ? 5 : 4,
            (reverse ? uniformity : dsnu).c_str()), combined.get(), "load adjacent first");
        requireResult(M_CalibrationLoadFileW(combined.get(), reverse ? 4 : 5,
            (reverse ? dsnu : uniformity).c_str()), combined.get(), "load adjacent second");
        for (int layout = 0; layout < 4; ++layout) {
            const std::uint32_t imageWidth = layout == 2 ? 5 : width;
            const std::uint32_t imageHeight = layout == 2 ? 5 : height;
            std::vector<std::uint16_t> expected(imageWidth * imageHeight * channels);
            for (std::size_t i = 0; i < expected.size(); ++i) expected[i] = levels[i % levels.size()];
            const auto source = expected;
            auto actual = expected;
            MCalibrationExecutionOptionsV1 options{};
            options.structSize = sizeof(options);
            options.interleavedBgr = layout == 1 ? 0 : 1;
            if (layout == 2) {
                options.roiX = 2; options.roiY = 1;
            }
            if (layout >= 2) {
                options.roiWidth = imageWidth; options.roiHeight = imageHeight;
            }
            const auto run = [&](void* context, std::vector<std::uint16_t>& pixels) {
                requireResult(M_CalibrationExecute(context, imageWidth, imageHeight, 16, channels,
                    reinterpret_cast<std::uint8_t*>(pixels.data()), pixels.size() * sizeof(std::uint16_t),
                    nullptr, 0, &options), context, "execute adjacent maps");
            };
            run(reverse ? second.get() : first.get(), expected);
            run(reverse ? first.get() : second.get(), expected);
            run(combined.get(), actual);
            if (actual != expected) throw std::runtime_error("Adjacent maps changed ordered calibration output");
            std::vector<std::uint16_t> distinct(source.size(), 0xA55A);
            auto readOnlySource = source;
            requireResult(M_CalibrationExecuteToV1(combined.get(), imageWidth, imageHeight, 16, channels,
                reinterpret_cast<const std::uint8_t*>(readOnlySource.data()), readOnlySource.size() * sizeof(std::uint16_t),
                reinterpret_cast<std::uint8_t*>(distinct.data()), distinct.size() * sizeof(std::uint16_t),
                nullptr, 0, &options), combined.get(), "execute adjacent maps to distinct output");
            if (readOnlySource != source || distinct != expected)
                throw std::runtime_error("Adjacent maps changed read-only source or distinct output");
            if (!reverse && options.interleavedBgr) {
                for (std::size_t index = 0; index < oddChains.size(); ++index) {
                    auto geometryExpected = expected;
                    auto corrected = source;
                    run(geometry[index].get(), geometryExpected);
                    run(oddChains[index].get(), corrected);
                    if (corrected != geometryExpected)
                        throw std::runtime_error("A leading map pair followed by geometry changed RAW output");
                }
                if (layout == 0 || layout == 2) {
                    auto corrected = source;
                    const int result = M_CalibrationExecute(badChain.get(), imageWidth, imageHeight, 16, channels,
                        reinterpret_cast<std::uint8_t*>(corrected.data()), corrected.size() * sizeof(std::uint16_t),
                        nullptr, 0, &options);
                    if (result != M_CALIBRATION_EXECUTE_FAILED || corrected != expected
                        || nativeError(badChain.get()) != "RAW dimensions do not match the distortion calibration") {
                        throw std::runtime_error("Failed geometry did not preserve the preceding RAW corrections");
                    }
                }

                auto prefixSource = source;
                const auto defectIndex = ((defectY - options.roiY) * imageWidth + defectX - options.roiX) * channels;
                std::fill_n(prefixSource.begin() + defectIndex, channels, std::uint16_t{65535});
                auto prefixExpected = prefixSource;
                run(dark.get(), prefixExpected);
                run(defects.get(), prefixExpected);
                if (prefixExpected[defectIndex] == prefixSource[defectIndex])
                    throw std::runtime_error("Prefixed geometry fixture did not exercise DefectPoint");
                run(first.get(), prefixExpected);
                run(prefixedGain.get(), prefixExpected);
                if (layout == 0 && prefixExpected[2] != 300)
                    throw std::runtime_error("Prefixed geometry fixture did not preserve the DarkNoise correction");

                const auto execute = [&](void* context, std::vector<std::uint16_t>& pixels, bool mirror) {
                    auto* data = reinterpret_cast<std::uint8_t*>(pixels.data());
                    const auto bytes = pixels.size() * sizeof(std::uint16_t);
                    return mirror ? M_CalibrationExecuteRawWithFlipV1(context, imageWidth, imageHeight, 16,
                        channels, data, bytes, &options, 1)
                        : M_CalibrationExecute(context, imageWidth, imageHeight, 16,
                            channels, data, bytes, nullptr, 0, &options);
                };
                auto separatedPrefix = prefixSource;
                run(first.get(), separatedPrefix);
                run(defects.get(), separatedPrefix);
                run(prefixedGain.get(), separatedPrefix);
                auto separatedResult = separatedPrefix;
                run(geometry[0].get(), separatedResult);
                auto separatedActual = prefixSource;
                run(separated.get(), separatedActual);
                if (separatedActual != separatedResult)
                    throw std::runtime_error("Distortion changed output after non-adjacent DSNU and Uniformity");
                separatedActual = prefixSource;
                if (execute(badSeparated.get(), separatedActual, false) != M_CALIBRATION_EXECUTE_FAILED
                    || separatedActual != separatedPrefix
                    || nativeError(badSeparated.get()) != "RAW dimensions do not match the distortion calibration") {
                    throw std::runtime_error("Failed Distortion lost the non-adjacent map prefix");
                }
                for (std::size_t index = 0; index < prefixedChains.size(); ++index) {
                    auto geometryExpected = prefixExpected;
                    run(geometry[index].get(), geometryExpected);
                    auto mirrored = geometryExpected;
                    cv::Mat image(imageHeight, imageWidth, CV_16UC3, mirrored.data());
                    cv::flip(image, image, 1);
                    // An unprepared cropped Distortion map must also work with the final-flip fallback.
                    auto corrected = prefixSource;
                    void* context = prefixedChains[index].get();
                    requireResult(execute(context, corrected, true), context, "execute prefixed geometry with horizontal mirror");
                    if (corrected != mirrored)
                        throw std::runtime_error("Prefixed geometry with mirror changed RAW output");
                    corrected = prefixSource;
                    run(context, corrected);
                    if (corrected != geometryExpected)
                        throw std::runtime_error("Prefixed geometry changed RAW output");

                    void* bad = badPrefixedChains[index].get();
                    const char* error = index == 0 ? "RAW dimensions do not match the distortion calibration"
                        : "RAW dimensions do not match the ColorDiff calibration";
                    for (bool mirror : {false, true}) {
                        corrected = prefixSource;
                        if (execute(bad, corrected, mirror) != M_CALIBRATION_EXECUTE_FAILED
                            || corrected != prefixExpected || nativeError(bad) != error) {
                            throw std::runtime_error("Failed geometry did not preserve the prefixed RAW corrections");
                        }
                    }
                }
                if (compactDsnu && layout == 0) {
                    // Color is applied after geometry even when registered before the map pair.
                    const auto colorFile = directory / "adjacent_eight_bit_color.json";
                    writeText(colorFile, R"({"bpp":8,"Texp_x":1.0,"Texp_y":1.0,"Texp_z":1.0,"Gain_x":1.0,"Gain_y":1.0,"Gain_z":1.0,"a":1.0,"b":0.0,"c":0.0,"d":0.0,"e":1.0,"f":0.0,"g":0.0,"h":0.0,"i":1.0})");
                    const Context withColor = createContext();
                    for (const auto& [type, path] : std::array{
                            std::pair{8, colorFile}, std::pair{4, dsnu},
                            std::pair{5, uniformity}, std::pair{11, distortion}}) {
                        requireResult(M_CalibrationLoadFileW(withColor.get(), type, path.c_str()),
                            withColor.get(), "load geometry with a color stage");
                    }
                    auto corrected = source;
                    std::vector<float> cie(source.size(), -1.0F);
                    auto colorOptions = options;
                    colorOptions.exposureX = colorOptions.exposureY = colorOptions.exposureZ = 1.0F;
                    const int result = M_CalibrationExecute(withColor.get(), imageWidth, imageHeight, 16, channels,
                        reinterpret_cast<std::uint8_t*>(corrected.data()), corrected.size() * sizeof(std::uint16_t),
                        cie.data(), cie.size(), &colorOptions);
                    if (result != M_CALIBRATION_EXECUTE_FAILED || corrected != expected
                        || nativeError(withColor.get()) != "LumFourColor calibration expects 8-bit RAW data"
                        || !std::all_of(cie.begin(), cie.end(), [](float value) { return value == -1.0F; })) {
                        throw std::runtime_error("Color failure after geometry changed the visible correction state");
                    }
                }
            }
            if (options.interleavedBgr) {
                const auto rowSamples = imageWidth * channels;
                for (std::size_t i = 0; i < actual.size(); ++i) {
                    const auto mapRow = options.roiY + i / rowSamples;
                    const auto mapIndex = (mapRow * width + options.roiX) * channels + i % rowSamples;
                    const auto applyDsnu = [&](std::uint16_t value) {
                        const auto offset = offsets[mapIndex];
                        return value < offset ? std::uint16_t{0} : static_cast<std::uint16_t>(value - offset);
                    };
                    const auto applyUniformity = [&](std::uint16_t value) {
                        const float corrected = factors[mapIndex] * value;
                        return corrected > 65535.0F ? std::uint16_t{65535} : static_cast<std::uint16_t>(corrected);
                    };
                    const auto value = levels[i % levels.size()];
                    const auto reference = reverse ? applyDsnu(applyUniformity(value)) : applyUniformity(applyDsnu(value));
                    if (actual[i] != reference) throw std::runtime_error("Adjacent maps differ from scalar arithmetic");
                }
            }
        }
    }
}

void verifyMono16MapEquivalence(const std::filesystem::path& directory)
{
    constexpr std::uint32_t width = 19, height = 13;
    constexpr std::size_t count = width * height;
    constexpr std::uint16_t guard = 0x2A7E;
    const std::array<std::uint16_t, 9> levels{0, 1, 3, 255, 256, 32767, 32768, 65534, 65535};
    const std::array<float, 8> gains{0.0F, -0.0F, 0.125F, 0.9999F, 1.0F, 1.0001F, 2.0F,
        (std::numeric_limits<float>::max)()};
    std::vector<std::uint16_t> source(count + 2, guard);
    std::vector<float> factors(count);
    for (std::size_t index = 0; index < count; ++index) {
        source[index + 1] = levels[index % levels.size()];
        factors[index] = gains[(index / levels.size()) % gains.size()];
    }
    source[count] = 65535;
    const auto uniformity = directory / "adjacent_mono_uniformity.dat";
    writeMap(uniformity, 32, 16, factors, 1, width, height);

    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    options.roiWidth = width;
    options.roiHeight = height;
    options.exposureX = options.exposureY = options.exposureZ = 1;
    const auto execute = [&](void* context, std::vector<std::uint16_t>& pixels) {
        requireResult(M_CalibrationExecute(context, width, height, 16, 1,
            reinterpret_cast<std::uint8_t*>(pixels.data() + 1), count * sizeof(std::uint16_t),
            nullptr, 0, &options), context, "execute Mono16 maps");
    };

    for (bool compact : {true, false}) {
        std::vector<std::uint16_t> offsets(count);
        for (std::size_t index = 0; index < count; ++index)
            offsets[index] = levels[(index / 17) % levels.size()] & 255;
        // Exercise a map whose only noncompact offset is in the SIMD tail.
        if (!compact) offsets.back() = 256;
        const auto dsnu = directory / (compact ? "adjacent_mono_dsnu8.dat" : "adjacent_mono_dsnu16.dat");
        writeMap(dsnu, 16, 16, offsets, 1, width, height);
        Context dark = createContext(), gain = createContext(), combined = createContext();
        requireResult(M_CalibrationLoadFileW(dark.get(), 4, dsnu.c_str()), dark.get(), "load Mono16 DSNU");
        requireResult(M_CalibrationLoadFileW(gain.get(), 5, uniformity.c_str()), gain.get(), "load Mono16 Uniformity");
        requireResult(M_CalibrationLoadFileW(combined.get(), 4, dsnu.c_str()), combined.get(), "load fused Mono16 DSNU");
        requireResult(M_CalibrationLoadFileW(combined.get(), 5, uniformity.c_str()), combined.get(), "load fused Mono16 Uniformity");

        auto expected = source;
        execute(dark.get(), expected);
        execute(gain.get(), expected);
        auto actual = source;
        execute(combined.get(), actual);
        if (actual != expected) throw std::runtime_error("Fused Mono16 maps changed RAW samples or guard values");

        cv::Mat image(height, width, CV_16UC1, expected.data() + 1);
        cv::flip(image, image, 0);
        actual = source;
        requireResult(M_CalibrationExecuteRawWithFlipV1(combined.get(), width, height, 16, 1,
            reinterpret_cast<std::uint8_t*>(actual.data() + 1), count * sizeof(std::uint16_t),
            &options, 0), combined.get(), "execute fused Mono16 vertical flip");
        if (actual != expected) throw std::runtime_error("Fused Mono16 vertical flip changed RAW samples or guard values");

        auto cropOptions = options;
        cropOptions.roiX = 2;
        cropOptions.roiY = 3;
        cropOptions.roiWidth = 7;
        cropOptions.roiHeight = 5;
        // A captured crop fills the output. Legacy Mono16 DSNU can instead
        // apply the same ROI to only a prefix of a larger caller-owned buffer.
        for (const auto [rawWidth, rawHeight] : {std::pair{7U, 5U}, std::pair{9U, 7U}}) {
            const auto samples = static_cast<std::size_t>(rawWidth) * rawHeight;
            const auto bytes = samples * sizeof(std::uint16_t);
            std::vector<std::uint16_t> crop(samples + 2, guard);
            std::copy_n(source.begin() + 1, samples, crop.begin() + 1);
            for (void* item : {dark.get(), gain.get()}) {
                auto reference = crop;
                auto readOnly = crop;
                std::vector<std::uint16_t> output(samples + 2, guard);
                requireResult(M_CalibrationExecute(item, rawWidth, rawHeight, 16, 1,
                    reinterpret_cast<std::uint8_t*>(reference.data() + 1), bytes,
                    nullptr, 0, &cropOptions), item, "apply Mono16 crop in place");
                requireResult(M_CalibrationExecuteToV1(item, rawWidth, rawHeight, 16, 1,
                    reinterpret_cast<const std::uint8_t*>(readOnly.data() + 1), bytes,
                    reinterpret_cast<std::uint8_t*>(output.data() + 1), bytes,
                    nullptr, 0, &cropOptions), item, "write separate Mono16 crop output");
                if (readOnly != crop || output != reference)
                    throw std::runtime_error("Separate Mono16 crop changed its source, pixels, or untouched tail");
            }
        }
    }
}

void verifyLegacyBinaryMaps(const std::filesystem::path& directory)
{
    constexpr std::uint32_t width = 9, height = 5;
    constexpr std::size_t count = width * height;
    const auto dsnu = directory / L"\u53bb\u6697\u573a-v0.dat";
    const auto uniformity = directory / L"\u5747\u5300\u6027-v0.dat";
    const auto writeLegacyMap = [&](const auto& path, const auto& values) {
        std::ofstream output(path, std::ios::binary);
        writeBinaryValue(output, height);
        writeBinaryValue(output, width);
        output.write(reinterpret_cast<const char*>(values.data()),
            static_cast<std::streamsize>(values.size() * sizeof(values.front())));
        if (!output) throw std::runtime_error("Unable to write V0 calibration map");
    };
    std::vector<std::uint16_t> offsets(count, 5);
    offsets.front() = 200;
    offsets.back() = 256;
    std::vector<float> gains(count, 2.0F);
    gains.back() = 1.5F;
    writeLegacyMap(dsnu, offsets);
    writeLegacyMap(uniformity, gains);

    const auto truncated = directory / "truncated_uniformity_v1.dat";
    writeMap(truncated, 32, 16, gains, 1, width, height);
    std::filesystem::resize_file(truncated, std::filesystem::file_size(truncated) - 1);
    Context context = createContext();
    loadMapAndCheckDigest(context.get(), 4, dsnu);
    loadMapAndCheckDigest(context.get(), 5, uniformity);
    if (M_CalibrationLoadFileW(context.get(), 5, truncated.c_str()) != M_CALIBRATION_LOAD_FAILED)
        throw std::runtime_error("Truncated V1 Uniformity map was not rejected");

    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    options.exposureX = options.exposureY = options.exposureZ = 1;
    std::vector<std::uint16_t> pixels(count, 400);
    requireResult(M_CalibrationExecute(context.get(), width, height, 16, 1,
        reinterpret_cast<std::uint8_t*>(pixels.data()), count * sizeof(std::uint16_t), nullptr, 0, &options),
        context.get(), "execute V0 calibration maps");
    auto expected = std::vector<std::uint16_t>(count, 790);
    expected.front() = 400;
    expected.back() = 216;
    if (pixels != expected) throw std::runtime_error("V0 calibration payload or failed load changed pixels");
}

void verifyLateDenseDsnu(const std::filesystem::path& directory)
{
    constexpr std::uint32_t width = 1400, height = 1000, channels = 3;
    constexpr std::size_t samples = static_cast<std::size_t>(width) * height * channels;
    constexpr std::uint16_t raw = 1000;
    std::vector<std::uint16_t> offsets(samples, 16), actual(samples);
    // The tail crosses the sparse exception limit only in the final read.
    std::fill(offsets.end() - samples / 128 - 1, offsets.end(), std::uint16_t{211});
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    for (int wideAt : {-1, 0, 1}) {
        offsets.front() = wideAt == 0 ? 256 : 13;
        offsets.back() = wideAt == 1 ? 256 : 255;
        const auto file = directory / ("late_dense_dsnu_" + std::to_string(wideAt) + ".dat");
        writeMap(file, 16, 16, offsets, channels, width, height);
        Context context = createContext();
        loadMapAndCheckDigest(context.get(), 4, file);
        std::uint64_t retained = 0;
        requireResult(M_CalibrationGetItemEstimatedBytesV1(context.get(), 0, &retained),
            context.get(), "read late dense DSNU retained size");
        const auto sampleBytes = wideAt == -1 ? 1 : sizeof(std::uint16_t);
        if (retained < samples * sampleBytes || retained >= samples * sampleBytes + samples / 2)
            throw std::runtime_error("Late dense DSNU used an unexpected sample width");
        std::fill(actual.begin(), actual.end(), raw);
        requireResult(M_CalibrationExecute(context.get(), width, height, 16, channels,
            reinterpret_cast<std::uint8_t*>(actual.data()), samples * sizeof(actual.front()), nullptr, 0, &options),
            context.get(), "replay late dense DSNU");
        if (!std::equal(actual.begin(), actual.end(), offsets.begin(),
                [](std::uint16_t value, std::uint16_t offset) { return value == raw - offset; }))
            throw std::runtime_error("Late dense DSNU changed an offset during expansion");
    }
    std::cout << "late_dense_dsnu_exact_cases,3" << std::endl;
}

void verifyLargeUniformityOutput(const std::filesystem::path& directory)
{
    constexpr std::uint32_t width = 3001, height = 1865, channels = 3;
    const std::size_t samples = static_cast<std::size_t>(width) * height * channels;
    std::vector<float> factors(samples);
    std::vector<std::uint16_t> source(samples), expected(samples), offsets(samples);
    for (std::size_t index = 0; index < samples; ++index) {
        factors[index] = 1.0F + static_cast<float>(index % 257) * 0.000123F;
        source[index] = static_cast<std::uint16_t>(index * 37 + 11);
    }
    // Both sides of the exact 24-bit delta boundary, plus zero, tiny values and
    // saturation. Odd dimensions also leave a partial final block in the map.
    factors[0] = factors[256] = 0.5F;
    factors[255] = std::nextafter(2.0F, 0.0F);
    factors[511] = 2.0F;
    factors[600] = -0.0F;
    factors[601] = (std::numeric_limits<float>::min)();
    factors[602] = 100.0F;
    // A verified Uniformity chunk ends inside this row. The support begins
    // in one chunk and ends in the next, with exact zero gains on both sides.
    constexpr std::size_t chunkSeam = 4 * 1024 * 1024 / sizeof(float);
    constexpr std::size_t rowSamples = width * channels;
    constexpr std::size_t seamRowStart = chunkSeam / rowSamples * rowSamples;
    std::fill_n(factors.begin() + seamRowStart, rowSamples, 0.0F);
    factors[chunkSeam - 1] = 0.875F;
    factors[chunkSeam] = 1.125F;
    constexpr auto cropX = static_cast<std::uint32_t>((chunkSeam - seamRowStart) / channels) - 17;
    constexpr auto cropY = static_cast<std::uint32_t>(seamRowStart / rowSamples) - 1;
    constexpr std::uint32_t cropWidth = 129, cropHeight = 13;
    factors[(cropY * width + cropX) * channels + 25] = 0.0F;
    const auto uniformity = directory / "large_uniformity.dat";
    writeMap(uniformity, 32, 16, factors, channels, width, height);
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    const auto bytes = samples * sizeof(std::uint16_t);
    constexpr int sparseDarkOffsets = -1;
    for (int darkRange : {0, 255, 65535, sparseDarkOffsets}) {
        Context context = createContext();
        if (darkRange != 0) {
            if (darkRange == sparseDarkOffsets) {
                std::fill(offsets.begin(), offsets.end(), std::uint16_t{16});
                offsets.front() = 1024;
                offsets[256] = 65535;
                offsets[width * channels - 1] = 0;
                offsets[(cropY * width + cropX) * channels + 26] = 300;
                offsets[samples - 2] = 1;
            }
            else {
                for (std::size_t index = 0; index < samples; ++index)
                    offsets[index] = static_cast<std::uint16_t>((index * 17) & darkRange);
            }
            const auto dsnu = directory / ("large_dsnu_" + std::to_string(darkRange) + ".dat");
            writeMap(dsnu, 16, 16, offsets, channels, width, height);
            if (darkRange == sparseDarkOffsets) {
                const auto originalDigest = loadMapAndCheckDigest(context.get(), 4, dsnu);
                std::uint64_t retained = 0;
                requireResult(M_CalibrationGetItemEstimatedBytesV1(context.get(), 0, &retained),
                    context.get(), "read sparse DSNU retained size");
                if (retained == 0 || retained >= bytes / 50)
                    throw std::runtime_error("Sparse DSNU retained an expanded source map");

                Context repeated = createContext();
                const auto before = readCalibrationCacheStats();
                if (loadMapAndCheckDigest(repeated.get(), 4, dsnu) != originalDigest
                    || readCalibrationCacheStats().hitCount != before.hitCount + 1) {
                    throw std::runtime_error("Verified sparse DSNU did not reuse identical source bytes");
                }
                const auto oldTime = std::filesystem::last_write_time(dsnu);
                offsets.back() = 511;
                writeMap(dsnu, 16, 16, offsets, channels, width, height);
                std::filesystem::last_write_time(dsnu, oldTime);
                Context changed = createContext();
                if (loadMapAndCheckDigest(changed.get(), 4, dsnu) == originalDigest)
                    throw std::runtime_error("Sparse DSNU cache reused an old digest after the final sample changed");
                // The first context must keep the map from its original generation.
                offsets.back() = 16;
            }
            else {
                requireResult(M_CalibrationLoadFileW(context.get(), 4, dsnu.c_str()), context.get(), "load large DSNU");
            }
        }
        loadMapAndCheckDigest(context.get(), 5, uniformity);
        for (std::size_t index = 0; index < samples; ++index) {
            const auto value = source[index] < offsets[index] ? std::uint16_t{0}
                : static_cast<std::uint16_t>(source[index] - offsets[index]);
            const float corrected = factors[index] * value;
            expected[index] = corrected > 65535.0F ? std::uint16_t{65535} : static_cast<std::uint16_t>(corrected);
        }
        auto actual = source;
        requireResult(M_CalibrationExecute(context.get(), width, height, 16, channels,
            reinterpret_cast<std::uint8_t*>(actual.data()), bytes, nullptr, 0, &options), context.get(), "large map arithmetic");
        if (actual != expected) throw std::runtime_error("Large map output differs from scalar arithmetic");

        if (darkRange == 255 || darkRange == sparseDarkOffsets) {
            auto cropOptions = options;
            cropOptions.roiX = cropX; cropOptions.roiY = cropY;
            cropOptions.roiWidth = cropWidth; cropOptions.roiHeight = cropHeight;
            constexpr auto cropRowSamples = cropWidth * channels;
            std::vector<std::uint16_t> cropped(cropRowSamples * cropHeight), expectedCrop(cropped.size());
            for (const bool lowSignal : {false, true}) {
                for (std::uint32_t row = 0; row < cropHeight; ++row) {
                    const auto from = ((cropY + row) * width + cropX) * channels;
                    const auto to = row * cropRowSamples;
                    for (std::uint32_t column = 0; column < cropRowSamples; ++column) {
                        const auto sample = to + column;
                        const auto mapSample = from + column;
                        // Equal-to-DSNU samples need the cropped map stride to probe as zero.
                        const bool dark = lowSignal && sample % 67 != 0 && sample % 1024 >= 16;
                        cropped[sample] = dark ? offsets[mapSample] : source[mapSample];
                        expectedCrop[sample] = dark ? std::uint16_t{0} : expected[mapSample];
                    }
                }
                const auto input = cropped;
                requireResult(M_CalibrationExecute(context.get(), cropWidth, cropHeight, 16, channels,
                    reinterpret_cast<std::uint8_t*>(cropped.data()), cropped.size() * sizeof(std::uint16_t),
                    nullptr, 0, &cropOptions), context.get(), "large cropped map arithmetic");
                if (cropped != expectedCrop) throw std::runtime_error("Large cropped map output differs from scalar arithmetic");
                if (darkRange == sparseDarkOffsets) {
                    std::fill(cropped.begin(), cropped.end(), std::uint16_t{0xA55A});
                    requireResult(M_CalibrationExecuteToV1(context.get(), cropWidth, cropHeight, 16, channels,
                        reinterpret_cast<const std::uint8_t*>(input.data()), input.size() * sizeof(std::uint16_t),
                        reinterpret_cast<std::uint8_t*>(cropped.data()), cropped.size() * sizeof(std::uint16_t),
                        nullptr, 0, &cropOptions), context.get(), "sparse DSNU cropped distinct output");
                    if (cropped != expectedCrop) throw std::runtime_error("Sparse DSNU changed cropped distinct output");
                }
            }
            if (darkRange == sparseDarkOffsets) {
                constexpr std::size_t pixelsPerPlane = cropWidth * cropHeight;
                for (const std::uint32_t inputChannels : {1U, channels}) {
                    const bool planar = inputChannels == channels;
                    cropOptions.interleavedBgr = planar ? 0 : 1;
                    cropOptions.rgbType = planar ? 0 : 1; // Planar RGB or single R.
                    std::vector<std::uint16_t> input(pixelsPerPlane * inputChannels), reference(input.size());
                    for (std::uint32_t plane = 0; plane < inputChannels; ++plane) {
                        for (std::uint32_t row = 0; row < cropHeight; ++row) {
                            for (std::uint32_t column = 0; column < cropWidth; ++column) {
                                const auto index = plane * pixelsPerPlane + row * cropWidth + column;
                                const auto mapIndex = ((cropY + row) * width + cropX + column) * channels + 2 - plane;
                                input[index] = source[mapIndex];
                                const auto corrected = factors[mapIndex] * (std::max)(0, input[index] - offsets[mapIndex]);
                                reference[index] = static_cast<std::uint16_t>((std::min)(65535.0F, corrected));
                            }
                        }
                    }
                    requireResult(M_CalibrationExecute(context.get(), cropWidth, cropHeight, 16, inputChannels,
                        reinterpret_cast<std::uint8_t*>(input.data()), input.size() * sizeof(std::uint16_t),
                        nullptr, 0, &cropOptions), context.get(), "sparse DSNU channel-strided crop");
                    if (input != reference) throw std::runtime_error("Sparse DSNU changed channel-strided calibration");
                }
            }
        }

        actual.assign(samples, 0xA55A);
        requireResult(M_CalibrationExecuteToV1(context.get(), width, height, 16, channels,
            reinterpret_cast<const std::uint8_t*>(source.data()), bytes,
            reinterpret_cast<std::uint8_t*>(actual.data()), bytes, nullptr, 0, &options), context.get(), "large map distinct output");
        if (actual != expected) throw std::runtime_error("Large map distinct output differs from scalar arithmetic");
        actual = source;
        cv::Mat view(height, width, CV_16UC3, expected.data());
        cv::flip(view, view, 0);
        requireResult(M_CalibrationExecuteRawWithFlipV1(context.get(), width, height, 16, channels,
            reinterpret_cast<std::uint8_t*>(actual.data()), bytes, &options, 0), context.get(), "large map vertical flip");
        if (actual != expected) throw std::runtime_error("Large map flip differs from scalar arithmetic");

        if (darkRange == 255) {
            // Sparse bright samples and occasional dense groups share rows with
            // unpacked gain blocks and scalar tails.
            for (std::size_t index = 0; index < samples; ++index) {
                const bool bright = index % 53 == 0 || index % 1024 < 16;
                const auto input = bright ? source[index] : static_cast<std::uint16_t>(offsets[index] / 2);
                actual[index] = input;
                const auto value = input < offsets[index] ? std::uint16_t{0}
                    : static_cast<std::uint16_t>(input - offsets[index]);
                const float corrected = factors[index] * value;
                expected[index] = corrected > 65535.0F ? std::uint16_t{65535} : static_cast<std::uint16_t>(corrected);
            }
            requireResult(M_CalibrationExecute(context.get(), width, height, 16, channels,
                reinterpret_cast<std::uint8_t*>(actual.data()), bytes, nullptr, 0, &options),
                context.get(), "large sparse map arithmetic");
            if (actual != expected) throw std::runtime_error("Large sparse map output differs from scalar arithmetic");
        }
    }
    // Alter bits above the packed delta in a SIMD lane, at a chunk seam, and in the scalar tail.
    const auto oldTime = std::filesystem::last_write_time(uniformity);
    constexpr std::size_t headerBytes = 5 * sizeof(std::uint32_t);
    for (const auto sample : {std::size_t{781}, chunkSeam, samples - 1}) {
        std::uint32_t gainBits = 0;
        std::memcpy(&gainBits, &factors[sample], sizeof(gainBits));
        gainBits += 0x01000000U;
        {
            std::fstream file(uniformity, std::ios::binary | std::ios::in | std::ios::out);
            file.seekp(static_cast<std::streamoff>(headerBytes + sample * sizeof(float)));
            file.write(reinterpret_cast<const char*>(&gainBits), sizeof(gainBits));
            if (!file) throw std::runtime_error("Unable to update a packed gain");
        }
        std::filesystem::last_write_time(uniformity, oldTime);
        const auto before = readCalibrationCacheStats();
        Context changed = createContext();
        loadMapAndCheckDigest(changed.get(), 5, uniformity);
        if (readCalibrationCacheStats().missCount != before.missCount + 1)
            throw std::runtime_error("A same-timestamp packed gain change reused stale cached bits");
    }

    // Keep both sides of the split gain blocks, but remove zero edges so the
    // packed-gain and sparse-DSNU pair can mirror during the correction write.
    factors[seamRowStart] = factors[seamRowStart + rowSamples - 1] = 1.0F;
    const auto mirroredGain = directory / "large_uniformity_mirrored.dat";
    writeMap(mirroredGain, 32, 16, factors, channels, width, height);
    Context mirrored = createContext();
    loadMapAndCheckDigest(mirrored.get(), 4, directory / "large_dsnu_-1.dat");
    loadMapAndCheckDigest(mirrored.get(), 5, mirroredGain);
    auto corrected = source;
    requireResult(M_CalibrationExecute(mirrored.get(), width, height, 16, channels,
        reinterpret_cast<std::uint8_t*>(corrected.data()), bytes, nullptr, 0, &options), mirrored.get(), "large map mirror reference");
    for (int flip : {1, -1}) {
        auto actual = source;
        requireResult(M_CalibrationExecuteRawWithFlipV1(mirrored.get(), width, height, 16, channels,
            reinterpret_cast<std::uint8_t*>(actual.data()), bytes, &options, flip), mirrored.get(), "large map mirrored write");
        cv::Mat reference;
        cv::flip(cv::Mat(height, width, CV_16UC3, corrected.data()), reference, flip);
        if (std::memcmp(reference.data, actual.data(), bytes) != 0)
            throw std::runtime_error("Sparse DSNU and packed gains changed mirrored pixels or the odd centre");
    }

    const auto defectFile = directory / "large_sparse_map_defects.dat";
    const std::array<std::pair<std::uint32_t, std::uint32_t>, 5> defects{{
        {0, 0}, {1499, 902}, {1501, 900}, {1499, 902}, {width - 1, height - 1}
    }};
    {
        std::ofstream output(defectFile, std::ios::binary);
        writeBinaryValue(output, static_cast<std::uint32_t>(defects.size()));
        for (const auto& [x, y] : defects) {
            writeBinaryValue(output, y);
            writeBinaryValue(output, x);
        }
    }
    const auto geometryFile = directory / "large_sparse_map_distortion.json";
    writeText(geometryFile, R"({"alpha":0,"cameraMatrix":[1450,0,1500,0,1450,932,0,0,1],"distCoeffs":[0.01,-0.003,0.0001,0.0002,0],"w":3001,"h":1865,"useFisheye":false})");
    const std::array paths{
        std::pair{4, directory / "large_dsnu_-1.dat"}, std::pair{3, defectFile},
        std::pair{5, mirroredGain}, std::pair{11, geometryFile}
    };
    const auto runChain = [&](const Context& context, std::vector<std::uint16_t>& pixels) {
        requireResult(M_CalibrationExecute(context.get(), width, height, 16, channels,
            reinterpret_cast<std::uint8_t*>(pixels.data()), bytes, nullptr, 0, &options),
            context.get(), "execute large ordered defect chain");
    };
    const Context fused = createContext();
    expected = source;
    for (const auto& [kind, file] : paths) {
        const Context stage = createContext();
        requireResult(M_CalibrationLoadFileW(stage.get(), kind, file.c_str()), stage.get(), "load separate defect chain stage");
        requireResult(M_CalibrationLoadFileW(fused.get(), kind, file.c_str()), fused.get(), "load fused defect chain stage");
        runChain(stage, expected);
    }
    corrected = source;
    runChain(fused, corrected);
    if (corrected != expected) throw std::runtime_error("Sparse fusion changed the ordered overlapping defect repairs");

    const auto matrixFile = directory / "large_sparse_map_matrix.json";
    writeText(matrixFile, R"({"bpp":16,"a":1,"b":0.5,"c":0,"d":0,"e":2,"f":0.5,"g":0.25,"h":0,"i":4})");
    requireResult(M_CalibrationLoadFileW(fused.get(), 8, matrixFile.c_str()), fused.get(), "load ordered chain matrix");
    MCalibrationFrameRequestV2 request{};
    request.structSize = sizeof(request);
    request.width = width;
    request.height = height;
    request.bitsPerChannel = 16;
    request.rawLayout = M_CALIBRATION_BGR_INTERLEAVED;
    request.outputMode = M_CALIBRATION_FULL_CIE;
    request.exposure[0] = 2.0F;
    request.exposure[1] = 4.0F;
    request.exposure[2] = 8.0F;
    std::vector<float> cie(samples);
    MRawColorTransformV1 transform{};
    corrected = source;
    requireResult(M_CalibrationExecuteFrameV2(fused.get(), &request,
        reinterpret_cast<std::uint8_t*>(corrected.data()), bytes, cie.data(), cie.size() * sizeof(float), &transform),
        fused.get(), "execute large ordered defect chain with FullCie");
    const MRawColorTransformV1 expectedTransform{sizeof(MRawColorTransformV1), 8, 3, 0, 1, 0,
        {0.5, 0.125, 0, 0, 0.5, 0.0625, 0.125, 0, 0.5}};
    if (corrected != expected || std::memcmp(&transform, &expectedTransform, sizeof(transform)) != 0)
        throw std::runtime_error("FullCie changed corrected RAW or prepared matrix parameters");
    const auto pixels = samples / channels;
    for (std::size_t index = 0; index < pixels; ++index) {
        const auto* bgr = expected.data() + index * channels;
        if (cie[index] != 0.5F * bgr[2] + 0.125F * bgr[1]
            || cie[pixels + index] != 0.5F * bgr[1] + 0.0625F * bgr[0]
            || cie[2 * pixels + index] != 0.125F * bgr[2] + 0.5F * bgr[0]) {
            throw std::runtime_error("FullCie changed XYZ from the independently corrected RAW");
        }
    }
    std::cout << "calibration_sparse_defect_full_cie_exact_cases,1" << std::endl;
    std::cout << "calibration_sparse_defect_chain_exact_cases,1" << std::endl;
    std::cout << "calibration_mirrored_map_pair_exact_cases,2" << std::endl;
    std::cout << "calibration_large_map_exact_cases,21" << std::endl;

    // Repeat the existing gain buffer to cross the 128 MiB streaming gate.
    std::fill(factors.begin(), factors.end(), 1.25F);
    factors.front() = 0.5F;
    factors[chunkSeam - 1] = 0.0F;
    factors[chunkSeam] = 1.5F;
    factors.back() = 2.0F;
    constexpr std::uint32_t streamedHeight = 2 * height;
    const auto streamedGain = directory / "large_uniformity_streamed_hash.dat";
    writeMap(streamedGain, 32, 16, factors, channels, width, streamedHeight);
    {
        std::ofstream output(streamedGain, std::ios::binary | std::ios::app);
        if (!output.write(reinterpret_cast<const char*>(factors.data()),
                static_cast<std::streamsize>(factors.size() * sizeof(float))))
            throw std::runtime_error("Unable to append repeated gain payload");
    }
    const Context streamed = createContext();
    std::array<std::uint8_t, 32> digest{};
    requireResult(M_CalibrationLoadMapWithSha256V1W(streamed.get(), 5, streamedGain.c_str(), digest.data(),
        static_cast<std::uint32_t>(digest.size())), streamed.get(), "load repeated gain with SHA-256");
    constexpr std::array<std::uint8_t, 32> expectedDigest{
        0xdf, 0x92, 0x78, 0x70, 0xf3, 0xe8, 0x91, 0x3c, 0x45, 0x36, 0x49, 0x0c, 0xb0, 0x38, 0x24, 0x28,
        0x69, 0x5f, 0x3e, 0x45, 0x5f, 0x44, 0xa4, 0xb4, 0xe8, 0xe3, 0x61, 0xb4, 0xcc, 0x96, 0xd3, 0xf3};
    if (digest != expectedDigest) throw std::runtime_error("Streamed Uniformity changed the original file digest");
    corrected.assign(samples * 2, 4096);
    requireResult(M_CalibrationExecute(streamed.get(), width, streamedHeight, 16, channels,
        reinterpret_cast<std::uint8_t*>(corrected.data()), bytes * 2, nullptr, 0, &options),
        streamed.get(), "execute repeated gain");
    requireHash("streamed Uniformity RAW", sha256(corrected.data(), bytes * 2),
        "28A377134517FABB539AFD727D207FCC21F217D346BDF3BB6DAF8294AED7E407");
    std::cout << "calibration_streamed_uniformity_hash_exact_cases,1" << std::endl;
}

void verifyLargeColorDiffOutput(const std::filesystem::path& directory)
{
    // An odd-sized large frame covers streaming blocks, differently aligned rows,
    // scalar tails and completion visibility with an independent pixel reference.
    constexpr int width = 3001, height = 1865;
    const std::size_t samples = static_cast<std::size_t>(width) * height * 3;
    const auto file = directory / "large_color_diff.json";
    writeText(file, R"({"CalibDis":1,"MeasDis":1,"CenterCol":1500,"CenterRow":932,"ColRowCoeffs_GB":[-1,2],"ColRowCoeffs_GR":[2,-1],"ColorDiffCoeffs_GB":[0],"ColorDiffCoeffs_GR":[0],"h":1865,"w":3001})");
    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), 14, file.c_str()), context.get(), "load large ColorDiff");
    std::vector<std::uint16_t> source(samples), expected(samples);
    for (std::size_t index = 0; index < samples; ++index)
        source[index] = static_cast<std::uint16_t>(index * 37 + 11);
    const auto pristine = source;
    const auto updateReference = [&](int blueX, int blueY, int redX, int redY) {
        for (int row = 0; row < height; ++row) {
            for (int column = 0; column < width; ++column) {
                const auto pixel = (static_cast<std::size_t>(row) * width + column) * 3;
                expected[pixel + 1] = source[pixel + 1];
                if (row == 0 || row == height - 1 || column == 0 || column == width - 1) continue;
                const auto mapped = [&](int dx, int dy) {
                    return (static_cast<std::size_t>(std::clamp(row + dy, 1, height - 2)) * width
                        + std::clamp(column + dx, 1, width - 2)) * 3;
                };
                expected[pixel] = source[mapped(blueX, blueY)];
                expected[pixel + 2] = source[mapped(redX, redY) + 2];
            }
        }
    };
    updateReference(1, -2, -2, 1);
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    const auto bytes = samples * sizeof(std::uint16_t);
    std::vector<std::uint8_t> distinct(bytes + 32, 0xA5);
    const auto checkDistinct = [&](const Context& current) {
        requireResult(M_CalibrationExecuteToV1(current.get(), width, height, 16, 3,
            reinterpret_cast<const std::uint8_t*>(source.data()), bytes, distinct.data() + 2, bytes,
            nullptr, 0, &options), current.get(), "large ColorDiff unaligned distinct output");
        if (source != pristine || std::memcmp(distinct.data() + 2, expected.data(), bytes) != 0
            || distinct[0] != 0xA5 || distinct[1] != 0xA5
            || !std::all_of(distinct.begin() + bytes + 2, distinct.end(), [](auto value) { return value == 0xA5; })) {
            throw std::runtime_error("Large ColorDiff changed pixels, source or output guards");
        }
    };
    checkDistinct(context);
    for (int flip : {0, 1, -1}) {
        auto reference = expected;
        cv::Mat view(height, width, CV_16UC3, reference.data());
        cv::flip(view, view, flip);
        auto actual = source;
        requireResult(M_CalibrationExecuteRawWithFlipV1(context.get(), width, height, 16, 3,
            reinterpret_cast<std::uint8_t*>(actual.data()), bytes, &options, flip), context.get(), "large ColorDiff flip");
        if (actual != reference) throw std::runtime_error("Large ColorDiff flip differs from pixel reference");
    }
    // Two distinct stages return the final ColorDiff output straight to RAW.
    // The identity ColorShift keeps the same independent pixel reference.
    const auto identity = directory / "large_color_diff_identity_shift.json";
    writeText(identity, R"({"fillOffset":false,"offset":{"X":0,"Y":0}})");
    Context chained = createContext();
    requireResult(M_CalibrationLoadFileW(chained.get(), 12, identity.c_str()), chained.get(), "load identity ColorShift");
    requireResult(M_CalibrationLoadFileW(chained.get(), 14, file.c_str()), chained.get(), "load chained large ColorDiff");
    for (int flip : {1, -1}) {
        auto reference = expected;
        cv::Mat view(height, width, CV_16UC3, reference.data());
        cv::flip(view, view, flip);
        auto actual = source;
        requireResult(M_CalibrationExecuteRawWithFlipV1(chained.get(), width, height, 16, 3,
            reinterpret_cast<std::uint8_t*>(actual.data()), bytes, &options, flip), chained.get(), "chained large ColorDiff flip");
        if (actual != reference) throw std::runtime_error("Chained large ColorDiff flip differs from pixel reference");
    }
    int caseNumber = 0;
    // Check both blend masks and the direct-copy case using the same output alignment.
    for (const auto [moveBlue, moveRed] : {std::pair{false, true}, std::pair{true, false}, std::pair{false, false}}) {
        const auto path = directory / ("large_color_diff_unchanged_" + std::to_string(++caseNumber) + ".json");
        writeText(path, nlohmann::json{
            {"CalibDis", 1}, {"MeasDis", 1}, {"CenterCol", 1500}, {"CenterRow", 932},
            {"ColRowCoeffs_GB", moveBlue ? nlohmann::json::array({-1, 2}) : nlohmann::json::array({0, 0})},
            {"ColRowCoeffs_GR", moveRed ? nlohmann::json::array({2, -1}) : nlohmann::json::array({0, 0})},
            {"ColorDiffCoeffs_GB", nlohmann::json::array({0})}, {"ColorDiffCoeffs_GR", nlohmann::json::array({0})},
            {"h", height}, {"w", width}}.dump());
        Context selected = createContext();
        requireResult(M_CalibrationLoadFileW(selected.get(), 14, path.c_str()), selected.get(), "load ColorDiff with an unchanged channel");
        updateReference(moveBlue ? 1 : 0, moveBlue ? -2 : 0, moveRed ? -2 : 0, moveRed ? 1 : 0);
        checkDistinct(selected);
    }

    const auto byteOffsets = directory / "large_color_diff_byte_offsets.json";
    writeText(byteOffsets, R"({"CalibDis":1,"MeasDis":1,"CenterCol":1500,"CenterRow":932,"ColRowCoeffs_GB":[-32,47],"ColRowCoeffs_GR":[65,-16],"ColorDiffCoeffs_GB":[0],"ColorDiffCoeffs_GR":[0],"h":1865,"w":3001})");
    Context shifted = createContext();
    requireResult(M_CalibrationLoadFileW(shifted.get(), 14, byteOffsets.c_str()), shifted.get(), "load ColorDiff byte offsets");
#if defined(_M_X64)
    std::uint64_t retainedBytes = 0;
    requireResult(M_CalibrationGetItemEstimatedBytesV1(shifted.get(), 0, &retainedBytes), shifted.get(), "measure ColorDiff byte offsets");
    if (retainedBytes >= samples / 3 * 2)
        throw std::runtime_error("ColorDiff byte offsets were expanded to a dense map");
#endif
    updateReference(32, -47, -65, 16);
    checkDistinct(shifted);
    std::cout << "calibration_stream_exact_cases,10" << std::endl;

    // At radius 256 the quadratic and cubic terms cancel and the red shift
    // is exactly one half before the small column correction. Check both sides
    // of the off-center partial mirror and the boundary around that radius.
    const auto polynomial = directory / "large_color_diff_mirrored_polynomial.json";
    writeText(polynomial, R"({"CalibDis":1,"MeasDis":1,"CenterCol":1101.75,"CenterRow":932,"ColRowCoeffs_GB":[-0.25,0],"ColRowCoeffs_GR":[9.094947017729282e-13,0],"ColorDiffCoeffs_GB":[0.25,0.00048828125,4.76837158203125e-7],"ColorDiffCoeffs_GR":[0.125,0.00146484375,2.384185791015625e-7,-9.313225746154785e-10],"h":1865,"w":3001})");
    Context mirrored = createContext();
    requireResult(M_CalibrationLoadFileW(mirrored.get(), 14, polynomial.c_str()), mirrored.get(), "load mirrored ColorDiff polynomial");
#if defined(_M_X64)
    requireResult(M_CalibrationGetItemEstimatedBytesV1(mirrored.get(), 0, &retainedBytes), mirrored.get(), "measure mirrored ColorDiff polynomial");
    if (retainedBytes >= samples / 3 * 2)
        throw std::runtime_error("Mirrored ColorDiff polynomial did not retain the compact map");
#endif
    requireResult(M_CalibrationExecuteToV1(mirrored.get(), width, height, 16, 3,
        reinterpret_cast<const std::uint8_t*>(source.data()), bytes, distinct.data() + 2, bytes,
        nullptr, 0, &options), mirrored.get(), "execute mirrored ColorDiff polynomial");
    constexpr int centerX = 1101, centerY = 932;
    for (const auto [offset, expectedOffset] : {std::pair{-257, -256}, std::pair{-256, -256}, std::pair{-255, -255},
        std::pair{255, 255}, std::pair{256, 255}, std::pair{257, 256}}) {
        const auto destinationIndex = (centerY * width + centerX + offset) * 3 + 2;
        const auto sourceIndex = (centerY * width + centerX + expectedOffset) * 3 + 2;
        if (std::memcmp(distinct.data() + 2 + destinationIndex * sizeof(std::uint16_t),
                &source[sourceIndex], sizeof(std::uint16_t)) != 0) {
            throw std::runtime_error("Mirrored ColorDiff polynomial changed a half-pixel boundary");
        }
    }
    std::cout << "calibration_mirrored_colordiff_boundary_checks,6" << std::endl;
}

void verifyColorDiffMixedOffsets(const std::filesystem::path& directory)
{
    constexpr int width = 51;
    constexpr int height = 55;
    constexpr int centerX = 10;
    constexpr int centerY = 16;
    constexpr double curve = 0.004013;
    const auto file = directory / "mixed_color_diff_offsets.json";
    // The red map fits in the compact layout throughout some rows. In other
    // rows a long valid prefix precedes an out-of-range offset.
    writeText(file, R"json({"CalibDis":1,"MeasDis":1,"CenterCol":10,"CenterRow":16,"ColRowCoeffs_GB":[-1,1],"ColRowCoeffs_GR":[1,0],"ColorDiffCoeffs_GB":[0],"ColorDiffCoeffs_GR":[0,0,0.004013],"h":55,"w":51})json");
    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), 14, file.c_str()), context.get(), "load mixed-offset ColorDiff");

    std::vector<std::uint16_t> source(width * height * 3), actual(source.size()), expected(source.size());
    for (std::size_t index = 0; index < source.size(); ++index) {
        source[index] = static_cast<std::uint16_t>(index * 37 + 11);
    }
    for (int row = 0; row < height; ++row) {
        for (int column = 0; column < width; ++column) {
            const auto pixel = (row * width + column) * 3;
            expected[pixel + 1] = source[pixel + 1];
            if (row == 0 || row == height - 1 || column == 0 || column == width - 1) continue;

            const auto deltaX = column - centerX;
            const auto deltaY = row - centerY;
            const auto radialFactor = curve * std::sqrt(deltaX * deltaX + deltaY * deltaY);
            const int redX = std::clamp(static_cast<int>(column - radialFactor * deltaX - 1 + 0.5), 1, width - 2);
            const int redY = std::clamp(static_cast<int>(row - radialFactor * deltaY + 0.5), 1, height - 2);
            const int blueX = (std::min)(column + 1, width - 2);
            const int blueY = (std::max)(row - 1, 1);
            expected[pixel] = source[(blueY * width + blueX) * 3];
            expected[pixel + 2] = source[(redY * width + redX) * 3 + 2];
        }
    }
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    const auto byteCount = source.size() * sizeof(source[0]);
    requireResult(M_CalibrationExecuteToV1(context.get(), width, height, 16, 3,
        reinterpret_cast<const std::uint8_t*>(source.data()), byteCount,
        reinterpret_cast<std::uint8_t*>(actual.data()), byteCount, nullptr, 0, &options),
        context.get(), "execute mixed-offset ColorDiff");
    if (actual != expected) throw std::runtime_error("Mixed-offset ColorDiff differs from the pixel reference");
}

void verifyAdjacentBgr8MapEquivalence(const std::filesystem::path& directory)
{
    constexpr std::uint32_t width = 33, height = 21, channels = 3;
    constexpr std::size_t sampleCount = width * height * channels;
    const std::array<std::uint8_t, 8> levels{ 0, 1, 31, 100, 127, 128, 254, 255 };
    const std::array<std::uint16_t, 8> darkOffsets{ 0, 1, 10, 127, 255, 256, 1024, 65535 };
    const std::array<float, 10> gains{
        0.0F, -0.0F, 0.125F, 0.9999F, 1.0F, 1.0001F, 1.5F, 2.0F,
        (std::numeric_limits<float>::min)(), (std::numeric_limits<float>::max)()
    };
    std::vector<std::uint8_t> input(sampleCount);
    std::vector<float> factors(sampleCount);
    for (std::size_t index = 0; index < sampleCount; ++index) {
        input[index] = levels[index % levels.size()];
        factors[index] = gains[(index / (levels.size() * darkOffsets.size())) % gains.size()];
    }
    const auto uniformity = directory / "adjacent_bgr8_uniformity.dat";
    writeMap(uniformity, 32, 8, factors, channels, width, height);
    Context second = createContext();
    requireResult(M_CalibrationLoadFileW(second.get(), 5, uniformity.c_str()), second.get(), "load 8-bit Uniformity");

    for (bool compact : { true, false }) {
        std::vector<std::uint16_t> offsets(sampleCount);
        for (std::size_t index = 0; index < sampleCount; ++index) {
            const auto offset = darkOffsets[(index / levels.size()) % darkOffsets.size()];
            offsets[index] = compact ? (std::min)(offset, std::uint16_t{255}) : offset;
        }
        const auto dsnu = directory / (compact ? "adjacent_bgr8_compact.dat" : "adjacent_bgr8_wide.dat");
        writeMap(dsnu, 16, 8, offsets, channels, width, height);
        Context first = createContext(), combined = createContext();
        requireResult(M_CalibrationLoadFileW(first.get(), 4, dsnu.c_str()), first.get(), "load 8-bit DSNU");
        requireResult(M_CalibrationLoadFileW(combined.get(), 4, dsnu.c_str()), combined.get(), "load 8-bit pair DSNU");
        requireResult(M_CalibrationLoadFileW(combined.get(), 5, uniformity.c_str()), combined.get(), "load 8-bit pair Uniformity");

        for (bool explicitRoi : { false, true }) {
            MCalibrationExecutionOptionsV1 options{};
            options.structSize = sizeof(options);
            options.interleavedBgr = 1;
            if (explicitRoi) {
                options.roiWidth = width;
                options.roiHeight = height;
            }
            const auto run = [&](void* context, std::vector<std::uint8_t>& pixels) {
                requireResult(M_CalibrationExecute(context, width, height, 8, channels,
                    pixels.data(), pixels.size(), nullptr, 0, &options), context, "execute 8-bit adjacent maps");
            };
            auto expected = input;
            auto actual = input;
            run(first.get(), expected);
            run(second.get(), expected);
            run(combined.get(), actual);
            if (actual != expected) throw std::runtime_error("8-bit adjacent maps changed ordered calibration output");
        }
    }
}

void verifyRawOutputFlip(const std::filesystem::path& directory)
{
    const auto distortion = directory / "mirror_distortion.json";
    const auto colorDiff = directory / "mirror_color_diff.json";
    const auto wideColorDiff = directory / "mirror_color_diff_wide.json";
    const auto dark = directory / "mirror_dark.json";
    const auto color = directory / "mirror_color.json";
    writeText(distortion, R"({"alpha":0.0,"cameraMatrix":[10,0,8,0,10,6,0,0,1],"distCoeffs":[0.01,-0.003,0.0001,0.0002,0],"h":13,"w":17,"useFisheye":false})");
    writeText(colorDiff, R"({"CalibDis":1,"MeasDis":1,"CenterCol":8,"CenterRow":6,"ColRowCoeffs_GB":[-1,0.25],"ColRowCoeffs_GR":[0.5,-1],"ColorDiffCoeffs_GB":[0.2,0.01],"ColorDiffCoeffs_GR":[-0.3,0.02],"h":13,"w":17})");
    writeText(wideColorDiff, R"({"CalibDis":1,"MeasDis":1,"CenterCol":8,"CenterRow":6,"ColRowCoeffs_GB":[0,20],"ColRowCoeffs_GR":[-20,0],"ColorDiffCoeffs_GB":[0],"ColorDiffCoeffs_GR":[0],"h":13,"w":17})");
    writeText(dark, R"({"Texp_x":1.0,"DarkNoiseRatio":1.5})");
    writeText(color, R"({"a":1,"b":0,"c":0,"d":0,"e":1,"f":0,"g":0,"h":0,"i":1})");
    std::vector<std::uint16_t> offsets(17 * 13 * 3);
    std::vector<float> factors(offsets.size());
    const std::array<float, 8> gains{0.0F, 0.125F, 0.9999F, 1.0F, 1.0001F, 1.5F, 2.0F, 100.0F};
    for (std::size_t index = 0; index < offsets.size(); ++index) {
        offsets[index] = static_cast<std::uint16_t>(index * 131);
        factors[index] = gains[index % gains.size()];
    }
    for (int bits : {8, 16}) {
        writeMap(directory / ("mirror_dsnu_" + std::to_string(bits)), 16, bits, offsets, 3, 17, 13);
        writeMap(directory / ("mirror_uniformity_" + std::to_string(bits)), 32, bits, factors, 3, 17, 13);
    }
    // Include map-only chains and maps before/after geometry: only the final
    // eligible stage may consume the flip, preserving order and scratch parity.
    const std::array<std::vector<int>, 18> chains{{
        {}, {0}, {11}, {14}, {11,14}, {14,11}, {14,0},
        {4}, {5}, {4,5}, {5,4}, {11,5}, {11,4,5}, {4,5,11}, {4,5,14}, {4,5,0}, {-14}, {11,-14}
    }};
    int cases = 0;
    for (const auto& chain : chains) {
        for (int bits : { 8, 16 }) {
            Context context = createContext();
            for (int type : chain) {
                const auto file = type == 4 ? directory / ("mirror_dsnu_" + std::to_string(bits))
                    : type == 5 ? directory / ("mirror_uniformity_" + std::to_string(bits))
                    : type == 11 ? distortion : type == 14 ? colorDiff : type == -14 ? wideColorDiff : dark;
                requireResult(M_CalibrationLoadFileW(context.get(), std::abs(type), file.c_str()), context.get(), "load mirror chain");
            }
            // BGR, planar RGB, and individual R/G/B exercise distinct writers.
            for (int layout = 0; layout < 5; ++layout) {
                for (int roiMode = 0; roiMode < 3; ++roiMode) {
                    const bool cropped = roiMode == 1;
                    const int width = cropped ? 9 : 17, height = cropped ? 7 : 13;
                    const int channels = layout < 2 ? 3 : 1;
                    MCalibrationExecutionOptionsV1 options{};
                    options.structSize = sizeof(options);
                    options.interleavedBgr = layout != 1;
                    options.rgbType = layout < 2 ? 0 : layout - 1;
                    options.exposureX = options.exposureY = options.exposureZ = 1;
                    if (cropped) {
                        options.roiX = 2; options.roiY = 1;
                    }
                    if (roiMode != 0) {
                        options.roiWidth = width; options.roiHeight = height;
                    }
                    std::vector<std::uint8_t> source(width * height * channels * bits / 8);
                    for (std::size_t i = 0; i < source.size(); ++i) source[i] = static_cast<std::uint8_t>(i * 37 + 11);
                    auto calibrated = source;
                    requireResult(M_CalibrationExecute(context.get(), width, height, bits, channels,
                        calibrated.data(), calibrated.size(), nullptr, 0, &options), context.get(), "baseline mirror calibration");
                    for (int flip : { 0, 1, -1 }) {
                        auto expected = calibrated;
                        const bool planar = layout == 1;
                        const std::size_t planeBytes = planar ? expected.size() / 3 : expected.size();
                        for (int plane = 0; plane < (planar ? 3 : 1); ++plane) {
                            cv::Mat image(height, width, CV_MAKETYPE(bits == 8 ? CV_8U : CV_16U, planar ? 1 : channels),
                                expected.data() + plane * planeBytes);
                            cv::flip(image, image, flip);
                        }
                        auto actual = source;
                        requireResult(M_CalibrationExecuteRawWithFlipV1(context.get(), width, height, bits, channels,
                            actual.data(), actual.size(), &options, flip), context.get(), "combined RAW calibration/mirror");
                        if (actual != expected) throw std::runtime_error("Combined calibration/mirror changed pixels or stage order");
                        ++cases;
                    }
                    auto invalid = source;
                    if (M_CalibrationExecuteRawWithFlipV1(context.get(), width, height, bits, channels,
                        invalid.data(), invalid.size(), &options, 2) != M_CALIBRATION_INVALID_ARGUMENT || invalid != source)
                        throw std::runtime_error("Invalid flip mode was not rejected before mutation");
                }
            }
        }
    }
    Context colorContext = createContext();
    requireResult(M_CalibrationLoadFileW(colorContext.get(), 8, color.c_str()), colorContext.get(), "load rejected color chain");
    std::vector<std::uint8_t> source(17 * 13 * 3 * 2, 37), actual = source;
    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    options.exposureX = options.exposureY = options.exposureZ = 1;
    if (M_CalibrationExecuteRawWithFlipV1(colorContext.get(), 17, 13, 16, 3,
        actual.data(), actual.size(), &options, 0) != M_CALIBRATION_EXECUTE_FAILED || actual != source)
        throw std::runtime_error("RAW-only mirror entry accepted a CIE template or modified RAW on rejection");
    std::cout << "calibration_mirror_exact_cases," << cases << std::endl;

    Context donor = createContext(), recipient = createContext();
    requireResult(M_CalibrationLoadFileW(donor.get(), 11, distortion.c_str()), donor.get(), "load donor distortion");
    requireResult(M_CalibrationLoadFileW(donor.get(), 14, colorDiff.c_str()), donor.get(), "load donor ColorDiff");
    requireResult(M_CalibrationLoadFileW(donor.get(), 8, color.c_str()), donor.get(), "load donor color transform");
    requireResult(M_CalibrationLoadFileW(recipient.get(), 14, colorDiff.c_str()), recipient.get(), "load recipient ColorDiff");
    requireResult(M_CalibrationLoadFileW(recipient.get(), 8, color.c_str()), recipient.get(), "load recipient color transform");
    const auto executeWithScratch = [&](void* context) {
        std::vector<float> cie(17 * 13 * 3);
        requireResult(M_CalibrationExecuteToV1(context, 17, 13, 16, 3, source.data(), source.size(),
            nullptr, 0, cie.data(), cie.size(), &options), context, "execute calibration with work buffers");
        return cie;
    };
    const auto expectedDonor = executeWithScratch(donor.get());
    const auto expectedRecipient = executeWithScratch(recipient.get());
    if (M_CalibrationTransferWorkBuffersV1(nullptr, donor.get()) != M_CALIBRATION_INVALID_ARGUMENT
        || nativeError(nullptr).empty()
        || M_CalibrationTransferWorkBuffersV1(recipient.get(), nullptr) != M_CALIBRATION_INVALID_ARGUMENT
        || nativeError(recipient.get()).empty()) {
        throw std::runtime_error("Work buffer transfer accepted a null context or lost its error");
    }
    requireResult(M_CalibrationTransferWorkBuffersV1(donor.get(), donor.get()), donor.get(), "transfer work buffers to self");
    requireResult(M_CalibrationTransferWorkBuffersV1(recipient.get(), donor.get()), recipient.get(), "transfer work buffers");
    requireResult(M_CalibrationTransferWorkBuffersV1(recipient.get(), donor.get()), recipient.get(), "transfer empty work buffers");
    if (M_CalibrationGetItemCount(donor.get()) != 3 || M_CalibrationGetItemCount(recipient.get()) != 2
        || executeWithScratch(donor.get()) != expectedDonor
        || executeWithScratch(recipient.get()) != expectedRecipient) {
        throw std::runtime_error("Work buffer transfer changed calibration items or computation");
    }
}

void verifyLargeMatrixColorOutput(const std::filesystem::path& directory)
{
    constexpr std::uint32_t width = 2503;
    constexpr std::uint32_t height = 2000;
    constexpr std::size_t pixels = static_cast<std::size_t>(width) * height;
    constexpr std::size_t cacheLine = 64;
    constexpr std::size_t lineFloats = cacheLine / sizeof(float);
    static_assert(pixels >= 5'000'000 && pixels % lineFloats == 0);
    constexpr std::array<double, 9> matrix{
        1.234567891, -0.5, 0.03125, -0.25, 1.765432109, 0.125, 0.0625, -0.1875, 1.5
    };
    constexpr std::array<double, 3> gain{1.25, 0.75, 2.5};
    constexpr std::array<float, 3> exposure{2.5F, 13.75F, 7.125F};
    constexpr float guard = -12345.0F;
    const auto sample = [](std::size_t index) {
        if (index % 23 == 0) return std::uint16_t{0};
        if (index % 31 == 0) return std::uint16_t{65535};
        return static_cast<std::uint16_t>((index * 0x9e3779b9U) ^ (index >> 7));
    };
    std::vector<std::uint16_t> raw(pixels * 3);
    for (std::size_t index = 0; index < raw.size(); ++index) raw[index] = sample(index);

    std::vector<float> storage(pixels * 3 + lineFloats * 3, guard);
    const auto address = reinterpret_cast<std::uintptr_t>(storage.data());
    const auto alignment = (cacheLine - address % cacheLine) % cacheLine / sizeof(float);
    // Offset all planes to exercise both scalar edges around the streaming blocks.
    auto* const cie = storage.data() + alignment + 7;
    const auto isGuard = [](float value) { return value == guard; };

    MCalibrationExecutionOptionsV1 options{};
    options.structSize = sizeof(options);
    options.interleavedBgr = 1;
    options.exposureX = exposure[0];
    options.exposureY = exposure[1];
    options.exposureZ = exposure[2];

    for (const bool multiColor : {false, true}) {
        const auto path = directory / (multiColor ? "large_multi_color.json" : "large_four_color.json");
        writeText(path, multiColor
            ? R"({"bpp":16,"Gain":[1.25,0.75,2.5],"pa":[1.234567891,-0.5,0.03125,-0.25,1.765432109,0.125,0.0625,-0.1875,1.5]})"
            : R"({"bpp":16,"a":1.234567891,"b":-0.5,"c":0.03125,"d":-0.25,"e":1.765432109,"f":0.125,"g":0.0625,"h":-0.1875,"i":1.5})");
        Context context = createContext();
        requireResult(M_CalibrationLoadFileW(context.get(), multiColor ? 9 : 8, path.c_str()),
            context.get(), "load large matrix calibration");
        requireResult(M_CalibrationExecuteToV1(context.get(), width, height, 16, 3,
            reinterpret_cast<const std::uint8_t*>(raw.data()), raw.size() * sizeof(raw[0]),
            nullptr, 0, cie, pixels * 3, &options), context.get(), "execute large matrix calibration");

        std::array<double, 9> factor{};
        for (std::size_t index = 0; index < factor.size(); ++index) {
            const auto channel = index % 3;
            const double coefficient = multiColor ? static_cast<float>(matrix[index]) : matrix[index];
            factor[index] = coefficient / exposure[channel];
            if (multiColor) factor[index] /= gain[channel];
        }
        for (std::size_t pixel = 0; pixel < pixels; ++pixel) {
            const auto* bgr = raw.data() + pixel * 3;
            if (bgr[0] != sample(pixel * 3) || bgr[1] != sample(pixel * 3 + 1) || bgr[2] != sample(pixel * 3 + 2))
                throw std::runtime_error("Large matrix calibration modified the input RAW");
            for (std::size_t plane = 0; plane < 3; ++plane) {
                const auto* coefficient = factor.data() + plane * 3;
                const double redGreen = coefficient[0] * bgr[2] + coefficient[1] * bgr[1];
                const float expected = static_cast<float>(redGreen + coefficient[2] * bgr[0]);
                if (std::memcmp(&expected, cie + plane * pixels + pixel, sizeof(expected)) != 0) {
                    throw std::runtime_error("Large matrix calibration changed a scalar XYZ value in " + path.string());
                }
            }
        }
        if (!std::all_of(storage.data(), cie, isGuard)
            || !std::all_of(cie + pixels * 3, storage.data() + storage.size(), isGuard)) {
            throw std::runtime_error("Large matrix calibration overwrote a CIE buffer guard");
        }
    }
}

void verifyFrameCalibrationModes(const std::filesystem::path& directory)
{
    const auto dark = directory / "frame-mode-dark.json";
    const auto color = directory / "frame-mode-color.json";
    writeText(dark, R"({"Texp_x":1.0,"DarkNoiseRatio":2.0})");
    writeText(color, R"({"bpp":16,"a":1,"b":0,"c":0,"d":0,"e":1,"f":0,"g":0,"h":0,"i":1})");

    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), 0, dark.c_str()), context.get(), "new frame basic stage");
    requireResult(M_CalibrationLoadFileW(context.get(), 8, color.c_str()), context.get(), "new frame color stage");
    MCalibrationFrameRequestV2 request{};
    request.structSize = sizeof(request);
    request.width = 2;
    request.height = 2;
    request.rawLayout = M_CALIBRATION_BGR_INTERLEAVED;
    std::fill_n(request.exposure, 3, 1.0F);

    std::array<std::uint8_t, 12> raw8{};
    raw8.fill(20);
    const auto original8 = raw8;
    std::array<float, 12> cie{};
    MRawColorTransformV1 transform{};
    request.bitsPerChannel = 8;
    request.outputMode = M_CALIBRATION_FULL_CIE;
    if (M_CalibrationExecuteFrameV2(context.get(), &request, raw8.data(), sizeof(raw8), cie.data(), sizeof(cie), &transform)
        != M_CALIBRATION_EXECUTE_FAILED || raw8 != original8) {
        throw std::runtime_error("Full CIE did not reject a RAW depth mismatch before correction");
    }
    request.outputMode = M_CALIBRATION_DEFERRED_COLOR;
    if (M_CalibrationExecuteFrameV2(context.get(), &request, raw8.data(), sizeof(raw8), nullptr, 0, &transform)
        != M_CALIBRATION_EXECUTE_FAILED || raw8 != original8) {
        throw std::runtime_error("Deferred color did not reject a RAW depth mismatch before correction");
    }

    request.bitsPerChannel = 16;
    std::array<std::uint16_t, 12> fullRaw{ 15, 20, 25, 30, 35, 40, 45, 50, 55, 60, 65, 70 };
    auto deferredRaw = fullRaw;
    request.outputMode = M_CALIBRATION_FULL_CIE;
    if (M_CalibrationExecuteFrameV2(context.get(), &request,
            reinterpret_cast<std::uint8_t*>(fullRaw.data()), sizeof(fullRaw), cie.data(), sizeof(cie) - sizeof(float), &transform)
        != M_CALIBRATION_EXECUTE_FAILED || fullRaw != deferredRaw) {
        throw std::runtime_error("Full CIE did not reject a short output before correction");
    }
    MRawColorTransformV1 aliased{};
    if (M_CalibrationExecuteFrameV2(context.get(), &request, reinterpret_cast<std::uint8_t*>(&aliased),
            sizeof(fullRaw), cie.data(), sizeof(cie), &aliased) != M_CALIBRATION_INVALID_ARGUMENT) {
        throw std::runtime_error("Calibration accepted overlapping transform and pixel buffers");
    }
    requireResult(M_CalibrationExecuteFrameV2(context.get(), &request,
        reinterpret_cast<std::uint8_t*>(fullRaw.data()), sizeof(fullRaw), cie.data(), sizeof(cie), &transform),
        context.get(), "full CIE output");
    request.outputMode = M_CALIBRATION_DEFERRED_COLOR;
    requireResult(M_CalibrationExecuteFrameV2(context.get(), &request,
        reinterpret_cast<std::uint8_t*>(deferredRaw.data()), sizeof(deferredRaw), nullptr, 0, &transform),
        context.get(), "deferred color output");
    std::array<float, 12> replay{};
    if (M_TransformRawColorV1(2, 2, 16, deferredRaw.data(), sizeof(deferredRaw), &transform,
            -1, replay.data(), replay.size()) != M_POI_OK
        || deferredRaw != fullRaw || std::memcmp(replay.data(), cie.data(), sizeof(cie)) != 0) {
        throw std::runtime_error("Deferred color did not reproduce full CIE output");
    }
}

template<class Sample>
void compareFrameLayouts(void* context, MCalibrationOutputMode mode, MCalibrationRawFlip flip)
{
    constexpr unsigned width = 7, height = 5, pixels = width * height;
    std::array<Sample, 3 * pixels> packed{}, planar{};
    for (unsigned pixel = 0; pixel < pixels; ++pixel) {
        for (unsigned channel = 0; channel < 3; ++channel) {
            const auto sample = static_cast<Sample>(pixel + 1 + channel * 80);
            planar[channel * pixels + pixel] = sample;
            packed[pixel * 3 + 2 - channel] = sample;
        }
    }
    MCalibrationFrameRequestV2 request{};
    request.structSize = sizeof(request);
    request.width = width;
    request.height = height;
    request.bitsPerChannel = sizeof(Sample) * 8;
    request.outputMode = mode;
    request.rawFlip = flip;
    std::fill_n(request.exposure, 3, 1.0F);
    std::array<float, 3 * pixels> packedCie{}, planarCie{};
    MRawColorTransformV1 transform{};
    const bool writeCie = mode == M_CALIBRATION_FULL_CIE;
    request.rawLayout = M_CALIBRATION_BGR_INTERLEAVED;
    requireResult(M_CalibrationExecuteFrameV2(context, &request, reinterpret_cast<std::uint8_t*>(packed.data()),
        sizeof(packed), writeCie ? packedCie.data() : nullptr, writeCie ? sizeof(packedCie) : 0, &transform),
        context, "packed reference");
    request.rawLayout = M_CALIBRATION_RGB_PLANAR;
    requireResult(M_CalibrationExecuteFrameV2(context, &request, reinterpret_cast<std::uint8_t*>(planar.data()),
        sizeof(planar), writeCie ? planarCie.data() : nullptr, writeCie ? sizeof(planarCie) : 0, &transform),
        context, "planar frame");
    if (mode == M_CALIBRATION_DEFERRED_COLOR && M_TransformRawColorV1(width, height, request.bitsPerChannel,
            planar.data(), sizeof(planar), &transform, -1, planarCie.data(), planarCie.size()) != M_POI_OK) {
        throw std::runtime_error("Failed to replay the planar transform");
    }
    if (mode != M_CALIBRATION_RAW_ONLY && transform.interleavedBgr != 0)
        throw std::runtime_error("Result transform does not describe the caller's planar layout");
    for (unsigned channel = 0; channel < 3; ++channel) {
        for (unsigned pixel = 0; pixel < pixels; ++pixel) {
            const auto index = channel * pixels + pixel;
            const auto expected = packed[pixel * 3 + 2 - channel];
            if (planar[index] != expected || (mode != M_CALIBRATION_RAW_ONLY && planarCie[index] != expected)
                || (writeCie && planarCie[index] != packedCie[index])) {
                throw std::runtime_error("Planar RAW or XYZ differs from the packed frame");
            }
        }
    }
}

void verifyPlanarFrameStages(const std::filesystem::path& directory)
{
    const auto shift = directory / "planar-shift.json";
    const auto dark = directory / "planar-dark.json";
    const auto color = directory / "planar-color.json";
    writeText(shift, R"({"fillOffset":false,"offset":[{"X":1,"Y":0},{"X":0,"Y":-1},{"X":-1,"Y":0}]})");
    writeText(dark, R"({"Texp_x":1.0,"DarkNoiseRatio":2.0})");
    writeText(color, R"({"a":1,"e":1,"i":1})");
    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), 12, shift.c_str()), context.get(), "planar ColorShift");
    requireResult(M_CalibrationLoadFileW(context.get(), 0, dark.c_str()), context.get(), "planar DarkNoise");
    compareFrameLayouts<std::uint16_t>(context.get(), M_CALIBRATION_RAW_ONLY, M_CALIBRATION_FLIP_BOTH);
    requireResult(M_CalibrationLoadFileW(context.get(), 8, color.c_str()), context.get(), "planar FourColor");
    compareFrameLayouts<std::uint16_t>(context.get(), M_CALIBRATION_FULL_CIE, M_CALIBRATION_FLIP_NONE);
    compareFrameLayouts<std::uint8_t>(context.get(), M_CALIBRATION_DEFERRED_COLOR, M_CALIBRATION_FLIP_HORIZONTAL);
}

void verifyActualFrameColorRange(const std::filesystem::path& directory)
{
    const auto color = directory / "color-range.json";
    const auto dark = directory / "color-range-dark.json";
    writeText(color, R"({"a":1e38})");
    writeText(dark, R"({"Texp_x":1.0,"DarkNoiseRatio":2.0})");
    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), 0, dark.c_str()), context.get(), "range dark stage");
    requireResult(M_CalibrationLoadFileW(context.get(), 6, color.c_str()), context.get(), "range luminance stage");
    MCalibrationFrameRequestV2 request{};
    request.structSize = sizeof(request);
    request.width = request.height = 1;
    request.bitsPerChannel = 16;
    request.rawLayout = M_CALIBRATION_MONO;
    std::fill_n(request.exposure, 3, 1.0F);
    for (auto mode : {M_CALIBRATION_FULL_CIE, M_CALIBRATION_DEFERRED_COLOR}) {
        request.outputMode = mode;
        for (auto source : std::array<std::uint16_t, 3>{0, 1, 2}) {
            std::uint16_t raw = source;
            float y = 0;
            MRawColorTransformV1 transform{};
            transform.reserved = 42;
            const bool full = mode == M_CALIBRATION_FULL_CIE;
            const int result = M_CalibrationExecuteFrameV2(context.get(), &request,
                reinterpret_cast<std::uint8_t*>(&raw), sizeof(raw), full ? &y : nullptr, full ? sizeof(y) : 0, &transform);
            if (source == 2) {
                if (result != M_CALIBRATION_EXECUTE_FAILED || transform.reserved != 42
                    || nativeError(context.get()).find("finite float range") == std::string::npos) {
                    throw std::runtime_error("Non-finite color result accepted or published");
                }
            }
            else {
                requireResult(result, context.get(), "representable actual luminance");
                if (!full && M_TransformRawColorV1(1, 1, 16, &raw, sizeof(raw), &transform, -1, &y, 1) != M_POI_OK)
                    throw std::runtime_error("Failed to replay extreme but valid luminance");
                if (y != static_cast<float>(1e38 * (source * 2)))
                    throw std::runtime_error("Extreme luminance factor changed a representable pixel");
            }
        }
    }
}

template<class Sample>
void verifyDarkNoiseSamples(void* context, std::uint32_t gainNumerator)
{
    constexpr std::uint32_t width = 7, height = 3, bits = sizeof(Sample) * 8;
    constexpr std::uint32_t limit = (std::numeric_limits<Sample>::max)();
    constexpr std::array<std::uint32_t, 20> levels{
        0, 1, 3, 17, 127, 169, 170, 171, 254, 255, 256, 257, 4096, 32767, 32768, 43689, 43690, 43691, 65534, 65535
    };
    for (auto layout : { M_CALIBRATION_MONO, M_CALIBRATION_BGR_INTERLEAVED, M_CALIBRATION_RGB_PLANAR }) {
        const std::uint32_t channels = layout == M_CALIBRATION_MONO ? 1 : 3;
        const auto samples = width * height * channels;
        const auto bytes = samples * sizeof(Sample);
        // One guard on either side also checks that calibration respects the declared buffer.
        std::vector<Sample> source(samples + 2, 0xA5);
        auto expected = source;
        for (std::size_t i = 0; i < samples; ++i) {
            const auto sample = (std::min)(levels[i % levels.size()], limit);
            source[i + 1] = static_cast<Sample>(sample);
            // Exact integer oracle for our half-integer gains, including truncation and saturation.
            expected[i + 1] = static_cast<Sample>((std::min)(sample * gainNumerator / 2, limit));
        }
        for (bool cropped : {false, true}) {
            MCalibrationFrameRequestV2 request{};
            request.structSize = sizeof(request);
            request.width = width;
            request.height = height;
            request.bitsPerChannel = bits;
            request.rawLayout = layout;
            request.outputMode = M_CALIBRATION_RAW_ONLY;
            MCalibrationExecutionOptionsV1 options{};
            options.structSize = sizeof(options);
            options.interleavedBgr = layout == M_CALIBRATION_BGR_INTERLEAVED;
            if (cropped) {
                // Here width and height describe the already-captured sensor crop.
                request.sensorRoi[0] = options.roiX = 13;
                request.sensorRoi[1] = options.roiY = 9;
                request.sensorRoi[2] = options.roiWidth = width;
                request.sensorRoi[3] = options.roiHeight = height;
            }
            auto pixels = source;
            requireResult(M_CalibrationExecuteFrameV2(context, &request,
                reinterpret_cast<std::uint8_t*>(pixels.data() + 1), bytes, nullptr, 0, nullptr),
                context, "in-place DarkNoise");
            if (pixels != expected) throw std::runtime_error("DarkNoise did not correct every sample at the input depth");

            auto readOnly = source;
            std::vector<Sample> output(samples + 2, 0xA5);
            requireResult(M_CalibrationExecuteToV1(context, width, height, bits, channels,
                reinterpret_cast<const std::uint8_t*>(readOnly.data() + 1), bytes,
                reinterpret_cast<std::uint8_t*>(output.data() + 1), bytes, nullptr, 0, &options),
                context, "separate DarkNoise output");
            if (readOnly != source || output != expected)
                throw std::runtime_error("Separate DarkNoise output corrupted its source or produced incorrect samples");
        }
    }
}

void verifyDarkNoise(const std::filesystem::path& directory)
{
    const auto dark = directory / "dark.json";
    writeText(dark, R"({"DarkNoiseRatio":1.5})");
    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), 0, dark.c_str()), context.get(), "load DarkNoise without exposure");
    verifyDarkNoiseSamples<std::uint8_t>(context.get(), 3);
    verifyDarkNoiseSamples<std::uint16_t>(context.get(), 3);

    for (std::uint32_t gain : {0U, 1U}) {
        const auto path = directory / ("dark-gain-" + std::to_string(gain) + ".json");
        writeText(path, "{\"DarkNoiseRatio\":" + std::to_string(gain) + "}");
        Context fastPath = createContext();
        requireResult(M_CalibrationLoadFileW(fastPath.get(), 0, path.c_str()), fastPath.get(), "load zero or unit DarkNoise gain");
        verifyDarkNoiseSamples<std::uint8_t>(fastPath.get(), 2 * gain);
        verifyDarkNoiseSamples<std::uint16_t>(fastPath.get(), 2 * gain);
    }

    const auto integerExposure = directory / "dark-integer-exposure.json";
    writeText(integerExposure, R"({"Texp_x":1,"DarkNoiseRatio":2})");
    std::vector<std::uint8_t> pixels{10, 50, 100, 200};
    runOne(0, integerExposure, 2, 2, 8, 1, pixels);
    if (pixels != std::vector<std::uint8_t>{20, 100, 200, 255})
        throw std::runtime_error("Integer exposure disabled the DarkNoise gain");

    const auto negativeGain = directory / "dark-negative.json";
    writeText(negativeGain, R"({"DarkNoiseRatio":-0.5})");
    runOne(0, negativeGain, 2, 2, 8, 1, pixels);
    if (pixels != std::vector<std::uint8_t>(4, 0))
        throw std::runtime_error("Negative DarkNoise gain did not saturate to zero");

    const auto invalid = directory / "dark-invalid.json";
    for (const char* json : {R"({"Texp_x":1.0})", R"({"DarkNoiseRatio":"2"})", R"({"DarkNoiseRatio":1e100})"}) {
        writeText(invalid, json);
        if (M_CalibrationLoadFileW(context.get(), 0, invalid.c_str()) != M_CALIBRATION_LOAD_FAILED
            || M_CalibrationGetItemCount(context.get()) != 1 || nativeError(context.get()).empty())
            throw std::runtime_error("Invalid DarkNoise gain was accepted or changed the prepared context");
    }
}

void verifyLut(const std::filesystem::path& directory)
{
    constexpr int lut = 16;
    const auto binaryPath = directory / "table.lut";
    const auto csvPath = directory / "table.CsV";
    // Independent CRC32 of the little-endian permutation below. Every output value occurs once.
    const std::array<std::uint32_t, 5> header{0x3154554c, 1, 16, 65536, 0xa23969bb};
    std::string binary(reinterpret_cast<const char*>(header.data()), sizeof(header));
    std::string csv = "\xEF\xBB\xBF";
    constexpr const char* separators[] = {"\r\n", "\r", "\n"};
    std::vector<std::uint16_t> table(65536), source(65536);
    for (std::size_t i = 0; i < table.size(); ++i) {
        source[i] = static_cast<std::uint16_t>(i);
        table[i] = static_cast<std::uint16_t>(i * 25173 + 13849);
        csv += std::to_string(table[i]);
        if (i + 1 < table.size()) csv += separators[i % 3];
    }
    binary.append(reinterpret_cast<const char*>(table.data()), table.size() * sizeof(table[0]));
    writeText(binaryPath, binary);
    writeText(csvPath, csv);

    for (const auto& path : {binaryPath, csvPath}) {
        const auto* bytes = reinterpret_cast<const std::uint8_t*>(source.data());
        std::vector<std::uint8_t> mono(bytes, bytes + source.size() * sizeof(source[0]));
        verifyReadOnlySingle(lut, path, 256, 256, 16, 1, mono);
        runOne(lut, path, 256, 256, 16, 1, mono);
        if (std::memcmp(mono.data(), table.data(), mono.size()) != 0)
            throw std::runtime_error("16-bit LUT lookup mismatch");

        std::vector<std::uint8_t> color(256 * 3);
        for (std::size_t i = 0; i < color.size(); ++i) color[i] = static_cast<std::uint8_t>(i);
        verifyReadOnlySingle(lut, path, 16, 16, 8, 3, color);
        runOne(lut, path, 16, 16, 8, 3, color, nullptr, false);
        for (std::size_t i = 0; i < color.size(); ++i) {
            const auto expected = std::lround(table[(i % 256) * 257] * 255.0 / 65535.0);
            if (color[i] != expected) throw std::runtime_error("8-bit LUT scaling or channel mismatch");
        }
    }

    Context context = createContext();
    requireResult(M_CalibrationLoadFileW(context.get(), lut, binaryPath.c_str()), context.get(), "load LUT");
    std::uint32_t depth = 99;
    requireResult(M_CalibrationGetInputDepthV1(context.get(), &depth), context.get(), "LUT depth");
    if (depth != 0) throw std::runtime_error("LUT unexpectedly constrained input depth");
    const auto reject = [&](const char* name, const std::string& data) {
        const auto path = directory / name;
        writeText(path, data);
        if (M_CalibrationLoadFileW(context.get(), lut, path.c_str()) != M_CALIBRATION_LOAD_FAILED
            || nativeError(context.get()).empty() || M_CalibrationGetItemCount(context.get()) != 1)
            throw std::runtime_error(std::string("Invalid LUT changed the prepared context: ") + name);
    };
    for (const auto offset : {0, 4, 8, 12, 20}) {
        auto corrupt = binary;
        corrupt[offset] ^= 1;
        reject("corrupt.lut", corrupt);
    }
    reject("short.lut", binary.substr(0, binary.size() - 1));
    const auto tail = csv.substr(csv.find('\n') + 1);
    reject("short.csv", tail);
    reject("long.csv", csv + "\n1\n");
    for (const char* value : {"bad", "-1", "65536", "3,4", "5.2"}) {
        reject("invalid.csv", std::string(value) + "\n" + tail);
    }

    const auto gain = directory / "after-lut.json";
    writeText(gain, R"({"DarkNoiseRatio":0.5})");
    requireResult(M_CalibrationLoadFileW(context.get(), 0, gain.c_str()), context.get(), "load gain after LUT");
    std::vector<std::uint8_t> raw{0, 1, 255};
    execute(context.get(), RawImage{3, 1, 8, 1}, raw);
    // LUT gives 54, 237, 211. The following gain truncates after multiplication.
    if (raw != std::vector<std::uint8_t>{27, 118, 105})
        throw std::runtime_error("LUT was lost after a rejected load or applied out of order");
}

void runSyntheticCoverage()
{
    TemporaryDirectory directory(
        std::filesystem::temp_directory_path()
        / ("colorvision_calibration_" + std::to_string(GetCurrentProcessId())));

    verifyConcurrentSharedMapLoad(directory.path);
    verifyReleaseLinearizesWithInFlightLoad(directory.path, false);
    verifyReleaseLinearizesWithInFlightLoad(directory.path, true);
    verifyProcessFileCacheAcrossGroups(directory.path);
    verifyRuntimeCacheBudget(directory.path);
    verifyExactMapSourceVersions(directory.path);
    verifyAdjacentMapEquivalence(directory.path, false);
    verifyAdjacentMapEquivalence(directory.path, true);
    verifyAdjacentBgr8MapEquivalence(directory.path);
    verifyMono16MapEquivalence(directory.path);
    verifyLegacyBinaryMaps(directory.path);
    verifyRawOutputFlip(directory.path);
    verifyLateDenseDsnu(directory.path);
    verifyLargeUniformityOutput(directory.path);
    verifyLargeDistortion(directory.path);
    verifyLargeFisheyeMap(directory.path);
    verifyDistortionOpticalEdgesAtTrueRoi(directory.path);
    verifyColorShiftInterleaved(directory.path);
    verifyLargeColorDiffOutput(directory.path);
    verifyColorDiffMixedOffsets(directory.path);
    verifyLargeMatrixColorOutput(directory.path);
    verifyFrameCalibrationModes(directory.path);
    verifyPlanarFrameStages(directory.path);
    verifyActualFrameColorRange(directory.path);

    verifyDarkNoise(directory.path);
    verifyLut(directory.path);

    const auto defects = directory.path / "defects.dat";
    {
        std::ofstream output(defects, std::ios::binary);
        const std::uint32_t count = 1;
        const std::uint32_t row = 3;
        const std::uint32_t column = 3;
        writeBinaryValue(output, count);
        writeBinaryValue(output, row);
        writeBinaryValue(output, column);
    }
    for (const std::int32_t type : { 1, 2, 3 }) {
        std::vector<std::uint16_t> pixels(49, 7);
        pixels[24] = 60000;
        std::vector<std::uint8_t> raw(pixels.size() * sizeof(std::uint16_t));
        std::memcpy(raw.data(), pixels.data(), raw.size());
        const std::vector<std::uint8_t> defectSource = raw;
        runOne(type, defects, 7, 7, 16, 1, raw);
        verifyReadOnlySingle(type, defects, 7, 7, 16, 1, defectSource);
        std::memcpy(pixels.data(), raw.data(), raw.size());
        if (pixels[24] != 7) throw std::runtime_error("Defect-point median replacement failed");
    }

    {
        Context context = createContext();
        requireResult(M_CalibrationLoadFileW(context.get(), 3, defects.c_str()), context.get(), "load ROI defect calibration");
        MCalibrationExecutionOptionsV1 options{};
        options.structSize = sizeof(options);
        options.interleavedBgr = 1;
        options.roiX = 1;
        options.roiY = 1;
        std::vector<std::uint16_t> pixels(49, 7);
        pixels[16] = 60000;
        std::vector<std::uint8_t> first(pixels.size() * sizeof(std::uint16_t));
        std::memcpy(first.data(), pixels.data(), first.size());
        std::vector<std::uint8_t> second = first;
        requireResult(M_CalibrationExecute(context.get(), 7, 7, 16, 1,
            first.data(), first.size(), nullptr, 0, &options), context.get(), "first ROI defect execute");
        requireResult(M_CalibrationExecute(context.get(), 7, 7, 16, 1,
            second.data(), second.size(), nullptr, 0, &options), context.get(), "second ROI defect execute");
        if (first != second) throw std::runtime_error("Defect-point ROI coordinates drifted between executions");
    }

    const auto dsnu = directory.path / "dsnu.dat";
    writeMap(dsnu, 16, 16, std::vector<std::uint16_t>(16, 1));
    std::vector<std::uint16_t> mapPixels(16, 10);
    std::vector<std::uint8_t> mapRaw(mapPixels.size() * sizeof(std::uint16_t));
    std::memcpy(mapRaw.data(), mapPixels.data(), mapRaw.size());
    runOne(4, dsnu, 4, 4, 16, 1, mapRaw);
    std::memcpy(mapPixels.data(), mapRaw.data(), mapRaw.size());
    if (!std::all_of(mapPixels.begin(), mapPixels.end(), [](auto value) { return value == 9; })) {
        throw std::runtime_error("DSNU synthetic correction failed");
    }
    verifySharedMapContextLifecycle(4, dsnu, 9, 8, [&] {
        writeMap(dsnu, 16, 16, std::vector<std::uint16_t>(16, 2));
    });

    const auto dsnu8 = directory.path / "dsnu8.dat";
    writeMap(dsnu8, 16, 8, std::vector<std::uint16_t>(16, 1));
    std::vector<std::uint8_t> mapRaw8(16, 10);
    runOne(4, dsnu8, 4, 4, 8, 1, mapRaw8);
    if (!std::all_of(mapRaw8.begin(), mapRaw8.end(), [](auto value) { return value == 9; })) {
        throw std::runtime_error("8-bit DSNU synthetic correction failed");
    }

    const auto uniformity = directory.path / "uniformity.dat";
    writeMap(uniformity, 32, 16, std::vector<float>(16, 2.0F));
    std::fill(mapPixels.begin(), mapPixels.end(), 10);
    std::memcpy(mapRaw.data(), mapPixels.data(), mapRaw.size());
    runOne(5, uniformity, 4, 4, 16, 1, mapRaw);
    std::memcpy(mapPixels.data(), mapRaw.data(), mapRaw.size());
    if (!std::all_of(mapPixels.begin(), mapPixels.end(), [](auto value) { return value == 20; })) {
        throw std::runtime_error("Uniformity synthetic correction failed");
    }
    verifySharedMapContextLifecycle(5, uniformity, 20, 30, [&] {
        writeMap(uniformity, 32, 16, std::vector<float>(16, 3.0F));
    });

    const auto lineArity = directory.path / "linearity.dat";
    {
        std::ofstream output(lineArity, std::ios::binary);
        const std::uint32_t count = 16;
        writeBinaryValue(output, count);
        const std::vector<float> factors(16, 1.5F);
        output.write(reinterpret_cast<const char*>(factors.data()), factors.size() * sizeof(float));
    }
    std::fill(mapPixels.begin(), mapPixels.end(), 10);
    std::memcpy(mapRaw.data(), mapPixels.data(), mapRaw.size());
    const std::vector<std::uint8_t> lineAritySource = mapRaw;
    runOne(13, lineArity, 4, 4, 16, 1, mapRaw);
    verifyReadOnlySingle(13, lineArity, 4, 4, 16, 1, lineAritySource);
    std::memcpy(mapPixels.data(), mapRaw.data(), mapRaw.size());
    if (!std::all_of(mapPixels.begin(), mapPixels.end(), [](auto value) { return value == 15; })) {
        throw std::runtime_error("LineArity synthetic correction failed");
    }

    const auto luminance = directory.path / "luminance.json";
    {
        Context context = createContext();
        std::uint32_t depth = 99;
        requireResult(M_CalibrationGetInputDepthV1(context.get(), &depth), context.get(), "query neutral depth");
        if (depth != 0 || M_CalibrationGetInputDepthV1(context.get(), nullptr) != M_CALIBRATION_INVALID_ARGUMENT)
            throw std::runtime_error("Invalid neutral calibration depth contract");
        requireResult(M_CalibrationLoadFileW(context.get(), 13, lineArity.c_str()), context.get(), "load linearity depth");
        requireResult(M_CalibrationGetInputDepthV1(context.get(), &depth), context.get(), "query linearity depth");
        if (depth != 16) throw std::runtime_error("Linearity must require 16-bit input");
        const auto lowDepth = directory.path / "depth8.json";
        writeText(lowDepth, R"({"a":1,"bpp":8})");
        requireResult(M_CalibrationLoadFileW(context.get(), 6, lowDepth.c_str()), context.get(), "load conflicting depth");
        depth = 99;
        if (M_CalibrationGetInputDepthV1(context.get(), &depth) != M_CALIBRATION_INVALID_ARGUMENT || depth != 99)
            throw std::runtime_error("A conflicting template published an input depth");
    }
    const auto oneColor = directory.path / "one.json";
    const auto fourColor = directory.path / "four.json";
    const auto multiColor = directory.path / "multi.json";
    writeText(luminance, R"({"bpp":16,"Texp_x":1.0,"Texp_y":1.0,"Texp_z":1.0,"Gain_x":1.0,"Gain_y":1.0,"Gain_z":1.0,"a":1.0,"b":0.0,"c":0.0,"d":0.0})");
    writeText(oneColor, R"({"bpp":16,"Texp_x":1.0,"Texp_y":1.0,"Texp_z":1.0,"Gain_x":1.0,"Gain_y":1.0,"Gain_z":1.0,"a":1.0,"b":1.0,"c":1.0,"d":0.0})");
    writeText(fourColor, R"({"bpp":16,"Texp_x":1.0,"Texp_y":1.0,"Texp_z":1.0,"Gain_x":1.0,"Gain_y":1.0,"Gain_z":1.0,"a":1.0,"b":0.0,"c":0.0,"d":0.0,"e":1.0,"f":0.0,"g":0.0,"h":0.0,"i":1.0})");
    writeText(multiColor, R"({"bpp":16,"pa":[1.0,0.0,0.0,0.0,1.0,0.0,0.0,0.0,1.0],"Gain":[1.0,1.0,1.0]})");

    std::vector<std::uint16_t> monoPixels{ 1, 2, 3, 4 };
    std::vector<std::uint8_t> monoRaw(monoPixels.size() * sizeof(std::uint16_t));
    std::memcpy(monoRaw.data(), monoPixels.data(), monoRaw.size());
    std::vector<float> monoCie(4);
    runOne(6, luminance, 2, 2, 16, 1, monoRaw, &monoCie);
    for (std::size_t index = 0; index < monoCie.size(); ++index) {
        if (monoCie[index] != monoPixels[index]) throw std::runtime_error("Luminance synthetic conversion failed");
    }

    const std::vector<std::uint16_t> bgrPixels{
        3, 2, 1, 6, 5, 4,
        9, 8, 7, 12, 11, 10
    };
    std::vector<std::uint8_t> colorRaw(bgrPixels.size() * sizeof(std::uint16_t));
    std::vector<float> colorCie(12);
    for (const auto& [type, file] : std::array<std::pair<std::int32_t, std::filesystem::path>, 3>{ {
        { 7, oneColor }, { 8, fourColor }, { 9, multiColor }
    } }) {
        std::memcpy(colorRaw.data(), bgrPixels.data(), colorRaw.size());
        runOne(type, file, 2, 2, 16, 3, colorRaw, &colorCie);
        if (!std::all_of(colorCie.begin(), colorCie.end(), [](float value) { return std::isfinite(value); })) {
            throw std::runtime_error("Color conversion generated a non-finite value");
        }
        const std::array<float, 4> expectedX{ 1, 4, 7, 10 };
        const std::array<float, 4> expectedY{ 2, 5, 8, 11 };
        const std::array<float, 4> expectedZ{ 3, 6, 9, 12 };
        if (!std::equal(expectedX.begin(), expectedX.end(), colorCie.begin())
            || !std::equal(expectedY.begin(), expectedY.end(), colorCie.begin() + 4)
            || !std::equal(expectedZ.begin(), expectedZ.end(), colorCie.begin() + 8)) {
            throw std::runtime_error("Color conversion XYZ values changed for type "
                + std::to_string(type) + "; first pixel="
                + std::to_string(colorCie[0]) + ","
                + std::to_string(colorCie[4]) + ","
                + std::to_string(colorCie[8]));
        }
    }

    const std::vector<std::uint16_t> planarPixels{
        1, 4, 7, 10,
        2, 5, 8, 11,
        3, 6, 9, 12
    };
    std::memcpy(colorRaw.data(), planarPixels.data(), colorRaw.size());
    runOne(8, fourColor, 2, 2, 16, 3, colorRaw, &colorCie, false);
    for (std::size_t index = 0; index < colorCie.size(); ++index) {
        if (colorCie[index] != planarPixels[index]) throw std::runtime_error("Planar FourColor conversion failed");
    }

    const auto distortion = directory.path / "distortion.json";
    const auto colorShift = directory.path / "color_shift.json";
    const auto colorDiff = directory.path / "color_diff.json";
    const auto angleShift = directory.path / "angle_shift.json";
    const auto fractionalAngleShift = directory.path / "angle_shift_fractional.json";
    writeText(distortion, R"({"alpha":0.0,"cameraMatrix":[1.0,0.0,1.5,0.0,1.0,1.5,0.0,0.0,1.0],"distCoeffs":[0.0,0.0,0.0,0.0,0.0],"h":4,"w":4,"useFisheye":false})");
    writeText(colorShift, R"({"fillOffset":false,"offset":[{"X":0,"Y":0},{"X":0,"Y":0},{"X":0,"Y":0}]})");
    writeText(colorDiff, R"({"CalibDis":1.0,"CenterCol":2,"CenterRow":2,"ColRowCoeffs_GB":[0.0,0.0],"ColRowCoeffs_GR":[0.0,0.0],"ColorDiffCoeffs_GB":[0.0],"ColorDiffCoeffs_GR":[0.0],"MeasDis":1.0,"h":4,"w":4})");
    writeText(angleShift, R"({"optical_center_x":2,"optical_center_y":2,"interpolate_ratio":1.0,"coefficient_order":0,"target_row":5,"target_col":5,"coeff_r":[0.0],"coeff_g":[0.0],"coeff_b":[0.0],"rowColShift":[0.0,0.0]})");
    writeText(fractionalAngleShift, R"({"optical_center_x":2.5,"optical_center_y":2.5,"interpolate_ratio":1.0,"coefficient_order":0,"target_row":5,"target_col":5,"coeff_r":[2.0],"coeff_g":[2.0],"coeff_b":[2.0],"rowColShift":[0.0,0.0]})");

    std::vector<std::uint16_t> geometricPixels(4 * 4 * 3);
    for (std::size_t index = 0; index < geometricPixels.size(); ++index) geometricPixels[index] = static_cast<std::uint16_t>(index + 1);
    std::vector<std::uint8_t> geometricRaw(geometricPixels.size() * sizeof(std::uint16_t));
    for (const auto& [type, file] : std::array<std::pair<std::int32_t, std::filesystem::path>, 3>{ {
        { 11, distortion }, { 12, colorShift }, { 14, colorDiff }
    } }) {
        std::memcpy(geometricRaw.data(), geometricPixels.data(), geometricRaw.size());
        const std::vector<std::uint8_t> geometricSource = geometricRaw;
        runOne(type, file, 4, 4, 16, 3, geometricRaw);
        verifyReadOnlySingle(type, file, 4, 4, 16, 3, geometricSource);
        std::vector<std::uint16_t> result(geometricPixels.size());
        std::memcpy(result.data(), geometricRaw.data(), geometricRaw.size());
        if (type == 11 || type == 12) {
            if (result != geometricPixels) throw std::runtime_error("Identity geometric calibration changed pixels");
        }
        else {
            for (int row = 0; row < 4; ++row) {
                for (int column = 0; column < 4; ++column) {
                    const std::size_t pixel = static_cast<std::size_t>(row * 4 + column) * 3;
                    const bool border = row == 0 || row == 3 || column == 0 || column == 3;
                    if (result[pixel + 1] != geometricPixels[pixel + 1]
                        || result[pixel] != (border ? 0 : geometricPixels[pixel])
                        || result[pixel + 2] != (border ? 0 : geometricPixels[pixel + 2])) {
                        throw std::runtime_error("ColorDiff identity-map behavior changed");
                    }
                }
            }
        }
    }

    const auto unequalColorDiffGr = directory.path / "color_diff_gr_degree.json";
    const auto unequalColorDiffGb = directory.path / "color_diff_gb_degree.json";
    writeText(unequalColorDiffGr, R"({"CalibDis":1,"MeasDis":1,"CenterCol":2,"CenterRow":2,"ColRowCoeffs_GB":[0,0],"ColRowCoeffs_GR":[0,0],"ColorDiffCoeffs_GB":[0],"ColorDiffCoeffs_GR":[0,1],"h":4,"w":4})");
    writeText(unequalColorDiffGb, R"({"CalibDis":1,"MeasDis":1,"CenterCol":2,"CenterRow":2,"ColRowCoeffs_GB":[0,0],"ColRowCoeffs_GR":[0,0],"ColorDiffCoeffs_GB":[0,1],"ColorDiffCoeffs_GR":[0],"h":4,"w":4})");
    // With targetRadius == radius, the longer polynomial maps its channel
    // to the center while the shorter polynomial keeps the interior pixel.
    constexpr std::size_t interior = (1 * 4 + 1) * 3, center = (2 * 4 + 2) * 3;
    for (const auto& [file, channel] : std::array<std::pair<std::filesystem::path, int>, 2>{{
        { unequalColorDiffGr, 2 }, { unequalColorDiffGb, 0 }
    }}) {
        std::memcpy(geometricRaw.data(), geometricPixels.data(), geometricRaw.size());
        runOne(14, file, 4, 4, 16, 3, geometricRaw);
        std::array<std::uint16_t, 3> pixel{};
        std::memcpy(pixel.data(), geometricRaw.data() + interior * sizeof(std::uint16_t), sizeof(pixel));
        for (int index = 0; index < 3; ++index) {
            if (pixel[index] != geometricPixels[(index == channel ? center : interior) + index])
                throw std::runtime_error("ColorDiff changed a channel with a different polynomial degree");
        }
    }

    Context geometricChain = createContext();
    requireResult(M_CalibrationLoadFileW(geometricChain.get(), 11, distortion.c_str()),
        geometricChain.get(), "load chained Distortion");
    requireResult(M_CalibrationLoadFileW(geometricChain.get(), 14, colorDiff.c_str()),
        geometricChain.get(), "load chained ColorDiff");
    std::memcpy(geometricRaw.data(), geometricPixels.data(), geometricRaw.size());
    RawImage geometricImage;
    geometricImage.width = 4;
    geometricImage.height = 4;
    geometricImage.bitsPerChannel = 16;
    geometricImage.channels = 3;
    execute(geometricChain.get(), geometricImage, geometricRaw);
    std::vector<std::uint16_t> chainedResult(geometricPixels.size());
    std::memcpy(chainedResult.data(), geometricRaw.data(), geometricRaw.size());
    for (int row = 0; row < 4; ++row) {
        for (int column = 0; column < 4; ++column) {
            const std::size_t pixel = static_cast<std::size_t>(row * 4 + column) * 3;
            const bool border = row == 0 || row == 3 || column == 0 || column == 3;
            if (chainedResult[pixel + 1] != geometricPixels[pixel + 1]
                || chainedResult[pixel] != (border ? 0 : geometricPixels[pixel])
                || chainedResult[pixel + 2] != (border ? 0 : geometricPixels[pixel + 2])) {
                throw std::runtime_error("Distortion/ColorDiff ping-pong output changed");
            }
        }
    }

    const auto dsnuColor = directory.path / "dsnu_color.dat";
    const auto uniformityColor = directory.path / "uniformity_color.dat";
    writeMap(dsnuColor, 16, 16, std::vector<std::uint16_t>(4 * 4 * 3, 1), 3);
    writeMap(uniformityColor, 32, 16, std::vector<float>(4 * 4 * 3, 2.0F), 3);
    Context readOnlySourceChain = createContext();
    for (const auto& [type, file] : std::array<std::pair<std::int32_t, std::filesystem::path>, 5>{ {
        { 4, dsnuColor }, { 5, uniformityColor }, { 11, distortion },
        { 14, colorDiff }, { 8, fourColor }
    } }) {
        requireResult(M_CalibrationLoadFileW(readOnlySourceChain.get(), type, file.c_str()),
            readOnlySourceChain.get(), "load read-only-source chain");
    }

    RawImage readOnlySourceImage;
    readOnlySourceImage.width = 4;
    readOnlySourceImage.height = 4;
    readOnlySourceImage.bitsPerChannel = 16;
    readOnlySourceImage.channels = 3;
    readOnlySourceImage.exposure = { 1.0F, 1.0F, 1.0F };
    std::vector<std::uint8_t> sourceRaw(geometricPixels.size() * sizeof(std::uint16_t));
    std::memcpy(sourceRaw.data(), geometricPixels.data(), sourceRaw.size());
    const std::vector<std::uint8_t> originalSourceRaw = sourceRaw;
    std::vector<std::uint8_t> mutableRaw = sourceRaw;
    std::vector<float> mutableCie(4 * 4 * 3);
    execute(readOnlySourceChain.get(), readOnlySourceImage, mutableRaw, &mutableCie);

    std::vector<std::uint8_t> correctedRaw(sourceRaw.size(), 0xA5);
    std::vector<float> readOnlyCie(mutableCie.size(), -1.0F);
    executeTo(readOnlySourceChain.get(), readOnlySourceImage, sourceRaw, &correctedRaw, &readOnlyCie);
    if (sourceRaw != originalSourceRaw) throw std::runtime_error("Read-only-source calibration modified its source RAW");
    if (correctedRaw != mutableRaw) throw std::runtime_error("Read-only-source corrected RAW differs from mutable calibration");
    if (std::memcmp(readOnlyCie.data(), mutableCie.data(), mutableCie.size() * sizeof(float)) != 0) {
        throw std::runtime_error("Read-only-source CIE differs from mutable calibration");
    }

    std::fill(readOnlyCie.begin(), readOnlyCie.end(), -2.0F);
    executeTo(readOnlySourceChain.get(), readOnlySourceImage, sourceRaw, nullptr, &readOnlyCie);
    if (sourceRaw != originalSourceRaw) throw std::runtime_error("CIE-only calibration modified its source RAW");
    if (std::memcmp(readOnlyCie.data(), mutableCie.data(), mutableCie.size() * sizeof(float)) != 0) {
        throw std::runtime_error("CIE-only read-only-source result differs from mutable calibration");
    }

    // Exercise odd ping-pong parity: the first basic stage writes to scratch,
    // then exactly one distinct-output stage must land in the requested RAW.
    Context oddDistinctChain = createContext();
    requireResult(M_CalibrationLoadFileW(oddDistinctChain.get(), 4, dsnuColor.c_str()),
        oddDistinctChain.get(), "load odd-chain DSNU");
    requireResult(M_CalibrationLoadFileW(oddDistinctChain.get(), 11, distortion.c_str()),
        oddDistinctChain.get(), "load odd-chain Distortion");
    std::vector<std::uint8_t> oddMutableRaw = sourceRaw;
    execute(oddDistinctChain.get(), readOnlySourceImage, oddMutableRaw);
    std::vector<std::uint8_t> oddReadOnlyRaw(sourceRaw.size(), 0xA5);
    executeTo(oddDistinctChain.get(), readOnlySourceImage, sourceRaw, &oddReadOnlyRaw, nullptr);
    if (sourceRaw != originalSourceRaw || oddReadOnlyRaw != oddMutableRaw) {
        throw std::runtime_error("Odd distinct-stage read-only calibration selected the wrong output slot");
    }

    auto options = optionsFor(readOnlySourceImage);
    const int overlapResult = M_CalibrationExecuteToV1(
        readOnlySourceChain.get(), 4, 4, 16, 3,
        sourceRaw.data(), sourceRaw.size(), sourceRaw.data(), sourceRaw.size(),
        readOnlyCie.data(), readOnlyCie.size(), &options);
    if (overlapResult != M_CALIBRATION_EXECUTE_FAILED
        || nativeError(readOnlySourceChain.get()).find("overlap") == std::string::npos
        || sourceRaw != originalSourceRaw) {
        throw std::runtime_error("Overlapping read-only-source buffers were not rejected safely");
    }

    std::vector<std::uint8_t> mutableOverlapRaw = sourceRaw;
    const int mutableOverlapResult = M_CalibrationExecute(
        readOnlySourceChain.get(), 4, 4, 16, 3,
        mutableOverlapRaw.data(), mutableOverlapRaw.size(),
        reinterpret_cast<float*>(mutableOverlapRaw.data()), mutableCie.size(), &options);
    if (mutableOverlapResult != M_CALIBRATION_EXECUTE_FAILED
        || nativeError(readOnlySourceChain.get()).find("overlap") == std::string::npos
        || mutableOverlapRaw != sourceRaw) {
        throw std::runtime_error("Overlapping mutable RAW/CIE buffers were not rejected safely");
    }

    constexpr std::uint32_t hugeWidth = 0x80000000U;
    constexpr std::uint32_t hugeHeight = 0x40000000U;
    constexpr std::uint64_t hugeSamples = static_cast<std::uint64_t>(hugeWidth) * hugeHeight * 3U;
    const int cieByteOverflowResult = M_CalibrationExecute(
        readOnlySourceChain.get(), hugeWidth, hugeHeight, 8, 3,
        mutableOverlapRaw.data(), hugeSamples, readOnlyCie.data(), hugeSamples, &options);
    if (cieByteOverflowResult != M_CALIBRATION_EXECUTE_FAILED
        || nativeError(readOnlySourceChain.get()).find("overflows") == std::string::npos) {
        throw std::runtime_error("Mutable calibration accepted an overflowing CIE byte count");
    }

    MCalibrationExecutionOptionsV1 invalidExposure = options;
    invalidExposure.exposureY = 0.0F;
    const int exposureResult = M_CalibrationExecuteToV1(
        readOnlySourceChain.get(), 4, 4, 16, 3,
        sourceRaw.data(), sourceRaw.size(), nullptr, 0,
        readOnlyCie.data(), readOnlyCie.size(), &invalidExposure);
    if (exposureResult != M_CALIBRATION_EXECUTE_FAILED
        || nativeError(readOnlySourceChain.get()).find("exposure") == std::string::npos
        || sourceRaw != originalSourceRaw) {
        throw std::runtime_error("Invalid color-calibration exposure was not rejected safely");
    }

    constexpr int fisheyeWidth = 12;
    constexpr int fisheyeHeight = 27;
    constexpr int middleRow = fisheyeHeight / 2;
    const std::array<std::pair<int, int>, 5> fisheyeCenters{{
        { 6, middleRow },                   // zero offset
        { 4, middleRow - 1 },               // positive X/Y offset
        { 8, middleRow + 2 },               // negative X/Y offset
        { -6, middleRow },                  // positive X offset equals width
        { 6, middleRow + fisheyeHeight },   // negative Y offset equals height
    }};
    for (bool fisheye : { false, true }) {
        for (std::size_t index = 0; index < fisheyeCenters.size(); ++index) {
            const auto [centerX, centerY] = fisheyeCenters[index];
            std::ostringstream calibration;
            calibration
                << "{\"alpha\":0.0,\"cameraMatrix\":[10.0,0.0," << centerX
                << ",0.0,10.0," << centerY
                << ",0.0,0.0,1.0],\"distCoeffs\":[0.01,-0.003,0.0001,0.0002,0.0],"
                << "\"h\":" << fisheyeHeight << ",\"w\":" << fisheyeWidth
                << ",\"useFisheye\":" << (fisheye ? "true" : "false") << "}";
            const auto calibrationFile = directory.path
                / ("distortion_map_" + std::to_string(fisheye) + "_" + std::to_string(index) + ".json");
            writeText(calibrationFile, calibration.str());
            Context context = createContext();
            requireResult(M_CalibrationLoadFileW(context.get(), 11, calibrationFile.c_str()),
                context.get(), "load distortion map equivalence");
            for (int bits : { 8, 16 }) {
                for (int channels : { 1, 3 }) {
                    for (bool roi : { false, true }) {
                        const int width = roi ? 8 : fisheyeWidth;
                        const int height = roi ? 19 : fisheyeHeight;
                        MCalibrationExecutionOptionsV1 options{};
                        options.structSize = sizeof(options);
                        options.interleavedBgr = 1;
                        options.exposureX = options.exposureY = options.exposureZ = 1.0F;
                        if (roi) {
                            options.roiX = 1; options.roiY = 2;
                            options.roiWidth = width; options.roiHeight = height;
                        }
                        std::vector<std::uint8_t> source(width * height * channels * bits / 8);
                        for (std::size_t sample = 0; sample < source.size(); ++sample) {
                            source[sample] = static_cast<std::uint8_t>(sample * 37 + 11);
                        }
                        const auto expected = referenceDistortion(
                            source, width, height, centerX, centerY, bits, channels, fisheye,
                            options.roiX, options.roiY);
                        const auto original = source;
                        auto actual = source;
                        requireResult(M_CalibrationExecute(context.get(), width, height, bits, channels,
                            actual.data(), actual.size(), nullptr, 0, &options), context.get(), "execute distortion maps");
                        if (actual != expected) {
                            throw std::runtime_error("Cached distortion maps changed interpolation or border pixels");
                        }
                        std::fill(actual.begin(), actual.end(), 0xA5);
                        requireResult(M_CalibrationExecuteToV1(context.get(), width, height, bits, channels,
                            source.data(), source.size(), actual.data(), actual.size(), nullptr, 0, &options),
                            context.get(), "execute read-only distortion maps");
                        if (actual != expected || source != original) {
                            throw std::runtime_error("Cached distortion maps changed read-only output or source");
                        }
                    }
                }
            }
        }
    }

    std::vector<std::uint16_t> anglePixels(5 * 5 * 3, 100);
    std::vector<std::uint8_t> angleRaw(anglePixels.size() * sizeof(std::uint16_t));
    std::memcpy(angleRaw.data(), anglePixels.data(), angleRaw.size());
    const std::vector<std::uint8_t> angleSource = angleRaw;
    runOne(15, angleShift, 5, 5, 16, 3, angleRaw);
    verifyReadOnlySingle(15, angleShift, 5, 5, 16, 3, angleSource);
    std::memcpy(anglePixels.data(), angleRaw.data(), angleRaw.size());
    if (anglePixels[(2 * 5 + 2) * 3] != 100
        || !std::all_of(anglePixels.begin(), anglePixels.end(), [](auto value) { return value == 0 || value == 100; })) {
        throw std::runtime_error("AngleShift synthetic output is invalid");
    }

    std::vector<std::uint16_t> fractionalAnglePixels(5 * 5 * 3);
    for (std::size_t index = 0; index < fractionalAnglePixels.size(); ++index) {
        fractionalAnglePixels[index] = static_cast<std::uint16_t>(index + 1);
    }
    const std::vector<std::uint16_t> fractionalAngleSourcePixels = fractionalAnglePixels;
    std::vector<std::uint8_t> fractionalAngleRaw(fractionalAnglePixels.size() * sizeof(std::uint16_t));
    std::memcpy(fractionalAngleRaw.data(), fractionalAnglePixels.data(), fractionalAngleRaw.size());
    runOne(15, fractionalAngleShift, 5, 5, 16, 3, fractionalAngleRaw);
    std::memcpy(fractionalAnglePixels.data(), fractionalAngleRaw.data(), fractionalAngleRaw.size());
    const std::size_t centerPixel = static_cast<std::size_t>(2 * 5 + 2) * 3;
    const std::size_t expectedSourcePixel = static_cast<std::size_t>(3 * 5 + 3) * 3;
    if (!std::equal(
            fractionalAnglePixels.begin() + centerPixel,
            fractionalAnglePixels.begin() + centerPixel + 3,
            fractionalAngleSourcePixels.begin() + expectedSourcePixel)) {
        throw std::runtime_error("AngleShift fractional optical center was truncated");
    }
}

std::vector<std::uint8_t> referenceAngleShift(const RawImage& raw, const nlohmann::json& config)
{
    const double ratio = config.at("interpolate_ratio");
    const int width = static_cast<std::uint16_t>(raw.width * ratio);
    const int height = static_cast<std::uint16_t>(raw.height * ratio);
    const double centerX = config.at("optical_center_x").get<double>() * ratio;
    const double centerY = config.at("optical_center_y").get<double>() * ratio;
    const auto shift = config.at("rowColShift").get<std::array<double, 2>>();
    const std::array<std::vector<double>, 3> coefficients{
        config.at("coeff_b").get<std::vector<double>>(),
        config.at("coeff_g").get<std::vector<double>>(),
        config.at("coeff_r").get<std::vector<double>>() };
    const int type = CV_MAKETYPE(raw.bitsPerChannel == 8 ? CV_8U : CV_16U, 3);
    cv::Mat source(raw.height, raw.width, type, const_cast<std::uint8_t*>(raw.data.data()));
    cv::Mat enlarged;
    // Independent legacy oracle: materialize the entire cubic resize and
    // gather global coordinates without using the tile plan or cached offsets.
    cv::resize(source, enlarged, cv::Size(width, height), 0.0, 0.0, cv::INTER_CUBIC);
    std::vector<std::uint8_t> result(raw.data.size(), 0);
    const std::size_t sampleBytes = raw.bitsPerChannel / 8;
    for (std::uint32_t row = 0; row < raw.height; ++row) {
        for (std::uint32_t column = 0; column < raw.width; ++column) {
            const double dx = column * ratio - centerX, dy = row * ratio - centerY;
            const double radius = std::sqrt(dy * dy + dx * dx);
            for (int channel = 0; channel < 3; ++channel) {
                double correction = 0.0, power = 1.0;
                for (double coefficient : coefficients[channel]) {
                    correction += coefficient * power;
                    power *= radius;
                }
                const int x = static_cast<int>((radius - correction) * (dx / (radius + 1.0e-12)) + centerX - shift[1]);
                const int y = static_cast<int>((radius - correction) * (dy / (radius + 1.0e-12)) + centerY - shift[0]);
                if (x < 0 || x >= width || y < 0 || y >= height || radius > height / 2.0 || radius > width / 2.0) continue;
                const auto destination = (static_cast<std::size_t>(row) * raw.width + column) * 3 + channel;
                std::memcpy(result.data() + destination * sampleBytes,
                    enlarged.ptr(y) + (static_cast<std::size_t>(x) * 3 + channel) * sampleBytes, sampleBytes);
            }
        }
    }
    return result;
}

void runAngleShiftTilingCoverage()
{
    struct RestoreRuntime {
        bool ipp = cv::ipp::useIPP();
        int threads = cv::getNumThreads();
        ~RestoreRuntime() { cv::ipp::setUseIPP(ipp); cv::setNumThreads(threads); }
    } restore;
    TemporaryDirectory directory(std::filesystem::temp_directory_path()
        / ("colorvision_angle_shift_" + std::to_string(GetCurrentProcessId())));
    cv::RNG random(0x29A753);
    int number = 0;
    for (const auto size : { cv::Size(641, 479), cv::Size(131, 129), cv::Size(1, 257), cv::Size(257, 1), cv::Size(1091, 997) }) {
        const bool largeMap = size.width == 1091;
        const int variants = largeMap ? 3 : size.width == 641 ? 5 : 1;
        for (const double ratio : { 1.0, 1.001, 1.5, 2.0, 3.0, 4.0 }) {
            if (largeMap && ratio != 1.0 && ratio != 2.0) continue;
            for (int variant = 0; variant < variants; ++variant) {
                // Unit scale isolates the exact radial boundary from cubic resize rounding.
                if (variant == 3 && ratio != 1.0) continue;
                if (largeMap && ratio == 2.0 && variant != 0) continue;
                const auto path = directory.path / ("angle_" + std::to_string(number++) + ".json");
                nlohmann::json config{
                    { "optical_center_x", size.width / 2.0 + 0.5 },
                    { "optical_center_y", size.height / 2.0 - 0.25 },
                    { "interpolate_ratio", ratio }, { "coefficient_order", 2 },
                    { "target_row", size.height }, { "target_col", size.width },
                    { "coeff_b", { -1.25, -0.08, 0.00001 } },
                    { "coeff_g", { 0.5, -0.04, -0.00002 } },
                    { "coeff_r", { 2.25, 0.06, 0.00001 } },
                    { "rowColShift", { -1.75, 2.5 } } };
                if (largeMap) {
                    // Small displacements let a large map use relative offsets.
                    // At the left edge, green can be invalid while red and blue are valid.
                    config["coeff_b"] = { -2.0, 0.0, 0.0 };
                    config["coeff_g"] = { -14.0, 0.0, 0.0 };
                    config["coeff_r"] = { 4.0, 0.0, 0.0 };
                    config["rowColShift"] = { 0.0, 52.0 };
                }
                if (variant == 1) config["rowColShift"] = { 1.0e6, -1.0e6 }; // Entirely zero output.
                if (variant == 2) {
                    // A nonlocal map exercises the bounded tiling fallback.
                    config["coeff_b"] = config["coeff_g"] = config["coeff_r"] = { -500.0, 5.0, 0.0 };
                }
                if (variant == 3) {
                    // Clip the circle on the right and keep samples exactly on the
                    // radius, including pixels with an invalid blue index only.
                    config["optical_center_x"] = size.width - 1.0;
                    config["optical_center_y"] = size.height / 2.0;
                    config["coeff_b"] = { 1.0e6, 0.0, 0.0 };
                    config["coeff_g"] = { 0.0, 0.0, 0.0 };
                    config["rowColShift"] = { 0.0, 0.0 };
                }
                if (variant == 4) {
                    // The optical circle misses the entire image.
                    config["optical_center_x"] = -2.0 * size.width;
                }
                writeText(path, config.dump());
                Context context = createContext();
                requireResult(M_CalibrationLoadFileW(context.get(), 15, path.c_str()), context.get(), "load angle tile test");
                // Reuse a context across content, thread-count, backend and
                // bit-depth changes: local offsets and scratch must not leak.
                for (int pass = 0; pass < 4; ++pass) {
                    cv::ipp::setUseIPP(pass == 1 ? false : restore.ipp);
                    cv::setNumThreads(pass == 0 ? 1 : 4);
                    const int bits = pass == 2 ? 8 : 16;
                    cv::Mat pixels(size, CV_MAKETYPE(bits == 8 ? CV_8U : CV_16U, 3));
                    random.fill(pixels, cv::RNG::UNIFORM, 0, bits == 8 ? 256 : 65536);
                    if (pass == 3) {
                        for (int row = 0; row < pixels.rows; ++row) {
                            auto* values = pixels.ptr<std::uint16_t>(row);
                            for (int column = 0; column < pixels.cols * 3; ++column)
                                values[column] = (row + column) % 2 == 0 ? 0 : 65535;
                        }
                    }
                    RawImage raw;
                    raw.width = size.width; raw.height = size.height; raw.channels = 3; raw.bitsPerChannel = bits;
                    raw.exposure = { 1.0F, 1.0F, 1.0F };
                    raw.data.assign(pixels.data, pixels.data + pixels.total() * pixels.elemSize());
                    const auto original = raw.data;
                    const auto expected = referenceAngleShift(raw, config);
                    auto actual = raw.data;
                    execute(context.get(), raw, actual);
                    if (actual != expected) throw std::runtime_error("AngleShift map/legacy mismatch: " + path.string() + " pass=" + std::to_string(pass));
                    std::fill(actual.begin(), actual.end(), 0xA5);
                    executeTo(context.get(), raw, raw.data, &actual, nullptr);
                    if (actual != expected || raw.data != original)
                        throw std::runtime_error("AngleShift read-only output or source mismatch");
                }
            }
        }
    }
    std::cout << "angle_shift_exact_cases," << number * 4 << std::endl;
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
void verifyPoiBatchFloatingState(bool preserveNonPositiveValues)
{
    const int width = preserveNonPositiveValues ? 769 : 257;
    const int height = preserveNonPositiveValues ? 701 : 223;
    const std::size_t pixels = static_cast<std::size_t>(width) * height;
    std::vector<float> cie(pixels * 3);
    for (std::size_t i = 0; i < cie.size(); ++i) {
        cie[i] = static_cast<float>((i * 17) % 1021) / 97.0F;
    }
    if (preserveNonPositiveValues) {
        for (std::size_t i = 0; i < pixels; ++i) cie[i] = -cie[i];
    }
    cie[pixels + (height - 31) * width + (width - 37)] = std::numeric_limits<float>::infinity();
    cie[3] = (std::numeric_limits<float>::denorm_min)();
    const int stepX = preserveNonPositiveValues ? 280 : 90;
    const int stepY = preserveNonPositiveValues ? 250 : 75;
    const int regionWidth = preserveNonPositiveValues ? 443 : 99;
    const int regionHeight = preserveNonPositiveValues ? 391 : 95;
    std::array<MPoiRequestV1, 9> requests;
    for (std::size_t i = 0; i < requests.size(); ++i) {
        requests[i] = {i % 2 == 0 ? 2 : 1, 35 + static_cast<int>(i % 3) * stepX,
            35 + static_cast<int>(i / 3) * stepY, regionWidth, regionHeight};
    }
    struct RestoreThreads {
        int original = cv::getNumThreads();
        ~RestoreThreads() { cv::setNumThreads(original); }
    } threads;
    cv::setNumThreads(4);
    MPoiOptionsV2 options{};
    options.structSize = sizeof(options);
    options.flags = preserveNonPositiveValues ? M_POI_OPTION_PRESERVE_NON_POSITIVE_VALUES : M_POI_OPTION_PERCENT_THRESHOLD;
    options.xyzChannel = 1;
    options.maxPercent = 0.25F;
    options.threshold = 0.65F;
    const int firstMode = preserveNonPositiveValues ? 0 : 1;
    const int lastMode = preserveNonPositiveValues ? 0 : 3;
    for (int mode = firstMode; mode <= lastMode; ++mode) {
        options.filterMode = mode;
        for (unsigned control : {0U, static_cast<unsigned>(_MM_ROUND_DOWN), 0x8040U}) {
            std::array<MPoiResultV1, requests.size()> serial{}, batch{};
            const unsigned original = _mm_getcsr();
            const unsigned initial = _MM_MASK_MASK | _MM_EXCEPT_DIV_ZERO | control;
            _mm_setcsr(initial);
            bool success = true;
            for (std::size_t i = 0; i < requests.size(); ++i) {
                success &= M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(), &requests[i],
                    1, &options, &serial[i]) == M_POI_OK;
            }
            const unsigned serialState = _mm_getcsr();
            _mm_setcsr(initial);
            success &= M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(), requests.data(),
                static_cast<std::uint32_t>(requests.size()), &options, batch.data()) == M_POI_OK;
            const unsigned batchState = _mm_getcsr();
            _mm_setcsr(original);
            if (!success || batchState != serialState || std::memcmp(serial.data(), batch.data(), sizeof(batch)) != 0)
                throw std::runtime_error("POI batch differs from independent requests or their floating-point state");
        }
    }
    std::cout << (preserveNonPositiveValues ? "poi_unfiltered_batch_exact_cases,3" : "poi_percent_batch_exact_cases,9") << std::endl;
}
#endif

void runPoiV2SyntheticCoverage()
{
#if defined(_M_X64) && !defined(_M_ARM64EC)
    verifyPoiBatchFloatingState(false);
    verifyPoiBatchFloatingState(true);
#endif
    constexpr int width = 5;
    constexpr int height = 5;
    constexpr std::size_t pixels = width * height;
    std::array<float, pixels * 3> cie{};
    for (std::size_t index = 0; index < pixels; ++index) {
        cie[index] = static_cast<float>(index + 1);
        cie[pixels + index] = static_cast<float>(101 + index);
        cie[pixels * 2 + index] = static_cast<float>(201 + index);
    }
    std::array<MPoiRequestV1, 2> requests{{
        { 1, 2, 2, 2, 2 },
        { 2, 2, 2, 2, 2 },
    }};
    std::array<MPoiResultV1, 2> v1{};
    std::array<MPoiResultV1, 2> v2{};
    if (M_CalculatePoiBatchV1(width, height, 32, 3, cie.data(), cie.size(),
            requests.data(), static_cast<std::uint32_t>(requests.size()), v1.data()) != M_POI_OK) {
        throw std::runtime_error("POI V1 synthetic setup failed");
    }
    MPoiOptionsV2 options{};
    options.structSize = sizeof(options);
    options.maxPercent = 0.2F;
    options.scaleX = 1;
    options.scaleY = 1;
    options.scaleZ = 1;
    if (M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(),
            requests.data(), static_cast<std::uint32_t>(requests.size()), &options, v2.data()) != M_POI_OK
        || std::memcmp(v1.data(), v2.data(), sizeof(v1)) != 0) {
        throw std::runtime_error("POI V2 default path differs from V1");
    }

    options.filterMode = 2;
    options.xyzChannel = 1;
    options.threshold = 113;
    if (M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(),
            requests.data(), static_cast<std::uint32_t>(requests.size()), &options, v2.data()) != M_POI_OK) {
        throw std::runtime_error("POI V2 XYZ-mask path failed");
    }
    if (v2[0].X != 15.0F || v2[0].Y != 115.0F || v2[0].Z != 215.0F) {
        throw std::runtime_error("POI V2 XYZ-mask common selection is incorrect");
    }

    std::array<MPoiRequestV1, 2> reversedRequests{{ requests[1], requests[0] }};
    std::array<MPoiResultV1, 2> reversedResults{};
    if (M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(),
            reversedRequests.data(), static_cast<std::uint32_t>(reversedRequests.size()),
            &options, reversedResults.data()) != M_POI_OK
        || std::memcmp(&v2[0], &reversedResults[1], sizeof(MPoiResultV1)) != 0
        || std::memcmp(&v2[1], &reversedResults[0], sizeof(MPoiResultV1)) != 0) {
        throw std::runtime_error("POI V2 XYZ-mask result depends on request order");
    }

    options.flags = M_POI_OPTION_PERCENT_THRESHOLD;
    options.threshold = 1.0F;
    options.maxPercent = 0.5F;
    if (M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(),
            requests.data(), static_cast<std::uint32_t>(requests.size()), &options, v2.data()) != M_POI_OK
        || v2[0].X != 15.0F || v2[0].Y != 115.0F || v2[0].Z != 215.0F
        || v2[1].X != 18.0F || v2[1].Y != 118.0F || v2[1].Z != 218.0F) {
        throw std::runtime_error("POI V2 percent XYZ-mask selected-plane threshold is incorrect");
    }
    if (M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(),
            reversedRequests.data(), static_cast<std::uint32_t>(reversedRequests.size()),
            &options, reversedResults.data()) != M_POI_OK
        || std::memcmp(&v2[0], &reversedResults[1], sizeof(MPoiResultV1)) != 0
        || std::memcmp(&v2[1], &reversedResults[0], sizeof(MPoiResultV1)) != 0) {
        throw std::runtime_error("POI V2 percent XYZ-mask result depends on request order");
    }

    MPoiOptionsV2 invalid = options;
    invalid.flags = 0x80000000U;
    if (M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(),
            requests.data(), static_cast<std::uint32_t>(requests.size()), &invalid, v2.data()) != M_POI_INVALID_ARGUMENT) {
        throw std::runtime_error("POI V2 accepted an unknown options flag");
    }

    std::array<float, pixels> luminance{};
    for (std::size_t index = 0; index < pixels; ++index) luminance[index] = static_cast<float>(index + 1);
    MPoiRequestV1 point{ 0, 2, 2, 1, 1 };
    MPoiResultV1 luminanceResult{};
    for (const auto [filterMode, expected] : std::array<std::pair<int, float>, 3>{ {
        { 1, 15.0F }, { 2, 15.0F }, { 3, 9.0F }
    } }) {
        options = {};
        options.structSize = sizeof(options);
        options.filterMode = filterMode;
        options.threshold = 13.0F;
        options.maxPercent = 0.2F;
        if (M_CalculatePoiBatchV2(width, height, 32, 1, luminance.data(), luminance.size(),
                &point, 1, &options, &luminanceResult) != M_POI_OK
            || luminanceResult.Y != expected) {
            throw std::runtime_error("POI V2 one-channel filter result is incorrect");
        }
    }

    options = {};
    options.structSize = sizeof(options);
    options.flags = M_POI_OPTION_PERCENT_THRESHOLD;
    options.filterMode = 1;
    options.threshold = 1.0F;
    options.maxPercent = 0.5F;
    if (M_CalculatePoiBatchV2(width, height, 32, 1, luminance.data(), luminance.size(),
            &point, 1, &options, &luminanceResult) != M_POI_OK
        || luminanceResult.Y != 15.0F) {
        throw std::runtime_error("POI V2 one-channel percent filter result is incorrect");
    }

    constexpr std::array<float, 4> levels{1.0F, 2.0F, 3.0F, 5.0F};
    std::array<float, 128> closeValues;
    for (std::size_t i = 0; i < closeValues.size(); ++i) closeValues[i] = levels[i % levels.size()];
    const MPoiRequestV1 closeRectangle{2, 8, 4, 16, 8};
    if (M_CalculatePoiBatchV2(16, 8, 32, 1, closeValues.data(), closeValues.size(),
            &closeRectangle, 1, &options, &luminanceResult) != M_POI_OK || luminanceResult.Y != 5.0F) {
        throw std::runtime_error("POI V2 large exact top-percent selection changed the accepted points");
    }

    constexpr int bucketWidth = 1024, bucketHeight = 520;
    constexpr std::array<float, 8> bucketLevels{-100.0F, 16.0F, 64.0F, 65.0F, 65.125F, 65.25F, 65.375F, 96.0F};
    std::vector<float> bucketedValues(bucketWidth * bucketHeight);
    for (std::size_t i = 0; i < bucketedValues.size(); ++i) bucketedValues[i] = bucketLevels[i % bucketLevels.size()];
    const MPoiRequestV1 bucketRectangle{2, bucketWidth / 2, bucketHeight / 2, bucketWidth, bucketHeight};
    auto bucketOptions = options;
    bucketOptions.maxPercent = 5.0F / 16.0F;
    // This selects all 96 and 65.375 samples and half of the tied 65.25 samples.
    constexpr float bucketTopMean = static_cast<float>((96.0 + 65.375 + 0.5 * 65.25) / 2.5);
    bucketOptions.threshold = std::nextafter(65.125F / bucketTopMean, 1.0F);
    const float expectedCutoff = bucketOptions.threshold * bucketTopMean;
    double acceptedSum = 0.0;
    int acceptedCount = 0;
    for (float level : bucketLevels) {
        if (level < expectedCutoff) continue;
        acceptedSum += level;
        ++acceptedCount;
    }
    if (M_CalculatePoiBatchV2(bucketWidth, bucketHeight, 32, 1, bucketedValues.data(), bucketedValues.size(),
            &bucketRectangle, 1, &bucketOptions, &luminanceResult) != M_POI_OK
        || luminanceResult.Y != static_cast<float>(acceptedSum / acceptedCount)) {
        throw std::runtime_error("POI V2 bucketed top-percent selection changed the cutoff around a tied rank");
    }

    // Descending addition leaves a halfway Float32 threshold at 1. An
    // unordered sum can move it above 1 and exclude the qualifying sample.
    std::array<float, 64> wideValues;
    wideValues.fill(0x1p-50F);
    wideValues[61] = 0x1p-18F;
    wideValues[62] = 1.0F;
    wideValues[63] = 63.0F;
    const MPoiRequestV1 wideRectangle{2, 4, 4, 8, 8};
    options.maxPercent = 1.0F;
    if (M_CalculatePoiBatchV2(8, 8, 32, 1, wideValues.data(), wideValues.size(),
            &wideRectangle, 1, &options, &luminanceResult) != M_POI_OK || luminanceResult.Y != 32.0F) {
        throw std::runtime_error("POI V2 wide-range top-percent threshold lost the original summation order");
    }

    constexpr int maskWidth = 263, maskHeight = 2;
    constexpr std::size_t maskPixels = maskWidth * maskHeight;
    std::array<float, maskPixels * 3> maskedCie{};
    std::fill_n(maskedCie.data() + maskPixels, maskPixels, -1.0F);
    constexpr std::array<std::size_t, 6> selectedPixels{ 0, 1, 8, 9, 17, maskWidth - 1 };
    constexpr std::array<float, 6> selectedValues{ 1.0e30F, 1.0F, -1.0e30F, 7.0F, 6.0F, 5.0F };
    for (std::size_t i = 0; i < selectedPixels.size(); ++i) {
        const auto pixel = selectedPixels[i];
        maskedCie[pixel] = selectedValues[i];
        maskedCie[maskPixels + pixel] = 1.0F;
        maskedCie[2 * maskPixels + pixel] = 42.0F;
    }
    maskedCie[maskPixels + 17] = std::numeric_limits<float>::quiet_NaN();
    const MPoiRequestV1 maskRectangle{ 2, maskWidth / 2, maskHeight / 2, maskWidth, maskHeight };
    MPoiOptionsV2 maskOptions{};
    maskOptions.structSize = sizeof(maskOptions);
    maskOptions.filterMode = 2;
    maskOptions.xyzChannel = 1;
    MPoiResultV1 maskedResult{};
    // The shared mask includes unordered comparisons and the last partial group.
    // Raster-order addition loses 1 between the large terms before the cancellation.
    if (M_CalculatePoiBatchV2(maskWidth, maskHeight, 32, 3, maskedCie.data(), maskedCie.size(),
            &maskRectangle, 1, &maskOptions, &maskedResult) != M_POI_OK
        || maskedResult.X != 3.0F || !std::isnan(maskedResult.Y) || maskedResult.Z != 42.0F) {
        throw std::runtime_error("POI V2 shared mask changed sample membership or raster-order addition");
    }

    constexpr int sumWidth = 1025, sumHeight = 512;
    constexpr std::size_t sumPixels = sumWidth * sumHeight;
    std::vector<float> orderedCie(3 * sumPixels);
    orderedCie[0] = 1.0e30F;
    orderedCie[1] = 1.0F;
    orderedCie[4] = -1.0e30F;
    orderedCie[5] = 7.0F;
    orderedCie[sumWidth - 1] = 5.0F;
    float* orderedY = orderedCie.data() + sumPixels;
    orderedY[0] = 1.0e30F;
    orderedY[1] = 2.0F;
    orderedY[4] = -1.0e30F;
    orderedY[5] = 13.0F;
    orderedY[sumWidth - 1] = 3.0F;
    orderedCie.back() = 11.0F;
    const MPoiRequestV1 sumRectangle{ 2, sumWidth / 2, sumHeight / 2, sumWidth, sumHeight };
    MPoiResultV1 orderedResult{}, orderedYResult{};
    // The original raster order loses the small terms between the large ones.
    // Odd row widths also keep the final sample outside the four-wide groups.
    if (M_CalculatePoiBatchV1(sumWidth, sumHeight, 32, 3, orderedCie.data(), orderedCie.size(),
            &sumRectangle, 1, &orderedResult) != M_POI_OK
        || M_CalculatePoiBatchV1(sumWidth, sumHeight, 32, 1, orderedY, sumPixels,
            &sumRectangle, 1, &orderedYResult) != M_POI_OK
        || orderedResult.X != static_cast<float>(12.0 / sumPixels)
        || orderedResult.Y != static_cast<float>(16.0 / sumPixels)
        || orderedResult.Z != static_cast<float>(11.0 / sumPixels)
        || orderedYResult.Y != orderedResult.Y) {
        throw std::runtime_error("Unfiltered POI changed its rectangular raster-order sums");
    }

    options = {};
    options.structSize = sizeof(options);
    options.flags = M_POI_OPTION_APPLY_MNP;
    options.filterMode = 1;
    options.threshold = 13.0F;
    options.scaleX = 2.0F;
    options.scaleY = 3.0F;
    options.scaleZ = 4.0F;
    MPoiResultV1 filteredMnp{};
    if (M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(),
            &point, 1, &options, &filteredMnp) != M_POI_OK
        || filteredMnp.X != 30.0F || filteredMnp.Y != 339.0F || filteredMnp.Z != 852.0F) {
        throw std::runtime_error("POI V2 filter plus MNP result is incorrect");
    }

    options = {};
    options.structSize = sizeof(options);
    options.flags = M_POI_OPTION_APPLY_MNP;
    options.scaleX = 10;
    options.scaleY = 20;
    options.scaleZ = 30;
    if (M_CalculatePoiBatchV2(width, height, 32, 1, luminance.data(), luminance.size(),
            &point, 1, &options, &luminanceResult) != M_POI_OK
        || luminanceResult.Y != 13.0F) {
        throw std::runtime_error("POI V2 incorrectly applies MNP to one-channel CIE");
    }

    const std::array<MPoiRequestV1, 4> boundaryRequests{{
        { 1, 0, 0, 7, 7 },
        { 1, width - 1, height - 1, 7, 7 },
        { 2, 0, height - 1, 8, 6 },
        { 2, width - 1, 0, 8, 6 },
    }};
    std::array<MPoiResultV1, boundaryRequests.size()> boundaryResults{};
    if (M_CalculatePoiBatchV1(width, height, 32, 3, cie.data(), cie.size(),
            boundaryRequests.data(), static_cast<std::uint32_t>(boundaryRequests.size()), boundaryResults.data()) != M_POI_OK
        || std::fabs(boundaryResults[0].X - 8.384615F) > 0.0001F
        || std::fabs(boundaryResults[1].X - 17.615385F) > 0.0001F
        || boundaryResults[2].X != 15.5F || boundaryResults[3].X != 10.5F) {
        throw std::runtime_error("POI V1 boundary ROI clipping changed");
    }

    const MPoiRequestV1 latticeCircle{ 1, 0, 0, 10, 10 };
    options = {};
    options.structSize = sizeof(options);
    options.filterMode = 1;
    if (M_CalculatePoiBatchV1(width, height, 32, 3, cie.data(), cie.size(), &latticeCircle, 1, v1.data()) != M_POI_OK
        || M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(), &latticeCircle, 1, &options, v2.data()) != M_POI_OK
        || v1[0].X != static_cast<float>(256.0 / 22.0) || v2[0].X != 12.5F) {
        throw std::runtime_error("POI circle sampling changed at the clipped 3-4-5 boundary");
    }

    std::array<MPoiRequestV1, 1> invalidRequest{{ { 2, -1, 0, 1, 1 } }};
    std::array<MPoiResultV1, 1> unchanged{};
    std::memset(unchanged.data(), 0x5A, sizeof(unchanged));
    const auto unchangedBefore = unchanged;
    if (M_CalculatePoiBatchV1(width, height, 32, 3, cie.data(), cie.size(),
            invalidRequest.data(), 1, unchanged.data()) != M_POI_INVALID_ARGUMENT
        || std::memcmp(unchanged.data(), unchangedBefore.data(), sizeof(unchanged)) != 0) {
        throw std::runtime_error("POI V1 invalid request changed output");
    }

    options = {};
    options.structSize = sizeof(options);
    options.filterMode = 1;
    options.threshold = std::numeric_limits<float>::quiet_NaN();
    if (M_CalculatePoiBatchV2(width, height, 32, 3, cie.data(), cie.size(),
            requests.data(), static_cast<std::uint32_t>(requests.size()), &options, v2.data()) != M_POI_INVALID_ARGUMENT) {
        throw std::runtime_error("POI V2 accepted a NaN threshold");
    }
}

using CalculatePoiBatchV1 = int(__cdecl*)(
    std::int32_t, std::int32_t, std::int32_t, std::int32_t,
    const float*, std::uint64_t, const MPoiRequestV1*, std::uint32_t, MPoiResultV1*);
using CalculatePoiBatchV2 = int(__cdecl*)(
    std::int32_t, std::int32_t, std::int32_t, std::int32_t,
    const float*, std::uint64_t, const MPoiRequestV1*, std::uint32_t, const MPoiOptionsV2*, MPoiResultV1*);

struct PoiBatchExports {
    CalculatePoiBatchV1 v1 = nullptr;
    CalculatePoiBatchV2 v2 = nullptr;
};

PoiBatchExports loadPoiBatchExports(HMODULE module)
{
    PoiBatchExports exports{
        reinterpret_cast<CalculatePoiBatchV1>(GetProcAddress(module, "M_CalculatePoiBatchV1")),
        reinterpret_cast<CalculatePoiBatchV2>(GetProcAddress(module, "M_CalculatePoiBatchV2")),
    };
    if (exports.v1 == nullptr || exports.v2 == nullptr) {
        throw std::runtime_error("POI baseline DLL is missing a batch export");
    }
    return exports;
}

void requirePoiResultsEqual(
    const std::vector<MPoiResultV1>& expected,
    const std::vector<MPoiResultV1>& actual,
    std::string_view label)
{
    if (expected.size() != actual.size()
        || std::memcmp(expected.data(), actual.data(), expected.size() * sizeof(MPoiResultV1)) != 0) {
        float maxDifference = 0.0F;
        for (std::size_t index = 0; index < expected.size() * 9; ++index) {
            const float expectedValue = reinterpret_cast<const float*>(expected.data())[index];
            const float actualValue = reinterpret_cast<const float*>(actual.data())[index];
            if (std::isfinite(expectedValue) && std::isfinite(actualValue)) {
                maxDifference = (std::max)(maxDifference, std::fabs(expectedValue - actualValue));
            }
        }
        throw std::runtime_error("POI baseline result mismatch for " + std::string(label)
            + "; max finite difference=" + std::to_string(maxDifference));
    }
}

std::vector<MPoiRequestV1> makePoiBenchmarkRequests(int width, int height, std::size_t count)
{
    const std::array<MPoiRequestV1, 9> boundaryRequests{{
        { 0, 0, 0, 1, 1 },
        { 1, 0, 0, 95, 95 },
        { 2, 0, height - 1, 96, 80 },
        { 1, width - 1, height - 1, 95, 95 },
        { 2, width - 1, 0, 96, 80 },
        { 0, width / 2, height / 2, 1, 1 },
        { 1, width / 2, height / 2, 79, 79 },
        { 2, width / 2, height / 2, 96, 80 },
        { 2, 1, 1, 192, 128 },
    }};

    std::vector<MPoiRequestV1> requests;
    requests.reserve(count);
    for (std::size_t index = 0; index < count; ++index) {
        if (index < boundaryRequests.size()) {
            requests.push_back(boundaryRequests[index]);
            continue;
        }
        const int type = static_cast<int>(index % 3);
        const int x = static_cast<int>((index * 37U) % static_cast<std::size_t>(width));
        const int y = static_cast<int>((index * 61U) % static_cast<std::size_t>(height));
        const int size = 47 + static_cast<int>((index % 4) * 16U);
        requests.push_back({ type, x, y, type == 0 ? 1 : size, type == 2 ? size - 8 : size });
    }
    return requests;
}

double millisecondsSince(const std::chrono::steady_clock::time_point& start)
{
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - start).count();
}

template <typename Call>
double measurePoiWarmAverage(Call&& call, std::size_t iterations)
{
    const auto start = std::chrono::steady_clock::now();
    for (std::size_t iteration = 0; iteration < iterations; ++iteration) call();
    return millisecondsSince(start) / static_cast<double>(iterations);
}

} // namespace

bool RunPoiBatchBaselineComparison(const std::filesystem::path& baselineDll)
{
    HMODULE baselineModule = nullptr;
    try {
        constexpr int width = 640;
        constexpr int height = 480;
        constexpr std::size_t largeRequestCount = 384;
        constexpr std::size_t warmIterations = 80;
        const auto setupStart = std::chrono::steady_clock::now();
        const std::size_t pixels = static_cast<std::size_t>(width) * height;
        std::vector<float> xyz(pixels * 3);
        std::vector<float> gray(pixels);
        for (std::size_t index = 0; index < pixels; ++index) {
            const float value = 0.1F + static_cast<float>((index * 17U) % 1009U) / 100.0F;
            xyz[index] = value;
            xyz[pixels + index] = value * 1.2F + 0.01F;
            xyz[pixels * 2 + index] = value * 0.8F + 0.02F;
            gray[index] = value;
        }
        xyz[0] = std::numeric_limits<float>::quiet_NaN();
        xyz[pixels + pixels / 2] = std::numeric_limits<float>::infinity();
        gray[pixels - 1] = -std::numeric_limits<float>::infinity();
        const std::vector<MPoiRequestV1> smallRequests = makePoiBenchmarkRequests(width, height, 9);
        const std::vector<MPoiRequestV1> largeRequests = makePoiBenchmarkRequests(width, height, largeRequestCount);
        const double setupMs = millisecondsSince(setupStart);

        const auto moduleLoadStart = std::chrono::steady_clock::now();
        baselineModule = LoadLibraryExW(baselineDll.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        if (baselineModule == nullptr) {
            throw std::runtime_error("Unable to load POI baseline DLL: " + std::to_string(GetLastError()));
        }
        const PoiBatchExports baseline = loadPoiBatchExports(baselineModule);
        const double baselineLoadMs = millisecondsSince(moduleLoadStart);
        const PoiBatchExports current{ M_CalculatePoiBatchV1, M_CalculatePoiBatchV2 };

#if defined(_M_X64) && !defined(_M_ARM64EC)
        // Downward rounding puts this chromaticity on the repeated spectral endpoint.
        // The degenerate intersections raise the masked invalid-operation flag.
        const std::array<float, 3> spectralEndpoint{
            -2.1653988824255066e-07F, 0.38976341485977173F, 0.6102368235588074F
        };
        const MPoiRequestV1 singlePoint{ 0, 0, 0, 1, 1 };
        MPoiOptionsV2 endpointOptions{};
        endpointOptions.structSize = sizeof(endpointOptions);
        endpointOptions.flags = M_POI_OPTION_PRESERVE_NON_POSITIVE_VALUES;
        const auto calculateEndpoint = [&](CalculatePoiBatchV2 calculate, MPoiResultV1& result) {
            const unsigned original = _mm_getcsr();
            _mm_setcsr(_MM_MASK_MASK | _MM_ROUND_DOWN);
            const int status = calculate(1, 1, 32, 3, spectralEndpoint.data(), spectralEndpoint.size(),
                &singlePoint, 1, &endpointOptions, &result);
            const unsigned state = _mm_getcsr();
            _mm_setcsr(original);
            return std::pair{ status, state };
        };
        MPoiResultV1 expectedEndpoint{}, actualEndpoint{};
        const auto expectedStatus = calculateEndpoint(baseline.v2, expectedEndpoint);
        const auto actualStatus = calculateEndpoint(current.v2, actualEndpoint);
        if (expectedStatus.first != M_POI_OK || (expectedStatus.second & _MM_EXCEPT_INVALID) == 0
            || expectedStatus != actualStatus || expectedEndpoint.wave != -99.0F
            || std::memcmp(&expectedEndpoint, &actualEndpoint, sizeof(actualEndpoint)) != 0) {
            throw std::runtime_error("POI V2 repeated spectral endpoint differs from baseline");
        }
#endif

        auto compareV1 = [&](std::string_view label, const std::vector<float>& data, int channels,
                             const std::vector<MPoiRequestV1>& requests) {
            std::vector<MPoiResultV1> expected(requests.size());
            std::vector<MPoiResultV1> actual(requests.size());
            const int expectedResult = baseline.v1(width, height, 32, channels, data.data(), data.size(),
                requests.data(), static_cast<std::uint32_t>(requests.size()), expected.data());
            const int actualResult = current.v1(width, height, 32, channels, data.data(), data.size(),
                requests.data(), static_cast<std::uint32_t>(requests.size()), actual.data());
            if (expectedResult != actualResult || actualResult != M_POI_OK) {
                throw std::runtime_error("POI V1 return-code mismatch for " + std::string(label));
            }
            requirePoiResultsEqual(expected, actual, label);
        };

        auto compareV2 = [&](std::string_view label, const std::vector<float>& data, int channels,
                             const std::vector<MPoiRequestV1>& requests, const MPoiOptionsV2& options) {
            std::vector<MPoiResultV1> expected(requests.size());
            std::vector<MPoiResultV1> actual(requests.size());
            const int expectedResult = baseline.v2(width, height, 32, channels, data.data(), data.size(),
                requests.data(), static_cast<std::uint32_t>(requests.size()), &options, expected.data());
            const int actualResult = current.v2(width, height, 32, channels, data.data(), data.size(),
                requests.data(), static_cast<std::uint32_t>(requests.size()), &options, actual.data());
            if (expectedResult != actualResult || actualResult != M_POI_OK) {
                throw std::runtime_error("POI V2 return-code mismatch for " + std::string(label));
            }
            requirePoiResultsEqual(expected, actual, label);
        };

        std::vector<MPoiResultV1> baselineFirst(largeRequests.size());
        const auto baselineFirstStart = std::chrono::steady_clock::now();
        if (baseline.v1(width, height, 32, 3, xyz.data(), xyz.size(), largeRequests.data(),
                static_cast<std::uint32_t>(largeRequests.size()), baselineFirst.data()) != M_POI_OK) {
            throw std::runtime_error("Baseline POI V1 cold call failed");
        }
        const double baselineFirstMs = millisecondsSince(baselineFirstStart);
        std::vector<MPoiResultV1> currentFirst(largeRequests.size());
        const auto currentFirstStart = std::chrono::steady_clock::now();
        if (current.v1(width, height, 32, 3, xyz.data(), xyz.size(), largeRequests.data(),
                static_cast<std::uint32_t>(largeRequests.size()), currentFirst.data()) != M_POI_OK) {
            throw std::runtime_error("Current POI V1 cold call failed");
        }
        const double currentFirstMs = millisecondsSince(currentFirstStart);
        requirePoiResultsEqual(baselineFirst, currentFirst, "v1_xyz_large_first_call");

        compareV1("v1_gray_small_boundary_nan_inf", gray, 1, smallRequests);
        compareV1("v1_gray_large", gray, 1, largeRequests);
        compareV1("v1_xyz_small_boundary_nan_inf", xyz, 3, smallRequests);
        compareV1("v1_xyz_large", xyz, 3, largeRequests);

        MPoiOptionsV2 options{};
        options.structSize = sizeof(options);
        options.maxPercent = 0.25F;
        options.scaleX = 1.0F;
        options.scaleY = 1.0F;
        options.scaleZ = 1.0F;
        compareV2("v2_default_xyz", xyz, 3, largeRequests, options);
        options.filterMode = 1;
        options.threshold = 1.0F;
        compareV2("v2_value_filter_xyz", xyz, 3, largeRequests, options);
        options.filterMode = 2;
        options.xyzChannel = 1;
        compareV2("v2_xyz_filter_xyz", xyz, 3, largeRequests, options);
        options.filterMode = 3;
        options.xyzChannel = 0;
        compareV2("v2_no_area_filter_xyz", xyz, 3, largeRequests, options);
        options.flags = M_POI_OPTION_PERCENT_THRESHOLD;
        options.filterMode = 1;
        options.threshold = 0.8F;
        compareV2("v2_percent_value_filter_xyz", xyz, 3, smallRequests, options);
        options.filterMode = 2;
        options.xyzChannel = 0;
        compareV2("v2_percent_xyz_filter_xyz", xyz, 3, smallRequests, options);
        options.flags = 0;
        options.filterMode = 1;
        options.threshold = 1.0F;
        compareV2("v2_value_filter_gray", gray, 1, largeRequests, options);
        options.filterMode = 2;
        options.xyzChannel = 0;
        compareV2("v2_xyz_filter_gray", gray, 1, largeRequests, options);
        options.filterMode = 3;
        compareV2("v2_no_area_filter_gray", gray, 1, largeRequests, options);

        std::vector<MPoiRequestV1> invalidRequests = smallRequests;
        invalidRequests[0].x = -1;
        std::array<MPoiResultV1, 9> invalidExpected{};
        std::array<MPoiResultV1, 9> invalidActual{};
        std::memset(invalidExpected.data(), 0xA5, sizeof(invalidExpected));
        std::memset(invalidActual.data(), 0xA5, sizeof(invalidActual));
        const int invalidV1Expected = baseline.v1(width, height, 32, 3, xyz.data(), xyz.size(),
            invalidRequests.data(), static_cast<std::uint32_t>(invalidRequests.size()), invalidExpected.data());
        const int invalidV1Actual = current.v1(width, height, 32, 3, xyz.data(), xyz.size(),
            invalidRequests.data(), static_cast<std::uint32_t>(invalidRequests.size()), invalidActual.data());
        if (invalidV1Expected != M_POI_INVALID_ARGUMENT || invalidV1Actual != invalidV1Expected
            || std::memcmp(invalidExpected.data(), invalidActual.data(), sizeof(invalidExpected)) != 0) {
            throw std::runtime_error("POI V1 invalid-request behavior differs from baseline");
        }
        options = {};
        options.structSize = sizeof(options);
        options.filterMode = 1;
        options.threshold = std::numeric_limits<float>::quiet_NaN();
        const int invalidV2Expected = baseline.v2(width, height, 32, 3, xyz.data(), xyz.size(),
            smallRequests.data(), static_cast<std::uint32_t>(smallRequests.size()), &options, invalidExpected.data());
        const int invalidV2Actual = current.v2(width, height, 32, 3, xyz.data(), xyz.size(),
            smallRequests.data(), static_cast<std::uint32_t>(smallRequests.size()), &options, invalidActual.data());
        if (invalidV2Expected != M_POI_INVALID_ARGUMENT || invalidV2Actual != invalidV2Expected
            || std::memcmp(invalidExpected.data(), invalidActual.data(), sizeof(invalidExpected)) != 0) {
            throw std::runtime_error("POI V2 invalid-options behavior differs from baseline");
        }

        options = {};
        options.structSize = sizeof(options);
        options.filterMode = 2;
        options.xyzChannel = 1;
        options.threshold = 1.0F;
        options.maxPercent = 0.25F;
        options.scaleX = 1.0F;
        options.scaleY = 1.0F;
        options.scaleZ = 1.0F;
        std::vector<MPoiResultV1> baselineWarm(largeRequests.size());
        std::vector<MPoiResultV1> currentWarm(largeRequests.size());
        const auto callBaselineV1 = [&] {
            if (baseline.v1(width, height, 32, 3, xyz.data(), xyz.size(), largeRequests.data(),
                    static_cast<std::uint32_t>(largeRequests.size()), baselineWarm.data()) != M_POI_OK) {
                throw std::runtime_error("Baseline POI V1 warm call failed");
            }
        };
        const auto callCurrentV1 = [&] {
            if (current.v1(width, height, 32, 3, xyz.data(), xyz.size(), largeRequests.data(),
                    static_cast<std::uint32_t>(largeRequests.size()), currentWarm.data()) != M_POI_OK) {
                throw std::runtime_error("Current POI V1 warm call failed");
            }
        };
        const auto callBaselineFiltered = [&] {
            if (baseline.v2(width, height, 32, 3, xyz.data(), xyz.size(), largeRequests.data(),
                    static_cast<std::uint32_t>(largeRequests.size()), &options, baselineWarm.data()) != M_POI_OK) {
                throw std::runtime_error("Baseline filtered POI warm call failed");
            }
        };
        const auto callCurrentFiltered = [&] {
            if (current.v2(width, height, 32, 3, xyz.data(), xyz.size(), largeRequests.data(),
                    static_cast<std::uint32_t>(largeRequests.size()), &options, currentWarm.data()) != M_POI_OK) {
                throw std::runtime_error("Current filtered POI warm call failed");
            }
        };
        callBaselineV1();
        callCurrentV1();
        callBaselineFiltered();
        callCurrentFiltered();
        requirePoiResultsEqual(baselineWarm, currentWarm, "v2_xyz_filter_warm");
        const double baselineV1WarmMs = measurePoiWarmAverage(callBaselineV1, warmIterations);
        const double currentV1WarmMs = measurePoiWarmAverage(callCurrentV1, warmIterations);
        const double baselineFilteredWarmMs = measurePoiWarmAverage(callBaselineFiltered, warmIterations);
        const double currentFilteredWarmMs = measurePoiWarmAverage(callCurrentFiltered, warmIterations);

        std::cout << std::fixed << std::setprecision(4);
        std::cout << "poi_batch_benchmark,setup_data_requests_ms," << setupMs << std::endl;
        std::cout << "poi_batch_benchmark,baseline_module_load_ms," << baselineLoadMs << std::endl;
        std::cout << "poi_batch_benchmark,requests_small," << smallRequests.size() << std::endl;
        std::cout << "poi_batch_benchmark,requests_large," << largeRequests.size() << std::endl;
        std::cout << "poi_batch_benchmark,warm_iterations," << warmIterations << std::endl;
        std::cout << "poi_batch_benchmark,v1_xyz_large_first_baseline_ms," << baselineFirstMs << std::endl;
        std::cout << "poi_batch_benchmark,v1_xyz_large_first_current_ms," << currentFirstMs << std::endl;
        std::cout << "poi_batch_benchmark,v1_xyz_large_warm_baseline_ms," << baselineV1WarmMs << std::endl;
        std::cout << "poi_batch_benchmark,v1_xyz_large_warm_current_ms," << currentV1WarmMs << std::endl;
        std::cout << "poi_batch_benchmark,v2_xyz_filter_large_warm_baseline_ms," << baselineFilteredWarmMs << std::endl;
        std::cout << "poi_batch_benchmark,v2_xyz_filter_large_warm_current_ms," << currentFilteredWarmMs << std::endl;
        std::cout << "poi_batch_benchmark,max_result_difference,0" << std::endl;
        FreeLibrary(baselineModule);
        return true;
    }
    catch (const std::exception& ex) {
        if (baselineModule != nullptr) FreeLibrary(baselineModule);
        std::cerr << "POI batch baseline comparison failed: " << ex.what() << std::endl;
        return false;
    }
}

static void verifyRawCircularPoiMatchesRuns()
{
    constexpr int width = 271;
    constexpr int height = 45;
    std::vector<std::uint16_t> raw(width * height * 3);
    for (std::size_t i = 0; i < raw.size(); ++i) {
        raw[i] = static_cast<std::uint16_t>((i * 2654435761U) ^ (i >> 3));
    }
    MRawColorTransformV1 transform{};
    transform.structSize = sizeof(transform);
    transform.channels = 3;
    transform.interleavedBgr = 1;
    for (std::size_t i = 0; i < 9; ++i) {
        transform.coefficients[i] = (i + 3.0) / 13.0;
    }
    MPoiOptionsV2 options{};
    options.structSize = sizeof(options);
    const MPoiRequestV1 requests[] = {
        {1, 23, 19, 1, 1}, {1, 35, 22, 2, 2}, {1, 35, 22, 10, 10}, {1, 35, 22, 21, 21},
        {1, 2, 1, 19, 19}, {1, 0, height - 1, 72, 72}, {1, width - 1, 4, 149, 149},
        {1, width / 2, height / 2, 131, 131}, {1, width - 1, 4, width * 2 + 3, width * 2 + 3}
    };
    const auto bytes = raw.size() * sizeof(raw[0]);
    for (const auto& request : requests) {
        std::vector<MRawPixelRunV1> runs;
        const double radius = request.width / 2.0;
        for (int y = 0; y < height; ++y) {
            int first = width;
            int end = 0;
            for (int x = 0; x < width; ++x) {
                const double dx = x - request.x;
                const double dy = y - request.y;
                if (dx * dx + dy * dy < radius * radius) {
                    first = (std::min)(first, x);
                    end = x + 1;
                }
            }
            if (first < end) {
                runs.push_back({y, first, end});
            }
        }
        MPoiResultV1 expected{}, actual{};
        if (M_CalculateRawRegionV1(width, height, 16, raw.data(), bytes, &transform, runs.data(),
                static_cast<std::uint32_t>(runs.size()), &options, &expected) != M_POI_OK
            || M_CalculateRawPoiBatchV1(width, height, 16, raw.data(), bytes, &transform,
                &request, 1, &options, &actual) != M_POI_OK
            || std::memcmp(&actual, &expected, sizeof(actual)) != 0) {
            throw std::runtime_error("Circular RAW POI differs from the corresponding explicit pixel runs");
        }
    }
}

static void verifyLargeRawPoiBatch()
{
    constexpr int width = 321;
    constexpr int height = 265;
    std::vector<std::uint16_t> raw(width * height * 3);
    for (std::size_t i = 0; i < raw.size(); ++i)
        raw[i] = static_cast<std::uint16_t>((i * 2654435761U) ^ (i >> 3));

    MRawColorTransformV1 transform{};
    transform.structSize = sizeof(transform);
    transform.channels = 3;
    transform.interleavedBgr = 1;
    for (std::size_t i = 0; i < 9; ++i)
        transform.coefficients[i] = (static_cast<int>(i) - 2) / 13.0;

    MPoiOptionsV2 options{};
    options.structSize = sizeof(options);
    options.flags = M_POI_OPTION_PRESERVE_NON_POSITIVE_VALUES;
    const std::array<MPoiRequestV1, 16> requests{{
        {0, 27, 32, 1, 1}, {0, 0, 0, 1, 1},
        {1, 0, 0, 480, 1}, {1, 160, 132, 360, 360},
        {2, width - 1, height - 1, 240, 180}, {2, 152, 112, 320, 260},
        {1, 0, 100, 320, 320}, {1, 251, 3, 260, 260},
        {0, width - 1, height - 1, 1, 1}, {1, 32, 32, 1, 1},
        {2, 30, 220, 160, 140}, {2, 300, 4, 300, 150},
        {1, 159, 140, 200, 200}, {1, 155, 48, 220, 220},
        {0, 159, 100, 1, 1}, {2, 5, 250, 320, 260}
    }};
    const auto invoke = [&](const std::uint16_t* pixels, const MPoiRequestV1* points, std::uint32_t count, MPoiResultV1* output) {
        return M_CalculateRawPoiBatchV1(width, height, 16, pixels, raw.size() * sizeof(raw[0]),
            &transform, points, count, &options, output);
    };
    const auto serial = [&](const std::uint16_t* pixels, MPoiResultV1* output) {
        for (std::size_t i = 0; i < requests.size(); ++i) {
            if (invoke(pixels, &requests[i], 1, &output[i]) != M_POI_OK) return false;
        }
        return true;
    };
    constexpr auto count = static_cast<std::uint32_t>(requests.size());
    std::array<MPoiResultV1, count> expected{}, actual{};
#if defined(_M_X64) && !defined(_M_ARM64EC)
    const unsigned original = _mm_getcsr();
    for (unsigned rounding : {0U, 0x2000U}) {
        // Also seed a sticky flag that must survive successful calculation.
        const unsigned initial = 0x1f84U | rounding;
        _mm_setcsr(initial);
        const bool expectedOk = serial(raw.data(), expected.data());
        const unsigned expectedState = _mm_getcsr();
        _mm_setcsr(initial);
        const int status = invoke(raw.data(), requests.data(), count, actual.data());
        const unsigned actualState = _mm_getcsr();
        _mm_setcsr(original);
        if (!expectedOk || status != M_POI_OK || expectedState != actualState
            || std::memcmp(actual.data(), expected.data(), sizeof(actual)) != 0)
            throw std::runtime_error("Large RAW POI batch differs from serial output or floating-point state");
    }
#else
    if (!serial(raw.data(), expected.data()) || invoke(raw.data(), requests.data(), count, actual.data()) != M_POI_OK
        || std::memcmp(actual.data(), expected.data(), sizeof(actual)) != 0)
        throw std::runtime_error("Large RAW POI batch differs from serial output");
#endif

    // The second point sees RAW samples replaced by the first result.
    std::vector<std::uint16_t> aliasExpected = raw;
    std::vector<std::uint16_t> aliasActual = raw;
    auto* const expectedOverlap = reinterpret_cast<MPoiResultV1*>(aliasExpected.data());
    auto* const actualOverlap = reinterpret_cast<MPoiResultV1*>(aliasActual.data());
    if (!serial(aliasExpected.data(), expectedOverlap)
        || invoke(aliasActual.data(), requests.data(), count, actualOverlap) != M_POI_OK
        || aliasExpected != aliasActual)
        throw std::runtime_error("Large RAW POI overlap changed the serial layout");

    const auto prior = actual;
    auto invalid = requests;
    invalid.back().x = width;
    if (invoke(raw.data(), invalid.data(), count, actual.data()) != M_POI_INVALID_ARGUMENT
        || std::memcmp(actual.data(), prior.data(), sizeof(actual)) != 0)
        throw std::runtime_error("Invalid RAW POI request wrote results before batch validation");

    options.reserved[0] = 1;
    if (invoke(raw.data(), requests.data(), count, actual.data()) != M_POI_INVALID_ARGUMENT
        || std::memcmp(actual.data(), prior.data(), sizeof(actual)) != 0)
        throw std::runtime_error("Invalid RAW POI options wrote results");
}

static void verifyRawColorMatrixReplay()
{
    struct RestoreOptimizations {
        bool wasEnabled = cv::useOptimized();
        ~RestoreOptimizations() { cv::setUseOptimized(wasEnabled); }
    };
    const auto readScalarPlane = [](int width, int height, const auto* bgr,
        const MRawColorTransformV1& transform, int channel, std::vector<float>& output) {
        RestoreOptimizations restore;
        cv::setUseOptimized(false);
        constexpr int bits = static_cast<int>(sizeof(*bgr) * 8);
        if (M_TransformRawColorV1(width, height, bits, bgr, output.size() * 3 * sizeof(*bgr),
                &transform, channel, output.data(), output.size()) != M_POI_OK) {
            throw std::runtime_error("Scalar RAW color plane replay failed");
        }
    };
    constexpr int pixels = 1027;
    // The four-pixel kernel must leave a three-pixel scalar tail and accept
    // buffers and plane starts without vector alignment.
    std::vector<std::uint16_t> raw(pixels * 3 + 1);
    auto* const bgr = raw.data() + 1;
    for (int index = 0; index < pixels * 3; ++index) {
        bgr[index] = static_cast<std::uint16_t>(index * 17041 + 123);
    }

    MRawColorTransformV1 transform{};
    transform.structSize = sizeof(transform);
    transform.channels = 3;
    transform.interleavedBgr = 1;
    constexpr std::array<double, 9> factors{ 0.69, -0.34, 0.11, 0.37, 0.72, -0.16, -0.11, 0.12, 1.20 };
    std::copy(factors.begin(), factors.end(), transform.coefficients);
    constexpr auto rawBytes = pixels * 3 * sizeof(std::uint16_t);
    constexpr float sentinel = -1.0f;
    std::vector<float> xyz(pixels * 3 + 2, sentinel);
    std::vector<float> expected(pixels);
    std::vector<float> plane(pixels + 2, sentinel);
    const auto verifyPair = [&](const auto* input, const MRawColorTransformV1& matrix) {
        constexpr auto bytes = pixels * 3 * sizeof(*input);
        constexpr int bits = static_cast<int>(sizeof(*input) * 8);
        std::vector<float> x(pixels + 2, sentinel);
        std::vector<float> z(pixels + 3, sentinel);
        if (M_TransformRawColorXZV1(pixels, 1, bits, input, bytes, &matrix, x.data() + 1, z.data() + 2, pixels) != M_POI_OK
            || x.front() != sentinel || x.back() != sentinel
            || z.front() != sentinel || z[1] != sentinel || z.back() != sentinel
            || std::memcmp(x.data() + 1, xyz.data() + 1, pixels * sizeof(float)) != 0
            || std::memcmp(z.data() + 2, xyz.data() + 1 + 2 * pixels, pixels * sizeof(float)) != 0) {
            throw std::runtime_error("Paired RAW X/Z replay differs from the scalar planes or changed padding");
        }
    };
    const auto verify = [&] {
        if (M_TransformRawColorV1(pixels, 1, 16, bgr, rawBytes, &transform, -1, xyz.data() + 1, pixels * 3) != M_POI_OK
            || xyz.front() != sentinel || xyz.back() != sentinel) {
            throw std::runtime_error("Packed RAW color replay failed or changed padding");
        }
        for (int channel = 0; channel < 3; ++channel) {
            readScalarPlane(pixels, 1, bgr, transform, channel, expected);
            if (M_TransformRawColorV1(pixels, 1, 16, bgr, rawBytes, &transform, channel, plane.data() + 1, pixels) != M_POI_OK
                || plane.front() != sentinel || plane.back() != sentinel
                || std::memcmp(xyz.data() + 1 + channel * pixels, expected.data(), pixels * sizeof(float)) != 0
                || std::memcmp(plane.data() + 1, expected.data(), pixels * sizeof(float)) != 0) {
                throw std::runtime_error("Packed RAW color replay differs from the scalar plane result");
            }
        }
        verifyPair(bgr, transform);
    };
    verify();
    // Finite factors that can overflow double products retain the scalar result.
    transform.coefficients[0] = (std::numeric_limits<double>::max)();
    verify();
    transform.coefficients[0] = factors[0];

    // Retain the three-pixel tail and unaligned buffer starts at 8 bits.
    std::vector<std::uint8_t> raw24(pixels * 3 + 2, 0xA5);
    auto* const bgr24 = raw24.data() + 1;
    for (int index = 0; index < pixels * 3; ++index) {
        bgr24[index] = static_cast<std::uint8_t>(index * 37 + (index >> 3));
    }
    const auto raw24Input = raw24;
    std::fill(xyz.begin(), xyz.end(), sentinel);
    if (M_TransformRawColorV1(pixels, 1, 8, bgr24, pixels * 3, &transform, -1, xyz.data() + 1, pixels * 3) != M_POI_OK
        || xyz.front() != sentinel || xyz.back() != sentinel) {
        throw std::runtime_error("BGR24 XYZ replay failed or changed padding");
    }
    for (int channel = 0; channel < 3; ++channel) {
        readScalarPlane(pixels, 1, bgr24, transform, channel, expected);
        std::fill(plane.begin(), plane.end(), sentinel);
        if (M_TransformRawColorV1(pixels, 1, 8, bgr24, pixels * 3, &transform, channel, plane.data() + 1, pixels) != M_POI_OK
            || plane.front() != sentinel || plane.back() != sentinel
            || std::memcmp(xyz.data() + 1 + channel * pixels, expected.data(), pixels * sizeof(float)) != 0
            || std::memcmp(plane.data() + 1, expected.data(), pixels * sizeof(float)) != 0) {
            throw std::runtime_error("BGR24 replay differs from the scalar plane result");
        }
    }
    if (raw24 != raw24Input) throw std::runtime_error("BGR24 replay modified the input RAW");
    verifyPair(bgr24, transform);

    const auto verifyPlanar = [&](const auto* packed) {
        using Sample = std::remove_cv_t<std::remove_pointer_t<decltype(packed)>>;
        std::vector<Sample> input(pixels * 3 + 1);
        Sample* planar = input.data() + 1;
        for (int channel = 0; channel < 3; ++channel) {
            for (int index = 0; index < pixels; ++index) {
                planar[channel * pixels + index] = packed[index * 3 + 2 - channel];
            }
        }
        const auto original = input;
        auto planarTransform = transform;
        planarTransform.interleavedBgr = 0;
        constexpr int bits = sizeof(Sample) * 8;
        constexpr auto bytes = pixels * 3 * sizeof(Sample);
        std::fill(xyz.begin(), xyz.end(), sentinel);
        if (M_TransformRawColorV1(pixels, 1, bits, planar, bytes, &planarTransform, -1, xyz.data() + 1, pixels * 3) != M_POI_OK
            || xyz.front() != sentinel || xyz.back() != sentinel) {
            throw std::runtime_error("Planar XYZ replay failed or changed padding");
        }
        for (int channel = 0; channel < 3; ++channel) {
            readScalarPlane(pixels, 1, packed, transform, channel, expected);
            std::fill(plane.begin(), plane.end(), sentinel);
            if (M_TransformRawColorV1(pixels, 1, bits, planar, bytes, &planarTransform, channel, plane.data() + 1, pixels) != M_POI_OK
                || plane.front() != sentinel || plane.back() != sentinel
                || std::memcmp(xyz.data() + 1 + channel * pixels, expected.data(), pixels * sizeof(float)) != 0
                || std::memcmp(plane.data() + 1, expected.data(), pixels * sizeof(float)) != 0) {
                throw std::runtime_error("Planar RAW color replay differs from the packed scalar result");
            }
        }
        verifyPair(planar, planarTransform);
        if (input != original) throw std::runtime_error("Planar color replay modified the input RAW");
    };
    verifyPlanar(bgr);
    verifyPlanar(bgr24);

    // A selected plane in a large frame also exercises streaming blocks,
    // with partial cache lines at the start and end of the output.
    constexpr int streamWidth = 4099, streamHeight = 1953;
    constexpr std::size_t streamPixels = static_cast<std::size_t>(streamWidth) * streamHeight;
    std::vector<std::uint16_t> streamRaw(streamPixels * 3 + 1);
    auto* const streamBgr = streamRaw.data() + 1;
    for (std::uint32_t index = 0; index < streamPixels * 3; ++index) {
        streamBgr[index] = static_cast<std::uint16_t>(index * 17041U + 123U);
    }
    expected.resize(streamPixels);
    plane.assign(streamPixels + 2, sentinel);
    readScalarPlane(streamWidth, streamHeight, streamBgr, transform, 1, expected);
    if (M_TransformRawColorV1(streamWidth, streamHeight, 16, streamBgr, streamPixels * 3 * sizeof(*streamBgr),
            &transform, 1, plane.data() + 1, streamPixels) != M_POI_OK
        || plane.front() != sentinel || plane.back() != sentinel
        || std::memcmp(plane.data() + 1, expected.data(), streamPixels * sizeof(float)) != 0) {
        throw std::runtime_error("Streaming RAW color plane differs from the scalar result");
    }

    // The Mono16 writer shares the output layout but uses a different SIMD kernel.
    transform.kind = 2;
    transform.channels = 1;
    constexpr double factor = -0.00272967219;
    transform.coefficients[0] = factor;
    std::fill(plane.begin(), plane.end(), sentinel);
    if (M_TransformRawColorV1(streamWidth, streamHeight, 16, streamBgr, streamPixels * sizeof(*streamBgr),
            &transform, 0, plane.data() + 1, streamPixels) != M_POI_OK
        || plane.front() != sentinel || plane.back() != sentinel) {
        throw std::runtime_error("Streaming Mono16 luminance replay failed or changed padding");
    }
    for (std::size_t index = 0; index < streamPixels; ++index) {
        const auto value = static_cast<float>(factor * streamBgr[index]);
        if (std::memcmp(&plane[index + 1], &value, sizeof(value)) != 0)
            throw std::runtime_error("Streaming Mono16 luminance differs from scalar arithmetic");
    }
}

static void runRawColorApiCoverage()
{
    static_assert(sizeof(MRawColorTransformV1) == 96);
    static_assert(sizeof(MRawPixelRunV1) == 12);
    MRawColorTransformV1 transform{};
    transform.structSize = sizeof(transform);
    transform.channels = 3;
    transform.interleavedBgr = 1;
    transform.coefficients[0] = 1;
    transform.coefficients[4] = 2;
    transform.coefficients[8] = 3;
    const std::array<std::uint16_t, 6> raw{ 1, 2, 3, 4, 5, 6 };
    std::array<float, 6> xyz{};
    if (M_TransformRawColorV1(2, 1, 16, raw.data(), sizeof(raw), &transform, -1, xyz.data(), xyz.size()) != M_POI_OK
        || xyz != std::array<float, 6>{ 3, 6, 4, 10, 3, 12 })
        throw std::runtime_error("RAW transform planar XYZ mismatch");
    std::array<float, 2> y{};
    if (M_TransformRawColorV1(2, 1, 16, raw.data(), sizeof(raw), &transform, 1, y.data(), y.size()) != M_POI_OK
        || y != std::array<float, 2>{ 4, 10 })
        throw std::runtime_error("RAW transform selected channel mismatch");
    const auto originalXyz = xyz;
    if (M_TransformRawColorXZV1(2, 1, 16, raw.data(), sizeof(raw) - 1, &transform, xyz.data(), xyz.data() + 4, 2) != M_POI_INVALID_ARGUMENT
        || M_TransformRawColorXZV1(2, 1, 16, raw.data(), sizeof(raw), &transform, xyz.data(), xyz.data() + 4, 1) != M_POI_INVALID_ARGUMENT
        || M_TransformRawColorXZV1(2, 1, 16, raw.data(), sizeof(raw), &transform, xyz.data(), xyz.data() + 1, 2) != M_POI_INVALID_ARGUMENT
        || xyz != originalXyz)
        throw std::runtime_error("Invalid paired RAW X/Z replay buffers changed the output");
    if (M_TransformRawColorV1(2, 1, 16, raw.data(), sizeof(raw) - 1, &transform, -1, xyz.data(), xyz.size()) != M_POI_INVALID_ARGUMENT
        || M_TransformRawColorV1(2, 1, 16, raw.data(), sizeof(raw), &transform, -1, xyz.data(), xyz.size() - 1) != M_POI_INVALID_ARGUMENT
        || M_TransformRawColorV1(2, 1, 16, raw.data(), sizeof(raw), &transform, 3, y.data(), y.size()) != M_POI_INVALID_ARGUMENT)
        throw std::runtime_error("RAW transform did not reject invalid buffers/channel");
    MPoiOptionsV2 options{};
    options.structSize = sizeof(options);
    MPoiRequestV1 request{ 0, 1, 0, 1, 1 };
    MPoiResultV1 point{};
    if (M_CalculateRawPoiBatchV1(2, 1, 16, raw.data(), sizeof(raw), &transform, &request, 1, &options, &point) != M_POI_OK
        || point.X != 6 || point.Y != 10 || point.Z != 12)
        throw std::runtime_error("RAW point calculation mismatch");
    MRawPixelRunV1 run{ 0, 0, 2 };
    if (M_CalculateRawRegionV1(2, 1, 16, raw.data(), sizeof(raw), &transform, &run, 1, &options, &point) != M_POI_OK
        || point.X != 4.5f || point.Y != 7 || point.Z != 7.5f)
        throw std::runtime_error("RAW region calculation mismatch");
    run.endX = 3;
    if (M_CalculateRawRegionV1(2, 1, 16, raw.data(), sizeof(raw), &transform, &run, 1, &options, &point) != M_POI_INVALID_ARGUMENT)
        throw std::runtime_error("RAW region did not reject out-of-bounds run");
}

bool RunCalibrationApiSmokeTests()
{
    try {
        Context context = createContext();
        if (M_CalibrationGetItemCount(context.get()) != 0) {
            throw std::runtime_error("New calibration context is not empty");
        }

        std::array<std::uint16_t, 12> raw{};
        MCalibrationExecutionOptionsV1 options{};
        options.structSize = sizeof(options);
        options.interleavedBgr = 1;
        requireResult(M_CalibrationExecute(context.get(), 2, 2, 16, 3,
            reinterpret_cast<std::uint8_t*>(raw.data()), sizeof(raw), nullptr, 0, &options),
            context.get(), "empty calibration execute");

        const int shortBufferResult = M_CalibrationExecute(context.get(), 2, 2, 16, 3,
            reinterpret_cast<std::uint8_t*>(raw.data()), sizeof(raw) - 1, nullptr, 0, &options);
        if (shortBufferResult != M_CALIBRATION_EXECUTE_FAILED
            || nativeError(context.get()).find("smaller") == std::string::npos) {
            throw std::runtime_error("Undersized RAW buffer was not rejected safely");
        }

        const int reservedResult = M_CalibrationLoadFileW(context.get(), 10, L"reserved.dat");
        if (reservedResult != M_CALIBRATION_UNSUPPORTED) {
            throw std::runtime_error("Reserved LumColor value was not rejected");
        }
        requireResult(M_CalibrationClear(context.get()), context.get(), "M_CalibrationClear");
        runSyntheticCoverage();
        runAngleShiftTilingCoverage();
        runPoiV2SyntheticCoverage();
        runRawColorApiCoverage();
        verifyRawColorMatrixReplay();
        verifyRawCircularPoiMatchesRuns();
        verifyLargeRawPoiBatch();
        std::array<wchar_t, 32768> baselinePath{};
        const DWORD baselinePathLength = GetEnvironmentVariableW(
            L"COLORVISION_POI_BATCH_BASELINE_DLL", baselinePath.data(), static_cast<DWORD>(baselinePath.size()));
        if (baselinePathLength != 0 && baselinePathLength < baselinePath.size()) {
            return RunPoiBatchBaselineComparison(std::filesystem::path(baselinePath.data()));
        }
        if (baselinePathLength >= baselinePath.size()) {
            throw std::runtime_error("COLORVISION_POI_BATCH_BASELINE_DLL path is too long");
        }
        return true;
    }
    catch (const std::exception& ex) {
        std::cerr << "Calibration API smoke test failed: " << ex.what() << std::endl;
        return false;
    }
}

bool RunCalibrationCacheSmallBudgetTests()
{
    try {
        runSmallBudgetCacheCoverage(false);
        runSmallBudgetCacheCoverage(true);
        return true;
    }
    catch (const std::exception& ex) {
        std::cerr << "Calibration small-budget cache test failed: " << ex.what() << std::endl;
        return false;
    }
}

bool RunCalibrationRealDataTests(const std::filesystem::path& testRoot)
{
    try {
        std::array<char, 16> threadText{};
        const DWORD threadTextLength = GetEnvironmentVariableA(
            "COLORVISION_CALIBRATION_TEST_THREADS", threadText.data(), static_cast<DWORD>(threadText.size()));
        if (threadTextLength > 0 && threadTextLength < threadText.size()) {
            cv::setNumThreads(std::stoi(threadText.data()));
        }
        std::cout << "calibration_runtime,opencv_threads," << cv::getNumThreads() << std::endl;

        const std::filesystem::path calibrationRoot = testRoot / "Calibration";
        const std::array<CalibrationFile, 4> basics = {{
            { 4, "DSNU", calibrationRoot / "DSNU" / "SV6100HK26026_Gain1_DSNU.dat", "A15E08778617B174D1475FAC640732EDA994246BEEAA5B1CF555F0AA2B8633B8" },
            { 5, "Uniformity", calibrationRoot / "Uniformity" / "SV6100HK26026_70mm_F3.6_ND0_0.7m_Gain1_White_Uniformity.dat", "B55061EDDD10D0494670CED40418F23DFB8A7C138A6D3D5130388458262FA313" },
            { 11, "Distortion", calibrationRoot / "Distortion" / "SV6100HK26026_Distortion.dat", "2826111A5D8BEEC8AB197D81C47B570E700FB8107671632AAC71AD9C69BC0D4C" },
            { 14, "ColorDiff", calibrationRoot / "ColorDiff" / "SV6100HK26026_ColorDiff.dat", "903E7BAFF0348793128BDE661C6FA3BAB441FD4CF668BC4FA33742494BC78211" },
        }};
        const CalibrationFile color{
            8,
            "FourColor",
            calibrationRoot / "LumFourColor" / "SV6100HK26026_70mm_F3.6_ND0_0.7m_Gain1_LED_FourColor.dat",
            "9BBA1CFA783E764511989A0B33726C9297AC315CB6A954909FAB139C06EE8B7D"
        };

        RawImage raw = readCvRaw(testRoot / "Local_20260802_034219_801.cvraw");
        std::vector<std::uint8_t> working = raw.data;
        const auto cieElements = static_cast<std::size_t>(raw.width) * raw.height * raw.channels;
        std::vector<float> cie(cieElements);

        for (const auto& file : basics) {
            Context context = createContext();
            requireResult(M_CalibrationLoadFileW(context.get(), file.type, file.path.c_str()), context.get(), std::string("load ") + file.name);
            const auto stageStart = std::chrono::steady_clock::now();
            execute(context.get(), raw, working);
            const auto stageEnd = std::chrono::steady_clock::now();
            std::cout << "calibration_time," << file.name << "_ms,"
                      << std::chrono::duration<double, std::milli>(stageEnd - stageStart).count() << std::endl;
            requireHash(file.name, sha256(working.data(), working.size()), file.expectedHash);
        }

        Context colorContext = createContext();
        requireResult(M_CalibrationLoadFileW(colorContext.get(), color.type, color.path.c_str()), colorContext.get(), "load FourColor");
        const auto colorStart = std::chrono::steady_clock::now();
        execute(colorContext.get(), raw, working, &cie);
        const auto colorEnd = std::chrono::steady_clock::now();
        std::cout << "calibration_time,FourColor_ms,"
                  << std::chrono::duration<double, std::milli>(colorEnd - colorStart).count() << std::endl;
        requireHash(color.name, sha256(cie.data(), cie.size() * sizeof(float)), color.expectedHash);

        Context combined = createContext();
        const auto loadStart = std::chrono::steady_clock::now();
        for (const auto& file : basics) {
            requireResult(M_CalibrationLoadFileW(combined.get(), file.type, file.path.c_str()), combined.get(), std::string("combined load ") + file.name);
        }
        requireResult(M_CalibrationLoadFileW(combined.get(), color.type, color.path.c_str()), combined.get(), "combined load FourColor");
        const auto loadEnd = std::chrono::steady_clock::now();
        const MCalibrationCacheStatsV1 cacheStats = readCalibrationCacheStats();
        std::cout << "calibration_cache,entry_count," << cacheStats.entryCount << std::endl;
        std::cout << "calibration_cache,estimated_mib,"
                  << cacheStats.estimatedMemoryBytes / (1024.0 * 1024.0) << std::endl;
        std::cout << "calibration_cache,budget_mib,"
                  << cacheStats.budgetBytes / (1024.0 * 1024.0) << std::endl;
        std::cout << "calibration_cache,hits," << cacheStats.hitCount << std::endl;
        std::cout << "calibration_cache,misses," << cacheStats.missCount << std::endl;
        if (cacheStats.entryCount < basics.size() + 1) {
            throw std::runtime_error("Calibration cache budget evicted part of one real-data group");
        }

        std::array<double, 4> executionTimes{};
        for (std::size_t iteration = 0; iteration < executionTimes.size(); ++iteration) {
            working = raw.data;
            const auto executeStart = std::chrono::steady_clock::now();
            execute(combined.get(), raw, working, &cie);
            const auto executeEnd = std::chrono::steady_clock::now();
            executionTimes[iteration] = std::chrono::duration<double, std::milli>(executeEnd - executeStart).count();
            std::cout << "calibration_time,execute_" << (iteration + 1) << "_ms," << executionTimes[iteration] << std::endl;
        }
        requireHash("CombinedRaw", sha256(working.data(), working.size()), basics.back().expectedHash);
        requireHash("CombinedCie", sha256(cie.data(), cie.size() * sizeof(float)), color.expectedHash);

        const std::string sourceHashBefore = sha256(raw.data.data(), raw.data.size());
        const auto readOnlyRawStart = std::chrono::steady_clock::now();
        executeTo(combined.get(), raw, raw.data, &working, &cie);
        const auto readOnlyRawEnd = std::chrono::steady_clock::now();
        std::cout << "calibration_time,execute_readonly_with_raw_ms,"
                  << std::chrono::duration<double, std::milli>(readOnlyRawEnd - readOnlyRawStart).count() << std::endl;
        requireHash("ReadOnlyCombinedRaw", sha256(working.data(), working.size()), basics.back().expectedHash);
        requireHash("ReadOnlyCombinedCieWithRaw", sha256(cie.data(), cie.size() * sizeof(float)), color.expectedHash);

        std::array<double, 4> readOnlyExecutionTimes{};
        for (std::size_t iteration = 0; iteration < readOnlyExecutionTimes.size(); ++iteration) {
            const auto executeStart = std::chrono::steady_clock::now();
            executeTo(combined.get(), raw, raw.data, nullptr, &cie);
            const auto executeEnd = std::chrono::steady_clock::now();
            readOnlyExecutionTimes[iteration] = std::chrono::duration<double, std::milli>(executeEnd - executeStart).count();
            std::cout << "calibration_time,execute_readonly_cie_" << (iteration + 1) << "_ms,"
                      << readOnlyExecutionTimes[iteration] << std::endl;
        }
        requireHash("ReadOnlyCombinedCie", sha256(cie.data(), cie.size() * sizeof(float)), color.expectedHash);
        if (sha256(raw.data.data(), raw.data.size()) != sourceHashBefore) {
            throw std::runtime_error("Real-data read-only-source calibration modified the source RAW");
        }

        const auto loadMilliseconds = std::chrono::duration<double, std::milli>(loadEnd - loadStart).count();
        std::cout << "calibration_time,load_ms," << loadMilliseconds << std::endl;
        return true;
    }
    catch (const std::exception& ex) {
        std::cerr << "Calibration real-data test failed: " << ex.what() << std::endl;
        return false;
    }
}
