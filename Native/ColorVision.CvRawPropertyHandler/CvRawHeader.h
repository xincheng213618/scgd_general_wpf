#pragma once

#include <cstdint>
#include <objidl.h>

struct CvRawHeader
{
    static constexpr int32_t MaxChannels = 16;

    uint32_t width{};
    uint32_t height{};
    uint32_t bitsPerPixel{};
    double exposureSeconds{};
    uint32_t formatVersion{};
    uint32_t channels{};
    uint32_t bitsPerChannel{};
    float exposureMilliseconds[MaxChannels]{};
    float gain{};
    bool hasFiniteGain{};
    int32_t ndPort{};
    bool hasNdPort{};
    uint64_t pixelEnd{};
    uint64_t fileSize{};
};

HRESULT ReadCvRawHeader(IStream* stream, CvRawHeader& header) noexcept;
