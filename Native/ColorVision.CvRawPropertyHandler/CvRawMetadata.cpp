#include "CvRawMetadata.h"

#include <bcrypt.h>
#include <nlohmann/json.hpp>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>
#include <set>
#include <string_view>
#include <utility>
#include <vector>

namespace
{
    using Json = nlohmann::json;

    constexpr uint64_t MaxMetadataBytes = 256 * 1024;
    constexpr std::string_view AcquisitionKind = "colorvision.acquisition.camera";
    constexpr std::string_view ProvenanceKind = "colorvision.calibration.provenance";

    // The FileIO tail is little-endian and the footer must remain exactly 64 bytes.
    struct MetadataFooter
    {
        char magic[8];
        uint32_t version;
        uint32_t recordCount;
        uint64_t pixelEnd;
        uint64_t bodyLength;
        unsigned char sha256[32];
    };
    static_assert(sizeof(MetadataFooter) == 64);

    struct RecordViews
    {
        std::string_view acquisition;
        std::string_view provenance;
    };

    bool ReadAt(IStream* stream, uint64_t offset, void* buffer, ULONG length) noexcept
    {
        LARGE_INTEGER position{};
        position.QuadPart = static_cast<LONGLONG>(offset);
        if (FAILED(stream->Seek(position, STREAM_SEEK_SET, nullptr))) return false;

        auto* output = static_cast<unsigned char*>(buffer);
        while (length != 0)
        {
            ULONG read{};
            if (FAILED(stream->Read(output, length, &read)) || read == 0 || read > length) return false;
            output += read;
            length -= read;
        }
        return true;
    }

    template <typename T>
    bool ReadValue(std::string_view& data, T& value) noexcept
    {
        if (data.size() < sizeof(T)) return false;
        std::memcpy(&value, data.data(), sizeof(T));
        data.remove_prefix(sizeof(T));
        return true;
    }

    bool ReadSlice(std::string_view& data, size_t length, std::string_view& value) noexcept
    {
        if (length > data.size()) return false;
        value = data.substr(0, length);
        data.remove_prefix(length);
        return true;
    }

    bool FindRecords(std::string_view body, uint32_t count, RecordViews& records)
    {
        std::set<std::string_view> names;
        for (uint32_t index = 0; index < count; ++index)
        {
            uint32_t nameLength{}, version{}, valueLength{};
            std::string_view name, value;
            if (!ReadValue(body, nameLength) || nameLength == 0 || nameLength > 4096
                || !ReadSlice(body, nameLength, name) || !ReadValue(body, version)
                || !ReadValue(body, valueLength) || !ReadSlice(body, valueLength, value))
                return false;
            if (MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, name.data(), static_cast<int>(nameLength), nullptr, 0) == 0
                || !names.insert(name).second)
                return false;

            if (version != 1) continue;
            if (name == AcquisitionKind) records.acquisition = value;
            if (name == ProvenanceKind) records.provenance = value;
        }
        return body.empty();
    }

    struct ExcessiveJsonDepth {};

    Json ParseObject(std::string_view record)
    {
        if (record.empty()) return nullptr;
        try
        {
            const auto checkDepth = [](int depth, Json::parse_event_t, Json&)
            {
                if (depth > 32) throw ExcessiveJsonDepth{};
                return true;
            };
            auto value = Json::parse(record.begin(), record.end(), checkDepth, false);
            return value.is_object() ? std::move(value) : Json(nullptr);
        }
        catch (const ExcessiveJsonDepth&)
        {
            return nullptr;
        }
    }

    const Json& Field(const Json& object, const char* name)
    {
        static const Json missing;
        const auto found = object.find(name);
        return found == object.end() ? missing : *found;
    }

    template <size_t N>
    void ReadText(const Json& object, const char* name, wchar_t (&output)[N])
    {
        const auto* value = Field(object, name).get_ptr<const Json::string_t*>();
        if (!value || value->empty() || value->size() > (N - 1) * 4) return;
        if (std::any_of(value->begin(), value->end(), [](unsigned char c) { return c < 0x20 || c == 0x7f; })) return;

        wchar_t buffer[N]{};
        const int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
            value->data(), static_cast<int>(value->size()), buffer, static_cast<int>(N - 1));
        if (length > 0) std::copy_n(buffer, length + 1, output);
    }

    bool ReadNonnegativeInt(const Json& object, const char* name, uint32_t& output)
    {
        const auto& value = Field(object, name);
        if (!value.is_number_integer()) return false;
        const double number = value.get<double>();
        if (number < 0 || number > std::numeric_limits<int32_t>::max()) return false;
        output = static_cast<uint32_t>(number);
        return true;
    }

    bool ReadFiniteDouble(const Json& object, const char* name, double& output)
    {
        const auto& value = Field(object, name);
        if (!value.is_number()) return false;
        const double number = value.get<double>();
        if (!std::isfinite(number)) return false;
        output = number;
        return true;
    }

    bool ReadDigits(std::string_view text, WORD& output) noexcept
    {
        output = 0;
        for (const char digit : text)
        {
            if (digit < '0' || digit > '9') return false;
            output = static_cast<WORD>(output * 10 + (digit - '0'));
        }
        return true;
    }

    FILETIME ParseCapturedUtc(const Json& field)
    {
        const auto* value = field.get_ptr<const Json::string_t*>();
        if (!value) return {};
        std::string_view text = *value;
        if (text.size() >= 1 && text.back() == 'Z') text.remove_suffix(1);
        else if (text.size() >= 6 && text.substr(text.size() - 6) == "+00:00") text.remove_suffix(6);
        else return {};

        if (text.size() < 19 || text.size() > 27 || text[4] != '-' || text[7] != '-' || text[10] != 'T'
            || text[13] != ':' || text[16] != ':')
            return {};

        SYSTEMTIME systemTime{};
        if (!ReadDigits(text.substr(0, 4), systemTime.wYear) || !ReadDigits(text.substr(5, 2), systemTime.wMonth)
            || !ReadDigits(text.substr(8, 2), systemTime.wDay) || !ReadDigits(text.substr(11, 2), systemTime.wHour)
            || !ReadDigits(text.substr(14, 2), systemTime.wMinute) || !ReadDigits(text.substr(17, 2), systemTime.wSecond))
            return {};

        uint32_t fraction{};
        if (text.size() != 19)
        {
            if (text[19] != '.' || text.size() < 21) return {};
            uint32_t place = 1'000'000;
            for (const char digit : text.substr(20))
            {
                if (digit < '0' || digit > '9') return {};
                fraction += static_cast<uint32_t>(digit - '0') * place;
                place /= 10;
            }
        }

        FILETIME fileTime{};
        if (!SystemTimeToFileTime(&systemTime, &fileTime)) return {};
        ULARGE_INTEGER ticks{};
        ticks.LowPart = fileTime.dwLowDateTime;
        ticks.HighPart = fileTime.dwHighDateTime;
        ticks.QuadPart += fraction;
        return {ticks.LowPart, ticks.HighPart};
    }

    void ReadAcquisition(const Json& acquisition, CvRawMetadata& metadata)
    {
        if (!acquisition.is_object()) return;
        metadata.capturedTime = ParseCapturedUtc(Field(acquisition, "CapturedUtc"));
        const auto& camera = Field(acquisition, "Camera");
        ReadText(camera, "Model", metadata.cameraModel);
        ReadText(camera, "Manufacturer", metadata.cameraManufacturer);
        ReadText(camera, "SerialNumber", metadata.cameraSerialNumber);
        ReadText(camera, "Mode", metadata.cameraMode);
        ReadText(camera, "DeviceName", metadata.deviceName);
        ReadText(acquisition, "ChannelOrder", metadata.channelOrder);
        ReadNonnegativeInt(acquisition, "AverageCount", metadata.averageCount);
        uint32_t ndPosition{};
        metadata.hasNdPosition = ReadNonnegativeInt(acquisition, "NdPort", ndPosition);
        metadata.ndPosition = static_cast<int32_t>(ndPosition);

        const auto& roi = Field(acquisition, "SensorRoi");
        const bool hasRoi = ReadNonnegativeInt(roi, "X", metadata.roiX) && ReadNonnegativeInt(roi, "Y", metadata.roiY)
            && ReadNonnegativeInt(roi, "Width", metadata.roiWidth) && ReadNonnegativeInt(roi, "Height", metadata.roiHeight);
        metadata.hasSensorRoi = hasRoi && ((metadata.roiWidth > 0 && metadata.roiHeight > 0)
            || (metadata.roiX == 0 && metadata.roiY == 0 && metadata.roiWidth == 0 && metadata.roiHeight == 0));

        const auto& center = Field(acquisition, "OpticalCenter");
        metadata.hasOpticalCenter = ReadFiniteDouble(center, "X", metadata.opticalCenterX)
            && ReadFiniteDouble(center, "Y", metadata.opticalCenterY);
    }
}

void ReadCvRawMetadata(IStream* stream, uint64_t pixelEnd, uint64_t fileSize, CvRawMetadata& metadata) noexcept
{
    metadata = {};
    if (!stream || fileSize > static_cast<uint64_t>(std::numeric_limits<LONGLONG>::max()) || pixelEnd > fileSize) return;
    const uint64_t tailLength = fileSize - pixelEnd;
    if (tailLength <= sizeof(MetadataFooter) || tailLength - sizeof(MetadataFooter) > MaxMetadataBytes) return;

    MetadataFooter footer{};
    if (!ReadAt(stream, fileSize - sizeof(footer), &footer, sizeof(footer)) || std::memcmp(footer.magic, "CVMD0001", 8) != 0
        || footer.version != 1 || footer.pixelEnd != pixelEnd || footer.bodyLength != tailLength - sizeof(footer)
        || footer.recordCount > footer.bodyLength / 12)
        return;

    try
    {
        std::vector<unsigned char> body(static_cast<size_t>(footer.bodyLength));
        if (!ReadAt(stream, pixelEnd, body.data(), static_cast<ULONG>(body.size()))) return;
        unsigned char digest[sizeof(footer.sha256)]{};
        if (!BCRYPT_SUCCESS(BCryptHash(BCRYPT_SHA256_ALG_HANDLE, nullptr, 0, body.data(), static_cast<ULONG>(body.size()), digest, sizeof(digest)))
            || std::memcmp(digest, footer.sha256, sizeof(digest)) != 0)
            return;

        RecordViews records;
        if (!FindRecords({reinterpret_cast<const char*>(body.data()), body.size()}, footer.recordCount, records)) return;

        CvRawMetadata parsed{};
        ReadAcquisition(ParseObject(records.acquisition), parsed);
        ReadText(ParseObject(records.provenance), "Template", parsed.calibrationTemplate);
        metadata = parsed;
    }
    catch (...)
    {
        // An optional record must not prevent Explorer from reading the validated header properties.
    }
}
