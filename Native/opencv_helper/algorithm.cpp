
#include "pch.h"
#include <opencv2/geometry.hpp>
#include "algorithm.h"
#include <opencv2/core/core.hpp>  
#include <opencv2/highgui/highgui.hpp>
#include <opencv2/imgproc/imgproc.hpp>

#include <vector>
#include <algorithm>
#include <array>
#include <cstring>
#include <limits>
#include <cfenv>
#include <cmath>
#include <ctime>
#include <cstdint>
#include <numeric>
#if defined(_M_X64)
#include <xmmintrin.h>
#endif
using namespace cv;

cv::Mat removeMoire(const cv::Mat& image) {
    cv::Mat filtered;
    cv::GaussianBlur(image, filtered, cv::Size(5, 5), 0);
    {
        cv::Mat downsampled, smoothed;
        cv::pyrDown(filtered, downsampled);
        cv::GaussianBlur(downsampled, smoothed, cv::Size(5, 5), 0);
        // After downsampling, the same full-frame storage holds the upsampled image.
        cv::pyrUp(smoothed, filtered, image.size());
    }
    if (image.depth() == CV_8U || image.depth() == CV_16U) {
        cv::addWeighted(image, 1.5, filtered, -0.5, 0, filtered);
        return filtered;
    }

    // Keep the original sharpening arithmetic for floating-point layouts.
    cv::Mat sharpened;
    cv::addWeighted(image, 1.5, filtered, -0.5, 0, sharpened);
    return sharpened;
}


void removeMoireInRowBands(const cv::Mat& image, cv::Mat& output)
{
    constexpr int bandRows = 128;
    // An even halo covers both Gaussian stages and preserves the pyramid's row phase.
    constexpr int haloRows = 16;
    const int bands = 1 + (image.rows - 1) / bandRows;
    const int workers = std::max(1, std::min({bands, 8, cv::getNumThreads()}));
    cv::parallel_for_(cv::Range(0, workers), [&](const cv::Range& range) {
        cv::Mat filtered, downsampled, smoothed;
        for (int worker = range.start; worker < range.end; ++worker) {
            const int firstBand = static_cast<int>(static_cast<std::int64_t>(bands) * worker / workers);
            const int lastBand = static_cast<int>(static_cast<std::int64_t>(bands) * (worker + 1) / workers);
            for (int band = firstBand; band < lastBand; ++band) {
                const int start = band * bandRows;
                const int end = start + std::min(bandRows, image.rows - start);
                const int top = std::max(0, start - haloRows);
                const int bottom = end + std::min(haloRows, image.rows - end);
                const cv::Mat input(bottom - top, image.cols, image.type(),
                    const_cast<unsigned char*>(image.ptr(top)), image.step);
                cv::GaussianBlur(input, filtered, cv::Size(5, 5), 0);
                cv::pyrDown(filtered, downsampled);
                cv::GaussianBlur(downsampled, smoothed, cv::Size(5, 5), 0);
                cv::pyrUp(smoothed, filtered, input.size());
                cv::Mat destination = output.rowRange(start, end);
                cv::addWeighted(image.rowRange(start, end), 1.5,
                    filtered.rowRange(start - top, end - top), -0.5, 0, destination);
            }
        }
    }, workers);
}

void LampBeadDetection(cv::Mat image, int rows, int cols)
{
    cv::Mat image8bit;
    image.convertTo(image8bit, CV_8UC3, 255.0 / 65535.0);

    cv::Mat gray;
    cv::cvtColor(image8bit, gray, cv::COLOR_BGR2GRAY);

    // 定义结构元素
    cv::Mat binary;
    cv::threshold(gray, binary, 20, 255, cv::THRESH_BINARY);


    // 腐蚀操作
    cv::erode(binary, binary, cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(2, 2)));

    cv::dilate(binary, binary, cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(4, 4)));
    cv::erode(binary, binary, cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(2, 2)));

    // 检测轮廓
    std::vector<std::vector<cv::Point>> contours;
    cv::findContours(binary, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);

    std::vector<cv::Point> centers;

    // 遍历轮廓
    for (const auto& contour : contours) {
        // 计算轮廓的边界框
        cv::Rect boundingBox = cv::boundingRect(contour);

        // 根据灯珠的已知大小过滤
        if (boundingBox.width > 2 && boundingBox.width < 20 &&
            boundingBox.height > 2 && boundingBox.height < 20) {

            // 计算中心点
            int cx = boundingBox.x + boundingBox.width / 2;
            int cy = boundingBox.y + boundingBox.height / 2;
            centers.push_back(cv::Point(cx, cy));
        }
        else {
            size_t coutns = centers.size();
        }
    }

    //总亮点
    size_t coutns = centers.size();

    // 计算中心点的凸包
    std::vector<cv::Point> hull;
    if (!centers.empty()) {
        cv::convexHull(centers, hull);
    }

    //绘制中心点
    for (const auto& center : centers) {
        cv::circle(image8bit, center, 4, cv::Scalar(255), -1);
    }

    // 绘制凸包
    if (!hull.empty()) {
        for (size_t i = 0; i < hull.size(); ++i) {
            cv::line(image8bit, hull[i], hull[(i + 1) % hull.size()], cv::Scalar(255), 2);
        }
    }

    // 计算凸包的面积
    double area = cv::contourArea(hull);

    // 计算凸包的边界矩形
    cv::Rect boundingRect = cv::boundingRect(hull);
    double width = boundingRect.width;
    double height = boundingRect.height;

    double singlewith = width / 850;
    double singleheight = height / 650;

    // 创建一个掩码，初始为全零
    cv::Mat mask = cv::Mat::zeros(image.size(), CV_8UC1);

    // 在掩码上绘制凸包区域
    std::vector<std::vector<cv::Point>> hulls = { hull };
    cv::fillPoly(mask, hulls, cv::Scalar(255));

    // 遍历图像的所有点
    for (int y = 0; y < binary.rows; ++y) {
        uchar* maskRow = mask.ptr<uchar>(y);
        uchar* imgRow = binary.ptr<uchar>(y);
        for (int x = 0; x < binary.cols; ++x) {
            // 如果掩码中该点不在凸包内，则设置为255
            if (maskRow[x] == 0) {
                imgRow[x] = 255;
            }
        }
    }

    //缺少的点
    size_t black = rows * cols - centers.size();

    std::vector<std::vector<cv::Point>> ledMatrix1;
    std::vector<cv::Point> currentRow;

    cv::dilate(binary, binary, cv::getStructuringElement(cv::MORPH_RECT, cv::Size(12, 12)));

    binary = 255 - binary;
    std::vector<cv::Point> blackcenters;

    std::vector<std::vector<cv::Point>> contourless;
    cv::findContours(binary, contourless, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);

    // 遍历轮廓
    for (const auto& contour : contourless) {
        // 计算轮廓的边界框
        cv::Rect boundingBox = cv::boundingRect(contour);

        // 根据灯珠的已知大小过滤
        if (boundingBox.width > 2 && boundingBox.width < 20 &&
            boundingBox.height > 2 && boundingBox.height < 20) {

            // 计算中心点
            int cx = boundingBox.x + boundingBox.width / 2;
            int cy = boundingBox.y + boundingBox.height / 2;
            blackcenters.push_back(cv::Point(cx, cy));
        }
        else
        {
            // 计算凸包的边界矩形
            cv::Rect boundingRect = cv::boundingRect(contour);

            // 点的间隔和起始偏移
            int offset = 4;

            // 存储在凸包内的点
            std::vector<cv::Point> pointsInsideHull;

            // 在边界矩形内迭代
            for (double y = boundingRect.y + offset; y < boundingRect.y + boundingRect.height; y += singlewith) {
                for (double x = boundingRect.x + offset; x < boundingRect.x + boundingRect.width; x += singleheight) {
                    cv::Point p(x, y);
                    // 检查点是否在凸包内
                    if (cv::pointPolygonTest(contour, p, false) >= 0) {
                        blackcenters.push_back(p);
                    }
                }
            }

        }
    }

    //缺少的点
    for (const auto& contour : blackcenters)
    {
        cv::circle(image8bit, contour, 5, cv::Scalar(0, 0, 255), 1);
    }

}

#if defined(_M_X64)
enum class PackedCleanup { Close, Dilate };

template<PackedCleanup Cleanup>
static bool preparePackedBinary(const cv::Mat& gray, int threshold, cv::Mat& binary);
#endif

static cv::Mat prepareLegacyLuminousMask(const cv::Mat& source, const cv::Mat& gray, int threshold)
{
    cv::Mat mask;
#if defined(_M_X64)
    // Borrowed grayscale input still holds the in-place Gaussian and CLAHE result.
    if (gray.data != source.data) mask = gray;
    if (preparePackedBinary<PackedCleanup::Dilate>(gray, threshold, mask)) return mask;
    mask.release();
#endif
    const int type = threshold < 0 ? cv::THRESH_BINARY | cv::THRESH_OTSU : cv::THRESH_BINARY;
    cv::threshold(gray, mask, threshold < 0 ? 0 : threshold, 255, type);
    const auto opening = cv::getStructuringElement(cv::MORPH_RECT, cv::Size(3, 3));
    cv::morphologyEx(mask, mask, cv::MORPH_OPEN, opening);
    const auto dilation = cv::getStructuringElement(cv::MORPH_RECT, cv::Size(5, 5));
    cv::dilate(mask, mask, dilation, cv::Point(-1, -1), 2);
    return mask;
}

// 返回0正常，-1图像空，-2未找到发光区
// points 返回发光区四个角点（顺序为 minAreaRect 顺序）
int findLuminousAreaCorners(cv::Mat& src, std::vector<cv::Point2f>& points, int threshold)
{
    points.clear();
    if (src.empty()) return -1;

    Mat gray;
    if (src.channels() != 1)
        cvtColor(src, gray, COLOR_BGR2GRAY);
    else
        gray = src;

    // 处理各种位深度
    if (gray.depth() == CV_16U)
        normalize(gray, gray, 0, 255, NORM_MINMAX, CV_8U);
    else if (gray.depth() == CV_32F || gray.depth() == CV_64F)
        normalize(gray, gray, 0, 255, NORM_MINMAX, CV_8U);

    GaussianBlur(gray, gray, Size(5, 5), 0);

    // CLAHE增强对比度
    cv::Ptr<cv::CLAHE> clahe = cv::createCLAHE(2.0, cv::Size(8, 8));
    clahe->apply(gray, gray);

    Mat thresh = prepareLegacyLuminousMask(src, gray, threshold);

    std::vector<std::vector<Point>> contours;
    findContours(thresh, contours, RETR_EXTERNAL, CHAIN_APPROX_SIMPLE);

    // 去除贴边的
    contours.erase(remove_if(contours.begin(), contours.end(),
        [&](const std::vector<Point>& contour) {
            Rect rect = boundingRect(contour);
            return rect.x == 0 || rect.y == 0 ||
                rect.x + rect.width == src.cols ||
                rect.y + rect.height == src.rows;
        }), contours.end());

    if (contours.empty()) return -2;

    // 找最大面积轮廓
    size_t maxIdx = 0;
    double maxArea = 0;
    for (size_t i = 0; i < contours.size(); ++i) {
        double area = contourArea(contours[i]);
        if (area > maxArea) {
            maxArea = area;
            maxIdx = i;
        }
    }

    std::vector<cv::Point> approx;
    double peri = cv::arcLength(contours[maxIdx], true);
    // 0.02 * peri 可调整，通常 0.01~0.05 之间
    cv::approxPolyDP(contours[maxIdx], approx, 0.02 * peri, true);

    if (approx.size() == 4) {
        // 这就是你要的四边形4个角点
        for (int i = 0; i < 4; ++i)
            points.push_back(cv::Point2f(approx[i]));
        return 0;
    }
    else {

        // 最小外接矩形
        RotatedRect minRect = minAreaRect(contours[maxIdx]);
        Point2f verts[4];
        minRect.points(verts);
        points.assign(verts, verts + 4);
    }

    return 0;
}


int findLuminousArea(cv::Mat& src, cv::Rect& largestRect,int threshold)
{
    if (src.empty()) {
        return -1;
    }
    Mat gray;
    if (src.channels() != 1) {
        cvtColor(src, gray, COLOR_BGR2GRAY);
    }
    else {
        gray = src;
    }

    // 处理各种位深度
    if (gray.depth() == CV_16U) {
        cv::normalize(gray, gray, 0, 255, cv::NORM_MINMAX, CV_8U);
    }
    else if (gray.depth() == CV_32F || gray.depth() == CV_64F) {
        cv::normalize(gray, gray, 0, 255, cv::NORM_MINMAX, CV_8U);
    }

    // 高斯模糊降噪
    GaussianBlur(gray, gray, Size(5, 5), 0);

    // 使用CLAHE增强对比度，改善低对比度图像的检测效果
    cv::Ptr<cv::CLAHE> clahe = cv::createCLAHE(2.0, cv::Size(8, 8));
    clahe->apply(gray, gray);

    Mat thresh = prepareLegacyLuminousMask(src, gray, threshold);

    // 轮廓检测
    std::vector<std::vector<Point>> contours;
    findContours(thresh, contours, RETR_EXTERNAL, CHAIN_APPROX_SIMPLE);

    // 过滤边界轮廓
    contours.erase(std::remove_if(contours.begin(), contours.end(),
        [&](const std::vector<cv::Point>& contour) {
            cv::Rect rect = cv::boundingRect(contour);
            return rect.x == 0 || rect.y == 0 ||
                rect.x + rect.width == src.cols ||
                rect.y + rect.height == src.rows;
        }), contours.end());

    if (contours.empty())
    {
        return -2;
    }

    // 如果有多个轮廓，尝试合并所有有效轮廓的外接矩形
    if (contours.size() > 1) {
        // 先找最大面积的轮廓
        double maxArea = 0;
        size_t maxIdx = 0;
        double totalArea = 0;
        for (size_t i = 0; i < contours.size(); i++) {
            double area = contourArea(contours[i]);
            totalArea += area;
            if (area > maxArea) {
                maxArea = area;
                maxIdx = i;
            }
        }

        // 如果最大轮廓面积占总面积的80%以上，直接用它
        if (maxArea > totalArea * 0.8) {
            largestRect = boundingRect(contours[maxIdx]);
        }
        else {
            // 否则合并所有轮廓求外接矩形
            std::vector<cv::Point> allPoints;
            for (const auto& contour : contours) {
                // 只合并面积大于最大面积1%的轮廓
                if (contourArea(contour) > maxArea * 0.01) {
                    allPoints.insert(allPoints.end(), contour.begin(), contour.end());
                }
            }
            largestRect = boundingRect(allPoints);
        }
    }
    else {
        largestRect = boundingRect(contours[0]);
    }

    return 0;
}

int findLuminousAreaLocalContrast(cv::Mat& src, std::vector<cv::Point2f>& points, float contrastThreshold, int windowSize = 15)
{
    points.clear();
    if (src.empty()) return -1;

    cv::Mat gray;
    if (src.channels() != 1)
        cv::cvtColor(src, gray, cv::COLOR_BGR2GRAY);
    else
        gray = src;
    if (gray.depth() == CV_16U)
        cv::normalize(gray, gray, 0, 255, cv::NORM_MINMAX, CV_8U);

    cv::Mat localMean;
    cv::blur(gray, localMean, cv::Size(windowSize, windowSize));
    cv::Mat contrast;
    cv::divide(gray, localMean + 1, contrast, 1, CV_32F);

    cv::Mat mask;
    cv::threshold(contrast, mask, contrastThreshold, 1, cv::THRESH_BINARY);

    mask.convertTo(mask, CV_8U, 255);

    cv::Mat kernel = cv::getStructuringElement(cv::MORPH_RECT, cv::Size(3, 3));
    cv::morphologyEx(mask, mask, cv::MORPH_OPEN, kernel);

    std::vector<std::vector<cv::Point>> contours;
    cv::findContours(mask, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);

    // 可选：针对加权区域筛选最大轮廓
    // ...

    if (contours.empty()) return -2;

    size_t maxIdx = 0;
    double maxArea = 0;
    for (size_t i = 0; i < contours.size(); ++i) {
        double area = cv::contourArea(contours[i]);
        if (area > maxArea) {
            maxArea = area;
            maxIdx = i;
        }
    }

    cv::RotatedRect minRect = cv::minAreaRect(contours[maxIdx]);
    cv::Point2f verts[4];
    minRect.points(verts);
    points.assign(verts, verts + 4);
    return 0;
}

int drawPoiImage(cv::Mat& src, cv::Mat& dst, int radius, int* points, int pointCount,int thickness)
{
    if (src.empty() || radius <= 0 || thickness < -1 || pointCount < 0 || (pointCount % 2) != 0) {
        return -1;
    }
    if (pointCount > 0 && points == nullptr) {
        return -1;
    }

    int depth = src.depth();
    int lutSize = (depth == CV_8U) ? 255 : 65535;
    // 创建输入图像的cv::Mat
    // 处理图像，绘制圆形
    for (int i = 0; i < pointCount/2; ++i)
    {
        int x = points[i * 2];
        int y = points[i * 2 + 1];
        cv::circle(src, cv::Point(x, y), radius, cv::Scalar(0, 0, lutSize), thickness);
    }
    dst = src;
    return 0; // 成功
}


int extractChannel(cv::Mat& input, cv::Mat& dst ,int channel)
{
    if (input.empty())
        return -1;
    if (channel < 0 || input.channels() <= channel)
        return -2;

    // 拆分通道

    std::vector<cv::Mat> channels;
    cv::split(input, channels);

    cv::Mat redChannel = channels[channel];

    // 创建单通道图像 (灰度图像)
    //cv::Mat grayImage;
    //std::vector<cv::Mat> grayChannels = { redChannel, redChannel, redChannel };
    //cv::merge(grayChannels, grayImage);
	dst = redChannel;
    return 0;
}

void GetOptimizedLUT(cv::ColormapTypes mapType, int minTh, int maxTh, cv::Mat& outLut)
{
    cv::Mat range(256, 1, CV_8U);
    std::iota(range.ptr<uint8_t>(), range.ptr<uint8_t>() + 256, 0);

    cv::applyColorMap(range, outLut, mapType);

    cv::Vec3b* ptr = outLut.ptr<cv::Vec3b>();

    if (minTh > 0) {
        std::memset(ptr, 0, std::min(minTh, 256) * 3);
    }

    for (int i = std::max(maxTh + 1, 0); i < 256; i++) {
        ptr[i] = cv::Vec3b(255, 255, 255);
    }
}

void GetStretchedLUT(cv::ColormapTypes mapType, int minTh, int maxTh, cv::Mat& outLut)
{
    cv::Mat range(256, 1, CV_8U);
    std::iota(range.ptr<uint8_t>(), range.ptr<uint8_t>() + 256, 0);

    cv::Mat fullColormap;
    cv::applyColorMap(range, fullColormap, mapType);
    const cv::Vec3b* cmPtr = fullColormap.ptr<cv::Vec3b>();

    outLut.create(256, 1, CV_8UC3);
    cv::Vec3b* ptr = outLut.ptr<cv::Vec3b>();

    int rangeSize = maxTh - minTh;

    for (int i = 0; i < 256; i++) {
        if (i < minTh) {
            ptr[i] = cv::Vec3b(0, 0, 0);
        }
        else if (i > maxTh) {
            ptr[i] = cv::Vec3b(255, 255, 255);
        }
        else {
            int cmIdx = (rangeSize > 0) ? (int)((double)(i - minTh) / rangeSize * 255.0) : 128;
            cmIdx = std::clamp(cmIdx, 0, 255);
            ptr[i] = cmPtr[cmIdx];
        }
    }
}

static void applyLUT(const cv::Mat& image, const cv::Mat& lut, cv::Mat& result, int channel)
{
    if (channel < 0) {
        cv::applyColorMap(image, result, lut);
        return;
    }

    result.create(image.rows, image.cols, CV_8UC3);
    const cv::Vec3b* lutPtr = lut.ptr<cv::Vec3b>();
    const int channels = image.channels();

    cv::parallel_for_(cv::Range(0, image.rows), [&](const cv::Range& range) {
        for (int y = range.start; y < range.end; y++) {
            const uint8_t* src = image.ptr<uint8_t>(y) + channel;
            cv::Vec3b* dstRow = result.ptr<cv::Vec3b>(y);
            for (int x = 0; x < image.cols; x++) {
                dstRow[x] = lutPtr[*src];
                src += channels;
            }
        }
    });
}

struct PseudoColorLutCache
{
    bool valid = false;
    bool stretched = false;
    int mapType = 0;
    int minTh = 0;
    int maxTh = 0;
    cv::Mat lut;
    bool expandedValid = false;
    int roundingMode = 0;
    double scale = 0.0;
    double offset = 0.0;
    cv::Mat expandedLut;
};

static PseudoColorLutCache& GetCachedPseudoColorLUT(cv::ColormapTypes mapType, int minTh, int maxTh, bool stretched)
{
    thread_local PseudoColorLutCache cache;
    const int mapTypeValue = static_cast<int>(mapType);

    if (cache.valid
        && cache.stretched == stretched
        && cache.mapType == mapTypeValue
        && cache.minTh == minTh
        && cache.maxTh == maxTh) {
        return cache;
    }

    cache.valid = false;
    cache.expandedValid = false;
    if (stretched) {
        GetStretchedLUT(mapType, minTh, maxTh, cache.lut);
    }
    else {
        GetOptimizedLUT(mapType, minTh, maxTh, cache.lut);
    }

    cache.valid = true;
    cache.stretched = stretched;
    cache.mapType = mapTypeValue;
    cache.minTh = minTh;
    cache.maxTh = maxTh;
    return cache;
}

static void applyLUT16U(const cv::Mat& image, PseudoColorLutCache& cache, cv::Mat& result, double scale, double offset, int channel)
{
    result.create(image.rows, image.cols, CV_8UC3);
    const cv::Vec3b* lutPtr = cache.lut.ptr<cv::Vec3b>();
    const int channels = image.channels();
    const int sourceChannel = channel >= 0 ? channel : 0;

    // Small regions have fewer pixels than a full expansion. Map them directly
    // without scheduling workers or allocating a 65,536-entry table.
    constexpr size_t directPixelLimit = 32768;
    if (image.total() <= directPixelLimit) {
        for (int y = 0; y < image.rows; ++y) {
            const uint16_t* src = image.ptr<uint16_t>(y) + sourceChannel;
            cv::Vec3b* dstRow = result.ptr<cv::Vec3b>(y);
            for (int x = 0; x < image.cols; ++x, src += channels) {
                dstRow[x] = lutPtr[cv::saturate_cast<uint8_t>(*src * scale + offset)];
            }
        }
        return;
    }

    // Keep one expanded table in the caller's existing color-map cache; bounds
    // and palette changes invalidate it together with the compact lookup table.
#if defined(_M_X64)
    // MSVC x64 cvRound converts with SSE and observes the MXCSR rounding bits.
    const int roundingMode = static_cast<int>(_MM_GET_ROUNDING_MODE());
#else
    const int roundingMode = std::fegetround();
#endif
    if (!cache.expandedValid || cache.scale != scale || cache.offset != offset || cache.roundingMode != roundingMode) {
        cache.expandedLut.create(65536, 1, CV_8UC3);
        auto* entries = cache.expandedLut.ptr<cv::Vec3b>();
        for (int value = 0; value < 65536; ++value) {
            entries[value] = lutPtr[cv::saturate_cast<uint8_t>(value * scale + offset)];
        }
        cache.scale = scale;
        cache.offset = offset;
        cache.roundingMode = roundingMode;
        cache.expandedValid = roundingMode >= 0;
    }
    const auto* expandedLutPtr = cache.expandedLut.ptr<cv::Vec3b>();
    cv::parallel_for_(cv::Range(0, image.rows), [&](const cv::Range& range) {
        for (int y = range.start; y < range.end; y++) {
            const uint16_t* src = image.ptr<uint16_t>(y) + sourceChannel;
            cv::Vec3b* dstRow = result.ptr<cv::Vec3b>(y);
            for (int x = 0; x < image.cols; x++) {
                dstRow[x] = expandedLutPtr[*src];
                src += channels;
            }
        }
    });
}

static int pseudoColorCore(const cv::Mat& image, cv::Mat& dst, uint min1, uint max1, cv::ColormapTypes types, bool autoRange, uint dataMin, uint dataMax, int channel)
{
    if (image.empty()) return -1;

    cv::Mat gray;
    const cv::Mat* source = &image;
    int sourceChannel = -1;
    if (image.channels() > 1) {
        const bool hasSelectedChannel = channel >= 0 && channel < image.channels();
        if (hasSelectedChannel && (image.depth() == CV_8U || image.depth() == CV_16U)) {
            sourceChannel = channel;
        }
        else {
            if (hasSelectedChannel) {
                cv::extractChannel(image, gray, channel);
            }
            else {
                cv::cvtColor(image, gray, cv::COLOR_BGR2GRAY);
            }
            source = &gray;
        }
    }

    cv::Mat source8;
    switch (source->depth()) {
    case CV_16U:
    {
        double scale = 1.0 / 257.0;
        double offset = 0.0;

        if (autoRange) {
            scale = (dataMax > dataMin) ? 255.0 / (dataMax - dataMin) : 1.0;
            offset = -((double)dataMin) * scale;
            if (dataMax > dataMin) {
                double range = (double)dataMax - (double)dataMin;
                min1 = (uint)std::clamp(((double)min1 - (double)dataMin) / range * 255.0, 0.0, 255.0);
                max1 = (uint)std::clamp(((double)max1 - (double)dataMin) / range * 255.0, 0.0, 255.0);
            }
        }
        else {
            min1 >>= 8;
            max1 >>= 8;
        }

        min1 = std::min(min1, 255u);
        max1 = std::min(max1, 255u);

        auto& cache = GetCachedPseudoColorLUT(types, (int)min1, (int)max1, autoRange);
        applyLUT16U(*source, cache, dst, scale, offset, sourceChannel);
        return 0;
    }
        break;
    case CV_32F:
    case CV_64F:
        cv::normalize(*source, source8, 0, 255, cv::NORM_MINMAX, CV_8U);
        if (autoRange) {
            min1 = 0;
            max1 = 255;
        }
        source = &source8;
        break;
    case CV_8U:
        break;
    default:
        source->convertTo(source8, CV_8U);
        source = &source8;
        break;
    }

    min1 = std::min(min1, 255u);
    max1 = std::min(max1, 255u);

    const auto& cache = GetCachedPseudoColorLUT(types, (int)min1, (int)max1, autoRange);
    applyLUT(*source, cache.lut, dst, sourceChannel);
    return 0;
}

int pseudoColorTo(const cv::Mat& image, cv::Mat& dst, uint min1, uint max1, cv::ColormapTypes types, int channel)
{
    return pseudoColorCore(image, dst, min1, max1, types, false, 0, 0, channel);
}

int pseudoColorAutoRangeTo(const cv::Mat& image, cv::Mat& dst, uint min1, uint max1, cv::ColormapTypes types, uint dataMin, uint dataMax, int channel)
{
    return pseudoColorCore(image, dst, min1, max1, types, true, dataMin, dataMax, channel);
}

int pseudoColor(cv::Mat& image, uint min1, uint max1, cv::ColormapTypes types)
{
    cv::Mat result;
    int ret = pseudoColorTo(image, result, min1, max1, types);
    if (ret != 0) return ret;
    image = std::move(result);
    return 0;
}

int pseudoColorAutoRange(cv::Mat& image, uint min1, uint max1, cv::ColormapTypes types, uint dataMin, uint dataMax)
{
    cv::Mat result;
    int ret = pseudoColorAutoRangeTo(image, result, min1, max1, types, dataMin, dataMax);
    if (ret != 0) return ret;
    image = std::move(result);
    return 0;
}


void AdjustWhiteBalance(const cv::Mat& src, cv::Mat& dst, double redBalance, double greenBalance, double blueBalance) {
    // Split the source image into BGR channels
    std::vector<cv::Mat> channels(3);
    cv::split(src, channels);

    // Apply balance parameters to each channel
    channels[2] *= redBalance;    // Red channel
    channels[1] *= greenBalance;  // Green channel
    channels[0] *= blueBalance;   // Blue channel

    // Merge the channels back into the destination image
    cv::merge(channels, dst);

    // Clip values to the appropriate range
    double maxVal = (src.depth() == CV_8U) ? 255.0 : 65535.0;
    cv::threshold(dst, dst, maxVal, maxVal, cv::THRESH_TRUNC);
}



static void BuildAutoLevelTable(int minValue, int maxValue, int table[256])
{
    if (table == nullptr) {
        return;
    }

    if (maxValue <= minValue) {
        for (int i = 0; i < 256; ++i) {
            table[i] = i;
        }
        return;
    }

    const float scale = 255.0f / static_cast<float>(maxValue - minValue);
    for (int i = 0; i < 256; ++i)
    {
        if (i <= minValue) {
            table[i] = 0;
        }
        else if (i < maxValue) {
            table[i] = cvRound(static_cast<float>(i - minValue) * scale);
        }
        else {
            table[i] = 255;
        }
    }
}

void autoLevelsAdjust(cv::Mat& src, cv::Mat& dst)
{
    CV_Assert(!src.empty() && src.channels() >= 3);

    //统计灰度直方图
    int BHist[256] = { 0 };    //B分离
    int GHist[256] = { 0 };    //G分量
    int RHist[256] = { 0 };    //R分量
    cv::MatIterator_<Vec3b> its, ends;
    for (its = src.begin<Vec3b>(), ends = src.end<Vec3b>(); its != ends; its++)
    {
        BHist[(*its)[0]]++;
        GHist[(*its)[1]]++;
        RHist[(*its)[2]]++;
    }

    //设置LowCut和HighCut
    float LowCut = 0.4;
    float HighCut = 0.4;

    //根据LowCut和HighCut查找每个通道最大值最小值
    int BMax = 0, BMin = 0;
    int GMax = 0, GMin = 0;
    int RMax = 0, RMin = 0;

    int TotalPixels = src.cols * src.rows;
    float LowTh = LowCut * 0.01 * TotalPixels;
    float HighTh = HighCut * 0.01 * TotalPixels;

    //B通道查找最小最大值
    int sumTempB = 0;
    for (int i = 0; i < 256; i++)
    {
        sumTempB += BHist[i];
        if (sumTempB >= LowTh)
        {
            BMin = i;
            break;
        }
    }
    sumTempB = 0;
    for (int i = 255; i >= 0; i--)
    {
        sumTempB += BHist[i];
        if (sumTempB >= HighTh)
        {
            BMax = i;
            break;
        }
    }

    //G通道查找最小最大值
    int sumTempG = 0;
    for (int i = 0; i < 256; i++)
    {
        sumTempG += GHist[i];
        if (sumTempG >= LowTh)
        {
            GMin = i;
            break;
        }
    }
    sumTempG = 0;
    for (int i = 255; i >= 0; i--)
    {
        sumTempG += GHist[i];
        if (sumTempG >= HighTh)
        {
            GMax = i;
            break;
        }
    }

    //R通道查找最小最大值
    int sumTempR = 0;
    for (int i = 0; i < 256; i++)
    {
        sumTempR += RHist[i];
        if (sumTempR >= LowTh)
        {
            RMin = i;
            break;
        }
    }
    sumTempR = 0;
    for (int i = 255; i >= 0; i--)
    {
        sumTempR += RHist[i];
        if (sumTempR >= HighTh)
        {
            RMax = i;
            break;
        }
    }

    int BTable[256] = { 0 };
    int GTable[256] = { 0 };
    int RTable[256] = { 0 };
    BuildAutoLevelTable(BMin, BMax, BTable);
    BuildAutoLevelTable(GMin, GMax, GTable);
    BuildAutoLevelTable(RMin, RMax, RTable);

    //对每个通道用相应的查找表进行分段线性拉伸
    cv::Mat dst_ = src.clone();
    cv::MatIterator_<Vec3b> itd, endd;
    for (itd = dst_.begin<Vec3b>(), endd = dst_.end<Vec3b>(); itd != endd; itd++)
    {
        (*itd)[0] = BTable[(*itd)[0]];
        (*itd)[1] = GTable[(*itd)[1]];
        (*itd)[2] = RTable[(*itd)[2]];
    }
    dst = dst_;
}



void automaticColorAdjustment(cv::Mat& image) {
    cv::Mat lab_image;
    cv::cvtColor(image, lab_image, cv::COLOR_BGR2Lab);

    std::vector<cv::Mat> lab_planes(3);
    cv::split(lab_image, lab_planes);

    double avg_a = cv::mean(lab_planes[1])[0];
    double avg_b = cv::mean(lab_planes[2])[0];

    lab_planes[1] = lab_planes[1] - ((avg_a - 128) * (lab_planes[0] / 255.0) * 1.1);
    lab_planes[2] = lab_planes[2] - ((avg_b - 128) * (lab_planes[0] / 255.0) * 1.1);

    cv::merge(lab_planes, lab_image);
    cv::cvtColor(lab_image, image, cv::COLOR_Lab2BGR);
}


void automaticToneAdjustment(cv::Mat& image, double clip_hist_percent) {
    cv::Mat gray;
    cv::cvtColor(image, gray, cv::COLOR_BGR2GRAY);

    int hist_size = 256;
    float range[] = { 0, 256 };
    const float* hist_range = { range };
    cv::Mat hist;

    cv::calcHist(&gray, 1, 0, cv::Mat(), hist, 1, &hist_size, &hist_range);

    std::vector<float> accumulator(hist_size);
    accumulator[0] = hist.at<float>(0);
    for (int i = 1; i < hist_size; i++) {
        accumulator[i] = accumulator[i - 1] + hist.at<float>(i);
    }

    float max_value = accumulator.back();
    if (max_value <= 0.0f) {
        return;
    }

    clip_hist_percent *= (max_value / 100.0);
    clip_hist_percent /= 2.0;

    int min_gray = 0;
    while (min_gray < hist_size - 1 && accumulator[min_gray] < clip_hist_percent) {
        min_gray++;
    }

    int max_gray = hist_size - 1;
    while (max_gray > 0 && accumulator[max_gray] >= (max_value - clip_hist_percent)) {
        max_gray--;
    }
    if (max_gray <= min_gray) {
        return;
    }

    double alpha = 255.0 / (max_gray - min_gray);
    double beta = -min_gray * alpha;

    image.convertTo(image, -1, alpha, beta);
}

void AdjustBrightnessContrast(const cv::Mat& src, cv::Mat& dst, double alpha, double beta)
{
    src.convertTo(dst, src.type(), alpha, beta);
}

void ApplyGammaCorrection(const cv::Mat& src, cv::Mat& dst, double gamma)
{
    CV_Assert(std::isfinite(gamma) && gamma > 0.0);

    double adjustedGamma = 1.0 / gamma;

    int depth = src.depth();
    int lutSize = (depth == CV_8U) ? 256 : 65536;

    if (depth == CV_8U)
    {
        cv::Mat lut(1, lutSize, CV_8UC1);

        uchar* p = lut.ptr<uchar>();
        for (int i = 0; i < lutSize; i++)
        {
            p[i] = cv::saturate_cast<uchar>(pow(i / 255.0, adjustedGamma) * 255.0);
        }
        cv::LUT(src, lut, dst);
    }
    else if (depth == CV_16U)
    {
        cv::Mat lut(1, lutSize, CV_16UC1);
        ushort* p = lut.ptr<ushort>();
        for (int i = 0; i < lutSize; i++)
        {
            p[i] = cv::saturate_cast<ushort>(pow(i / 65535.0, adjustedGamma) * 65535.0);
        }
        dst.create(src.size(), src.type());

        int channels = src.channels();
        for (int y = 0; y < src.rows; y++)
        {
            const ushort* srcRow = src.ptr<ushort>(y);
            ushort* dstRow = dst.ptr<ushort>(y);
            for (int x = 0; x < src.cols * channels; x++)
            {
                dstRow[x] = p[srcRow[x]];
            }
        }
    }
    else
    {
        CV_Error(cv::Error::StsUnsupportedFormat, "Unsupported image depth");
    }
}

// 高斯模糊
void ApplyGaussianBlur(const cv::Mat& src, cv::Mat& dst, int kernelSize, double sigma)
{
    CV_Assert(kernelSize > 0 && kernelSize % 2 == 1);
    cv::GaussianBlur(src, dst, cv::Size(kernelSize, kernelSize), sigma);
}

// 中值滤波
void ApplyMedianBlur(const cv::Mat& src, cv::Mat& dst, int kernelSize)
{
    CV_Assert(kernelSize > 0 && kernelSize % 2 == 1);
    cv::medianBlur(src, dst, kernelSize);
}

// 锐化
void ApplySharpen(const cv::Mat& src, cv::Mat& dst)
{
    const cv::Mat_<float> kernel({ 3, 3 }, {
        0.0f, -1.0f, 0.0f,
        -1.0f, 5.0f, -1.0f,
        0.0f, -1.0f, 0.0f
    });
    cv::filter2D(src, dst, src.depth(), kernel);
}

// Canny边缘检测
void ApplyCannyEdgeDetection(const cv::Mat& src, cv::Mat& dst, double threshold1, double threshold2)
{
    cv::Mat gray;
    if (src.channels() == 3 || src.channels() == 4)
    {
        cv::cvtColor(src, gray, cv::COLOR_BGR2GRAY);
    }
    else
    {
        gray = src;
    }
    
    // Convert to 8-bit if needed
    if (gray.depth() != CV_8U)
    {
        gray.convertTo(gray, CV_8U, 255.0 / 65535.0);
    }
    
    cv::Canny(gray, dst, threshold1, threshold2);
}

// 直方图均衡化 (仅用于灰度图像)
void ApplyHistogramEqualization(const cv::Mat& src, cv::Mat& dst)
{
    cv::Mat gray;
    if (src.channels() == 3 || src.channels() == 4)
    {
        cv::cvtColor(src, gray, cv::COLOR_BGR2GRAY);
    }
    else
    {
        gray = src.clone();
    }
    
    // Convert to 8-bit if needed
    if (gray.depth() != CV_8U)
    {
        gray.convertTo(gray, CV_8U, 255.0 / 65535.0);
    }
    
    cv::equalizeHist(gray, dst);
}

// 寻找灯珠 (Find Light Beads)
int findLightBeads(
    cv::Mat& src,
    std::vector<cv::Point>& centers,
    std::vector<cv::Point>& blackCenters,
    int threshold,
    int minSize,
    int maxSize,
    int rows,
    int cols)
{
    // 用于网格遍历的偏移量，避免边界重复检测
    const int GRID_OFFSET = 4;

    centers.clear();
    blackCenters.clear();

    if (src.empty()) {
        return -1;
    }

    // 转换为8位图像，保持原始通道数
    cv::Mat image8bit;
    if (src.depth() == CV_16U) {
        // 16位转8位，保持通道数
        int targetType = (src.channels() == 1) ? CV_8UC1 : CV_8UC3;
        src.convertTo(image8bit, targetType, 255.0 / 65535.0);
    }
    else if (src.depth() != CV_8U) {
        // 其他深度转8位
        int targetType = (src.channels() == 1) ? CV_8UC1 : CV_8UC3;
        src.convertTo(image8bit, targetType);
    }
    else {
        image8bit = src;
    }

    // 转换为灰度图
    cv::Mat gray;
    if (image8bit.channels() == 3 || image8bit.channels() == 4) {
        cv::cvtColor(image8bit, gray, cv::COLOR_BGR2GRAY);
    }
    else {
        gray = image8bit;
    }

    image8bit.release();

    // Reuse the converted pixels while leaving a borrowed grayscale input intact.
    cv::Mat binary;
    if (gray.data != src.data) {
        binary = gray;
    }
    cv::threshold(gray, binary, threshold, 255, cv::THRESH_BINARY);
    gray.release();

    // 形态学操作
    cv::erode(binary, binary, cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(2, 2)));
    cv::dilate(binary, binary, cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(4, 4)));
    cv::erode(binary, binary, cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(2, 2)));

    // 检测轮廓
    std::vector<std::vector<cv::Point>> contours;
    cv::findContours(binary, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);

    // 遍历轮廓，找到灯珠中心点
    for (const auto& contour : contours) {
        cv::Rect boundingBox = cv::boundingRect(contour);


        if ((boundingBox.width > minSize || minSize <= 0) && (maxSize <= 0 || boundingBox.width < maxSize) &&
            (boundingBox.height > minSize || minSize <= 0) && (maxSize <= 0 || boundingBox.height < maxSize)) {

            // 计算中心点
            int cx = boundingBox.x + boundingBox.width / 2;
            int cy = boundingBox.y + boundingBox.height / 2;
            centers.push_back(cv::Point(cx, cy));
        }
    }

    // Direct dark candidates need a size cap. Grid inference needs dimensions and bright centers.
    if (maxSize <= 0 && (rows <= 0 || cols <= 0 || centers.empty())) return 0;

    // 计算凸包
    std::vector<cv::Point> hull;
    if (!centers.empty()) {
        cv::convexHull(centers, hull);
    }

    const cv::Rect hullBounds = hull.empty() ? cv::Rect{} : cv::boundingRect(hull);
    const bool cropMissing = hullBounds.x > 0 && hullBounds.y > 0
        && hullBounds.br().x < binary.cols && hullBounds.br().y < binary.rows;
    const cv::Point missingOffset = cropMissing ? hullBounds.tl() : cv::Point{};
    cv::Mat missing = cropMissing ? binary(hullBounds) : binary;
    if (!hull.empty()) {
        cv::Mat outside(missing.size(), CV_8UC1, cv::Scalar(255));
        const std::vector<std::vector<cv::Point>> hulls{ hull };
        cv::fillPoly(outside, hulls, cv::Scalar(0), cv::LINE_8, 0, -missingOffset);
        cv::bitwise_or(missing, outside, missing);
    }

    // An interior crop has white neighbours after masking. Isolate it from the
    // unmodified parent pixels and use the same white border for dilation.
    cv::dilate(missing, missing, cv::getStructuringElement(cv::MORPH_RECT, cv::Size(12, 12)),
        cv::Point(-1, -1), 1,
        cropMissing ? cv::BORDER_CONSTANT | cv::BORDER_ISOLATED : cv::BORDER_CONSTANT,
        cropMissing ? cv::Scalar(255) : cv::morphologyDefaultBorderValue());
    cv::bitwise_not(missing, missing);

    std::vector<std::vector<cv::Point>> contourless;
    cv::findContours(missing, contourless, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE, missingOffset);

    // 遍历轮廓，找到缺失的灯珠
    for (const auto& contour : contourless) {
        cv::Rect boundingBox = cv::boundingRect(contour);

        // 根据灯珠的已知大小过滤
        if (boundingBox.width > minSize && boundingBox.width < maxSize &&
            boundingBox.height > minSize && boundingBox.height < maxSize) {

            // 计算中心点
            int cx = boundingBox.x + boundingBox.width / 2;
            int cy = boundingBox.y + boundingBox.height / 2;
            blackCenters.push_back(cv::Point(cx, cy));
        }
        else if (!hull.empty()) {
            // 对于较大的区域，计算单个灯珠的尺寸并填充网格点
            double width = hullBounds.width;
            double height = hullBounds.height;

            if (cols > 0 && rows > 0)
            {
                double singleWidth = width / cols;
                double singleHeight = height / rows;

                // 在边界框内遍历网格点
                for (double y = boundingBox.y + GRID_OFFSET; y < boundingBox.y + boundingBox.height; y += singleHeight) {
                    for (double x = boundingBox.x + GRID_OFFSET; x < boundingBox.x + boundingBox.width; x += singleWidth) {
                        cv::Point p(static_cast<int>(x), static_cast<int>(y));
                        // 检查是否在轮廓内
                        if (cv::pointPolygonTest(contour, p, false) >= 0) {
                            blackCenters.push_back(p);
                        }
                    }
                }
            }
        }

        return 0;
    }
	return 0;   
}

static cv::Mat prepareKeyRegionGray(const cv::Mat& source)
{
    constexpr double scale16To8 = 255.0 / 65535.0;
    const int channels = source.channels();

    if (source.depth() == CV_16U && (channels == 3 || channels == 4) && source.total() >= 1024 * 1024) {
        // Keep the original 16-to-8 bit conversion before computing luminance.
        constexpr size_t scratchBytes = 512 * 1024;
        const auto rowBytes = static_cast<size_t>(source.cols) * channels;
        const int bandRows = static_cast<int>((std::max)(size_t{1}, scratchBytes / rowBytes));
        const int bandCount = 1 + (source.rows - 1) / bandRows;
        const int stripes = (std::min)({bandCount, 8, cv::getNumThreads()});
        cv::Mat gray(source.size(), CV_8UC1);
        cv::parallel_for_(cv::Range(0, bandCount), [&](const cv::Range& range) {
            cv::Mat color8;
            for (int band = range.start; band < range.end; ++band) {
                const int top = band * bandRows;
                const int bottom = top + (std::min)(bandRows, source.rows - top);
                source.rowRange(top, bottom).convertTo(color8, CV_8U, scale16To8);
                cv::Mat destination = gray.rowRange(top, bottom);
                cv::cvtColor(color8, destination, cv::COLOR_BGR2GRAY);
            }
        }, stripes);
        return gray;
    }

    cv::Mat work;
    if (source.depth() == CV_8U) {
        work = source;
    }
    else {
        source.convertTo(work, CV_8U, source.depth() == CV_16U ? scale16To8 : 1.0);
    }
    if (channels < 3) return work;

    cv::Mat gray;
    cv::cvtColor(work, gray, cv::COLOR_BGR2GRAY);
    return gray;
}

#if defined(_M_X64)
template<bool Dilate>
std::uint64_t combineBinaryWords(std::uint64_t left, std::uint64_t right)
{
    if constexpr (Dilate) return left | right;
    else return left & right;
}

template<int Radius, bool Dilate>
void morphBinaryWords(const std::vector<std::uint64_t>& source, std::vector<std::uint64_t>& output,
    int height, int wordsPerRow, std::uint64_t lastMask, int workers)
{
    constexpr std::uint64_t border = Dilate ? 0 : ~std::uint64_t{0};
    cv::parallel_for_(cv::Range(0, height), [&](const cv::Range& range) {
        std::vector<std::uint64_t> vertical(wordsPerRow + 2, border);
        auto* row = vertical.data() + 1;
        for (int y = range.start; y < range.end; ++y) {
            const int first = std::max(0, y - Radius);
            const int last = std::min(height - 1, y + Radius);
            std::copy_n(source.data() + static_cast<std::size_t>(first) * wordsPerRow, wordsPerRow, row);
            for (int k = first + 1; k <= last; ++k) {
                const auto* neighbor = source.data() + static_cast<std::size_t>(k) * wordsPerRow;
                for (int x = 0; x < wordsPerRow; ++x) {
                    row[x] = combineBinaryWords<Dilate>(row[x], neighbor[x]);
                }
            }
            // Padding past the right edge must be neutral for this pass.
            row[wordsPerRow - 1] = (row[wordsPerRow - 1] & lastMask) | (border & ~lastMask);
            auto* dst = output.data() + static_cast<std::size_t>(y) * wordsPerRow;
            for (int x = 0; x < wordsPerRow; ++x) {
                const auto left = row[x - 1], center = row[x], right = row[x + 1];
                auto result = center;
                for (int shift = 1; shift <= Radius; ++shift) {
                    result = combineBinaryWords<Dilate>(result, (center << shift) | (left >> (64 - shift)));
                    result = combineBinaryWords<Dilate>(result, (center >> shift) | (right << (64 - shift)));
                }
                dst[x] = result;
            }
        }
    }, workers);
}

template<PackedCleanup Cleanup>
static bool preparePackedBinary(const cv::Mat& gray, int threshold, cv::Mat& binary)
{
    if (gray.type() != CV_8UC1 || gray.total() < 4 * 1024 * 1024
        || gray.total() > static_cast<std::size_t>((std::numeric_limits<int>::max)())
        || gray.rows < 64 || gray.cols < 128 || threshold >= 255) return false;

    if (threshold < 0) {
        threshold = static_cast<int>(cv::threshold(gray, cv::noArray(), 0, 255,
            cv::THRESH_BINARY | cv::THRESH_OTSU | cv::THRESH_DRYRUN));
    }

    const int workers = std::min(8, cv::getNumThreads());
    const int fullWords = gray.cols / 64;
    const int tail = gray.cols % 64;
    const int words = fullWords + (tail != 0);
    const std::uint64_t lastMask = tail ? (std::uint64_t{1} << tail) - 1 : ~std::uint64_t{0};
    const auto wordCount = static_cast<std::size_t>(words) * gray.rows;
    std::vector<std::uint64_t> primary(wordCount), scratch(wordCount);
    const auto sign = _mm_set1_epi8(static_cast<char>(0x80));
    const auto cut = _mm_set1_epi8(static_cast<char>(threshold ^ 0x80));
    cv::parallel_for_(cv::Range(0, gray.rows), [&](const cv::Range& range) {
        for (int y = range.start; y < range.end; ++y) {
            const auto* samples = gray.ptr<unsigned char>(y);
            auto* bits = primary.data() + static_cast<std::size_t>(y) * words;
            for (int x = 0; x < fullWords; ++x, samples += 64) {
                std::uint64_t word = 0;
                for (int lane = 0; lane < 4; ++lane) {
                    const auto pixels = _mm_loadu_si128(reinterpret_cast<const __m128i*>(samples + 16 * lane));
                    const auto above = _mm_cmpgt_epi8(_mm_xor_si128(pixels, sign), cut);
                    word |= static_cast<std::uint64_t>(_mm_movemask_epi8(above)) << (16 * lane);
                }
                bits[x] = word;
            }
            if (tail) {
                std::uint64_t word = 0;
                for (int x = 0; x < tail; ++x) {
                    word |= static_cast<std::uint64_t>(samples[x] > threshold) << x;
                }
                bits[fullWords] = word;
            }
        }
    }, workers);

    morphBinaryWords<1, false>(primary, scratch, gray.rows, words, lastMask, workers);
    morphBinaryWords<1, true>(scratch, primary, gray.rows, words, lastMask, workers);
    if constexpr (Cleanup == PackedCleanup::Close) {
        morphBinaryWords<3, true>(primary, scratch, gray.rows, words, lastMask, workers);
        morphBinaryWords<3, false>(scratch, primary, gray.rows, words, lastMask, workers);
    }
    else {
        // Two passes of a filled 5x5 kernel give one radius-four dilation.
        morphBinaryWords<4, true>(primary, scratch, gray.rows, words, lastMask, workers);
    }
    const auto& result = Cleanup == PackedCleanup::Close ? primary : scratch;

    static constexpr auto unpack = [] {
        std::array<std::uint64_t, 256> table{};
        for (std::size_t i = 0; i < table.size(); ++i) {
            for (int bit = 0; bit < 8; ++bit) {
                if ((i >> bit) & 1) table[i] |= std::uint64_t{255} << (bit * 8);
            }
        }
        return table;
    }();
    binary.create(gray.size(), CV_8UC1);
    cv::parallel_for_(cv::Range(0, gray.rows), [&](const cv::Range& range) {
        for (int y = range.start; y < range.end; ++y) {
            const auto* bits = result.data() + static_cast<std::size_t>(y) * words;
            auto* samples = binary.ptr<unsigned char>(y);
            for (int x = 0; x < fullWords; ++x, samples += 64) {
                const auto word = bits[x];
                for (int lane = 0; lane < 8; ++lane) {
                    const auto bytes = unpack[(word >> (8 * lane)) & 255];
                    std::memcpy(samples + lane * 8, &bytes, 8);
                }
            }
            if (tail) {
                const auto word = bits[fullWords];
                for (int x = 0; x < tail; ++x) {
                    samples[x] = static_cast<unsigned char>(0u - ((word >> x) & 1u));
                }
            }
        }
    }, workers);
    return true;
}
#endif

int detectKeyRegions(
    cv::Mat& src,
    std::vector<cv::Rect>& keyRects,
    int threshold,
    int minArea,
    int maxArea,
    double marginRatio)
{
    keyRects.clear();
    if (src.empty()) return -1;

    cv::Mat gray = prepareKeyRegionGray(src);
    cv::GaussianBlur(gray, gray, cv::Size(5, 5), 0);

    // Borrowed Gray8 input retains its blurred values. Reuse only owned grayscale storage.
    cv::Mat binary;
    if (gray.data != src.data) binary = gray;
    bool packed = false;
#if defined(_M_X64)
    packed = preparePackedBinary<PackedCleanup::Close>(gray, threshold, binary);
#endif
    if (!packed) {
        if (threshold < 0) {
            cv::threshold(gray, binary, 0, 255, cv::THRESH_BINARY | cv::THRESH_OTSU);
        }
        else {
            cv::threshold(gray, binary, threshold, 255, cv::THRESH_BINARY);
        }
        const auto kernelOpen = cv::getStructuringElement(cv::MORPH_RECT, cv::Size(3, 3));
        cv::morphologyEx(binary, binary, cv::MORPH_OPEN, kernelOpen);
        const auto kernelClose = cv::getStructuringElement(cv::MORPH_RECT, cv::Size(7, 7));
        cv::morphologyEx(binary, binary, cv::MORPH_CLOSE, kernelClose);
    }

    // 轮廓检测
    std::vector<std::vector<cv::Point>> contours;
    cv::findContours(binary, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);

    if (contours.empty()) return -2;

    // 计算图像总面积作为参考
    double imageArea = (double)src.rows * src.cols;
    if (maxArea <= 0) {
        maxArea = (int)(imageArea * 0.25); // 默认最大面积不超过图像面积的25%
    }

    // 收集有效轮廓的矩形
    std::vector<cv::Rect> candidateRects;
    for (const auto& contour : contours) {
        double area = cv::contourArea(contour);
        if (area < minArea || area > maxArea) continue;

        cv::Rect rect = cv::boundingRect(contour);

        // 过滤掉贴着图像边界的轮廓（通常是背景噪声）
        if (rect.x == 0 || rect.y == 0 ||
            rect.x + rect.width == src.cols ||
            rect.y + rect.height == src.rows) {
            continue;
        }

        // 过滤掉宽高比过于极端的区域（非按键形状）
        double aspect = (double)rect.width / rect.height;
        if (aspect < 0.15 || aspect > 8.0) continue;

        candidateRects.push_back(rect);
    }

    if (candidateRects.empty()) return -2;

    // 对矩形应用边距缩进（如果指定）
    double mr = std::max(0.0, std::min(0.45, marginRatio));
    for (auto& r : candidateRects) {
        int dx = (int)(r.width * mr);
        int dy = (int)(r.height * mr);
        r.x += dx;
        r.y += dy;
        r.width -= 2 * dx;
        r.height -= 2 * dy;
        if (r.width < 1) r.width = 1;
        if (r.height < 1) r.height = 1;
    }

    // 按位置排序：先按y分行，再按x排列
    // 先找到行的y坐标范围
    if (!candidateRects.empty()) {
        // 按y坐标排序
        std::sort(candidateRects.begin(), candidateRects.end(),
            [](const cv::Rect& a, const cv::Rect& b) {
                return a.y < b.y;
            });

        // 对同一行内的按x排序
        // 简单方法：按中心y分组,容差为平均高度的一半
        double avgHeight = 0;
        for (const auto& r : candidateRects) avgHeight += r.height;
        avgHeight /= candidateRects.size();
        double rowTolerance = avgHeight * 0.5;

        std::vector<std::vector<cv::Rect>> rows;
        std::vector<cv::Rect> currentRow;
        int lastY = candidateRects[0].y + candidateRects[0].height / 2;

        for (const auto& r : candidateRects) {
            int centerY = r.y + r.height / 2;
            if (std::abs(centerY - lastY) > rowTolerance && !currentRow.empty()) {
                // 新行
                std::sort(currentRow.begin(), currentRow.end(),
                    [](const cv::Rect& a, const cv::Rect& b) { return a.x < b.x; });
                rows.push_back(currentRow);
                currentRow.clear();
            }
            currentRow.push_back(r);
            lastY = centerY;
        }
        if (!currentRow.empty()) {
            std::sort(currentRow.begin(), currentRow.end(),
                [](const cv::Rect& a, const cv::Rect& b) { return a.x < b.x; });
            rows.push_back(currentRow);
        }

        // 展开为排序后的列表
        keyRects.clear();
        for (const auto& row : rows) {
            for (const auto& r : row) {
                keyRects.push_back(r);
            }
        }
    }

    return 0;
}

