#include "pch.h"
#include "fusion_request.h"
#include "Windows.h"
#include "opencv_media_export.h"
#include "algorithm.h"
#include "algorithm/distortion/distortion_p9.h"
#include "algorithm/distortion/grid_distortion_v2.h"
#include "algorithm/luminous_area/luminous_area_v2.h"
#include "algorithm/sfr/sfr_bmw4.h"
#include "algorithm/surface_defect/surface_defect.h"
#include "native_log.h"
#include <opencv2/opencv.hpp>
#include <nlohmann\json.hpp>
#include <algorithm>
#include <array>
#include <atomic>
#include <string>
#include <locale>
#include <codecvt>
#include <cmath>
#include <combaseapi.h>
#include <cctype>
#include <cstring>
#include <cstdint>
#include <exception>
#include <future>
#include <limits>
#include <memory>
#include <source_location>
#include <vector>

#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <immintrin.h>
#endif

using json = nlohmann::json;

namespace
{
constexpr int ExportInvalidArgument = -1;
constexpr int ExportAlgorithmFailed = -2;
constexpr int ExportAllocationFailed = -3;
constexpr int ExportInvalidJson = -4;
constexpr int ExportOpenCvException = -5;
constexpr int ExportStdException = -6;
constexpr int ExportUnknownException = -7;

void LogCommonFailure(const char* operation, int resultCode) noexcept
{
	if (resultCode >= 0) {
		return;
	}

	const auto level = resultCode == ExportAlgorithmFailed
		? cvnative::LogLevel::Warn
		: resultCode == ExportAllocationFailed
		? cvnative::LogLevel::Error
		: cvnative::LogLevel::Debug;
	cvnative::LogFailure(level, "common.export", operation, resultCode);
}

template <typename Func>
int GuardIntExportImpl(const char* operation, Func func) noexcept
{
	try {
		const int result = func();
		LogCommonFailure(operation, result);
		return result;
	}
	catch (const json::exception& ex) {
		cvnative::LogException("common.export", operation, ExportInvalidJson, "json::exception", ex.what());
		return ExportInvalidJson;
	}
	catch (const cv::Exception& ex) {
		cvnative::LogException("common.export", operation, ExportOpenCvException, "cv::Exception", ex.what());
		return ExportOpenCvException;
	}
	catch (const std::exception& ex) {
		cvnative::LogException("common.export", operation, ExportStdException, "std::exception", ex.what());
		return ExportStdException;
	}
	catch (...) {
		cvnative::LogException("common.export", operation, ExportUnknownException, "unknown");
		return ExportUnknownException;
	}
}

template <typename Func>
double GuardDoubleExportImpl(const char* operation, Func func) noexcept
{
	try {
		const double result = func();
		if (result < 0.0) {
			cvnative::LogFailure(cvnative::LogLevel::Debug, "common.export", operation, -1);
		}
		return result;
	}
	catch (const cv::Exception& ex) {
		cvnative::LogException("common.export", operation, -1, "cv::Exception", ex.what());
		return -1.0;
	}
	catch (const std::exception& ex) {
		cvnative::LogException("common.export", operation, -1, "std::exception", ex.what());
		return -1.0;
	}
	catch (...) {
		cvnative::LogException("common.export", operation, -1, "unknown");
		return -1.0;
	}
}

template <typename Func>
int GuardHImageExportImpl(const char* operation, HImage* outImage, Func func) noexcept
{
	if (outImage != nullptr) {
		*outImage = HImage{};
	}

	return GuardIntExportImpl(operation, [&]() -> int {
		if (outImage == nullptr) {
			return ExportInvalidArgument;
		}

		return func();
		});
}

template <typename Func>
int GuardIntExport(
	Func func,
	const std::source_location& location = std::source_location::current()) noexcept
{
	return GuardIntExportImpl(location.function_name(), std::move(func));
}

template <typename Func>
double GuardDoubleExport(
	Func func,
	const std::source_location& location = std::source_location::current()) noexcept
{
	return GuardDoubleExportImpl(location.function_name(), std::move(func));
}

template <typename Func>
int GuardHImageExport(
	HImage* outImage,
	Func func,
	const std::source_location& location = std::source_location::current()) noexcept
{
	return GuardHImageExportImpl(location.function_name(), outImage, std::move(func));
}

cv::Mat CreateMatView(const HImage& img)
{
	return HImageToMatView(img);
}

bool TryParseJson(const char* text, json& parsed)
{
	if (text == nullptr) {
		return false;
	}

	parsed = json::parse(text, nullptr, false);
	return !parsed.is_discarded();
}

bool TryParseJson(const std::string& text, json& parsed)
{
	parsed = json::parse(text, nullptr, false);
	return !parsed.is_discarded();
}

int CopyJsonResult(const json& outputJson, char** result)
{
	if (result == nullptr) {
		return ExportInvalidArgument;
	}

	*result = nullptr;
	const std::string output = outputJson.dump();
	const size_t length = output.length() + 1;
	if (length > static_cast<size_t>(std::numeric_limits<int>::max())) {
		return ExportAllocationFailed;
	}

	char* buffer = static_cast<char*>(CoTaskMemAlloc(static_cast<SIZE_T>(length)));
	if (buffer == nullptr) {
		return ExportAllocationFailed;
	}

	std::memcpy(buffer, output.c_str(), length);
	*result = buffer;
	return static_cast<int>(length);
}

void ReadBmwSfr4ConfigFields(const json& j, cvcore::sfr::BmwSfr4Config& config)
{
	if (!j.is_object()) {
		return;
	}

	config.pixelPitch = j.value("PixelPitch", j.value("pixelPitch", config.pixelPitch));
	config.polynomialDegree = j.value("PolynomialDegree", j.value("polynomialDegree", config.polynomialDegree));
	config.binning = j.value("Binning", j.value("binning", config.binning));
	config.threshold = j.value("Threshold", j.value("threshold", config.threshold));
	config.minTargetArea = j.value("MinArea", j.value("minTargetArea", config.minTargetArea));
	config.maxTargetArea = j.value("MaxArea", j.value("maxTargetArea", config.maxTargetArea));
	config.maxTargets = j.value("MaxTargets", j.value("maxTargets", config.maxTargets));
	config.roiWidth = j.value("RoiWidth", j.value("roi_w", j.value("dst_roi_w", config.roiWidth)));
	config.roiHeight = j.value("RoiHeight", j.value("roi_h", j.value("dst_roi_h", config.roiHeight)));
	config.maxCurveLength = j.value("MaxCurveLength", j.value("maxCurveLength", config.maxCurveLength));
	config.edgeOffsetRatio = j.value("EdgeOffsetRatio", j.value("edgeOffsetRatio", config.edgeOffsetRatio));
	config.minAspectRatio = j.value("MinAspectRatio", j.value("minAspectRatio", config.minAspectRatio));
	config.maxAspectRatio = j.value("MaxAspectRatio", j.value("maxAspectRatio", config.maxAspectRatio));
	config.closeKernel = j.value("CloseKernel", j.value("closeKernel", config.closeKernel));
	config.openKernel = j.value("OpenKernel", j.value("openKernel", config.openKernel));
	config.borderMargin = j.value("BorderMargin", j.value("borderMargin", config.borderMargin));
	config.requireFullTarget = j.value("RequireFullTarget", j.value("requireFullTarget", config.requireFullTarget));
	config.requireFourCurves = j.value("RequireFourCurves", j.value("requireFourCurves", config.requireFourCurves));
	config.usePcaAngle = j.value("UsePcaAngle", j.value("usePcaAngle", config.usePcaAngle));

	config.activeEdges[0] = j.value("ActiveLeft", j.value("active_Left", config.activeEdges[0]));
	config.activeEdges[1] = j.value("ActiveTop", j.value("active_Top", config.activeEdges[1]));
	config.activeEdges[2] = j.value("ActiveRight", j.value("active_Right", config.activeEdges[2]));
	config.activeEdges[3] = j.value("ActiveBottom", j.value("active_Bottom", config.activeEdges[3]));
}

cvcore::sfr::BmwSfr4Config ParseBmwSfr4Config(const json& root)
{
	cvcore::sfr::BmwSfr4Config config;
	ReadBmwSfr4ConfigFields(root, config);
	if (root.contains("sfrAutoPoi1")) {
		ReadBmwSfr4ConfigFields(root.at("sfrAutoPoi1"), config);
	}
	return config;
}

void ReadDistortionP9ConfigFields(const json& j, cvcore::distortion::DistortionP9Config& config)
{
	if (!j.is_object()) {
		return;
	}

	config.expectedRows = j.value("expectedRows", j.value("brightNumY", config.expectedRows));
	config.expectedCols = j.value("expectedCols", j.value("brightNumX", config.expectedCols));
	config.threshold = j.value("threshold", j.value("Threshold", config.threshold));
	config.brightTarget = j.value("brightTarget", j.value("BrightTarget", config.brightTarget));
	config.minRectSize = j.value("minRectSize", j.value("outRectSizeMin", j.value("MinRectSize", config.minRectSize)));
	config.maxRectSize = j.value("maxRectSize", j.value("outRectSizeMax", j.value("MaxRectSize", config.maxRectSize)));
	config.minArea = j.value("minArea", j.value("MinArea", config.minArea));
	config.maxArea = j.value("maxArea", j.value("MaxArea", config.maxArea));
	config.erodeKernel = j.value("erodeKernel", j.value("ErodeKernel", config.erodeKernel));
	config.erodeIterations = j.value("erodeIterations", j.value("erodeTime", j.value("ErodeIterations", config.erodeIterations)));
	config.dilateIterations = j.value("dilateIterations", j.value("DilateIterations", config.dilateIterations));
	config.maxCandidates = j.value("maxCandidates", j.value("MaxCandidates", config.maxCandidates));
	config.tvCalcWay = j.value("tvCalcWay", j.value("TvCaclWay", config.tvCalcWay));
	config.sortWithPca = j.value("sortWithPca", j.value("SortWithPca", config.sortWithPca));
}

cvcore::distortion::DistortionP9Config ParseDistortionP9Config(const json& root)
{
	cvcore::distortion::DistortionP9Config config;
	ReadDistortionP9ConfigFields(root, config);
	if (root.contains("CommonParams")) {
		ReadDistortionP9ConfigFields(root.at("CommonParams"), config);
	}
	if (root.contains("Point9Params")) {
		ReadDistortionP9ConfigFields(root.at("Point9Params"), config);
	}
	if (root.contains("caclDistorType")) {
		ReadDistortionP9ConfigFields(root.at("caclDistorType"), config);
	}
	return config;
}

double ReadRatioValue(const json& root, const char* lowerName, const char* upperName, double fallback)
{
	double value = root.value(lowerName, root.value(upperName, fallback));
	return value > 1.0 ? value / 100.0 : value;
}

std::vector<int> ReadIntArray(const json& root, const char* lowerName, const char* upperName, const std::vector<int>& fallback)
{
	const json* value = nullptr;
	if (root.contains(lowerName) && root.at(lowerName).is_array()) {
		value = &root.at(lowerName);
	}
	else if (root.contains(upperName) && root.at(upperName).is_array()) {
		value = &root.at(upperName);
	}

	if (value == nullptr) {
		return fallback;
	}

	std::vector<int> output;
	output.reserve(value->size());
	for (const auto& item : *value) {
		if (item.is_number_integer()) {
			output.push_back(item.get<int>());
		}
	}

	return output.empty() ? fallback : output;
}

int ReadSurfaceDefectChannel(const json& root, int fallback)
{
	if (root.contains("channel")) {
		const json& value = root.at("channel");
		if (value.is_number_integer()) {
			return value.get<int>();
		}
		if (value.is_string()) {
			std::string channel = value.get<std::string>();
			std::transform(channel.begin(), channel.end(), channel.begin(), [](unsigned char c) {
				return static_cast<char>(std::tolower(c));
			});
			if (channel == "b" || channel == "blue") return 0;
			if (channel == "g" || channel == "green") return 1;
			if (channel == "r" || channel == "red") return 2;
			return -1;
		}
	}
	if (root.contains("Channel") && root.at("Channel").is_number_integer()) {
		return root.at("Channel").get<int>();
	}
	return fallback;
}

cvcore::surface_defect::SurfaceDefectConfig ParseSurfaceDefectConfig(const json& root)
{
	cvcore::surface_defect::SurfaceDefectConfig config;
	if (!root.is_object()) {
		return config;
	}

	config.channel = ReadSurfaceDefectChannel(root, config.channel);
	config.scales = ReadIntArray(root, "scales", "Scales", config.scales);
	config.darkThreshold = ReadRatioValue(root, "darkThreshold", "DarkThreshold", config.darkThreshold);
	config.brightThreshold = ReadRatioValue(root, "brightThreshold", "BrightThreshold", config.brightThreshold);
	config.minArea = root.value("minArea", root.value("MinArea", config.minArea));
	config.maxArea = root.value("maxArea", root.value("MaxArea", config.maxArea));
	config.muraMinArea = root.value("muraMinArea", root.value("MuraMinArea", config.muraMinArea));
	config.openKernel = root.value("openKernel", root.value("OpenKernel", config.openKernel));
	config.closeKernel = root.value("closeKernel", root.value("CloseKernel", config.closeKernel));
	config.mergeDistance = root.value("mergeDistance", root.value("MergeDistance", config.mergeDistance));
	config.maxDefects = root.value("maxDefects", root.value("MaxDefects", config.maxDefects));
	config.enableDark = root.value("enableDark", root.value("EnableDark", config.enableDark));
	config.enableBright = root.value("enableBright", root.value("EnableBright", config.enableBright));
	config.enableLineDetect = root.value("enableLineDetect", root.value("EnableLineDetect", config.enableLineDetect));
	config.lineAspectRatio = root.value("lineAspectRatio", root.value("LineAspectRatio", config.lineAspectRatio));
	config.minSeverity = root.value("minSeverity", root.value("MinSeverity", config.minSeverity));
	config.minorSeverity = root.value("minorSeverity", root.value("MinorSeverity", config.minorSeverity));
	config.majorSeverity = root.value("majorSeverity", root.value("MajorSeverity", config.majorSeverity));
	config.criticalSeverity = root.value("criticalSeverity", root.value("CriticalSeverity", config.criticalSeverity));
	return config;
}

json SurfaceDefectConfigToJson(const cvcore::surface_defect::SurfaceDefectConfig& config)
{
	return json{
		{ "channel", config.channel },
		{ "scales", config.scales },
		{ "darkThreshold", config.darkThreshold },
		{ "brightThreshold", config.brightThreshold },
		{ "minArea", config.minArea },
		{ "maxArea", config.maxArea },
		{ "muraMinArea", config.muraMinArea },
		{ "openKernel", config.openKernel },
		{ "closeKernel", config.closeKernel },
		{ "mergeDistance", config.mergeDistance },
		{ "maxDefects", config.maxDefects },
		{ "enableDark", config.enableDark },
		{ "enableBright", config.enableBright },
		{ "enableLineDetect", config.enableLineDetect },
		{ "lineAspectRatio", config.lineAspectRatio },
		{ "minSeverity", config.minSeverity },
		{ "minorSeverity", config.minorSeverity },
		{ "majorSeverity", config.majorSeverity },
		{ "criticalSeverity", config.criticalSeverity }
	};
}

json DistortionP9ConfigToJson(const cvcore::distortion::DistortionP9Config& config)
{
	return json{
		{ "expectedRows", config.expectedRows },
		{ "expectedCols", config.expectedCols },
		{ "threshold", config.threshold },
		{ "brightTarget", config.brightTarget },
		{ "minRectSize", config.minRectSize },
		{ "maxRectSize", config.maxRectSize },
		{ "minArea", config.minArea },
		{ "maxArea", config.maxArea },
		{ "erodeKernel", config.erodeKernel },
		{ "erodeIterations", config.erodeIterations },
		{ "dilateIterations", config.dilateIterations },
		{ "maxCandidates", config.maxCandidates },
		{ "tvCalcWay", config.tvCalcWay },
		{ "sortWithPca", config.sortWithPca }
	};
}

json DistortionP9MetricsToJson(const cvcore::distortion::DistortionP9Metric& metrics)
{
	return json{
		{ "horizontalTvPercent", metrics.horizontalTvPercent },
		{ "verticalTvPercent", metrics.verticalTvPercent },
		{ "topPercent", metrics.topPercent },
		{ "bottomPercent", metrics.bottomPercent },
		{ "leftPercent", metrics.leftPercent },
		{ "rightPercent", metrics.rightPercent },
		{ "keystoneHorizontalPercent", metrics.keystoneHorizontalPercent },
		{ "keystoneVerticalPercent", metrics.keystoneVerticalPercent },
		{ "topWidth", metrics.topWidth },
		{ "middleWidth", metrics.middleWidth },
		{ "bottomWidth", metrics.bottomWidth },
		{ "leftHeight", metrics.leftHeight },
		{ "centerHeight", metrics.centerHeight },
		{ "rightHeight", metrics.rightHeight },
		{ "gridWidth", metrics.gridWidth },
		{ "gridHeight", metrics.gridHeight }
	};
}

json StringArrayToJson(const std::vector<std::string>& values)
{
	json output = json::array();
	for (const auto& value : values) {
		output.push_back(value);
	}
	return output;
}

json RectToJson(const cv::Rect& rect, const cv::Point& origin);

json DistortionP9PointToJson(const cvcore::distortion::DistortionP9Point& point, const cv::Point& origin)
{
	return json{
		{ "id", point.id },
		{ "row", point.row },
		{ "col", point.col },
		{ "name", point.name },
		{ "x", point.center.x + origin.x },
		{ "y", point.center.y + origin.y },
		{ "area", point.area },
		{ "boundingRect", point.boundingRect.empty() ? json(nullptr) : RectToJson(point.boundingRect, origin) }
	};
}

cv::Rect TryGetConfigMaskRect(const json& root)
{
	if (!root.contains("MaskRect") || !root.at("MaskRect").is_object()) {
		return cv::Rect();
	}

	const json& mask = root.at("MaskRect");
	if (!mask.value("enable", false)) {
		return cv::Rect();
	}

	return cv::Rect(
		mask.value("x", 0),
		mask.value("y", 0),
		mask.value("w", 0),
		mask.value("h", 0));
}

json RectToJson(const cv::Rect& rect, const cv::Point& origin)
{
	return json{
		{ "x", rect.x + origin.x },
		{ "y", rect.y + origin.y },
		{ "w", rect.width },
		{ "h", rect.height }
	};
}

json PointToJson(const cv::Point2d& point, const cv::Point& origin)
{
	return json{
		{ "x", point.x + origin.x },
		{ "y", point.y + origin.y }
	};
}

std::string SurfaceDefectGrade(double severity, const cvcore::surface_defect::SurfaceDefectConfig& config)
{
	if (severity >= config.criticalSeverity) {
		return "critical";
	}
	if (severity >= config.majorSeverity) {
		return "major";
	}
	if (severity >= config.minorSeverity) {
		return "minor";
	}
	return severity > 0.0 ? "trace" : "ok";
}

json SurfaceDefectToJson(
	const cvcore::surface_defect::SurfaceDefectItem& defect,
	const cv::Point& origin,
	const cvcore::surface_defect::SurfaceDefectConfig& config)
{
	return json{
		{ "id", defect.id },
		{ "type", defect.type },
		{ "polarity", defect.polarity },
		{ "grade", SurfaceDefectGrade(defect.severity, config) },
		{ "scale", defect.scale },
		{ "x", defect.boundingRect.x + origin.x },
		{ "y", defect.boundingRect.y + origin.y },
		{ "w", defect.boundingRect.width },
		{ "h", defect.boundingRect.height },
		{ "centerX", defect.center.x + origin.x },
		{ "centerY", defect.center.y + origin.y },
		{ "area", defect.area },
		{ "meanDelta", defect.meanDelta },
		{ "minDelta", defect.minDelta },
		{ "maxDelta", defect.maxDelta },
		{ "maxDeltaAbs", defect.maxDeltaAbs },
		{ "severity", defect.severity },
		{ "aspectRatio", defect.aspectRatio },
		{ "fillRatio", defect.fillRatio },
		{ "boundingRect", RectToJson(defect.boundingRect, origin) }
	};
}

json SfrCurveToJson(const cvcore::sfr::BmwSfr4Curve& curve, const cv::Point& origin, int maxCurveLength)
{
	json curveJson;
	curveJson["id"] = curve.id;
	curveJson["name"] = curve.name;
	curveJson["roi"] = RectToJson(curve.roi, origin);
	curveJson["edgeSlope"] = curve.sfr.edgeSlope;
	curveJson["mtf10_norm"] = curve.sfr.mtf10_norm;
	curveJson["mtf50_norm"] = curve.sfr.mtf50_norm;
	curveJson["mtf10_cypix"] = curve.sfr.mtf10_cypix;
	curveJson["mtf50_cypix"] = curve.sfr.mtf50_cypix;

	int length = static_cast<int>(std::min(curve.sfr.freq.size(), curve.sfr.sfr.size()));
	if (maxCurveLength > 0) {
		length = std::min(length, maxCurveLength);
	}

	curveJson["frequency"] = json::array();
	curveJson["domainSamplingData"] = json::array();
	for (int i = 0; i < length; ++i) {
		curveJson["frequency"].push_back(curve.sfr.freq[static_cast<size_t>(i)]);
		curveJson["domainSamplingData"].push_back(curve.sfr.sfr[static_cast<size_t>(i)]);
	}

	return curveJson;
}

struct CoTaskMemBufferDeleter
{
	void operator()(unsigned char* data) const noexcept
	{
		if (data != nullptr) {
			CoTaskMemFree(data);
		}
	}
};

using CoTaskMemBuffer = std::unique_ptr<unsigned char, CoTaskMemBufferDeleter>;

cv::Mat SelectRangeChannel(const cv::Mat& mat, int channel, cv::ColorConversionCodes grayConversion, cv::Mat& temp)
{
	if (mat.channels() == 1) return mat;

	if (channel >= 0 && channel < mat.channels()) {
		cv::extractChannel(mat, temp, channel);
	}
	else {
		cv::cvtColor(mat, temp, grayConversion);
	}

	return temp;
}


#if defined(_M_X64) && !defined(_M_ARM64EC)
__declspec(noinline) void FindBgr48ChannelRange(const cv::Mat& mat, int channel, double& minimum, double& maximum)
{
	constexpr int pixels = 16;
	constexpr int pixelBytes = 6;
	alignas(16) std::int8_t bytes[3][16];
	std::memset(bytes, -1, sizeof(bytes));
	for (int lane = 0; lane < 16; ++lane) {
		const int offset = (lane / 2) * pixelBytes + channel * 2 + lane % 2;
		bytes[offset / 16][lane] = static_cast<std::int8_t>(offset % 16);
	}
	const auto mask0 = _mm256_broadcastsi128_si256(_mm_load_si128(reinterpret_cast<const __m128i*>(bytes[0])));
	const auto mask1 = _mm256_broadcastsi128_si256(_mm_load_si128(reinterpret_cast<const __m128i*>(bytes[1])));
	const auto mask2 = _mm256_broadcastsi128_si256(_mm_load_si128(reinterpret_cast<const __m128i*>(bytes[2])));

	const int stripeCount = std::max(1, std::min({mat.rows, 32, cv::getNumThreads()}));
	std::array<std::array<std::uint16_t, 2>, 32> extrema{};
	cv::parallel_for_(cv::Range(0, stripeCount), [&](const cv::Range& range) {
		for (int stripe = range.start; stripe < range.end; ++stripe) {
			const int start = static_cast<int>(static_cast<std::int64_t>(mat.rows) * stripe / stripeCount);
			const int end = static_cast<int>(static_cast<std::int64_t>(mat.rows) * (stripe + 1) / stripeCount);
			auto low = _mm256_set1_epi16(-1);
			auto high = _mm256_setzero_si256();
			std::uint16_t tailMin = 65535, tailMax = 0;
			for (int y = start; y < end; ++y) {
				const auto* row = mat.ptr<unsigned char>(y);
				int x = 0;
				for (; x <= mat.cols - pixels; x += pixels) {
					const auto* p = row + static_cast<std::size_t>(x) * pixelBytes;
					const auto first = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(p));
					const auto second = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(p + 32));
					const auto third = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(p + 64));
					// Arrange the two eight-pixel blocks in separate AVX lanes.
					const auto a = _mm256_shuffle_epi8(_mm256_permute2x128_si256(first, second, 0x30), mask0);
					const auto b = _mm256_shuffle_epi8(_mm256_permute2x128_si256(first, third, 0x21), mask1);
					const auto c = _mm256_shuffle_epi8(_mm256_permute2x128_si256(second, third, 0x30), mask2);
					const auto values = _mm256_or_si256(_mm256_or_si256(a, b), c);
					low = _mm256_min_epu16(low, values);
					high = _mm256_max_epu16(high, values);
				}
				for (; x < mat.cols; ++x) {
					std::uint16_t value;
					std::memcpy(&value, row + static_cast<std::size_t>(x) * pixelBytes + channel * 2, sizeof(value));
					tailMin = std::min(tailMin, value);
					tailMax = std::max(tailMax, value);
				}
			}
			alignas(32) std::uint16_t lows[16], highs[16];
			_mm256_store_si256(reinterpret_cast<__m256i*>(lows), low);
			_mm256_store_si256(reinterpret_cast<__m256i*>(highs), high);
			extrema[stripe] = { std::min(tailMin, *std::min_element(std::begin(lows), std::end(lows))),
				std::max(tailMax, *std::max_element(std::begin(highs), std::end(highs))) };
		}
		_mm256_zeroupper();
	}, stripeCount);
	minimum = 65535;
	maximum = 0;
	for (int stripe = 0; stripe < stripeCount; ++stripe) {
		minimum = std::min(minimum, static_cast<double>(extrema[stripe][0]));
		maximum = std::max(maximum, static_cast<double>(extrema[stripe][1]));
	}
}
#endif

void FindIntegerColorRange(const cv::Mat& mat, int channel, cv::ColorConversionCodes grayConversion, double& minimum, double& maximum)
{
	constexpr size_t tileBytes = 512 * 1024;
	const int rowsPerTile = static_cast<int>(std::max(size_t{1}, tileBytes / (mat.cols * mat.elemSize1())));
	const int tileCount = 1 + (mat.rows - 1) / rowsPerTile;
	std::vector<cv::Vec2d> extrema(tileCount);
	cv::parallel_for_(cv::Range(0, tileCount), [&](const cv::Range& range) {
		cv::Mat temp;
		for (int tile = range.start; tile < range.end; ++tile) {
			const int top = tile * rowsPerTile;
			const int bottom = top + std::min(rowsPerTile, mat.rows - top);
			const cv::Mat source = SelectRangeChannel(mat.rowRange(top, bottom), channel, grayConversion, temp);
			cv::minMaxLoc(source, &extrema[tile][0], &extrema[tile][1]);
		}
	});
	minimum = extrema[0][0];
	maximum = extrema[0][1];
	for (const cv::Vec2d& tile : extrema) {
		minimum = std::min(minimum, tile[0]);
		maximum = std::max(maximum, tile[1]);
	}
}

int GetImageRange(const HImage& image, uint* outMin, uint* outMax, int channel, cv::ColorConversionCodes grayConversion)
{
	if (outMin != nullptr) *outMin = 0;
	if (outMax != nullptr) *outMax = 0;
	if (outMin == nullptr || outMax == nullptr) return ExportInvalidArgument;

	const cv::Mat mat = CreateMatView(image);
	if (mat.empty()) return -1;

	double minimum, maximum;
#if defined(_M_X64) && !defined(_M_ARM64EC)
	if (mat.total() >= 2'000'000 && mat.type() == CV_16UC3 && mat.cols >= 16
		&& channel >= 0 && channel < 3 && cv::checkHardwareSupport(CV_CPU_AVX2)) {
		FindBgr48ChannelRange(mat, channel, minimum, maximum);
	}
	else
#endif
	if (mat.total() >= 2'000'000 && (mat.channels() == 3 || mat.channels() == 4)
		&& (mat.depth() == CV_8U || mat.depth() == CV_16U)) {
		// Reduce each temporary gray tile before reading the next one.
		FindIntegerColorRange(mat, channel, grayConversion, minimum, maximum);
	}
	else {
		cv::Mat temp;
		const cv::Mat gray = SelectRangeChannel(mat, channel, grayConversion, temp);
		cv::minMaxLoc(gray, &minimum, &maximum);
	}

	*outMin = (uint)std::max(minimum, 0.0);
	*outMax = (uint)std::max(maximum, 0.0);
	return 0;
}

bool IsPseudoColorOutputCompatible(const cv::Mat& source, const cv::Mat& output)
{
	return !source.empty()
		&& !output.empty()
		&& output.rows == source.rows
		&& output.cols == source.cols
		&& output.type() == CV_8UC3;
}

bool TryBuildBgr8Image(const cv::Mat& mat, cv::Mat& bgr8)
{
	if (mat.empty()) {
		return false;
	}

	cv::Mat bgr;
	switch (mat.channels())
	{
	case 3:
		bgr = mat;
		break;
	case 4:
		cv::cvtColor(mat, bgr, cv::COLOR_BGRA2BGR);
		break;
	default:
		return false;
	}

	if (bgr.depth() == CV_8U) {
		bgr8 = bgr;
		return !bgr8.empty() && bgr8.type() == CV_8UC3;
	}

	cv::Mat source = bgr;
	cv::Mat temp32;
	if (bgr.depth() == CV_64F) {
		bgr.convertTo(temp32, CV_MAKETYPE(CV_32F, bgr.channels()));
		source = temp32;
	}
	if (source.depth() == CV_32F) {
		cv::patchNaNs(source, 0.0);
	}

	cv::normalize(source, bgr8, 0, 255, cv::NORM_MINMAX, CV_8U);
	return !bgr8.empty() && bgr8.type() == CV_8UC3;
}

cv::Mat ClipToRoi(const cv::Mat& mat, const RoiRect& roi)
{
	if (mat.empty()) {
		return mat;
	}

	const cv::Rect imageRect(0, 0, mat.cols, mat.rows);
	const cv::Rect requested(roi.x, roi.y, roi.width, roi.height);
	const cv::Rect clipped = requested & imageRect;

	if (clipped.width > 0 && clipped.height > 0) {
		return mat(clipped);
	}

	return mat;
}

int LoadImagesParallel(const std::vector<std::string>& files, std::vector<cv::Mat>& images, bool inputFilesReadLocked)
{
	if (files.empty()) {
		return ExportInvalidArgument;
	}

	for (const auto& file : files) {
		if (file.empty()) {
			return ExportInvalidArgument;
		}
	}

	std::vector<std::future<cv::Mat>> futures;
	futures.reserve(files.size());
	for (const auto& file : files) {
		futures.emplace_back(std::async(std::launch::async, [file, inputFilesReadLocked]() {
			return ReadFusionImage(file, inputFilesReadLocked);
			}));
	}

	images.resize(files.size());
	for (size_t i = 0; i < futures.size(); ++i) {
		images[i] = futures[i].get();
		if (images[i].empty()) {
			return ExportAlgorithmFailed;
		}
	}

	return 0;
}

bool TryConvertToGray(const cv::Mat& mat, cv::Mat& grayMat)

{
	switch (mat.channels())
	{
	case 1:
		grayMat = mat;
		break;
	case 3:
		cv::cvtColor(mat, grayMat, cv::COLOR_BGR2GRAY);
		break;
	case 4:
		cv::cvtColor(mat, grayMat, cv::COLOR_BGRA2GRAY);
		break;
	default:
		cv::extractChannel(mat, grayMat, 0);
		break;
	}

	return !grayMat.empty();
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
__m256i FloatNaNMask(__m256i bits)
{
    const auto magnitude = _mm256_set1_epi32(0x7fffffff);
    const auto infinity = _mm256_set1_epi32(0x7f800000);
    return _mm256_cmpgt_epi32(_mm256_and_si256(bits, magnitude), infinity);
}

__declspec(noinline) bool ContainsFloatNaN(const cv::Mat& image)
{
    constexpr int lanes = 8;
    const int vectorCount = static_cast<int>(image.total() / lanes);
    std::atomic<bool> found{false};
    cv::parallel_for_(cv::Range(0, vectorCount), [&](const cv::Range& vectors) {
        if (found.load(std::memory_order_relaxed)) return;
        const auto* input = image.data + static_cast<size_t>(vectors.start) * lanes * sizeof(float);
        for (int vector = vectors.start; vector < vectors.end; ++vector, input += lanes * sizeof(float)) {
            const auto bits = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(input));
            const auto nan = FloatNaNMask(bits);
            if (!_mm256_testz_si256(nan, nan)) {
                found.store(true, std::memory_order_relaxed);
                return;
            }
        }
    }, (std::min)(cv::getNumThreads(), 8));
    if (found.load(std::memory_order_relaxed)) return true;

    // Inspect bits so signaling NaNs also take the original sanitizing path.
    for (size_t i = static_cast<size_t>(vectorCount) * lanes; i < image.total(); ++i) {
        std::uint32_t bits;
        std::memcpy(&bits, image.data + i * sizeof(float), sizeof(bits));
        if ((bits & 0x7fffffffu) > 0x7f800000u) return true;
    }
    return false;
}

__declspec(noinline) cv::Mat CopyFocusFloats(const cv::Mat& image)
{
    constexpr int lanes = 8;
    cv::Mat clean(image.size(), CV_32F);
    cv::parallel_for_(cv::Range(0, image.rows), [&](const cv::Range& rows) {
        for (int y = rows.start; y < rows.end; ++y) {
            const auto* source = image.ptr(y);
            auto* destination = clean.ptr(y);
            int x = 0;
            for (; x <= image.cols - lanes; x += lanes) {
                const size_t offset = static_cast<size_t>(x) * sizeof(float);
                const auto bits = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(source + offset));
                const auto values = _mm256_andnot_si256(FloatNaNMask(bits), bits);
                _mm256_storeu_si256(reinterpret_cast<__m256i*>(destination + offset), values);
            }
            for (; x < image.cols; ++x) {
                const size_t offset = static_cast<size_t>(x) * sizeof(float);
                std::uint32_t bits;
                std::memcpy(&bits, source + offset, sizeof(bits));
                if ((bits & 0x7fffffffu) > 0x7f800000u) bits = 0;
                std::memcpy(destination + offset, &bits, sizeof(bits));
            }
        }
    }, (std::min)(cv::getNumThreads(), 8));
    return clean;
}
#endif

bool TryBuildGrayFocusInput(const cv::Mat& mat, cv::Mat& grayMat)
{
	if (mat.empty() || mat.data == nullptr) {
		return false;
	}

	if (mat.depth() == CV_64F) {
		cv::Mat mat32;
		mat.convertTo(mat32, CV_MAKETYPE(CV_32F, mat.channels()));
		if (!TryConvertToGray(mat32, grayMat)) {
			return false;
		}
		cv::patchNaNs(grayMat, 0.0f);
		return true;
	}

#if defined(_M_X64) && !defined(_M_ARM64EC)
	if (mat.type() == CV_32FC1 && mat.total() >= 512 * 1024
		&& mat.total() <= (std::numeric_limits<int>::max)() && cv::checkHardwareSupport(CV_CPU_AVX2)) {
		if (mat.isContinuous() && !ContainsFloatNaN(mat)) {
			// The former clone made Sobel and Laplacian treat the ROI as an isolated image.
			grayMat = cv::Mat(mat.rows, mat.cols, mat.type(), mat.data, mat.step);
		}
		else {
			grayMat = CopyFocusFloats(mat);
		}
		return !grayMat.empty();
	}
#endif

	if (!TryConvertToGray(mat, grayMat)) {
		return false;
	}

	if (grayMat.depth() == CV_32F) {
		// A single-channel conversion is a shallow view of the caller-owned frame.
		// Keep leased source buffers immutable while sanitizing non-finite values.
		if (grayMat.data == mat.data) {
			grayMat = grayMat.clone();
			if (grayMat.empty()) {
				return false;
			}
		}
		cv::patchNaNs(grayMat, 0.0f);
	}
	else if (grayMat.depth() != CV_8U && grayMat.depth() != CV_16U) {
		return false;
	}

	return true;
}

inline double Square(double value)
{
	return value * value;
}

#ifdef _MSC_VER
#pragma float_control(precise, on, push)
#endif
double ReduceLaplacian8(const cv::Mat& gray, bool variance)
{
	constexpr int bandRows = 64;
	const int bandCount = (gray.rows - 1) / bandRows + 1;
	struct Moments { double sum = 0.0; double magnitude = 0.0; };
	std::vector<Moments> bands(bandCount);
	const int stripes = (std::min)({bandCount, 8, cv::getNumThreads()});
	cv::parallel_for_(cv::Range(0, bandCount), [&](const cv::Range& range) {
		cv::Mat laplacian;
		for (int band = range.start; band < range.end; ++band) {
			const int top = band * bandRows;
			const int end = top + (std::min)(bandRows, gray.rows - top);
			// Keep the parent image visible to OpenCV at band and ROI borders.
			cv::Laplacian(gray.rowRange(top, end), laplacian, CV_16S, 3);
			if (variance) bands[band].sum = cv::sum(laplacian)[0];
			bands[band].magnitude = variance ? laplacian.dot(laplacian) : cv::norm(laplacian, cv::NORM_L1);
		}
	}, stripes);

	// For 8-bit input, all 3x3 derivatives have magnitude at most 2040.
	// Their integer sums and square sums fit exactly in double for int-sized images.
	Moments total;
	for (const auto& band : bands) {
		total.sum += band.sum;
		total.magnitude += band.magnitude;
	}
	const double scale = 1.0 / gray.total();
	if (!variance) return total.magnitude * scale;
	// Match meanStdDev's rounding and the original squared-deviation score.
	const double mean = total.sum * scale;
	const double deviation = std::sqrt((std::max)(total.magnitude * scale - mean * mean, 0.0));
	return Square(deviation);
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
constexpr unsigned FocusMxcsrControls = 0xFFC0;
constexpr unsigned DefaultFocusMxcsrControls = 0x1F80;

template<typename Sample>
__m256i LoadFocusSamples(const Sample* row)
{
	if constexpr (sizeof(Sample) == 1) {
		return _mm256_cvtepu8_epi32(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(row)));
	}
	else {
		return _mm256_cvtepu16_epi32(_mm_loadu_si128(reinterpret_cast<const __m128i*>(row)));
	}
}

struct LaplacianMoments
{
    std::int64_t sum = 0;
    std::uint64_t squares = 0;
};

template<typename Sample, bool variance>
__declspec(noinline) LaplacianMoments ReduceLaplacianRow(const Sample* up, const Sample* center,
    const Sample* down, int width, bool firstIsBorder, bool lastIsBorder)
{
    auto sum = _mm256_setzero_si256();
    auto squaresEven = _mm256_setzero_si256();
    auto squaresOdd = _mm256_setzero_si256();
    int x = firstIsBorder ? 1 : 0;
    const int end = width - static_cast<int>(lastIsBorder);
    for (; x <= end - 8; x += 8) {
        const auto upper = _mm256_add_epi32(LoadFocusSamples(up + x - 1), LoadFocusSamples(up + x + 1));
        const auto lower = _mm256_add_epi32(LoadFocusSamples(down + x - 1), LoadFocusSamples(down + x + 1));
        const auto diff = _mm256_sub_epi32(_mm256_add_epi32(upper, lower), _mm256_slli_epi32(LoadFocusSamples(center + x), 2));
        if constexpr (variance) {
            sum = _mm256_add_epi32(sum, diff);
            squaresEven = _mm256_add_epi64(squaresEven, _mm256_mul_epi32(diff, diff));
            const auto odd = _mm256_srli_epi64(diff, 32);
            squaresOdd = _mm256_add_epi64(squaresOdd, _mm256_mul_epi32(odd, odd));
        }
        else {
            sum = _mm256_add_epi32(sum, _mm256_abs_epi32(diff));
        }
    }
    alignas(32) std::int32_t sums[8];
    _mm256_store_si256(reinterpret_cast<__m256i*>(sums), sum);
    LaplacianMoments moments;
    for (int lane = 0; lane < 8; ++lane) moments.sum += sums[lane];
    if constexpr (variance) {
        alignas(32) std::uint64_t squares[4];
        _mm256_store_si256(reinterpret_cast<__m256i*>(squares), _mm256_add_epi64(squaresEven, squaresOdd));
        for (int lane = 0; lane < 4; ++lane) moments.squares += squares[lane];
    }
    const auto addPixel = [&](int pixel, int left, int right) {
        const std::int64_t diff = up[left] + up[right] + down[left] + down[right] - 4 * center[pixel];
        if constexpr (variance) {
            moments.sum += diff;
            moments.squares += diff * diff;
        }
        else {
            moments.sum += std::abs(diff);
        }
    };
    for (; x < end; ++x) addPixel(x, x - 1, x + 1);
    if (firstIsBorder) addPixel(0, 1, 1);
    if (lastIsBorder) addPixel(width - 1, width - 2, width - 2);
    return moments;
}

template<typename Sample, bool variance>
bool TryReduceIntegerLaplacian(const cv::Mat& input, double& score)
{
    constexpr std::uint64_t maxExactSquares = std::uint64_t{1} << 53;
    // Each int32 lane holds at most 8,192 magnitudes of at most 262,140.
    constexpr int maxWidth = 65536;
    constexpr int colorBandRows = 128;
    const bool convertToGray = input.channels() != 1;
    constexpr int depth = sizeof(Sample) == 1 ? CV_8U : CV_16U;
    if (input.depth() != depth || input.cols < 2 || input.rows < 2 || input.cols > maxWidth
        || input.total() > (std::numeric_limits<int>::max)()
        || !cv::checkHardwareSupport(CV_CPU_AVX2)
        || (_mm_getcsr() & FocusMxcsrControls) != DefaultFocusMxcsrControls)
        return false;

    if (convertToGray) {
        if ((input.channels() != 3 && input.channels() != 4)
            || input.rows <= colorBandRows || input.total() < 4 * 1024 * 1024)
            return false;
    }
    else if (input.total() < 256 * 1024
        || (reinterpret_cast<std::uintptr_t>(input.datastart) % sizeof(Sample)) || (input.step[0] % sizeof(Sample))) {
        return false;
    }

    constexpr int maxWorkers = 8;
    const int workers = (std::max)(1, (std::min)({maxWorkers, input.rows, cv::getNumThreads()}));
    std::array<LaplacianMoments, maxWorkers> partitions{};
    std::atomic<bool> outsideExactRange{false};
    const auto reduceRows = [&](const cv::Mat& gray, int firstRow, int lastRow, LaplacianMoments& total) {
        cv::Point origin;
        cv::Size parent;
        gray.locateROI(parent, origin);
        const auto rowAt = [&](int y) {
            return reinterpret_cast<const Sample*>(gray.datastart + static_cast<size_t>(y) * gray.step[0]) + origin.x;
        };
        const bool firstIsBorder = origin.x == 0;
        const bool lastIsBorder = origin.x + gray.cols == parent.width;
        for (int y = firstRow; y < lastRow; ++y) {
            if constexpr (variance) {
                if (outsideExactRange.load(std::memory_order_relaxed)) return false;
            }
            const int row = origin.y + y;
            const int top = row == 0 ? 1 : row - 1;
            const int bottom = row + 1 == parent.height ? row - 1 : row + 1;
            const LaplacianMoments result = ReduceLaplacianRow<Sample, variance>(rowAt(top), rowAt(row), rowAt(bottom),
                gray.cols, firstIsBorder, lastIsBorder);
            if constexpr (variance) {
                if (result.squares > maxExactSquares - total.squares) {
                    outsideExactRange.store(true, std::memory_order_relaxed);
                    return false;
                }
                total.squares += result.squares;
            }
            total.sum += result.sum;
        }
        return true;
    };

    const int colorConversion = input.channels() == 3 ? cv::COLOR_BGR2GRAY : cv::COLOR_BGRA2GRAY;
    cv::parallel_for_(cv::Range(0, workers), [&](const cv::Range& range) {
        for (int worker = range.start; worker < range.end; ++worker) {
            const int firstRow = static_cast<int>(static_cast<std::int64_t>(input.rows) * worker / workers);
            const int lastRow = static_cast<int>(static_cast<std::int64_t>(input.rows) * (worker + 1) / workers);
            LaplacianMoments total;
            if (convertToGray) {
                cv::Mat grayBand;
                for (int row = firstRow; row < lastRow;) {
                    const int end = row + (std::min)(colorBandRows, lastRow - row);
                    // The full conversion isolates the clipped ROI. Include the neighboring
                    // rows of that ROI so only its outer edges use reflected borders.
                    const int top = (std::max)(0, row - 1);
                    const int bottom = end < input.rows ? end + 1 : end;
                    cv::cvtColor(input.rowRange(top, bottom), grayBand, colorConversion);
                    if (!reduceRows(grayBand, row - top, end - top, total)) return;
                    row = end;
                }
            }
            else if (!reduceRows(input, firstRow, lastRow, total)) {
                return;
            }
            partitions[worker] = total;
        }
    }, workers);

    if constexpr (variance) {
        if (outsideExactRange.load(std::memory_order_relaxed)) return false;
    }
    LaplacianMoments total;
    for (int worker = 0; worker < workers; ++worker) {
        if constexpr (variance) {
            if (partitions[worker].squares > maxExactSquares - total.squares) return false;
            total.squares += partitions[worker].squares;
        }
        total.sum += partitions[worker].sum;
    }
    // The stencil returns half the exact even Laplacian. Restore its scale
    // after accumulating the integer sums.
    const double scale = 1.0 / input.total();
    score = (2.0 * total.sum) * scale;
    if constexpr (variance) {
        const double deviation = std::sqrt((std::max)((4.0 * total.squares) * scale - score * score, 0.0));
        score = Square(deviation);
    }
    return true;
}

#if CV_VERSION_MAJOR == 5 && CV_VERSION_MINOR == 0
struct FocusGradientSums
{
    double horizontal = 0;
    double vertical = 0;
};

#pragma float_control(precise, on, push)
template<typename Sample>
__declspec(noinline) FocusGradientSums SumSquaredFocusGradients(const cv::Mat& gray, const cv::Range& rows)
{
    auto horizontalLow = _mm256_setzero_pd();
    auto horizontalHigh = _mm256_setzero_pd();
    auto verticalLow = _mm256_setzero_pd();
    auto verticalHigh = _mm256_setzero_pd();
    FocusGradientSums tail;
    const auto accumulate = [](__m256i center, __m256i neighbor, __m256d& low, __m256d& high) {
        const auto difference = _mm256_cvtepi32_ps(_mm256_sub_epi32(center, neighbor));
        const auto squared = _mm256_mul_ps(difference, difference);
        low = _mm256_add_pd(low, _mm256_cvtps_pd(_mm256_castps256_ps128(squared)));
        high = _mm256_add_pd(high, _mm256_cvtps_pd(_mm256_extractf128_ps(squared, 1)));
    };
    const auto squareDifference = [](Sample first, Sample second) {
        const float difference = static_cast<float>(first - second);
        return difference * difference;
    };
    const int columns = gray.cols;
    for (int y = rows.start; y < rows.end; ++y) {
        const Sample* row = gray.ptr<Sample>(y);
        // A self-difference in the last row contributes zero to the vertical sum.
        const Sample* next = gray.ptr<Sample>(y + (y + 1 < gray.rows));
        int x = 0;
        for (; x <= columns - 9; x += 8) {
            const auto center = LoadFocusSamples(row + x);
            accumulate(center, LoadFocusSamples(row + x + 1), horizontalLow, horizontalHigh);
            accumulate(center, LoadFocusSamples(next + x), verticalLow, verticalHigh);
        }
        for (; x < columns - 1; ++x) {
            tail.horizontal += squareDifference(row[x], row[x + 1]);
            tail.vertical += squareDifference(row[x], next[x]);
        }
        tail.vertical += squareDifference(row[x], next[x]);
    }
    alignas(32) double lanes[4];
    const auto finish = [&](double& sum, __m256d low, __m256d high) {
        _mm256_store_pd(lanes, _mm256_add_pd(low, high));
        for (double lane : lanes) sum += lane;
    };
    finish(tail.horizontal, horizontalLow, horizontalHigh);
    finish(tail.vertical, verticalLow, verticalHigh);
    return tail;
}

double FocusGradientTailCorrection(const cv::Mat& gray, int count, bool horizontal)
{
    // OpenCV 5.0's x64 CV_32F sum processes groups of six double SIMD vectors.
    // 48 is a multiple of that group for SSE2, AVX2 and AVX-512. Its scalar
    // tail can round groups of four float squares before widening them.
    constexpr int sumBlock = 48;
    const int tail = count % sumBlock;
    if (tail < 4) return 0.0;

    const int columns = gray.cols - horizontal;
    alignas(32) float squares[sumBlock];
    double exactSum = 0.0;
    for (int k = 0; k < tail; ++k) {
        const int index = count - tail + k;
        const int y = index / columns;
        const int x = index % columns;
        const float difference = static_cast<float>(gray.ptr<std::uint16_t>(y)[x]
            - gray.ptr<std::uint16_t>(y + !horizontal)[x + horizontal]);
        squares[k] = difference * difference;
        exactSum += squares[k];
    }
    // Recover this small integer sum from the original mean kernel. The
    // reciprocal's error is less than half an integer at this size.
    const double roundedSum = std::round(cv::mean(cv::Mat(1, tail, CV_32F, squares))[0] * tail);
    return roundedSum - exactSum;
}
#pragma float_control(pop)
#endif

template<typename Sample>
__declspec(noinline) void FillSquaredFocusGradient(
	const cv::Mat& gray, cv::Mat& gradient, bool horizontal, const cv::Range& rows)
{
	for (int y = rows.start; y < rows.end; ++y) {
		const Sample* first = gray.ptr<Sample>(y);
		const Sample* second = horizontal ? first + 1 : gray.ptr<Sample>(y + 1);
		float* output = gradient.ptr<float>(y);
		int x = 0;
		for (; x <= gradient.cols - 8; x += 8) {
			const auto difference = _mm256_cvtepi32_ps(_mm256_sub_epi32(
				LoadFocusSamples(first + x), LoadFocusSamples(second + x)));
			_mm256_storeu_ps(output + x, _mm256_mul_ps(difference, difference));
		}
		for (; x < gradient.cols; ++x) {
			const float difference = static_cast<float>(first[x] - second[x]);
			output[x] = difference * difference;
		}
	}
}
#endif

// Michelson contrast using the mean of each 1% tail, not single extreme pixels.
double FocusModulation(const cv::Mat& gray)
{
    const size_t n = (std::max)(size_t{1}, gray.total() / 100);
    double low = 0, high = 0;
    if (gray.depth() == CV_8U || gray.depth() == CV_16U) {
        std::vector<size_t> histogram(gray.depth() == CV_8U ? 256 : 65536);
        for (int y = 0; y < gray.rows; ++y) {
            if (gray.depth() == CV_8U) {
                const auto row = gray.ptr<unsigned char>(y);
                for (int x = 0; x < gray.cols; ++x) ++histogram[row[x]];
            } else {
                const auto row = gray.ptr<std::uint16_t>(y);
                for (int x = 0; x < gray.cols; ++x) ++histogram[row[x]];
            }
        }
        size_t left = n, right = n;
        for (size_t i = 0; i < histogram.size() && (left || right); ++i) {
            const size_t j = histogram.size() - 1 - i;
            const auto a = (std::min)(left, histogram[i]), b = (std::min)(right, histogram[j]);
            low += static_cast<double>(i) * a;
            high += static_cast<double>(j) * b;
            left -= a;
            right -= b;
        }
    } else {
        if (gray.depth() != CV_32F || !cv::checkRange(gray, true, nullptr, 0)) return -1;
        auto copy = gray.clone();
        auto first = copy.ptr<float>(), end = first + gray.total();
        std::nth_element(first, first + n - 1, end);
        for (size_t i = 0; i < n; ++i) low += first[i];
        std::nth_element(first, end - n, end);
        for (size_t i = 0; i < n; ++i) high += *(end - n + i);
    }
    return high + low > 0 ? (high - low) / (high + low) : 0;
}

#if defined(_M_X64) && !defined(_M_ARM64EC)
constexpr int kTenengradBandRows = 64;

double MeanTenengradInBands(const cv::Mat& input)
{
    // Per-band energy avoids a full-size float plane. Reduce in a fixed order.
    const bool convertToGray = input.channels() != 1;
    const int bandCount = (input.rows - 1) / kTenengradBandRows + 1;
    std::vector<double> energy(bandCount);
    cv::parallel_for_(cv::Range(0, bandCount), [&](const cv::Range& bands) {
        cv::Mat grayBand;
        cv::Mat horizontal;
        cv::Mat vertical;
        for (int band = bands.start; band < bands.end; ++band) {
            const int top = band * kTenengradBandRows;
            const int bottom = top + (std::min)(input.rows - top, kTenengradBandRows);
            cv::Mat inputs;
            if (convertToGray) {
                // Use one halo row for the Sobel kernel on each interior band edge.
                const int first = top - (top > 0);
                const int end = bottom + (bottom < input.rows);
                cv::cvtColor(input.rowRange(first, end), grayBand,
                    input.channels() == 3 ? cv::COLOR_BGR2GRAY : cv::COLOR_BGRA2GRAY);
                inputs = grayBand.rowRange(top - first, bottom - first);
            }
            else {
                inputs = input.rowRange(top, bottom);
            }
            cv::Sobel(inputs, horizontal, CV_32F, 1, 0, 3);
            cv::Sobel(inputs, vertical, CV_32F, 0, 1, 3);
            energy[band] = cv::norm(horizontal, cv::NORM_L2SQR) + cv::norm(vertical, cv::NORM_L2SQR);
        }
    }, (std::min)(8, cv::getNumThreads()));
    double total = 0;
    for (const double sum : energy) total += sum;
    return total / input.total();
}
#endif

#if defined(_M_X64) && !defined(_M_ARM64EC) && CV_VERSION_MAJOR == 5 && CV_VERSION_MINOR == 0
struct FocusIntegerMoments
{
    std::uint64_t sum = 0;
    std::uint64_t squares = 0;
    bool complete = false;
};

__declspec(noinline) void AccumulateFocusMoments16(const cv::Mat& gray, FocusIntegerMoments& total)
{
    auto squares = _mm256_setzero_si256();
    const auto low32 = _mm256_set1_epi64x(0xffffffff);
    const auto low16 = _mm256_set1_epi32(0xffff);
    for (int y = 0; y < gray.rows; ++y) {
        const unsigned char* row = gray.ptr<unsigned char>(y);
        auto sums = _mm256_setzero_si256();
        int x = 0;
        for (; x <= gray.cols - 16; x += 16) {
            const auto samples = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(row + 2 * x));
            sums = _mm256_add_epi32(sums, _mm256_add_epi32(
                _mm256_and_si256(samples, low16), _mm256_srli_epi32(samples, 16)));
            const auto squareLow = _mm256_mullo_epi16(samples, samples);
            const auto squareHigh = _mm256_mulhi_epu16(samples, samples);
            const auto lowHalf = _mm256_unpacklo_epi16(squareLow, squareHigh);
            const auto highHalf = _mm256_unpackhi_epi16(squareLow, squareHigh);
            squares = _mm256_add_epi64(squares, _mm256_add_epi64(
                _mm256_and_si256(lowHalf, low32), _mm256_srli_epi64(lowHalf, 32)));
            squares = _mm256_add_epi64(squares, _mm256_add_epi64(
                _mm256_and_si256(highHalf, low32), _mm256_srli_epi64(highHalf, 32)));
        }
        alignas(32) std::uint32_t rowSums[8];
        _mm256_store_si256(reinterpret_cast<__m256i*>(rowSums), sums);
        for (const auto sum : rowSums) total.sum += sum;
        for (; x < gray.cols; ++x) {
            std::uint16_t value;
            std::memcpy(&value, row + 2 * x, sizeof(value));
            total.sum += value;
            total.squares += static_cast<std::uint64_t>(value) * value;
        }
    }
    alignas(32) std::uint64_t totals[4];
    _mm256_store_si256(reinterpret_cast<__m256i*>(totals), squares);
    for (const auto square : totals) total.squares += square;
    _mm256_zeroupper();
}

constexpr std::uint64_t maximumExactFocusSquares = std::uint64_t{1} << 53;

bool SampledFocusSquaresFit(const cv::Mat& input, int conversion)
{
    // A small grid can reject an obviously bright frame before repeating work
    // on the legacy path. Only the complete integer sum can admit a fast result.
    constexpr int side = 16;
    constexpr int count = side * side;
    std::array<std::uint16_t, count * 4> samples;
    const std::size_t pixelBytes = input.elemSize();
    auto* output = reinterpret_cast<unsigned char*>(samples.data());
    for (int row = 0; row < side; ++row) {
        const auto* source = input.ptr<unsigned char>(
            static_cast<int>(std::int64_t{2 * row + 1} * input.rows / (2 * side)));
        for (int column = 0; column < side; ++column) {
            const auto x = std::int64_t{2 * column + 1} * input.cols / (2 * side);
            std::memcpy(output, source + x * pixelBytes, pixelBytes);
            output += pixelBytes;
        }
    }
    const cv::Mat sample(side, side, input.type(), samples.data());
    cv::Mat gray;
    if (input.channels() == 1) gray = sample;
    else cv::cvtColor(sample, gray, conversion);
    FocusIntegerMoments summary;
    AccumulateFocusMoments16(gray, summary);
    return summary.squares <= maximumExactFocusSquares * count / input.total();
}

bool TryReduceFocusDeviation16(const cv::Mat& input, double& deviation)
{
    if (input.depth() != CV_16U || input.cols > 65536 || input.cols < 32
        || (input.channels() != 1 && input.channels() != 3 && input.channels() != 4)
        || input.total() < 4 * 1024 * 1024 || input.total() > (std::numeric_limits<int>::max)()
        || !cv::checkHardwareSupport(CV_CPU_AVX2)
        || (_mm_getcsr() & FocusMxcsrControls) != DefaultFocusMxcsrControls
        || !cv::ipp::useIPP() || cv::ipp::useIPP_NotExact()) {
        return false;
    }

    constexpr int maximumWorkers = 8;
    constexpr int bandRows = 128;
    const int workers = (std::max)(1, (std::min)({maximumWorkers, input.rows, cv::getNumThreads()}));
    std::array<FocusIntegerMoments, maximumWorkers> partitions;
    const int conversion = input.channels() == 3 ? cv::COLOR_BGR2GRAY : cv::COLOR_BGRA2GRAY;
    if (!SampledFocusSquaresFit(input, conversion)) return false;
    std::atomic<std::uint64_t> completedSquares{0};
    cv::parallel_for_(cv::Range(0, workers), [&](const cv::Range& range) {
        if ((_mm_getcsr() & FocusMxcsrControls) != DefaultFocusMxcsrControls
            || !cv::ipp::useIPP() || cv::ipp::useIPP_NotExact()) return;
        cv::Mat gray;
        for (int worker = range.start; worker < range.end; ++worker) {
            const int first = static_cast<int>(static_cast<std::int64_t>(input.rows) * worker / workers);
            const int end = static_cast<int>(static_cast<std::int64_t>(input.rows) * (worker + 1) / workers);
            auto& partial = partitions[worker];
            for (int row = first; row < end;) {
                if (completedSquares.load(std::memory_order_relaxed) > maximumExactFocusSquares) return;
                const int bottom = row + (std::min)(end - row, bandRows);
                const auto source = input.rowRange(row, bottom);
                const auto before = partial.squares;
                if (input.channels() == 1) {
                    AccumulateFocusMoments16(source, partial);
                }
                else {
                    cv::cvtColor(source, gray, conversion);
                    AccumulateFocusMoments16(gray, partial);
                }
                completedSquares.fetch_add(partial.squares - before, std::memory_order_relaxed);
                row = bottom;
            }
            partial.complete = true;
        }
    }, workers);

    FocusIntegerMoments total;
    for (int worker = 0; worker < workers; ++worker) {
        if (!partitions[worker].complete) return false;
        total.sum += partitions[worker].sum;
        total.squares += partitions[worker].squares;
    }
    // OpenCV's double sum is independent of grouping in this integer range.
    if (total.squares > maximumExactFocusSquares) return false;
    const double scale = 1.0 / input.total();
    const double mean = total.sum * scale;
    deviation = std::sqrt((std::max)(total.squares * scale - mean * mean, 0.0));
    return true;
}
#endif

bool TryReduceFocusGradient(const cv::Mat& gray, double& horizontalMean, double& verticalMean)
{
#if defined(_M_X64) && !defined(_M_ARM64EC)
	if ((gray.depth() != CV_8U && gray.depth() != CV_16U)
		|| gray.total() < 256 * 1024
		|| gray.total() > (std::numeric_limits<int>::max)()
		|| !cv::checkHardwareSupport(CV_CPU_AVX2)
		|| (_mm_getcsr() & FocusMxcsrControls) != DefaultFocusMxcsrControls) {
		return false;
	}

#if CV_VERSION_MAJOR == 5 && CV_VERSION_MINOR == 0
	constexpr int maxWorkers = 8;
	const int workers = (std::max)(1, (std::min)({maxWorkers, gray.rows, cv::getNumThreads()}));
	std::array<FocusGradientSums, maxWorkers> sums{};
	std::atomic<bool> defaultControls = true;
	cv::parallel_for_(cv::Range(0, workers), [&](const cv::Range& range) {
		if ((_mm_getcsr() & FocusMxcsrControls) != DefaultFocusMxcsrControls) {
			defaultControls.store(false, std::memory_order_relaxed);
			return;
		}
		for (int worker = range.start; worker < range.end; ++worker) {
			const int first = static_cast<int>(static_cast<std::int64_t>(gray.rows) * worker / workers);
			const int end = static_cast<int>(static_cast<std::int64_t>(gray.rows) * (worker + 1) / workers);
			sums[worker] = gray.depth() == CV_8U
				? SumSquaredFocusGradients<unsigned char>(gray, cv::Range(first, end))
				: SumSquaredFocusGradients<std::uint16_t>(gray, cv::Range(first, end));
		}
	}, workers);
	if (!defaultControls.load(std::memory_order_relaxed)) return false;

	FocusGradientSums total;
	for (int worker = 0; worker < workers; ++worker) {
		total.horizontal += sums[worker].horizontal;
		total.vertical += sums[worker].vertical;
	}
	// Every float square is an integer. Below 2^53, the double additions are exact
	// regardless of grouping. Restore OpenCV's separate float tail rounding for 16U.
	constexpr double exactSumLimit = static_cast<double>(std::uint64_t{1} << 53);
	if (total.horizontal < exactSumLimit && total.vertical < exactSumLimit) {
		const int horizontalCount = static_cast<int>(gray.total()) - gray.rows;
		const int verticalCount = static_cast<int>(gray.total()) - gray.cols;
		if (gray.depth() == CV_16U) {
			total.horizontal += FocusGradientTailCorrection(gray, horizontalCount, true);
			total.vertical += FocusGradientTailCorrection(gray, verticalCount, false);
		}
		if (total.horizontal < exactSumLimit && total.vertical < exactSumLimit) {
			horizontalMean = total.horizontal * (1.0 / horizontalCount);
			verticalMean = total.vertical * (1.0 / verticalCount);
			return true;
		}
	}
#endif

	// Keep the original dimensions, strides and cv::mean reduction for both
	// axes while storing the squared differences in the same buffer.
	const size_t requiredPixels = gray.total() - (std::min)(gray.rows, gray.cols);
	cv::Mat backing(1, static_cast<int>(requiredPixels), CV_32F);
	const auto meanOfGradient = [&](bool horizontal, double& mean) {
		cv::Mat gradient(gray.rows - !horizontal, gray.cols - horizontal, CV_32F, backing.data);
		const int stripes = (std::min)({gradient.rows, 8, cv::getNumThreads()});
		std::atomic<bool> sameRounding = true;
		cv::parallel_for_(cv::Range(0, gradient.rows), [&](const cv::Range& rows) {
			if ((_mm_getcsr() & FocusMxcsrControls) != DefaultFocusMxcsrControls) {
				sameRounding.store(false, std::memory_order_relaxed);
				return;
			}
			if (gray.depth() == CV_8U) {
				FillSquaredFocusGradient<unsigned char>(gray, gradient, horizontal, rows);
			}
			else {
				FillSquaredFocusGradient<std::uint16_t>(gray, gradient, horizontal, rows);
			}
		}, stripes);
		if (!sameRounding.load(std::memory_order_relaxed)) return false;
		mean = cv::mean(gradient)[0];
		return true;
	};
	return meanOfGradient(true, horizontalMean) && meanOfGradient(false, verticalMean);
#else
	return false;
#endif
}
#ifdef _MSC_VER
#pragma float_control(pop)
#endif
}


COLORVISIONCORE_API void M_FreeHImageData(unsigned char* data)
{
	if (data != nullptr) {
		CoTaskMemFree(data);
	}
}

COLORVISIONCORE_API double M_CalArtculation(HImage img, FocusAlgorithm type, RoiRect roi)
{
    return M_FocusScoreV1(img, type, roi, 0);
}

COLORVISIONCORE_API double M_FocusScoreV1(HImage img, FocusAlgorithm type, RoiRect roi, int sourceIsRgb)
{
	return GuardDoubleExport([&]() -> double {
		cv::Mat input = ClipToRoi(CreateMatView(img), roi);
		if (input.empty()) return -1.0;
		if (sourceIsRgb && input.channels() == 3) {
			cv::Mat gray;
			cv::cvtColor(input, gray, cv::COLOR_RGB2GRAY);
			input = gray;
		}
		double value = -1.0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
		const auto reduceIntegerLaplacian = [&](const cv::Mat& view) {
			if (type == VarianceOfLaplacian) return TryReduceIntegerLaplacian<std::uint16_t, true>(view, value);
			return view.depth() == CV_8U
				? TryReduceIntegerLaplacian<unsigned char, false>(view, value)
				: TryReduceIntegerLaplacian<std::uint16_t, false>(view, value);
		};
		if ((type == Laplacian || type == VarianceOfLaplacian) && (input.channels() == 3 || input.channels() == 4)
			&& reduceIntegerLaplacian(input)) {
			return value;
		}
		if (type == Tenengrad && (input.channels() == 3 || input.channels() == 4)
			&& (input.depth() == CV_8U || input.depth() == CV_16U) && input.cols >= 2
			&& input.total() >= 4 * 1024 * 1024 && input.rows > kTenengradBandRows
			&& cv::checkHardwareSupport(CV_CPU_AVX2)) {
			return MeanTenengradInBands(input);
		}
#endif
#if defined(_M_X64) && !defined(_M_ARM64EC) && CV_VERSION_MAJOR == 5 && CV_VERSION_MINOR == 0
		if ((type == Variance || type == StandardDeviation) && TryReduceFocusDeviation16(input, value)) {
			return type == Variance ? Square(value) : value;
		}
#endif
		cv::Mat gray_mat;
		if (!TryBuildGrayFocusInput(input, gray_mat)) {
			return -1.0;
		}

		cv::Mat mean;
		cv::Mat stddev;
		cv::Mat grad_x;
		cv::Mat grad_y;

		switch (type)
		{
		case Variance:
			cv::meanStdDev(gray_mat, mean, stddev);
			value = Square(stddev.at<double>(0, 0));
			break;

		case StandardDeviation:
			cv::meanStdDev(gray_mat, mean, stddev);
			value = stddev.at<double>(0, 0);
			break;

		case Tenengrad:
			if (gray_mat.rows < 2 || gray_mat.cols < 2) {
				return 0.0;
			}
#if defined(_M_X64) && !defined(_M_ARM64EC)
			if ((gray_mat.depth() == CV_8U || gray_mat.depth() == CV_16U)
				&& gray_mat.total() >= 512 * 1024 && gray_mat.rows > kTenengradBandRows) {
				value = MeanTenengradInBands(gray_mat);
				break;
			}
#endif
			cv::Sobel(gray_mat, grad_x, CV_32F, 1, 0, 3);
			cv::Sobel(gray_mat, grad_y, CV_32F, 0, 1, 3);
			value = (cv::norm(grad_x, cv::NORM_L2SQR) + cv::norm(grad_y, cv::NORM_L2SQR)) / gray_mat.total();
			break;

		case CalResol:
			value = FocusModulation(gray_mat);
			break;

		case Laplacian:
		case VarianceOfLaplacian:
		{
			if (gray_mat.rows < 2 || gray_mat.cols < 2) {
				return 0.0;
			}
			const bool variance = type == VarianceOfLaplacian;
#if defined(_M_X64) && !defined(_M_ARM64EC)
			if (reduceIntegerLaplacian(gray_mat)) {
				break;
			}
#endif
			if (gray_mat.depth() == CV_8U && gray_mat.total() >= 256 * 1024
				&& gray_mat.total() <= (std::numeric_limits<int>::max)()) {
				value = ReduceLaplacian8(gray_mat, variance);
				break;
			}
			cv::Mat laplacian_mat;
			cv::Laplacian(gray_mat, laplacian_mat, CV_32F, 3);
			if (variance) {
				cv::meanStdDev(laplacian_mat, mean, stddev);
				value = Square(stddev.at<double>(0, 0));
			}
			else {
				value = cv::mean(cv::abs(laplacian_mat))[0];
			}
			break;
		}

		case EnergyOfGradient:
		{
			if (gray_mat.rows < 2 || gray_mat.cols < 2) {
				return 0.0;
			}
			double horizontalMean = 0.0;
			double verticalMean = 0.0;
			if (TryReduceFocusGradient(gray_mat, horizontalMean, verticalMean)) {
				value = horizontalMean + verticalMean;
				break;
			}
			cv::subtract(gray_mat(cv::Rect(1, 0, gray_mat.cols - 1, gray_mat.rows)), gray_mat(cv::Rect(0, 0, gray_mat.cols - 1, gray_mat.rows)), grad_x, cv::noArray(), CV_32F);
			cv::subtract(gray_mat(cv::Rect(0, 1, gray_mat.cols, gray_mat.rows - 1)), gray_mat(cv::Rect(0, 0, gray_mat.cols, gray_mat.rows - 1)), grad_y, cv::noArray(), CV_32F);
			cv::multiply(grad_x, grad_x, grad_x);
			cv::multiply(grad_y, grad_y, grad_y);
			value = cv::mean(grad_x)[0] + cv::mean(grad_y)[0];
			break;
		}

		case SpatialFrequency:
		{
			if (gray_mat.rows < 2 || gray_mat.cols < 2) {
				return 0.0;
			}

#if defined(_M_FP_FAST)
			// Release /fp:fast folds each squared square root to its input.
			double horizontalMean = 0.0;
			double verticalMean = 0.0;
			if (TryReduceFocusGradient(gray_mat, horizontalMean, verticalMean)) {
				value = std::sqrt(horizontalMean + verticalMean);
				break;
			}
#endif

			double RF = 0.0;
			double CF = 0.0;
			cv::Mat diff_x;
			cv::Mat diff_y;

			cv::subtract(gray_mat.colRange(1, gray_mat.cols), gray_mat.colRange(0, gray_mat.cols - 1), diff_x, cv::noArray(), CV_32F);
			cv::subtract(gray_mat.rowRange(1, gray_mat.rows), gray_mat.rowRange(0, gray_mat.rows - 1), diff_y, cv::noArray(), CV_32F);
			cv::multiply(diff_x, diff_x, diff_x);
			cv::multiply(diff_y, diff_y, diff_y);
			RF = std::sqrt(cv::mean(diff_x)[0]);
			CF = std::sqrt(cv::mean(diff_y)[0]);
			value = std::sqrt(RF * RF + CF * CF);
			break;
		}
		default:
			cv::meanStdDev(gray_mat, mean, stddev);
			value = Square(stddev.at<double>(0, 0));
			break;
		}

		return std::isfinite(value) ? value : -1.0;
		});
}

	COLORVISIONCORE_API int FreeResult(char* result) {
		if (result != nullptr) {
			CoTaskMemFree(result);
		}
		return 0;
	}



COLORVISIONCORE_API int M_PseudoColor(HImage img, HImage* outImage, uint min, uint max, cv::ColormapTypes types, int channel)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);

		if (mat.empty())
			return -1;

		cv::Mat out;
		int ret = pseudoColorTo(mat, out, min, max, types, channel);
		if (ret != 0)
			return ret;

		return MatToHImage(out, outImage);
		});
}

COLORVISIONCORE_API int M_PseudoColorAutoRange(HImage img, HImage* outImage, uint min, uint max, cv::ColormapTypes types, int channel, uint dataMin, uint dataMax)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);

		if (mat.empty())
			return -1;

		cv::Mat out;
		int ret = pseudoColorAutoRangeTo(mat, out, min, max, types, dataMin, dataMax, channel);
		if (ret != 0)
			return ret;

		return MatToHImage(out, outImage);
		});
}

COLORVISIONCORE_API int M_PseudoColorInto(HImage img, HImage outImage, uint min, uint max, cv::ColormapTypes types, int channel)
{
	return GuardIntExport([&]() -> int {
		cv::Mat mat = CreateMatView(img);
		cv::Mat output = CreateMatView(outImage);

		if (mat.empty())
			return -1;

		if (!IsPseudoColorOutputCompatible(mat, output))
			return -2;

		return pseudoColorTo(mat, output, min, max, types, channel);
		});
}

COLORVISIONCORE_API int M_PseudoColorAutoRangeInto(HImage img, HImage outImage, uint min, uint max, cv::ColormapTypes types, int channel, uint dataMin, uint dataMax)
{
	return GuardIntExport([&]() -> int {
		cv::Mat mat = CreateMatView(img);
		cv::Mat output = CreateMatView(outImage);

		if (mat.empty())
			return -1;

		if (!IsPseudoColorOutputCompatible(mat, output))
			return -2;

		return pseudoColorAutoRangeTo(mat, output, min, max, types, dataMin, dataMax, channel);
		});
}

COLORVISIONCORE_API int M_GetMinMax(HImage img, uint* outMin, uint* outMax, int channel)
{
	return GuardIntExport([&]() { return GetImageRange(img, outMin, outMax, channel, cv::COLOR_BGR2GRAY); });
}

COLORVISIONCORE_API int M_GetRgbMinMax(HImage img, uint* outMin, uint* outMax)
{
	return GuardIntExport([&]() { return GetImageRange(img, outMin, outMax, -1, cv::COLOR_RGB2GRAY); });
}

COLORVISIONCORE_API int M_AutoLevelsAdjust(HImage img, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);

		if (mat.empty())
			return -1;
		cv::Mat out;
		if (!TryBuildBgr8Image(mat, out)) {
			return ExportInvalidArgument;
		}
		cv::Mat outMat;
		autoLevelsAdjust(out, outMat);
		return MatToHImage(outMat, outImage);
		});
}

COLORVISIONCORE_API int M_AutomaticColorAdjustment(HImage img, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		cv::Mat out;
		if (!TryBuildBgr8Image(mat, out)) {
			return ExportInvalidArgument;
		}
		automaticColorAdjustment(out);
		return MatToHImage(out, outImage);
		});
}

COLORVISIONCORE_API int M_AutomaticToneAdjustment(HImage img, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		cv::Mat out;
		if (!TryBuildBgr8Image(mat, out)) {
			return ExportInvalidArgument;
		}
		automaticToneAdjustment(out, 1);
		return MatToHImage(out, outImage);
		});
}

COLORVISIONCORE_API int M_DrawPoiImage(HImage img, HImage* outImage,int radius, int* point , int pointCount, int thickness)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		if (radius <= 0 || thickness < -1 || pointCount < 0 || (pointCount % 2) != 0) {
			return ExportInvalidArgument;
		}
		if (pointCount > 0 && point == nullptr) {
			return ExportInvalidArgument;
		}
		if (mat.channels() != 1 && mat.channels() != 3) {
			return ExportInvalidArgument;
		}
		if (mat.channels() == 1 && mat.depth() == CV_64F) {
			// Preserve OpenCV's unsupported-depth error before attempting output allocation.
			cv::cvtColor(mat, mat, cv::COLOR_GRAY2BGR);
		}

		constexpr int outputChannels = 3;
		size_t stride = 0;
		size_t totalBytes = 0;
		int outputType = 0;
		if (!HImageTryGetRowBytes(mat.cols, outputChannels, img.depth, &stride, &outputType)
			|| stride > static_cast<size_t>((std::numeric_limits<int>::max)())
			|| !HImageTryMultiplySize(mat.rows, stride, &totalBytes)) {
			return ExportAllocationFailed;
		}
		CoTaskMemBuffer buffer(static_cast<uchar*>(CoTaskMemAlloc(totalBytes)));
		if (!buffer) {
			return ExportAllocationFailed;
		}

		cv::Mat out(mat.rows, mat.cols, outputType, buffer.get(), stride);
		if (mat.channels() == 1) {
			cv::cvtColor(mat, out, cv::COLOR_GRAY2BGR);
		}
		else {
			mat.copyTo(out);
		}
		const int drawRet = drawPoiImage(out, out, radius, point, pointCount, thickness);
		if (drawRet != 0) {
			return ExportAlgorithmFailed;
		}

		*outImage = HImage{ mat.rows, mat.cols, outputChannels, img.depth, static_cast<int>(stride), false, buffer.release() };
		return 0;
		});
}





template <std::size_t N>
static int FindClosestFactor(int value, const int (&allowedFactors)[N])
{
	int closestFactor = allowedFactors[0];
	for (std::size_t i = 1; i < N; ++i)
	{
		if (std::abs(value - allowedFactors[i]) < std::abs(value - closestFactor))
		{
			closestFactor = allowedFactors[i];
		}
	}
	return closestFactor;
}

COLORVISIONCORE_API int M_ConvertImage(HImage img, uchar** rowGrayPixels, int* length, int* scaleFactout,int targetPixelsX, int targetPixelsY)
{
	return GuardIntExport([&]() -> int {
		if (rowGrayPixels != nullptr) {
			*rowGrayPixels = nullptr;
		}
		if (length != nullptr) {
			*length = 0;
		}
		if (scaleFactout != nullptr) {
			*scaleFactout = 0;
		}

		if (rowGrayPixels == nullptr || length == nullptr || scaleFactout == nullptr ||
			targetPixelsX <= 0 || targetPixelsY <= 0) {
			return ExportInvalidArgument;
		}

		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;

		if (mat.channels() == 4) {
			cv::cvtColor(mat, mat, cv::COLOR_BGRA2GRAY);
		}
		else if (mat.channels() == 3) {
			cv::cvtColor(mat, mat, cv::COLOR_BGR2GRAY);
		}
		else if (mat.channels() != 1) {
			return ExportInvalidArgument;
		}

		if (mat.depth() != CV_8U) {
			cv::normalize(mat, mat, 0, 255, cv::NORM_MINMAX, CV_8U);
		}

		const long long targetPixels = static_cast<long long>(targetPixelsX) * targetPixelsY;
		const int originalWidth = mat.cols;
		const int originalHeight = mat.rows;
		if (targetPixels <= 0 || originalWidth <= 0 || originalHeight <= 0) {
			return ExportInvalidArgument;
		}

		double initialScaleFactor = std::sqrt(static_cast<double>(originalWidth) * originalHeight / targetPixels);

		constexpr int allowedFactors[] = { 1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048 };
		int scaleFactor = FindClosestFactor(static_cast<int>(std::round(initialScaleFactor)), allowedFactors);
		if (scaleFactor <= 0) {
			scaleFactor = 1;
		}

		const int newWidth = std::max(originalWidth / scaleFactor, 1);
		const int newHeight = std::max(originalHeight / scaleFactor, 1);
		const long long outputLength = static_cast<long long>(newWidth) * newHeight;
		if (outputLength <= 0 || outputLength > std::numeric_limits<int>::max()) {
			return ExportAllocationFailed;
		}

		CoTaskMemBuffer buffer(static_cast<uchar*>(CoTaskMemAlloc(static_cast<SIZE_T>(outputLength))));
		if (buffer == nullptr) {
			return ExportAllocationFailed;
		}
		uchar* const outputBuffer = buffer.get();

#pragma omp parallel for
		for (int y = 0; y < newHeight; ++y)
		{
			uchar* row = outputBuffer + static_cast<size_t>(y) * newWidth;
			for (int x = 0; x < newWidth; ++x)
			{
				const int oldX = std::min(x * scaleFactor, originalWidth - 1);
				const int oldY = std::min(y * scaleFactor, originalHeight - 1);
				row[x] = mat.at<uchar>(oldY, oldX);
			}
		}

		*length = static_cast<int>(outputLength);
		*scaleFactout = scaleFactor;
		*rowGrayPixels = buffer.release();
		return 0;
		});
}

COLORVISIONCORE_API int M_ExtractChannel(HImage img, HImage* outImage, int channel)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		if (channel < 0 || channel >= mat.channels()) {
			return ExportInvalidArgument;
		}
		cv::Mat outMat;
		cv::extractChannel(mat, outMat, channel);
		return MatToHImage(outMat, outImage);
		});
}


COLORVISIONCORE_API int M_GetWhiteBalance(HImage img, HImage* outImage, double redBalance, double greenBalance, double blueBalance)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		if (mat.channels() != 3
			|| !std::isfinite(redBalance)
			|| !std::isfinite(greenBalance)
			|| !std::isfinite(blueBalance)) {
			return ExportInvalidArgument;
		}
		cv::Mat dst;

		AdjustWhiteBalance(mat,dst, redBalance, greenBalance, blueBalance);

		return MatToHImage(dst, outImage);
		});
}

COLORVISIONCORE_API int M_ApplyGammaCorrection(HImage img, HImage* outImage, double gamma)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		if (!std::isfinite(gamma) || gamma <= 0.0) {
			return ExportInvalidArgument;
		}
		cv::Mat dst;

		ApplyGammaCorrection(mat, dst, gamma);

		return MatToHImage(dst, outImage);
		});
}

COLORVISIONCORE_API int M_AdjustBrightnessContrast(HImage img, HImage* outImage, double alpha, double beta)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;

		cv::Mat dst;
		AdjustBrightnessContrast(mat, dst, alpha, beta);

		return MatToHImage(dst, outImage);
		});
}

/// <summary>
/// 反相
/// </summary>
/// <param name="img"></param>
/// <param name="outImage"></param>
/// <returns></returns>
COLORVISIONCORE_API int M_InvertImage(HImage img, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;

		cv::Mat dst;
		cv::bitwise_not(mat, dst);

		return MatToHImage(dst, outImage);
		});
}

/// <summary>
/// 
/// </summary>
/// <param name="img"></param>
/// <param name="outImage"></param>
/// <returns></returns>
COLORVISIONCORE_API int M_Threshold(HImage img, HImage* outImage, double thresh, double maxval, int type)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;

		cv::Mat dst;
		cv::threshold(mat, dst, thresh, maxval, type);

		return MatToHImage(dst, outImage);
		});
}

COLORVISIONCORE_API int M_FindLuminousArea(HImage img, RoiRect roi, const char* config, char** result)
{
	return GuardIntExport([&]() -> int {
		if (result != nullptr) {
			*result = nullptr;
		}

		cv::Mat mat = CreateMatView(img);
		if (mat.empty() || config == nullptr || result == nullptr) {
			return ExportInvalidArgument;
		}

		cv::Rect mroi(roi.x, roi.y, roi.width, roi.height);
		bool use_roi = (mroi.width > 0 && mroi.height > 0 && (mroi & cv::Rect(0, 0, mat.cols, mat.rows)) == mroi);
		mat = use_roi ? mat(mroi) : mat;

		json j;
		if (!TryParseJson(config, j)) {
			return ExportInvalidJson;
		}
		int threshold = -1;
		if (j.contains("Threshold")) {
			threshold = j.at("Threshold").get<int>();
		}
		bool useRotatedRect = false;
		if (j.contains("UseRotatedRect")) {
			useRotatedRect = j.at("UseRotatedRect").get<bool>();
		}

		json outputJson;
		int ret = 0;

		if (useRotatedRect) {
			std::vector<cv::Point2f> corners;
			ret = findLuminousAreaCorners(mat, corners, threshold);
			if (ret == 0 && corners.size() == 4) {
				outputJson["Corners"] = {
					{corners[0].x, corners[0].y},
					{corners[1].x, corners[1].y},
					{corners[2].x, corners[2].y},
					{corners[3].x, corners[3].y}
				};
			}
			else {
				return ExportAlgorithmFailed;
			}
		}
		else {
			cv::Rect LuminousArea;
			ret = findLuminousArea(mat, LuminousArea, threshold);
			if (ret == 0) {
				outputJson["X"] = LuminousArea.x;
				outputJson["Y"] = LuminousArea.y;
				outputJson["Width"] = LuminousArea.width;
				outputJson["Height"] = LuminousArea.height;
			}
			else {
				return ExportAlgorithmFailed;
			}
		}

		return CopyJsonResult(outputJson, result);
	});
}

COLORVISIONCORE_API int M_FindLuminousAreaV2(HImage image, RoiRect roi, const char* configJson, char** resultJson)
{
	return GuardIntExport([&]() -> int {
		if (resultJson != nullptr) {
			*resultJson = nullptr;
		}

		cv::Mat imageMat = CreateMatView(image);
		if (imageMat.empty() || configJson == nullptr || resultJson == nullptr) {
			return ExportInvalidArgument;
		}

		const cv::Rect imageBounds(0, 0, imageMat.cols, imageMat.rows);
		const bool emptyRoi = roi.x == 0 && roi.y == 0 && roi.width == 0 && roi.height == 0;
		const cv::Rect requestedRoi(roi.x, roi.y, roi.width, roi.height);
		if (!emptyRoi && (requestedRoi.width <= 0 || requestedRoi.height <= 0
			|| (requestedRoi & imageBounds) != requestedRoi)) {
			return ExportInvalidArgument;
		}
		cv::Mat workImage = emptyRoi ? imageMat : imageMat(requestedRoi);

		json config;
		if (!TryParseJson(configJson, config)) {
			return ExportInvalidJson;
		}
		cvnative::luminous::FindLuminousAreaV2Config parsedConfig;
		std::string configError;
		if (!cvnative::luminous::ParseFindLuminousAreaV2Config(config, parsedConfig, configError)) {
			return ExportInvalidJson;
		}

		const cvnative::luminous::FindLuminousAreaV2Result detection =
			cvnative::luminous::FindLuminousAreaV2(workImage, parsedConfig);
		json output;
		output["Success"] = detection.success;
		output["Algorithm"] = "RobustV2";
		output["Corners"] = json::array();
		if (detection.hasCorners) {
			for (const cv::Point2f& corner : detection.corners) {
				output["Corners"].push_back({ { "X", corner.x }, { "Y", corner.y } });
			}
		}
		output["Confidence"] = std::clamp(detection.confidence, 0.0, 1.0);
		output["SideQuality"] = json::array();
		static constexpr std::array<const char*, 4> sideNames{ "Top", "Right", "Bottom", "Left" };
		for (size_t index = 0; index < detection.sideQuality.size(); ++index) {
			const auto& side = detection.sideQuality[index];
			output["SideQuality"].push_back({
				{ "Name", sideNames[index] },
				{ "Coverage", side.coverage },
				{ "InlierRatio", side.inlierRatio },
				{ "ContrastP10", side.contrastP10 },
				{ "FitRms", side.fitRms },
				{ "MaxGap", side.maxGap },
				{ "Confidence", std::clamp(side.confidence, 0.0, 1.0) },
				{ "SampleCount", side.sampleCount },
				{ "InlierCount", side.inlierCount }
			});
		}
		output["FailureReason"] = detection.success ? "" : detection.failureReason;
		output["Warnings"] = detection.warnings;
		return CopyJsonResult(output, resultJson);
	});
}

COLORVISIONCORE_API int M_FindLightBeads(HImage img, RoiRect roi, const char* config, char** result)
{
	return GuardIntExport([&]() -> int {
		if (result != nullptr) {
			*result = nullptr;
		}

		cv::Mat mat = CreateMatView(img);
		if (mat.empty() || config == nullptr || result == nullptr) {
			return ExportInvalidArgument;
		}

		// Validate and apply ROI
		cv::Rect mroi(roi.x, roi.y, roi.width, roi.height);
		cv::Rect imageRect(0, 0, mat.cols, mat.rows);
		bool hasValidRoi = (mroi.width > 0 && mroi.height > 0);
		bool roiWithinBounds = hasValidRoi && ((mroi & imageRect) == mroi);
		bool use_roi = hasValidRoi && roiWithinBounds;

		mat = use_roi ? mat(mroi) : mat;

		// 解析 JSON 配置
		json j;
		if (!TryParseJson(config, j)) {
			return ExportInvalidJson;
		}
		int threshold = j.value("Threshold", 20);
		int minSize = j.value("MinSize", 2);
		int maxSize = j.value("MaxSize", 20);
		int rows = j.value("Rows", 650);
		int cols = j.value("Cols", 850);

		std::vector<cv::Point> centers;
		std::vector<cv::Point> blackCenters;

		int ret = findLightBeads(mat, centers, blackCenters, threshold, minSize, maxSize, rows, cols);
		if (ret != 0) {
			return ExportAlgorithmFailed;
		}

		// 构建 JSON 输出
		json outputJson;

		outputJson["Centers"] = nlohmann::json::array();
		for (const auto& center : centers) {
			outputJson["Centers"].push_back({ center.x, center.y });
		}
		outputJson["CenterCount"] = centers.size();

		outputJson["BlackCenters"] = nlohmann::json::array();
		for (const auto& blackCenter : blackCenters) {
			outputJson["BlackCenters"].push_back({ blackCenter.x, blackCenter.y });
		}
		outputJson["BlackCenterCount"] = blackCenters.size();

		// 预期数量 (使用 size_t 避免整数溢出)
		size_t expectedCount = static_cast<size_t>(rows) * static_cast<size_t>(cols);
		size_t actualCount = centers.size();
		size_t missingCount = (expectedCount > actualCount) ? (expectedCount - actualCount) : 0;

		outputJson["ExpectedCount"] = expectedCount;
		outputJson["MissingCount"] = missingCount;

		return CopyJsonResult(outputJson, result);
	});
}

COLORVISIONCORE_API int M_DetectKeyRegions(HImage img, RoiRect roi, const char* config, char** result)
{
	return GuardIntExport([&]() -> int {
		if (result != nullptr) {
			*result = nullptr;
		}

		cv::Mat mat = CreateMatView(img);
		if (mat.empty() || config == nullptr || result == nullptr) {
			return ExportInvalidArgument;
		}

		// 应用ROI
		cv::Rect mroi(roi.x, roi.y, roi.width, roi.height);
		bool use_roi = (mroi.width > 0 && mroi.height > 0 && (mroi & cv::Rect(0, 0, mat.cols, mat.rows)) == mroi);
		cv::Mat workMat = use_roi ? mat(mroi) : mat;

		// 解析JSON配置
		json j;
		if (!TryParseJson(config, j)) {
			return ExportInvalidJson;
		}
		int threshold = j.value("Threshold", -1);
		int minArea = j.value("MinArea", 500);
		int maxArea = j.value("MaxArea", 0);
		double marginRatio = j.value("MarginRatio", 0.05);

		std::vector<cv::Rect> keyRects;
		int ret = detectKeyRegions(workMat, keyRects, threshold, minArea, maxArea, marginRatio);
		if (ret != 0 || keyRects.empty()) {
			return ExportAlgorithmFailed;
		}

		// 构建JSON输出
		json outputJson;
		json rectsArray = json::array();
		for (const auto& r : keyRects) {
			json rectObj;
			rectObj["X"] = r.x + (use_roi ? roi.x : 0);
			rectObj["Y"] = r.y + (use_roi ? roi.y : 0);
			rectObj["Width"] = r.width;
			rectObj["Height"] = r.height;
			rectsArray.push_back(rectObj);
		}
		outputJson["KeyRegions"] = rectsArray;
		outputJson["Count"] = keyRects.size();

		return CopyJsonResult(outputJson, result);
	});
}

COLORVISIONCORE_API int M_DetectSurfaceDefects(HImage img, RoiRect roi, const char* config, char** result)
{
	return GuardIntExport([&]() -> int {
		if (result != nullptr) {
			*result = nullptr;
		}

		cv::Mat mat = CreateMatView(img);
		if (mat.empty() || result == nullptr) {
			return ExportInvalidArgument;
		}

		json j = json::object();
		if (config != nullptr && config[0] != '\0') {
			if (!TryParseJson(config, j)) {
				return ExportInvalidJson;
			}
		}

		cv::Point origin(0, 0);
		cv::Rect mroi(roi.x, roi.y, roi.width, roi.height);
		const cv::Rect imageRect(0, 0, mat.cols, mat.rows);
		const bool useRoi = (mroi.width > 0 && mroi.height > 0 && (mroi & imageRect) == mroi);
		if (useRoi) {
			mat = mat(mroi);
			origin = cv::Point(mroi.x, mroi.y);
		}

		cvcore::surface_defect::SurfaceDefectConfig defectConfig = ParseSurfaceDefectConfig(j);
		cvcore::surface_defect::SurfaceDefectResult calcResult =
			cvcore::surface_defect::detectSurfaceDefects(mat, defectConfig);

		json outputJson;
		outputJson["algorithm"] = "SurfaceDefect";
		outputJson["version"] = "0.1";
		outputJson["success"] = calcResult.success;
		outputJson["statusCode"] = calcResult.statusCode;
		outputJson["message"] = calcResult.message;
		outputJson["count"] = calcResult.defects.size();
		outputJson["image"] = {
			{ "width", img.cols },
			{ "height", img.rows },
			{ "roi", RectToJson(useRoi ? mroi : cv::Rect(0, 0, mat.cols, mat.rows), cv::Point(0, 0)) }
		};
		outputJson["configUsed"] = SurfaceDefectConfigToJson(defectConfig);
		outputJson["summary"] = {
			{ "defectCount", calcResult.summary.defectCount },
			{ "darkCount", calcResult.summary.darkCount },
			{ "brightCount", calcResult.summary.brightCount },
			{ "maxSeverity", calcResult.summary.maxSeverity },
			{ "meanSeverity", calcResult.summary.meanSeverity },
			{ "grade", calcResult.summary.grade }
		};
		outputJson["diagnostics"] = {
			{ "roiUsed", useRoi },
			{ "relativeResidual", true },
			{ "background", "gaussian" }
		};
		outputJson["defects"] = json::array();
		for (const auto& defect : calcResult.defects) {
			outputJson["defects"].push_back(SurfaceDefectToJson(defect, origin, defectConfig));
		}

		return CopyJsonResult(outputJson, result);
	});
}

COLORVISIONCORE_API int M_CalSFRBmw4In1(HImage img, RoiRect roi, const char* config, char** result)
{
	return GuardIntExport([&]() -> int {
		if (result != nullptr) {
			*result = nullptr;
		}

		cv::Mat mat = CreateMatView(img);
		if (mat.empty() || result == nullptr) {
			return ExportInvalidArgument;
		}

		json j = json::object();
		if (config != nullptr && config[0] != '\0') {
			if (!TryParseJson(config, j)) {
				return ExportInvalidJson;
			}
		}

		cv::Point origin(0, 0);
		cv::Rect mroi(roi.x, roi.y, roi.width, roi.height);
		const cv::Rect imageRect(0, 0, mat.cols, mat.rows);
		const bool useRoi = (mroi.width > 0 && mroi.height > 0 && (mroi & imageRect) == mroi);
		if (useRoi) {
			mat = mat(mroi);
			origin = cv::Point(mroi.x, mroi.y);
		}

		cvcore::sfr::BmwSfr4Config sfrConfig = ParseBmwSfr4Config(j);
		cvcore::sfr::BmwSfr4Result calcResult = cvcore::sfr::calculateBmwSfr4In1(mat, sfrConfig);
		if (calcResult.points.empty()) {
			return ExportAlgorithmFailed;
		}

		json outputJson;
		outputJson["count"] = calcResult.points.size();
		outputJson["result"] = json::array();

		for (const auto& point : calcResult.points) {
			json pointJson;
			pointJson["name"] = point.name;
			pointJson["center"] = PointToJson(point.center, origin);
			pointJson["angle"] = point.angleRadians;
			pointJson["targetRect"] = RectToJson(point.targetRect, origin);
			pointJson["data"] = json::array();

			for (const auto& curve : point.curves) {
				pointJson["data"].push_back(SfrCurveToJson(curve, origin, sfrConfig.maxCurveLength));
			}

			outputJson["result"].push_back(std::move(pointJson));
		}

		return CopyJsonResult(outputJson, result);
	});
}

COLORVISIONCORE_API int M_CalDistortionGridV2(HImage img, RoiRect roi, const char* config, char** result)
{
	return GuardIntExport([&]() -> int {
		if (result == nullptr) return ExportInvalidArgument;
		*result = nullptr;
		json options = json::object();
		if (config != nullptr && config[0] != '\0' && !TryParseJson(config, options)) return ExportInvalidJson;
		cv::Mat image = CreateMatView(img);
		const bool fullImage = roi.x == 0 && roi.y == 0 && roi.width == 0 && roi.height == 0;
		const bool validRoi = fullImage || (roi.x >= 0 && roi.y >= 0 && roi.width > 0 && roi.height > 0
			&& static_cast<int64_t>(roi.x) + roi.width <= image.cols && static_cast<int64_t>(roi.y) + roi.height <= image.rows);
		if (!validRoi) {
			json rejected = cvcore::distortion::calculateGridDistortionV2(cv::Mat(), options);
			rejected["statusCode"] = "invalid_roi";
			rejected["message"] = "ROI must be entirely within the image, or all zero for the full image.";
			return CopyJsonResult(rejected, result);
		}
		const cv::Point origin = fullImage ? cv::Point() : cv::Point(roi.x, roi.y);
		if (!fullImage && !image.empty()) image = image(cv::Rect(roi.x, roi.y, roi.width, roi.height));
		return CopyJsonResult(cvcore::distortion::calculateGridDistortionV2(image, options, origin), result);
	});
}

COLORVISIONCORE_API int M_CalDistortionP9(HImage img, RoiRect roi, const char* config, char** result)
{
	return GuardIntExport([&]() -> int {
		if (result != nullptr) {
			*result = nullptr;
		}

		cv::Mat mat = CreateMatView(img);
		if (mat.empty() || result == nullptr) {
			return ExportInvalidArgument;
		}

		json j = json::object();
		if (config != nullptr && config[0] != '\0') {
			if (!TryParseJson(config, j)) {
				return ExportInvalidJson;
			}
		}

		cv::Point origin(0, 0);
		cv::Rect mroi(roi.x, roi.y, roi.width, roi.height);
		if (mroi.width <= 0 || mroi.height <= 0) {
			mroi = TryGetConfigMaskRect(j);
		}

		const cv::Rect imageRect(0, 0, mat.cols, mat.rows);
		const bool useRoi = (mroi.width > 0 && mroi.height > 0 && (mroi & imageRect) == mroi);
		if (useRoi) {
			mat = mat(mroi);
			origin = cv::Point(mroi.x, mroi.y);
		}

		cvcore::distortion::DistortionP9Config distortionConfig = ParseDistortionP9Config(j);
		cvcore::distortion::DistortionP9Result calcResult = cvcore::distortion::calculateDistortionP9(mat, distortionConfig);
		const int expectedCount = distortionConfig.expectedRows * distortionConfig.expectedCols;

		json outputJson;
		outputJson["algorithm"] = "DistortionP9";
		outputJson["version"] = "1.0";
		outputJson["success"] = calcResult.success;
		outputJson["statusCode"] = calcResult.statusCode;
		outputJson["message"] = calcResult.message;
		outputJson["count"] = calcResult.points.size();
		outputJson["selectedCount"] = calcResult.points.size();
		outputJson["expectedCount"] = expectedCount;
		outputJson["candidateCount"] = calcResult.candidateCount;
		outputJson["image"] = {
			{ "width", img.cols },
			{ "height", img.rows },
			{ "roi", RectToJson(useRoi ? mroi : cv::Rect(0, 0, mat.cols, mat.rows), cv::Point(0, 0)) }
		};
		outputJson["configUsed"] = DistortionP9ConfigToJson(distortionConfig);
		outputJson["metrics"] = calcResult.success ? DistortionP9MetricsToJson(calcResult.metrics) : json(nullptr);
		outputJson["warnings"] = StringArrayToJson(calcResult.warnings);
		outputJson["diagnostics"] = {
			{ "expectedPointCount", expectedCount },
			{ "candidateCount", calcResult.candidateCount },
			{ "missingCount", std::max(0, expectedCount - calcResult.candidateCount) },
			{ "extraCount", std::max(0, calcResult.candidateCount - expectedCount) },
			{ "roiUsed", useRoi },
			{ "canCalculateMetrics", calcResult.success }
		};
		outputJson["method"] = {
			{ "pointOrder", "TL,TC,TR,ML,C,MR,BL,BC,BR" },
			{ "tvFormula", "((edge1 + edge2) / 2 - center) / center * 100; TvCaclWay=1 halves the percentage" },
			{ "edgeFormula", "signed middle-point bow relative to the edge chord, normalized by average grid span" }
		};

		outputJson["points"] = json::array();
		for (const auto& point : calcResult.points) {
			outputJson["points"].push_back(DistortionP9PointToJson(point, origin));
		}

		outputJson["candidatePoints"] = json::array();
		for (const auto& point : calcResult.candidatePoints) {
			outputJson["candidatePoints"].push_back(DistortionP9PointToJson(point, origin));
		}

		outputJson["grid"] = json::array();
		for (int row = 0; row < distortionConfig.expectedRows; ++row) {
			json rowJson = json::array();
			for (int col = 0; col < distortionConfig.expectedCols; ++col) {
				const int id = row * distortionConfig.expectedCols + col;
				rowJson.push_back(id);
			}
			outputJson["grid"].push_back(std::move(rowJson));
		}

		return CopyJsonResult(outputJson, result);
	});
}


StitchingErrorCode stitchImages(const std::vector<std::string>& image_files, cv::Mat& result) {
	if (image_files.empty()) {
		return StitchingErrorCode::EMPTY_INPUT;
	}

	std::vector<cv::Mat> images;

	for (const auto& file : image_files) {
		std::string ss = UTF8ToGB(file.c_str());
		cv::Mat img = cv::imread(ss, cv::IMREAD_UNCHANGED);
		if (img.empty()) {
			return StitchingErrorCode::FILE_NOT_FOUND;
		}

		if (images.empty()) {
			// 读取第一张图像以获取参考尺寸和类型
			int ref_height = img.rows;
			int ref_width = img.cols;
			int ref_type = img.type(); // 获取图像类型，例如 CV_8UC1 表示灰度图像

			// 检查后续图像的尺寸和类型是否与第一张图像相同
			for (size_t i = 1; i < image_files.size(); ++i) {
				std::string ss = UTF8ToGB(image_files[i].c_str());
				cv::Mat img = cv::imread(ss, cv::IMREAD_UNCHANGED);
				if (img.empty() || img.rows != ref_height || img.cols != ref_width || img.type() != ref_type) {
					return StitchingErrorCode::DIFFERENT_DIMENSIONS;
				}
			}
		}

		images.push_back(img);
	}

	size_t num_images = images.size();
	if (num_images == 0) {
		return StitchingErrorCode::NO_VALID_IMAGES;
	}

	// 使用最后一张图像作为底图
	cv::Mat last_image = images.back();
	int result_height = last_image.rows;
	int result_width = last_image.cols;

	result.create(result_height, result_width, last_image.type());

	if (result.empty()) {
		return StitchingErrorCode::NO_VALID_IMAGES;
	}
	last_image.copyTo(result);

	size_t width = result_width / num_images;
	for (int i = 0; i < num_images -1; ++i) {
		cv::Mat part = images[i](cv::Rect(i* (int)width, 0, (int)width, result_height));
		part.copyTo(result(cv::Rect(i * (int)width, 0, (int)width, result_height)));
	}

	return StitchingErrorCode::SUCCESS;
}

bool TryGbkToUtf8(const char* srcStr, std::string& output)
{
	output.clear();
	if (srcStr == nullptr || srcStr[0] == '\0') {
		return false;
	}

	const int wideLen = MultiByteToWideChar(CP_ACP, 0, srcStr, -1, nullptr, 0);
	if (wideLen <= 0) {
		return false;
	}

	std::vector<wchar_t> wideBuffer(static_cast<size_t>(wideLen));
	if (MultiByteToWideChar(CP_ACP, 0, srcStr, -1, wideBuffer.data(), wideLen) == 0) {
		return false;
	}

	const int utf8Len = WideCharToMultiByte(CP_UTF8, 0, wideBuffer.data(), -1, nullptr, 0, nullptr, nullptr);
	if (utf8Len <= 0) {
		return false;
	}

	std::vector<char> utf8Buffer(static_cast<size_t>(utf8Len));
	if (WideCharToMultiByte(CP_UTF8, 0, wideBuffer.data(), -1, utf8Buffer.data(), utf8Len, nullptr, nullptr) == 0) {
		return false;
	}

	output.assign(utf8Buffer.data());
	return true;
}

COLORVISIONCORE_API int M_StitchImages(const char* config, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		if (config == nullptr) {
			return ExportInvalidArgument;
		}

		std::string utf8Config;
		if (!TryGbkToUtf8(config, utf8Config)) {
			return ExportInvalidArgument;
		}

		json j;
		if (!TryParseJson(utf8Config, j)) {
			return ExportInvalidJson;
		}

		if (!j.contains("ImageFiles") || !j["ImageFiles"].is_array()) {
			return ExportInvalidJson;
		}

		const auto image_files = j.at("ImageFiles").get<std::vector<std::string>>();
		if (image_files.empty()) {
			return ExportInvalidArgument;
		}
		cv::Mat result;

		StitchingErrorCode code = stitchImages(image_files, result);

		if (code != StitchingErrorCode::SUCCESS) {
			return static_cast<int>(code);
		}

		if (result.empty()) {
			return ExportAlgorithmFailed;
		}

		const int convertCode = MatToHImage(result, outImage);
		if (convertCode != 0) {
			return ExportAllocationFailed;
		}
		return 0;
	});
}



COLORVISIONCORE_API int M_ConvertGray32Float(HImage img, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);

		if (mat.empty() || mat.type() != CV_32FC1) {
			return -1;
		}

		double minVal, maxVal;
		cv::minMaxLoc(mat, &minVal, &maxVal);

		cv::Mat outMat(img.rows, img.cols, CV_16UC1);

		if (minVal >= 0.0 && maxVal <= 5.0) {
			mat.convertTo(outMat, CV_16UC1, 65535);
		}
		else {
			if (maxVal <= minVal) {
				return ExportInvalidArgument;
			}

			float scale = 65535 / static_cast<float>(maxVal - minVal);
			float delta = static_cast<float>(-minVal) * scale;

			mat.convertTo(outMat, CV_16UC1, scale, delta);
		}

		return MatToHImage(outMat, outImage);
		});
}

COLORVISIONCORE_API int M_CvtColor(HImage img, HImage* outImage, double thresh, double maxval, int type)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;

		cv::Mat dst;
		cv::cvtColor(mat, dst, cv::COLOR_RGBA2GRAY);

		return MatToHImage(dst, outImage);
		});
}
COLORVISIONCORE_API int M_RemoveMoire(HImage img, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		if ((mat.depth() == CV_8U || mat.depth() == CV_16U) && mat.total() >= 8 * 1024 * 1024
			&& mat.rows >= 512 && mat.cols >= 32) {
			const size_t stride = static_cast<size_t>(mat.cols) * mat.elemSize();
			if (stride > static_cast<size_t>((std::numeric_limits<int>::max)())) return -6;
			size_t bytes;
			if (!HImageTryMultiplySize(mat.rows, stride, &bytes)) return -7;
			CoTaskMemBuffer buffer(static_cast<unsigned char*>(CoTaskMemAlloc(bytes)));
			if (!buffer) return ExportAllocationFailed;
			cv::Mat output(mat.rows, mat.cols, mat.type(), buffer.get(), stride);
			removeMoireInRowBands(mat, output);
			*outImage = HImage{ mat.rows, mat.cols, mat.channels(), img.depth, static_cast<int>(stride), false, buffer.release() };
			return 0;
		}
		cv::Mat dst = removeMoire(mat);
		return MatToHImage(dst, outImage);
		});
}

COLORVISIONCORE_API int M_ApplyGaussianBlur(HImage img, HImage* outImage, int kernelSize, double sigma)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		cv::Mat dst;
		ApplyGaussianBlur(mat, dst, kernelSize, sigma);
		return MatToHImage(dst, outImage);
		});
}

COLORVISIONCORE_API int M_ApplyMedianBlur(HImage img, HImage* outImage, int kernelSize)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		cv::Mat dst;
		ApplyMedianBlur(mat, dst, kernelSize);
		return MatToHImage(dst, outImage);
		});
}

COLORVISIONCORE_API int M_ApplySharpen(HImage img, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		cv::Mat dst;
		ApplySharpen(mat, dst);
		return MatToHImage(dst, outImage);
		});
}

COLORVISIONCORE_API int M_ApplyCannyEdgeDetection(HImage img, HImage* outImage, double threshold1, double threshold2)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		cv::Mat dst;
		ApplyCannyEdgeDetection(mat, dst, threshold1, threshold2);
		return MatToHImage(dst, outImage);
		});
}

COLORVISIONCORE_API int M_ApplyHistogramEqualization(HImage img, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		cv::Mat mat = CreateMatView(img);
		if (mat.empty())
			return -1;
		cv::Mat dst;
		ApplyHistogramEqualization(mat, dst);
		return MatToHImage(dst, outImage);
		});
}

COLORVISIONCORE_API int M_Fusion(const char* fusionjson, HImage* outImage)
{
	return GuardHImageExport(outImage, [&]() -> int {
		if (fusionjson == nullptr) {
			return ExportInvalidArgument;
		}

		std::vector<std::string> files;
		FusionOptions options;
		bool inputFilesReadLocked = false;
		if (!ParseFusionRequest(fusionjson, files, options, inputFilesReadLocked)) {
			return ExportInvalidArgument;
		}

		std::vector<cv::Mat> imgs;
		const int loadCode = LoadImagesParallel(files, imgs, inputFilesReadLocked);
		if (loadCode != 0) {
			return loadCode;
		}

		cv::Mat out = fusion(imgs, options);
		if (out.empty()) {
			return ExportAlgorithmFailed;
		}

		const int convertCode = MatToHImage(out, outImage);
		if (convertCode != 0) {
			return ExportAllocationFailed;
		}

		return 0;
	});
}
