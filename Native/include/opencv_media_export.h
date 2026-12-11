#pragma once

#include <cstdint>
#include <string>
#include <opencv2/opencv.hpp>

#include "custom_structs.h"
#include "common.h"

#ifdef OPENCV_EXPORTS
#define COLORVISIONCORE_API __declspec(dllexport)
#else
#define COLORVISIONCORE_API __declspec(dllimport)
#endif

enum FocusAlgorithm {
    Variance = 0,
    StandardDeviation = 1,
    Tenengrad = 2,
    Laplacian = 3,
    VarianceOfLaplacian = 4,
    EnergyOfGradient = 5,
    SpatialFrequency = 6,
    CalResol = 7
};

// 定义错误代码枚举
enum class StitchingErrorCode {
    SUCCESS = 0,          // 成功
    EMPTY_INPUT = -1,     // 输入为空
    FILE_NOT_FOUND = -2,  // 文件未找到
    DIFFERENT_DIMENSIONS = -3, // 尺寸不同
    DIFFERENT_TYPE = -4,  // 类型不同
    NO_VALID_IMAGES = -5 // 没有有效的图像
};

extern "C" COLORVISIONCORE_API int M_ExtractChannel(HImage img, HImage* outImage, int channel);

// Versioned diagnostic SFR. Positive UTF-8 byte count (including NUL) on success;
// negative transport/config error. Per-channel measurement validity is in JSON.
// Strict ROI, cycles/input-pixel units. Release result using FreeResult.
extern "C" COLORVISIONCORE_API int M_AnalyzeSfrV2(HImage img, RoiRect roi, const char* config, char** result);

// Explicit search rectangle only; JSON buffer is released with FreeResult.
extern "C" COLORVISIONCORE_API int M_LocateBmwTargetV1(HImage img, RoiRect roi, char** result);
// chartType: 0 BMW, 1 checkerboard junction, 2 automatic (BMW shape first).
extern "C" COLORVISIONCORE_API int M_LocateSfrTargetV1(HImage img, RoiRect roi, int chartType, char** result);
extern "C" COLORVISIONCORE_API int M_PseudoColor(HImage img, HImage* outImage, uint min, uint max, cv::ColormapTypes types = cv::ColormapTypes::COLORMAP_JET, int channel = -1);
extern "C" COLORVISIONCORE_API int M_PseudoColorAutoRange(HImage img, HImage* outImage, uint min, uint max, cv::ColormapTypes types, int channel, uint dataMin, uint dataMax);
extern "C" COLORVISIONCORE_API int M_PseudoColorInto(HImage img, HImage outImage, uint min, uint max, cv::ColormapTypes types = cv::ColormapTypes::COLORMAP_JET, int channel = -1);
extern "C" COLORVISIONCORE_API int M_PseudoColorAutoRangeInto(HImage img, HImage outImage, uint min, uint max, cv::ColormapTypes types, int channel, uint dataMin, uint dataMax);
extern "C" COLORVISIONCORE_API int M_GetMinMax(HImage img, uint* outMin, uint* outMax, int channel = -1);
extern "C" COLORVISIONCORE_API int M_GetRgbMinMax(HImage img, uint* outMin, uint* outMax);

extern "C" COLORVISIONCORE_API int M_AutoLevelsAdjust(HImage img, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_AutomaticColorAdjustment(HImage img, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_AutomaticToneAdjustment(HImage img, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_DrawPoiImage(HImage img, HImage* outImage, int radius, int* point, int pointCount, int thickness);

// rowGrayPixels is allocated by the DLL with CoTaskMemAlloc; release with M_FreeHImageData.
extern "C" COLORVISIONCORE_API int M_ConvertImage(HImage img, uchar** rowGrayPixels, int* length, int* scaleFactor, int targetPixelsX = 512, int targetPixelsY = 512);

extern "C" COLORVISIONCORE_API void M_FreeHImageData(unsigned char* data);

// Returns the raw pixel-unit focus measure for the selected algorithm.
// This value is not normalized to 0..1; thresholds depend on algorithm, bit depth,
// exposure, ROI, and preprocessing. Use SFR/MTF exports for calibrated optical
// resolution measurements.
extern "C" COLORVISIONCORE_API double M_CalArtculation(HImage img, FocusAlgorithm type, RoiRect roi);
extern "C" COLORVISIONCORE_API double M_FocusScoreV1(HImage img, FocusAlgorithm type, RoiRect roi, int sourceIsRgb);

extern "C" COLORVISIONCORE_API int M_GetWhiteBalance(HImage img, HImage* outImage, double redBalance, double greenBalance, double blueBalance);

extern "C" COLORVISIONCORE_API int M_ApplyGammaCorrection(HImage img, HImage* outImage, double gamma);

extern "C" COLORVISIONCORE_API int M_AdjustBrightnessContrast(HImage img, HImage* outImage, double alpha, double beta);

extern "C" COLORVISIONCORE_API int M_InvertImage(HImage img, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_Threshold(HImage img, HImage* outImage, double thresh, double maxval, int type);

extern "C" COLORVISIONCORE_API int M_FindLuminousArea(HImage img, RoiRect roi,const char* config, char** result);

// Robust four-edge luminous-area locator. A positive return value means a JSON
// result was produced; inspect JSON Success because a valid call may be rejected
// for insufficient image evidence. ROI coordinates remain ROI-local, matching
// M_FindLuminousArea. Release result with FreeResult.
extern "C" COLORVISIONCORE_API int M_FindLuminousAreaV2(HImage image, RoiRect roi, const char* configJson, char** resultJson);

// Local replacement for the legacy FindCross entry point. PatternCross is the
// default mode and fits the two displayed Pattern axes; OuterPanel is available
// only as an explicit assist mode. Results use global image coordinates in a
// legacy-compatible {result:[...]} envelope plus diagnostics. A valid call can
// return an empty result array when Pattern evidence is insufficient. Release
// the positive-length JSON result with FreeResult.
extern "C" COLORVISIONCORE_API int M_FindCrossLocal(HImage image, RoiRect roi, const char* configJson, char** resultJson);

// Returns the byte count required for the current thread's most recent
// M_FindCrossLocal error, including the trailing null. If buffer is null or too
// small, no bytes are written and the required count is still returned. Call on
// the same thread immediately after M_FindCrossLocal reports an error.
extern "C" COLORVISIONCORE_API int M_FindCrossLocalGetLastError(char* buffer, std::uint32_t bufferLength);

extern "C" COLORVISIONCORE_API int M_ConvertGray32Float(HImage img, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_StitchImages(const char* config, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_Fusion(const char* fusionjson, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_RemoveMoire(HImage img, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_ApplyGaussianBlur(HImage img, HImage* outImage, int kernelSize, double sigma);

extern "C" COLORVISIONCORE_API int M_ApplyMedianBlur(HImage img, HImage* outImage, int kernelSize);

extern "C" COLORVISIONCORE_API int M_ApplySharpen(HImage img, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_ApplyCannyEdgeDetection(HImage img, HImage* outImage, double threshold1, double threshold2);

extern "C" COLORVISIONCORE_API int M_ApplyHistogramEqualization(HImage img, HImage* outImage);

extern "C" COLORVISIONCORE_API int M_FindLightBeads(HImage img, RoiRect roi, const char* config, char** result);

extern "C" COLORVISIONCORE_API int M_DetectKeyRegions(HImage img, RoiRect roi, const char* config, char** result);

// Surface defect / mura detector.
// Returns JSON with summary + defect list. Thresholds are relative ratios; values > 1 are treated as percentages.
extern "C" COLORVISIONCORE_API int M_DetectSurfaceDefects(HImage img, RoiRect roi, const char* config, char** result);

// P2 local image-analysis capabilities. Each function returns a CoTaskMemAlloc
// UTF-8 JSON buffer; release it with FreeResult. A positive return value is the
// allocated byte count (including the terminating null), while negative values
// are stable export-layer error codes.
extern "C" COLORVISIONCORE_API int M_DetectGhosts(HImage img, RoiRect roi, const char* config, char** result);
extern "C" COLORVISIONCORE_API int M_AnalyzeKeyboardHalo(HImage img, RoiRect roi, const char* config, char** result);
extern "C" COLORVISIONCORE_API int M_AnalyzeLedArray(HImage img, RoiRect roi, const char* config, char** result);
extern "C" COLORVISIONCORE_API int M_MatchRotatedTemplate(HImage img, HImage templateImage, RoiRect roi, const char* config, char** result);
extern "C" COLORVISIONCORE_API int M_CalBinocularFusion(HImage img, RoiRect roi, const char* config, char** result);
extern "C" COLORVISIONCORE_API int M_CalStereoBinocularFusion(
    HImage leftImage, HImage rightImage,
    RoiRect leftRoi, RoiRect rightRoi,
    const char* config, char** result);

extern "C" COLORVISIONCORE_API int FreeResult(char* result);

extern "C" COLORVISIONCORE_API int M_CalSFR(
    HImage img,
    double del,
    RoiRect roi,
    double* freq,   // 输出：频率数组
    double* sfr,    // 输出：SFR 数组
    int    maxLen,  // 输入：数组容量
    int* outLen,  // 输出：实际长度
    double* mtf10_norm,
    double* mtf50_norm,
    double* mtf10_cypix,
    double* mtf50_cypix);

// Multi-channel SFR calculation for RGB + L channels
// For 3-channel images: outputs R, G, B, L (4 channels)
// For single-channel images: outputs only L (1 channel)
// L is calculated with sfrmat5-compatible weights: 0.213*R + 0.715*G + 0.072*B.
extern "C" COLORVISIONCORE_API int M_CalSFRMultiChannel(
    HImage img,
    double del,
    RoiRect roi,
    double* freq,           // 输出：频率数组（所有通道共享）
    double* sfr_r,          // 输出：R通道 SFR（3通道时有效）
    double* sfr_g,          // 输出：G通道 SFR（3通道时有效）
    double* sfr_b,          // 输出：B通道 SFR（3通道时有效）
    double* sfr_l,          // 输出：L通道 SFR（总是输出）
    int    maxLen,          // 输入：数组容量
    int* outLen,            // 输出：实际长度
    int* channelCount,      // 输出：有效通道数（1或4）
    double* mtf10_norm_r, double* mtf50_norm_r, double* mtf10_cypix_r, double* mtf50_cypix_r,
    double* mtf10_norm_g, double* mtf50_norm_g, double* mtf10_cypix_g, double* mtf50_cypix_g,
    double* mtf10_norm_b, double* mtf50_norm_b, double* mtf10_cypix_b, double* mtf50_cypix_b,
    double* mtf10_norm_l, double* mtf50_norm_l, double* mtf10_cypix_l, double* mtf50_cypix_l);

// BMW target SFR 4-in-1.
// Returns JSON compatible with SFR2 result shape:
// { "result": [ { "name": "Point_1", "data": [
//   { "id": 0, "frequency": [...], "domainSamplingData": [...] }, ... ] } ] }
extern "C" COLORVISIONCORE_API int M_CalSFRBmw4In1(
    HImage img,
    RoiRect roi,
    const char* config,
    char** result);

// 9-point distortion measurement.
// Returns JSON with detected 3x3 points and horizontal/vertical TV + point9 metrics.
extern "C" COLORVISIONCORE_API int M_CalDistortionP9(
    HImage img,
    RoiRect roi,
    const char* config,
    char** result);

// Complete odd 3..15 row/column circle-grid measurement, version 2.
// UTF-8 JSON; positive return is the allocated byte count, not measurement success.
// Inspect success/statusCode; rejected measurements have metrics=null. Point
// coordinates are full-image coordinates. All-zero ROI means the full image;
// other ROIs must be positive and fully within the image. Release with FreeResult.
extern "C" COLORVISIONCORE_API int M_CalDistortionGridV2(
    HImage image, RoiRect roi, const char* config, char** result);

// Process-local calibration pipeline. The opaque context owns parsed files,
// large gain/offset tables and precomputed OpenCV maps across frames.
// Mutating/execution functions use the C calling convention and return 1 on
// success or a stable negative MCalibrationResult value on failure. The two
// accessor functions below return a UTF-8 byte count or an item count.
enum MCalibrationResult : std::int32_t {
    M_CALIBRATION_OK = 1,
    M_CALIBRATION_INVALID_ARGUMENT = -1,
    M_CALIBRATION_UNSUPPORTED = -2,
    M_CALIBRATION_LOAD_FAILED = -3,
    M_CALIBRATION_EXECUTE_FAILED = -4,
    M_CALIBRATION_INTERNAL_ERROR = -5,
};

struct MCalibrationExecutionOptionsV1 {
    std::uint32_t structSize;
    std::int32_t interleavedBgr;
    std::int32_t rgbType;
    std::uint32_t roiX;
    std::uint32_t roiY;
    std::uint32_t roiWidth;
    std::uint32_t roiHeight;
    std::uint32_t obLeft;
    std::uint32_t obRight;
    std::uint32_t obTop;
    std::uint32_t obBottom;
    float exposureX;
    float exposureY;
    float exposureZ;
};

static_assert(sizeof(MCalibrationExecutionOptionsV1) == 56, "Calibration options ABI layout changed");

struct MRawColorTransformV1 {
    std::uint32_t structSize;
    std::int32_t calibrationType;
    std::int32_t channels;
    std::int32_t kind; // 0: matrix, 1: one-color factors, 2: luminance factor
    std::int32_t interleavedBgr;
    std::uint32_t reserved;
    double coefficients[9];
};
static_assert(sizeof(MRawColorTransformV1) == 96, "RAW color transform ABI changed");

// Snapshot the actual immutable item held by this context, without reopening its file.
// Serialize this with execution on the same context and use the execution's options.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationGetColorTransformV1(
    void* context, const MCalibrationExecutionOptionsV1* options, MRawColorTransformV1* transform);

enum MCalibrationCacheEntryFlagsV1 : std::uint32_t {
    M_CALIBRATION_CACHE_ENTRY_LOADING = 1U,
    M_CALIBRATION_CACHE_ENTRY_READY = 2U,
};

struct MCalibrationCacheStatsV1 {
    std::uint32_t structSize;
    std::uint32_t entryCount;
    std::uint64_t generation;
    std::uint64_t estimatedMemoryBytes;
    std::uint64_t budgetBytes;
    std::uint64_t hitCount;
    std::uint64_t missCount;
};

struct MCalibrationCacheEntryV1 {
    std::uint32_t structSize;
    std::int32_t calibrationType;
    std::uint32_t flags;
    // Required UTF-16 code-unit count including the null terminator.
    std::uint32_t pathCharacterCount;
    std::uint64_t generation;
    std::uint64_t fileBytes;
    std::uint64_t estimatedMemoryBytes;
    std::uint64_t hitCount;
    std::uint64_t lastAccessSequence;
    std::uint32_t activeOwnerCount;
    std::uint32_t reserved;
};

struct MCalibrationCacheReleaseResultV1 {
    std::uint32_t structSize;
    std::uint32_t releasedEntryCount;
    std::uint64_t releasedEstimatedMemoryBytes;
    std::uint32_t activeEntryCount;
    std::uint32_t activeOwnerCount;
    std::uint64_t activeEstimatedMemoryBytes;
    std::uint64_t generation;
};

static_assert(sizeof(MCalibrationCacheStatsV1) == 48, "Calibration cache stats ABI layout changed");
static_assert(sizeof(MCalibrationCacheEntryV1) == 64, "Calibration cache entry ABI layout changed");
static_assert(sizeof(MCalibrationCacheReleaseResultV1) == 40, "Calibration cache release ABI layout changed");

// Calls on a context are serialized internally. To keep an error associated
// with its failed call, callers must serialize that call together with
// M_CalibrationGetLastError. M_CalibrationDestroy must not overlap any other
// operation on the same context.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationCreate(void** context);
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationDestroy(void* context);
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationClear(void* context);
// Keeps the larger allocation in each corresponding RAW work buffer slot at
// the destination and empties the distinct source slots. Both contexts keep
// their calibration items. Passing the same context twice succeeds as a no-op.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationTransferWorkBuffersV1(
    void* destinationContext, void* sourceContext);
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationLoadFileW(
    void* context,
    std::int32_t calibrationType,
    const wchar_t* filePath);
// Reports the common RAW input requirement of the loaded stages. On success,
// zero accepts either sample depth; 8 and 16 require that depth. Incompatible
// or unsupported declarations fail without writing the output.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationGetInputDepthV1(void* context, std::uint32_t* bitsPerChannel);
// DSNU and Uniformity only. On success, sha256 receives the 32-byte digest
// of the exact file contents used by the newly attached calibration item.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationLoadMapWithSha256V1W(
    void* context, std::int32_t calibrationType, const wchar_t* filePath,
    std::uint8_t* sha256, std::uint32_t sha256Size);
// Mutable RAW compatibility entry point. RAW and CIE ranges must not overlap;
// color-transform exposure values must be finite and positive.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationExecute(
    void* context,
    std::uint32_t width,
    std::uint32_t height,
    std::uint32_t bitsPerChannel,
    std::uint32_t channels,
    std::uint8_t* rawData,
    std::uint64_t rawByteLength,
    float* cieData,
    std::uint64_t cieFloatCount,
    const MCalibrationExecutionOptionsV1* options);
// Basic-only calibration followed by RAW mirroring. flipMode is 0 (vertical),
// 1 (horizontal), or -1 (both), as in cv::flip. Color/CIE templates are rejected.
// Final output is equivalent to M_CalibrationExecute then mirroring; eligible
// final stages write mirrored output directly. V1 options and old exports keep
// their original layout and behavior. Output is undefined after a failure.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationExecuteRawWithFlipV1(
    void* context,
    std::uint32_t width,
    std::uint32_t height,
    std::uint32_t bitsPerChannel,
    std::uint32_t channels,
    std::uint8_t* rawData,
    std::uint64_t rawByteLength,
    const MCalibrationExecutionOptionsV1* options,
    std::int32_t flipMode);
// Read-only-source variant. correctedRawData may be null when the selected
// template contains a luminance/color transform. Source RAW, corrected RAW and
// CIE ranges must not overlap. Output buffers are undefined after a failure,
// while sourceRawData is never modified.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationExecuteToV1(
    void* context,
    std::uint32_t width,
    std::uint32_t height,
    std::uint32_t bitsPerChannel,
    std::uint32_t channels,
    const std::uint8_t* sourceRawData,
    std::uint64_t sourceRawByteLength,
    std::uint8_t* correctedRawData,
    std::uint64_t correctedRawByteLength,
    float* cieData,
    std::uint64_t cieFloatCount,
    const MCalibrationExecutionOptionsV1* options);

enum MCalibrationRawLayout : std::uint32_t {
    M_CALIBRATION_MONO = 0,
    M_CALIBRATION_BGR_INTERLEAVED = 1,
    M_CALIBRATION_RGB_PLANAR = 2,
};

enum MCalibrationOutputMode : std::uint32_t {
    M_CALIBRATION_RAW_ONLY = 0,
    M_CALIBRATION_FULL_CIE = 1,
    M_CALIBRATION_DEFERRED_COLOR = 2,
};

enum MCalibrationRawFlip : std::uint32_t {
    M_CALIBRATION_FLIP_NONE = 0,
    M_CALIBRATION_FLIP_VERTICAL = 1,
    M_CALIBRATION_FLIP_HORIZONTAL = 2,
    M_CALIBRATION_FLIP_BOTH = 3,
};

struct MCalibrationFrameRequestV2 {
    std::uint32_t structSize;
    std::uint32_t width;
    std::uint32_t height;
    std::uint32_t bitsPerChannel;
    MCalibrationRawLayout rawLayout;
    MCalibrationOutputMode outputMode;
    MCalibrationRawFlip rawFlip;
    std::uint32_t sensorRoi[4]; // x, y, width, height
    std::uint32_t opticalBlack[4]; // left, right, top, bottom
    float exposure[3]; // X, Y, Z, in the calibration file's exposure units
};
static_assert(sizeof(MCalibrationFrameRequestV2) == 72, "Calibration frame request ABI layout changed");

// Runs the prepared stages against an exclusively owned, mutable RAW frame.
// RawOnly requires a basic-only plan. FullCie writes planar XYZ (or a single Y
// plane for luminance) and DeferredColor leaves it unmaterialized. Both color
// modes validate the input layout and return the effective transform on success.
// Corrected RAW retains the requested sample layout after basic stages and mirroring.
// The CIE buffer is exclusive to FullCie, which does not support RAW mirroring.
// RAW, CIE and transform storage must be disjoint. Pixel buffers may contain
// partial output on execution failure.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationExecuteFrameV2(
    void* context,
    const MCalibrationFrameRequestV2* request,
    std::uint8_t* rawData,
    std::uint64_t rawByteLength,
    float* cieData,
    std::uint64_t cieByteLength,
    MRawColorTransformV1* transform);
// Returns the required UTF-8 byte count including the null terminator. If the
// supplied buffer is large enough it is populated as well.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationGetLastError(
    void* context,
    char* buffer,
    std::uint32_t bufferLength);
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationGetItemCount(void* context);
// Reports the estimated parsed bytes of the file generation leased by this item.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationGetItemEstimatedBytesV1(
    void* context, std::uint32_t itemIndex, std::uint64_t* estimatedBytes);

// Process-wide, per-file parsed calibration cache. The default budget is 4
// GiB and may be overridden before first use with the
// COLORVISION_CALIBRATION_CACHE_MB environment variable (0 disables retained
// entries but still permits the current load). Query calls never affect LRU
// order, hit counts, or generation.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationCacheGetStatsV1(
    MCalibrationCacheStatsV1* stats);
// Sets the process-wide retention budget in bytes and trims idle LRU entries now.
// Live contexts keep their assets. Zero drops retained references and disables retention.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationCacheSetBudgetV1(
    std::uint64_t budgetBytes);
// Entries are ordered by most-recent access. pathCapacity is measured in
// UTF-16 wchar_t code units. A null/undersized path buffer is not an error: no
// partial path is copied and pathCharacterCount reports the required size.
// If cache mutation makes index invalid, INVALID_ARGUMENT is returned; callers
// should restart enumeration. A generation different from the preceding stats
// snapshot likewise means the enumeration should be retried.
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationCacheGetEntryV1(
    std::uint32_t index,
    MCalibrationCacheEntryV1* entry,
    wchar_t* path,
    std::uint32_t pathCapacity);
// Removes all cache-owned references. Existing contexts remain valid and own
// their data until destroyed; active* fields report that deferred memory at
// release time. Loads that have not yet published a context lease are canceled
// at the release boundary and counted as deferred active entries while their
// native loader unwinds (activeOwnerCount remains zero for those entries).
extern "C" COLORVISIONCORE_API int __cdecl M_CalibrationCacheReleaseV1(
    MCalibrationCacheReleaseResultV1* result);

// Zero-copy POI calculation over planar float CIE data (...XXX...YYY...ZZZ,
// or one Y plane). The input buffer is borrowed only for this call.
enum MPoiResultCode : std::int32_t {
    M_POI_OK = 1,
    M_POI_INVALID_ARGUMENT = -1,
    M_POI_INTERNAL_ERROR = -2,
};

struct MPoiRequestV1 {
    std::int32_t type; // 0: solid point, 1: circle, 2: rectangle
    std::int32_t x;
    std::int32_t y;
    std::int32_t width;
    std::int32_t height;
};

struct MPoiResultV1 {
    float X;
    float Y;
    float Z;
    float x;
    float y;
    float u;
    float v;
    float cct;
    float wave;
};

enum MPoiOptionsFlagsV2 : std::uint32_t {
    M_POI_OPTION_PERCENT_THRESHOLD = 1U,
    M_POI_OPTION_APPLY_MNP = 2U,
    M_POI_OPTION_PRESERVE_NON_POSITIVE_VALUES = 4U,
};

struct MPoiOptionsV2 {
    std::uint32_t structSize;
    std::uint32_t flags;
    std::int32_t filterMode; // 0: none, 1: per-plane, 2: shared XYZ mask, 3: preserve area
    std::int32_t xyzChannel; // selected plane for filterMode 2
    float threshold;
    float maxPercent;
    float scaleX;
    float scaleY;
    float scaleZ;
    std::uint32_t reserved[3];
};

static_assert(sizeof(MPoiRequestV1) == 20, "POI request ABI layout changed");
static_assert(sizeof(MPoiResultV1) == 36, "POI result ABI layout changed");
static_assert(sizeof(MPoiOptionsV2) == 48, "POI V2 options ABI layout changed");

extern "C" COLORVISIONCORE_API int __cdecl M_CalculatePoiBatchV1(
    std::int32_t width,
    std::int32_t height,
    std::int32_t bitsPerChannel,
    std::int32_t channels,
    const float* cieData,
    std::uint64_t cieFloatCount,
    const MPoiRequestV1* requests,
    std::uint32_t requestCount,
    MPoiResultV1* results);

extern "C" COLORVISIONCORE_API int __cdecl M_CalculatePoiBatchV2(
    std::int32_t width,
    std::int32_t height,
    std::int32_t bitsPerChannel,
    std::int32_t channels,
    const float* cieData,
    std::uint64_t cieFloatCount,
    const MPoiRequestV1* requests,
    std::uint32_t requestCount,
    const MPoiOptionsV2* options,
    MPoiResultV1* results);

// RAW replay: no ownership transfer, 8/16-bit input, float output; buffers must not overlap.
// channel == -1 writes all planes, otherwise writes just the selected plane.
extern "C" COLORVISIONCORE_API int __cdecl M_TransformRawColorV1(
    std::int32_t width, std::int32_t height, std::int32_t bpp,
    const void* raw, std::uint64_t rawBytes, const MRawColorTransformV1* transform,
    std::int32_t channel, float* output, std::uint64_t outputFloats);
// Replays X and Z into disjoint Float32 buffers of at least width * height samples each.
extern "C" COLORVISIONCORE_API int __cdecl M_TransformRawColorXZV1(
    int width, int height, int bpp, const void* raw, std::uint64_t rawBytes,
    const MRawColorTransformV1* transform, float* x, float* z, std::uint64_t planeFloats);

extern "C" COLORVISIONCORE_API int __cdecl M_CalculateRawPoiBatchV1(
    std::int32_t width, std::int32_t height, std::int32_t bpp,
    const void* raw, std::uint64_t rawBytes, const MRawColorTransformV1* transform,
    const MPoiRequestV1* requests, std::uint32_t count, const MPoiOptionsV2* options, MPoiResultV1* results);
struct MRawPixelRunV1 { std::int32_t y, startX, endX; }; // end exclusive, exact region coverage
static_assert(sizeof(MRawPixelRunV1) == 12, "RAW pixel run ABI changed");
extern "C" COLORVISIONCORE_API int __cdecl M_CalculateRawRegionV1(
    std::int32_t width, std::int32_t height, std::int32_t bpp,
    const void* raw, std::uint64_t rawBytes, const MRawColorTransformV1* transform,
    const MRawPixelRunV1* runs, std::uint32_t count, const MPoiOptionsV2* options, MPoiResultV1* result);

// Synchronous logging callback. message is a borrowed, null-terminated UTF-8
// string that is valid only for the duration of the callback. The callback must
// copy data it retains, must not throw across the ABI, and must remain alive
// while registered. Unregister/replacement is quiescent when called outside the
// callback; do not change registration from inside the callback. Logging is
// process-local and disabled by default.
typedef void(__stdcall* CVNativeLogCallback)(int source, int level, const char* message);

extern "C" COLORVISIONCORE_API void __cdecl M_SetLogCallback(CVNativeLogCallback callback);
extern "C" COLORVISIONCORE_API void __cdecl M_SetLogEnabled(int enabled);
extern "C" COLORVISIONCORE_API void __cdecl M_SetLogLevel(int level);
extern "C" COLORVISIONCORE_API void __cdecl M_EnableNativeSink(int enabled);
