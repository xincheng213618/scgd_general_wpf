#include "CvRawHeader.h"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace
{
    constexpr char Magic[] = "CVCIE";
    constexpr size_t MagicLength = sizeof(Magic) - 1;

    struct CameraFields
    {
        float gain;
        int32_t channels;
    };
    static_assert(sizeof(CameraFields) == sizeof(float) + sizeof(int32_t));

    HRESULT ReadExactly(IStream* stream, void* buffer, ULONG length) noexcept
    {
        auto* output = static_cast<unsigned char*>(buffer);
        while (length != 0)
        {
            ULONG read = 0;
            const HRESULT result = stream->Read(output, length, &read);
            if (FAILED(result))
                return result;
            if (read == 0 || read > length)
                return STG_E_INVALIDHEADER;
            output += read;
            length -= read;
        }
        return S_OK;
    }
}

HRESULT ReadCvRawHeader(IStream* stream, CvRawHeader& header) noexcept
{
    header = {};
    if (stream == nullptr)
        return E_POINTER;

    STATSTG stat{};
    HRESULT result = stream->Stat(&stat, STATFLAG_NONAME);
    if (FAILED(result))
        return result;

    const LARGE_INTEGER start{};
    result = stream->Seek(start, STREAM_SEEK_SET, nullptr);
    if (FAILED(result))
        return result;

    // The Windows targets and the on-disk numeric fields are little-endian.
    unsigned char prefix[MagicLength + sizeof(uint32_t) + sizeof(int32_t)]{};
    result = ReadExactly(stream, prefix, sizeof(prefix));
    if (FAILED(result))
        return result;

    uint32_t version{};
    int32_t sourceNameLength{};
    std::memcpy(&version, prefix + MagicLength, sizeof(version));
    std::memcpy(&sourceNameLength, prefix + MagicLength + sizeof(version), sizeof(sourceNameLength));
    if (std::memcmp(prefix, Magic, MagicLength) != 0 || version < 1 || version > 3 || sourceNameLength < 0)
        return STG_E_INVALIDHEADER;

    // The source name can be a path. Skip it without reading or allocating its bytes.
    const uint64_t cameraOffset = sizeof(prefix) + static_cast<uint64_t>(sourceNameLength);
    if (cameraOffset > stat.cbSize.QuadPart)
        return STG_E_INVALIDHEADER;

    LARGE_INTEGER cameraPosition{};
    cameraPosition.QuadPart = static_cast<LONGLONG>(cameraOffset);
    result = stream->Seek(cameraPosition, STREAM_SEEK_SET, nullptr);
    if (FAILED(result))
        return result;

    int32_t ndPort = -1;
    const ULONG ndPortBytes = version == 3 ? sizeof(ndPort) : 0;
    if (ndPortBytes != 0)
    {
        result = ReadExactly(stream, &ndPort, ndPortBytes);
        if (FAILED(result))
            return result;
    }

    CameraFields camera{};
    result = ReadExactly(stream, &camera, sizeof(camera));
    if (FAILED(result))
        return result;
    const int32_t channels = camera.channels;
    if (channels <= 0 || channels > CvRawHeader::MaxChannels)
        return STG_E_INVALIDHEADER;

    float exposure[CvRawHeader::MaxChannels]{};
    const ULONG exposureBytes = static_cast<ULONG>(channels * sizeof(float));
    result = ReadExactly(stream, exposure, exposureBytes);
    if (FAILED(result))
        return result;

    // Width, height and sample depth precede the version-specific length field.
    int32_t layout[3]{};
    result = ReadExactly(stream, layout, sizeof(layout));
    if (FAILED(result))
        return result;
    const int32_t width = layout[0];
    const int32_t height = layout[1];
    const int32_t bitsPerChannel = layout[2];
    if (width <= 0 || height <= 0 || (bitsPerChannel != 8 && bitsPerChannel != 16
        && bitsPerChannel != 32 && bitsPerChannel != 64))
        return STG_E_INVALIDHEADER;

    int64_t declaredBytes{};
    const ULONG lengthBytes = version == 2 ? sizeof(declaredBytes) : sizeof(int32_t);
    if (version == 2)
    {
        result = ReadExactly(stream, &declaredBytes, lengthBytes);
    }
    else
    {
        int32_t shortLength{};
        result = ReadExactly(stream, &shortLength, lengthBytes);
        declaredBytes = shortLength;
    }
    if (FAILED(result))
        return result;

    const uint64_t payloadStart = cameraOffset + ndPortBytes + sizeof(camera) + exposureBytes + sizeof(layout) + lengthBytes;
    const uint64_t fileSize = stat.cbSize.QuadPart;
    const uint32_t bitsPerPixel = static_cast<uint32_t>(bitsPerChannel * channels);
    const uint64_t pixelCount = static_cast<uint64_t>(width) * height;
    if (declaredBytes <= 0 || payloadStart > fileSize || static_cast<uint64_t>(declaredBytes) > fileSize - payloadStart
        || pixelCount > static_cast<uint64_t>(declaredBytes) / (bitsPerPixel / 8))
        return STG_E_INVALIDHEADER;

    header.width = static_cast<uint32_t>(width);
    header.height = static_cast<uint32_t>(height);
    header.bitsPerPixel = bitsPerPixel;
    header.formatVersion = version;
    header.channels = static_cast<uint32_t>(channels);
    header.bitsPerChannel = static_cast<uint32_t>(bitsPerChannel);
    header.pixelEnd = payloadStart + static_cast<uint64_t>(declaredBytes);
    header.fileSize = fileSize;
    header.hasFiniteGain = std::isfinite(camera.gain);
    if (header.hasFiniteGain)
        header.gain = camera.gain;
    header.hasNdPort = ndPort >= 0;
    if (header.hasNdPort)
        header.ndPort = ndPort;
    for (int32_t channel = 0; channel < channels; ++channel)
    {
        const float value = exposure[channel];
        if (value > 0 && std::isfinite(value))
            header.exposureMilliseconds[channel] = value;
    }

    // The camera writes milliseconds in each channel. Windows displays a single exposure in seconds.
    const float firstExposure = exposure[0];
    if (firstExposure > 0 && std::isfinite(firstExposure)
        && std::all_of(exposure + 1, exposure + channels, [firstExposure](float value) { return value == firstExposure; }))
        header.exposureSeconds = static_cast<double>(firstExposure) / 1000.0;

    return S_OK;
}
