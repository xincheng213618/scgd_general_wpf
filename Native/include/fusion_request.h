#pragma once
#include "fusion_options.h"
#include <nlohmann/json.hpp>
#include <opencv2/imgcodecs.hpp>
#include <filesystem>
#include <fstream>
#include <limits>
#include <string>
#include <vector>
#include <string_view>
#include <utility>

#include <array>
#include <memory>
#include <optional>
#include <Windows.h>

namespace fusion_read_detail {
struct CloseFileHandle {
    void operator()(void* handle) const noexcept { CloseHandle(handle); }
};

struct UnmapFileView {
    void operator()(const void* view) const noexcept { UnmapViewOfFile(view); }
};

inline std::optional<cv::Mat> TryDecodeMappedFile(const std::filesystem::path& path) {
    constexpr LONGLONG minimumLength = 8LL * 1024 * 1024;
    HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return std::nullopt;
    const std::unique_ptr<void, CloseFileHandle> fileOwner(file);
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file, &size) || size.QuadPart < minimumLength || size.QuadPart > (std::numeric_limits<int>::max)())
        return std::nullopt;

    // A volume GUID is available for a local volume only. Confirm it is fixed.
    std::array<wchar_t, 1024> finalPath{};
    const DWORD length = GetFinalPathNameByHandleW(file, finalPath.data(), static_cast<DWORD>(finalPath.size()),
        VOLUME_NAME_GUID | FILE_NAME_OPENED);
    if (length == 0 || length >= finalPath.size()) return std::nullopt;
    std::wstring_view name(finalPath.data(), length);
    constexpr std::wstring_view volumePrefix = LR"(\\?\Volume{)";
    if (!name.starts_with(volumePrefix)) return std::nullopt;
    const size_t separator = name.find(L'}', volumePrefix.size());
    if (separator == std::wstring_view::npos || separator + 1 >= name.size() || name[separator + 1] != L'\\')
        return std::nullopt;
    finalPath[separator + 2] = L'\0';
    if (GetDriveTypeW(finalPath.data()) != DRIVE_FIXED) return std::nullopt;

    const std::unique_ptr<void, CloseFileHandle> mapping(CreateFileMappingW(file, nullptr, PAGE_READONLY, 0, 0, nullptr));
    if (!mapping) return std::nullopt;
    const size_t bytes = static_cast<size_t>(size.QuadPart);
    const std::unique_ptr<const void, UnmapFileView> view(MapViewOfFile(mapping.get(), FILE_MAP_READ, 0, 0, bytes));
    if (!view) return std::nullopt;
    cv::Mat encoded(1, static_cast<int>(bytes), CV_8U, const_cast<void*>(view.get()));
    return cv::imdecode(encoded, cv::IMREAD_UNCHANGED);
}
}


inline bool ParseFusionRequest(const char* text, std::vector<std::string>& files, FusionOptions& options,
    bool& inputFilesReadLocked) {
    inputFilesReadLocked = false;
    if (!text) return false;
    const auto request = nlohmann::json::parse(text, nullptr, false);
    if (request.is_discarded()) return false;
    try {
        const auto& paths = request.is_array() ? request : request.at("files");
        files = paths.get<std::vector<std::string>>();
        if (request.is_object() && request.contains("options")) {
            const auto& config = request.at("options");
            if (!config.is_object()) return false;
            for (const auto& item : config.items()) {
                const auto& key = item.key();
                const auto& value = item.value();
                if (key == "focusWindow" || key == "consistencyWindow" || key == "focusStep") {
                    if (!value.is_number_integer()) return false;
                    const auto number = value.get<int64_t>();
                    if (number < 1 || number > 1024) return false;
                    if (key == "focusWindow") options.focusWindow = static_cast<int>(number);
                    else if (key == "consistencyWindow") options.consistencyWindow = static_cast<int>(number);
                    else options.focusStep = static_cast<int>(number);
                }
                else if (key == "alpha" || key == "threshold") {
                    if (!value.is_number()) return false;
                    if (key == "alpha") options.alpha = value.get<float>();
                    else options.threshold = value.get<float>();
                }
                else return false;
            }
        }
        if (files.empty() || !options.valid()) return false;
        for (const auto& path : files) if (path.empty()) return false;
        if (request.is_object()) {
            const auto locked = request.find("inputFilesReadLocked");
            inputFilesReadLocked = locked != request.end() && locked->is_boolean() && locked->get<bool>();
        }
        return true;
    }
    catch (const nlohmann::json::exception&) { return false; }
}

// JSON paths are UTF-8. Windows OpenCV imread uses the active ANSI codepage;
// open through std::filesystem instead so Chinese and other Unicode paths work.
inline cv::Mat ReadFusionImage(const std::string& path, bool inputFilesReadLocked) {
#if defined(__cpp_char8_t)
    const std::filesystem::path nativePath(std::u8string(path.begin(), path.end()));
#else
    const std::filesystem::path nativePath = std::filesystem::u8path(path);
#endif
    if (inputFilesReadLocked) {
        if (auto decoded = fusion_read_detail::TryDecodeMappedFile(nativePath)) return std::move(*decoded);
    }
    std::ifstream stream(nativePath, std::ios::binary | std::ios::ate);
    if (!stream) return {};
    const std::streamoff length = stream.tellg();
    if (length <= 0 || length > (std::numeric_limits<int>::max)()) return {};
    std::vector<unsigned char> bytes(static_cast<size_t>(length));
    stream.seekg(0);
    if (!stream.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(length))) return {};
    return cv::imdecode(bytes, cv::IMREAD_UNCHANGED);
}
