#include <windows.h>
#include <objbase.h>
#include <propkey.h>
#include <propsys.h>
#include <propvarutil.h>
#include <strsafe.h>

#include <algorithm>
#include <atomic>
#include <new>

#include "CvRawHeader.h"
#include "CvRawMetadata.h"

namespace
{
    // Keep in sync with the ServiceHost file association registration.
    constexpr CLSID HandlerClsid =
        {0x6a30d11b, 0xe95e, 0x49d3, {0xb4, 0x7e, 0xc8, 0x71, 0x35, 0x0a, 0x7a, 0x49}};

    // Keep these IDs in sync with ColorVision.CvRaw.propdesc.
    constexpr GUID CvRawProperties =
        {0x4b23a2ec, 0x5880, 0x4bd5, {0xa8, 0x79, 0x20, 0x80, 0x82, 0xfa, 0x65, 0x0d}};
    constexpr PROPERTYKEY ChannelCount{CvRawProperties, 2};
    constexpr PROPERTYKEY BitsPerChannel{CvRawProperties, 3};
    constexpr PROPERTYKEY ExposureByChannel{CvRawProperties, 4};
    constexpr PROPERTYKEY Gain{CvRawProperties, 5};
    constexpr PROPERTYKEY NdPosition{CvRawProperties, 6};
    constexpr PROPERTYKEY FormatVersion{CvRawProperties, 7};
    constexpr PROPERTYKEY CameraMode{CvRawProperties, 8};
    constexpr PROPERTYKEY CaptureDeviceName{CvRawProperties, 9};
    constexpr PROPERTYKEY CaptureChannelOrder{CvRawProperties, 10};
    constexpr PROPERTYKEY AverageFrameCount{CvRawProperties, 11};
    constexpr PROPERTYKEY SensorRoi{CvRawProperties, 12};
    constexpr PROPERTYKEY OpticalCenter{CvRawProperties, 13};
    constexpr PROPERTYKEY CalibrationTemplate{CvRawProperties, 14};

    const PROPERTYKEY* const Properties[] = {
        &PKEY_Image_Dimensions,
        &PKEY_Image_HorizontalSize,
        &PKEY_Image_VerticalSize,
        &PKEY_Image_BitDepth,
        &ChannelCount,
        &BitsPerChannel,
        &PKEY_Photo_ExposureTime,
        &ExposureByChannel,
        &Gain,
        &NdPosition,
        &FormatVersion,
        &PKEY_Photo_DateTaken,
        &PKEY_Photo_CameraManufacturer,
        &PKEY_Photo_CameraModel,
        &PKEY_Photo_CameraSerialNumber,
        &CameraMode,
        &CaptureDeviceName,
        &CaptureChannelOrder,
        &AverageFrameCount,
        &SensorRoi,
        &OpticalCenter,
        &CalibrationTemplate,
    };

    std::atomic_ulong moduleReferences{0};

    HRESULT FormatChannelExposures(const CvRawHeader& header, PROPVARIANT* value) noexcept
    {
        wchar_t text[ARRAYSIZE(header.exposureMilliseconds) * 20 + 1];
        wchar_t* next = text;
        size_t remaining = ARRAYSIZE(text);
        for (uint32_t index = 0; index < header.channels; ++index)
        {
            const wchar_t* separator = index == 0 ? L"" : L" / ";
            const float exposure = header.exposureMilliseconds[index];
            const HRESULT result = exposure > 0
                ? StringCchPrintfExW(next, remaining, &next, &remaining, 0, L"%ls%.7g", separator, static_cast<double>(exposure))
                : StringCchCopyExW(next, remaining, separator, &next, &remaining, 0);
            if (FAILED(result)) return result;
        }
        return InitPropVariantFromString(text, value);
    }

    class ModuleReference
    {
    public:
        ModuleReference() noexcept { ++moduleReferences; }
        ~ModuleReference() { --moduleReferences; }
        ModuleReference(const ModuleReference&) = delete;
        ModuleReference& operator=(const ModuleReference&) = delete;
    };

    class CvRawPropertyHandler final : public IInitializeWithStream, public IPropertyStore, public IPropertyStoreCapabilities
    {
    public:
        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** result) noexcept override
        {
            if (!result) return E_POINTER;
            *result = nullptr;
            if (iid == __uuidof(IUnknown) || iid == __uuidof(IPropertyStore))
                *result = static_cast<IPropertyStore*>(this);
            else if (iid == __uuidof(IInitializeWithStream))
                *result = static_cast<IInitializeWithStream*>(this);
            else if (iid == __uuidof(IPropertyStoreCapabilities))
                *result = static_cast<IPropertyStoreCapabilities*>(this);
            else
                return E_NOINTERFACE;
            AddRef();
            return S_OK;
        }

        ULONG STDMETHODCALLTYPE AddRef() noexcept override { return ++references_; }

        ULONG STDMETHODCALLTYPE Release() noexcept override
        {
            const ULONG remaining = --references_;
            if (!remaining) delete this;
            return remaining;
        }

        HRESULT STDMETHODCALLTYPE Initialize(IStream* stream, DWORD mode) noexcept override
        {
            if (!stream) return E_POINTER;
            if ((mode & 0x3) != STGM_READ) return STG_E_ACCESSDENIED;

            Initialization expected = Initialization::Empty;
            if (!initialization_.compare_exchange_strong(expected, Initialization::Reading))
                return HRESULT_FROM_WIN32(ERROR_ALREADY_INITIALIZED);

            const HRESULT result = ReadCvRawHeader(stream, header_);
            if (SUCCEEDED(result)) ReadCvRawMetadata(stream, header_.pixelEnd, header_.fileSize, metadata_);
            initialization_.store(SUCCEEDED(result) ? Initialization::Ready : Initialization::Empty);
            return result;
        }

        HRESULT STDMETHODCALLTYPE GetCount(DWORD* count) noexcept override
        {
            if (!count) return E_POINTER;
            *count = 0;
            if (initialization_.load() != Initialization::Ready) return CO_E_NOTINITIALIZED;
            for (const auto* key : Properties)
                if (HasValue(*key)) ++*count;
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetAt(DWORD index, PROPERTYKEY* key) noexcept override
        {
            if (!key) return E_POINTER;
            *key = PKEY_Null;
            if (initialization_.load() != Initialization::Ready) return CO_E_NOTINITIALIZED;
            for (const auto* candidate : Properties)
            {
                if (!HasValue(*candidate)) continue;
                if (index-- != 0) continue;
                *key = *candidate;
                return S_OK;
            }
            return E_INVALIDARG;
        }

        HRESULT STDMETHODCALLTYPE GetValue(REFPROPERTYKEY key, PROPVARIANT* value) noexcept override
        {
            if (!value) return E_POINTER;
            PropVariantInit(value);
            if (initialization_.load() != Initialization::Ready) return CO_E_NOTINITIALIZED;
            if (!HasValue(key)) return S_OK;
            if (const wchar_t* text = GetMetadataText(key))
                return InitPropVariantFromString(text, value);

            if (IsEqualPropertyKey(key, PKEY_Image_Dimensions))
            {
                wchar_t dimensions[32];
                const HRESULT result = StringCchPrintfW(dimensions, ARRAYSIZE(dimensions), L"%u x %u", header_.width, header_.height);
                if (FAILED(result)) return result;
                return InitPropVariantFromString(dimensions, value);
            }
            if (IsEqualPropertyKey(key, PKEY_Image_HorizontalSize))
                return InitPropVariantFromUInt32(header_.width, value);
            if (IsEqualPropertyKey(key, PKEY_Image_VerticalSize))
                return InitPropVariantFromUInt32(header_.height, value);
            if (IsEqualPropertyKey(key, PKEY_Image_BitDepth))
                return InitPropVariantFromUInt32(header_.bitsPerPixel, value);
            if (IsEqualPropertyKey(key, PKEY_Photo_ExposureTime))
                return InitPropVariantFromDouble(header_.exposureSeconds, value);
            if (IsEqualPropertyKey(key, ChannelCount))
                return InitPropVariantFromUInt32(header_.channels, value);
            if (IsEqualPropertyKey(key, BitsPerChannel))
                return InitPropVariantFromUInt32(header_.bitsPerChannel, value);
            if (IsEqualPropertyKey(key, ExposureByChannel))
                return FormatChannelExposures(header_, value);
            if (IsEqualPropertyKey(key, Gain))
                return InitPropVariantFromDouble(header_.gain, value);
            if (IsEqualPropertyKey(key, NdPosition))
                return InitPropVariantFromUInt32(static_cast<uint32_t>(header_.hasNdPort ? header_.ndPort : metadata_.ndPosition), value);
            if (IsEqualPropertyKey(key, FormatVersion))
                return InitPropVariantFromUInt32(header_.formatVersion, value);
            if (IsEqualPropertyKey(key, PKEY_Photo_DateTaken))
                return InitPropVariantFromFileTime(&metadata_.capturedTime, value);
            if (IsEqualPropertyKey(key, AverageFrameCount))
                return InitPropVariantFromUInt32(metadata_.averageCount, value);
            if (IsEqualPropertyKey(key, SensorRoi))
            {
                if (metadata_.roiWidth == 0 && metadata_.roiHeight == 0)
                    return InitPropVariantFromString(L"全幅", value);

                wchar_t roi[96];
                const HRESULT result = StringCchPrintfW(roi, ARRAYSIZE(roi), L"X=%u, Y=%u, %u x %u",
                    metadata_.roiX, metadata_.roiY, metadata_.roiWidth, metadata_.roiHeight);
                if (FAILED(result)) return result;
                return InitPropVariantFromString(roi, value);
            }
            if (IsEqualPropertyKey(key, OpticalCenter))
            {
                wchar_t center[64];
                const HRESULT result = StringCchPrintfW(center, ARRAYSIZE(center), L"(%.8g, %.8g)",
                    metadata_.opticalCenterX, metadata_.opticalCenterY);
                if (FAILED(result)) return result;
                return InitPropVariantFromString(center, value);
            }
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE SetValue(REFPROPERTYKEY, REFPROPVARIANT) noexcept override { return STG_E_ACCESSDENIED; }
        HRESULT STDMETHODCALLTYPE Commit() noexcept override { return STG_E_ACCESSDENIED; }
        HRESULT STDMETHODCALLTYPE IsPropertyWritable(REFPROPERTYKEY) noexcept override { return S_FALSE; }

    private:
        enum class Initialization { Empty, Reading, Ready };

        bool HasValue(REFPROPERTYKEY key) const noexcept
        {
            if (const wchar_t* text = GetMetadataText(key)) return *text != L'\0';
            if (IsEqualPropertyKey(key, PKEY_Photo_ExposureTime)) return header_.exposureSeconds > 0;
            if (IsEqualPropertyKey(key, ExposureByChannel))
                return std::any_of(header_.exposureMilliseconds, header_.exposureMilliseconds + header_.channels,
                    [](float exposure) { return exposure > 0; });
            if (IsEqualPropertyKey(key, Gain)) return header_.hasFiniteGain;
            if (IsEqualPropertyKey(key, NdPosition)) return header_.hasNdPort || metadata_.hasNdPosition;
            if (IsEqualPropertyKey(key, PKEY_Photo_DateTaken))
                return metadata_.capturedTime.dwHighDateTime != 0 || metadata_.capturedTime.dwLowDateTime != 0;
            if (IsEqualPropertyKey(key, AverageFrameCount)) return metadata_.averageCount != 0;
            if (IsEqualPropertyKey(key, SensorRoi)) return metadata_.hasSensorRoi;
            if (IsEqualPropertyKey(key, OpticalCenter)) return metadata_.hasOpticalCenter;
            return true;
        }

        const wchar_t* GetMetadataText(REFPROPERTYKEY key) const noexcept
        {
            if (IsEqualPropertyKey(key, PKEY_Photo_CameraManufacturer)) return metadata_.cameraManufacturer;
            if (IsEqualPropertyKey(key, PKEY_Photo_CameraModel)) return metadata_.cameraModel;
            if (IsEqualPropertyKey(key, PKEY_Photo_CameraSerialNumber)) return metadata_.cameraSerialNumber;
            if (IsEqualPropertyKey(key, CameraMode)) return metadata_.cameraMode;
            if (IsEqualPropertyKey(key, CaptureDeviceName)) return metadata_.deviceName;
            if (IsEqualPropertyKey(key, CaptureChannelOrder)) return metadata_.channelOrder;
            if (IsEqualPropertyKey(key, CalibrationTemplate)) return metadata_.calibrationTemplate;
            return nullptr;
        }

        ModuleReference module_;
        std::atomic_ulong references_{1};
        std::atomic<Initialization> initialization_{Initialization::Empty};
        CvRawHeader header_{};
        CvRawMetadata metadata_{};
    };

    class HandlerClassFactory final : public IClassFactory
    {
    public:
        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** result) noexcept override
        {
            if (!result) return E_POINTER;
            *result = nullptr;
            if (iid != __uuidof(IUnknown) && iid != __uuidof(IClassFactory)) return E_NOINTERFACE;
            *result = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }

        ULONG STDMETHODCALLTYPE AddRef() noexcept override { return ++references_; }

        ULONG STDMETHODCALLTYPE Release() noexcept override
        {
            const ULONG remaining = --references_;
            if (!remaining) delete this;
            return remaining;
        }

        HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** result) noexcept override
        {
            if (!result) return E_POINTER;
            *result = nullptr;
            if (outer) return CLASS_E_NOAGGREGATION;
            auto* handler = new (std::nothrow) CvRawPropertyHandler;
            if (!handler) return E_OUTOFMEMORY;
            const HRESULT status = handler->QueryInterface(iid, result);
            handler->Release();
            return status;
        }

        HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) noexcept override
        {
            if (lock) ++moduleReferences;
            else --moduleReferences;
            return S_OK;
        }

    private:
        ModuleReference module_;
        std::atomic_ulong references_{1};
    };
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID iid, void** result)
{
    if (!result) return E_POINTER;
    *result = nullptr;
    if (clsid != HandlerClsid) return CLASS_E_CLASSNOTAVAILABLE;
    auto* factory = new (std::nothrow) HandlerClassFactory;
    if (!factory) return E_OUTOFMEMORY;
    const HRESULT status = factory->QueryInterface(iid, result);
    factory->Release();
    return status;
}

STDAPI DllCanUnloadNow()
{
    return moduleReferences.load() == 0 ? S_OK : S_FALSE;
}
