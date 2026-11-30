#pragma once

#include <cstdint>
#include <objidl.h>

struct CvRawMetadata
{
    FILETIME capturedTime{};
    wchar_t cameraModel[128]{};
    wchar_t cameraManufacturer[128]{};
    wchar_t cameraSerialNumber[128]{};
    wchar_t cameraMode[128]{};
    wchar_t deviceName[128]{};
    wchar_t channelOrder[64]{};
    wchar_t calibrationTemplate[128]{};
    uint32_t averageCount{};
    int32_t ndPosition{};
    bool hasNdPosition{};
    bool hasSensorRoi{};
    uint32_t roiX{};
    uint32_t roiY{};
    uint32_t roiWidth{};
    uint32_t roiHeight{};
    bool hasOpticalCenter{};
    double opticalCenterX{};
    double opticalCenterY{};
};

// Read optional acquisition and provenance records after the validated pixel payload.
void ReadCvRawMetadata(IStream* stream, uint64_t pixelEnd, uint64_t fileSize, CvRawMetadata& metadata) noexcept;
