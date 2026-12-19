// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

#include "sfr_bmw4.h"
#include <opencv2/geometry.hpp>

#include <algorithm>
#include <cmath>
#include <limits>
#include <numeric>
#include <stdexcept>

namespace cvcore {
namespace sfr {

namespace {

constexpr double PI = 3.141592653589793238462643383279502884;

const char* edgeName(int id)
{
    static constexpr const char* names[] = { "Left", "Top", "Right", "Bottom" };
    return (id >= 0 && id < 4) ? names[id] : "";
}

cv::Mat toGray8(const cv::Mat& img)
{
    if (img.empty()) {
        return {};
    }

    cv::Mat gray;
    if (img.channels() == 1) {
        gray = img;
    }
    else if (img.channels() == 3) {
        cv::cvtColor(img, gray, cv::COLOR_BGR2GRAY);
    }
    else if (img.channels() == 4) {
        cv::cvtColor(img, gray, cv::COLOR_BGRA2GRAY);
    }
    else {
        return {};
    }

    if (gray.depth() == CV_8U) {
        return gray.clone();
    }

    cv::Mat out;
    cv::normalize(gray, out, 0, 255, cv::NORM_MINMAX, CV_8U);
    return out;
}

int normalizedOddKernel(int value)
{
    if (value <= 1) {
        return 0;
    }

    return (value % 2 == 0) ? value + 1 : value;
}

cv::Mat makeDarkMask(const cv::Mat& gray8, const BmwSfr4Config& config)
{
    cv::Mat mask;
    if (config.threshold >= 0) {
        cv::threshold(gray8, mask, config.threshold, 255, cv::THRESH_BINARY_INV);
    }
    else {
        cv::threshold(gray8, mask, 0, 255, cv::THRESH_BINARY_INV | cv::THRESH_OTSU);
    }

    int openKernel = normalizedOddKernel(config.openKernel);
    if (openKernel > 0) {
        cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(openKernel, openKernel));
        cv::morphologyEx(mask, mask, cv::MORPH_OPEN, kernel);
    }

    int closeKernel = normalizedOddKernel(config.closeKernel);
    if (closeKernel > 0) {
        cv::Mat kernel = cv::getStructuringElement(cv::MORPH_ELLIPSE, cv::Size(closeKernel, closeKernel));
        cv::morphologyEx(mask, mask, cv::MORPH_CLOSE, kernel);
    }

    return mask;
}

double normalizeHalfTurn(double angle)
{
    while (angle <= -PI / 2.0) {
        angle += PI;
    }
    while (angle > PI / 2.0) {
        angle -= PI;
    }
    return angle;
}

double estimateTargetAngle(const cv::Mat& labels, int labelId, const cv::Rect& rect)
{
    std::vector<cv::Point2d> points;
    points.reserve(static_cast<size_t>(rect.area()));

    for (int y = rect.y; y < rect.y + rect.height; ++y) {
        const int* row = labels.ptr<int>(y);
        for (int x = rect.x; x < rect.x + rect.width; ++x) {
            if (row[x] == labelId) {
                points.emplace_back(static_cast<double>(x), static_cast<double>(y));
            }
        }
    }

    if (points.size() < 8) {
        return 0.0;
    }

    cv::Mat data(static_cast<int>(points.size()), 2, CV_64F);
    for (int i = 0; i < static_cast<int>(points.size()); ++i) {
        data.at<double>(i, 0) = points[i].x;
        data.at<double>(i, 1) = points[i].y;
    }

    cv::PCA pca(data, cv::Mat(), cv::PCA::DATA_AS_ROW);
    if (pca.eigenvectors.empty()) {
        return 0.0;
    }

    const double vx = pca.eigenvectors.at<double>(0, 0);
    const double vy = pca.eigenvectors.at<double>(0, 1);
    const double principalAngle = std::atan2(vy, vx);

    return normalizeHalfTurn(principalAngle + PI / 4.0);
}

bool isTargetCandidate(const cv::Rect& rect, int area, const cv::Size& imageSize, const BmwSfr4Config& config)
{
    if (area < config.minTargetArea) {
        return false;
    }
    if (config.maxTargetArea > 0 && area > config.maxTargetArea) {
        return false;
    }
    if (rect.width <= 0 || rect.height <= 0) {
        return false;
    }

    const double aspect = static_cast<double>(rect.width) / static_cast<double>(rect.height);
    if (aspect < config.minAspectRatio || aspect > config.maxAspectRatio) {
        return false;
    }

    if (config.requireFullTarget) {
        const int margin = std::max(0, config.borderMargin);
        if (rect.x <= margin || rect.y <= margin ||
            rect.x + rect.width >= imageSize.width - margin ||
            rect.y + rect.height >= imageSize.height - margin) {
            return false;
        }
    }

    return true;
}

cv::Rect makeCenteredRoi(const cv::Point2d& center, int width, int height, const cv::Size& bounds)
{
    width = std::max(1, width);
    height = std::max(1, height);

    cv::Rect roi(
        static_cast<int>(std::round(center.x - width / 2.0)),
        static_cast<int>(std::round(center.y - height / 2.0)),
        width,
        height);

    cv::Rect imageRect(0, 0, bounds.width, bounds.height);
    return ((roi & imageRect) == roi) ? roi : cv::Rect();
}

std::array<cv::Point2d, 4> edgeCenters(const BmwSfr4Point& point, const BmwSfr4Config& config)
{
    const double halfW = std::max(1.0, point.targetRect.width * 0.5);
    const double halfH = std::max(1.0, point.targetRect.height * 0.5);
    const double ox = std::clamp(config.edgeOffsetRatio, 0.1, 0.85) * halfW;
    const double oy = std::clamp(config.edgeOffsetRatio, 0.1, 0.85) * halfH;

    const double c = std::cos(point.angleRadians);
    const double s = std::sin(point.angleRadians);
    const cv::Point2d axisX(c, s);
    const cv::Point2d axisY(-s, c);

    return {
        point.center - axisX * ox,
        point.center - axisY * oy,
        point.center + axisX * ox,
        point.center + axisY * oy
    };
}

std::vector<BmwSfr4Point> findTargets(const cv::Mat& img, const BmwSfr4Config& config)
{
    cv::Mat gray8 = toGray8(img);
    if (gray8.empty()) {
        return {};
    }

    cv::Mat mask = makeDarkMask(gray8, config);

    cv::Mat labels;
    cv::Mat stats;
    cv::Mat centroids;
    const int count = cv::connectedComponentsWithStats(mask, labels, stats, centroids, 8, CV_32S);

    std::vector<BmwSfr4Point> points;
    const cv::Size imageSize(gray8.cols, gray8.rows);
    for (int label = 1; label < count; ++label) {
        const int x = stats.at<int>(label, cv::CC_STAT_LEFT);
        const int y = stats.at<int>(label, cv::CC_STAT_TOP);
        const int w = stats.at<int>(label, cv::CC_STAT_WIDTH);
        const int h = stats.at<int>(label, cv::CC_STAT_HEIGHT);
        const int area = stats.at<int>(label, cv::CC_STAT_AREA);
        const cv::Rect rect(x, y, w, h);

        if (!isTargetCandidate(rect, area, imageSize, config)) {
            continue;
        }

        BmwSfr4Point point;
        point.targetRect = rect;
        point.center = cv::Point2d(centroids.at<double>(label, 0), centroids.at<double>(label, 1));
        point.angleRadians = config.usePcaAngle ? estimateTargetAngle(labels, label, rect) : 0.0;
        points.push_back(std::move(point));
    }

    std::sort(points.begin(), points.end(), [](const BmwSfr4Point& a, const BmwSfr4Point& b) {
        const double rowTol = std::max(a.targetRect.height, b.targetRect.height) * 0.5;
        if (std::abs(a.center.y - b.center.y) > rowTol) {
            return a.center.y < b.center.y;
        }
        return a.center.x < b.center.x;
    });

    if (config.maxTargets > 0 && static_cast<int>(points.size()) > config.maxTargets) {
        points.resize(static_cast<size_t>(config.maxTargets));
    }

    for (int i = 0; i < static_cast<int>(points.size()); ++i) {
        points[i].name = "Point_" + std::to_string(i + 1);
    }

    return points;
}

} // namespace

BmwSfr4Result calculateBmwSfr4In1(const cv::Mat& img, const BmwSfr4Config& config)
{
    BmwSfr4Result output;
    if (img.empty()) {
        return output;
    }

    std::vector<BmwSfr4Point> candidates = findTargets(img, config);
    const cv::Size bounds(img.cols, img.rows);

    for (auto& point : candidates) {
        const auto centers = edgeCenters(point, config);
        for (int id = 0; id < 4; ++id) {
            if (!config.activeEdges[static_cast<size_t>(id)]) {
                continue;
            }

            cv::Rect roi = makeCenteredRoi(centers[static_cast<size_t>(id)],
                config.roiWidth, config.roiHeight, bounds);
            if (roi.empty()) {
                continue;
            }

            cv::Mat crop = img(roi);
            SFRResult sfr = calculateSlantedEdgeSFR(
                crop,
                config.pixelPitch,
                config.polynomialDegree,
                config.binning);
            if (!sfr.isValid()) {
                continue;
            }

            BmwSfr4Curve curve;
            curve.id = id;
            curve.name = edgeName(id);
            curve.roi = roi;
            curve.sfr = std::move(sfr);
            point.curves.push_back(std::move(curve));
        }

        if (!config.requireFourCurves || point.curves.size() == 4) {
            output.points.push_back(std::move(point));
        }
    }

    for (int i = 0; i < static_cast<int>(output.points.size()); ++i) {
        output.points[i].name = "Point_" + std::to_string(i + 1);
    }

    return output;
}

} // namespace sfr
} // namespace cvcore

namespace cvcore::sfr {
BmwLocatedTarget locateBmwTarget(const cv::Mat& crop)
{
    BmwLocatedTarget output;
    cv::Mat detection = crop;
    if (crop.depth() == CV_64F) crop.convertTo(detection, CV_32F);
    if (!cv::checkRange(detection)) return output;
    cv::Mat gray = toGray8(detection);
    if (gray.empty()) return output;
    cv::Mat mask;
    cv::threshold(gray, mask, 0, 255, cv::THRESH_BINARY_INV | cv::THRESH_OTSU);
    // Closing directly on the search crop can extend a nearby dark sector to
    // the crop boundary during erosion. Pad only this segmentation workspace so
    // a complete target is not mistaken for a clipped one. All validation and
    // measurement still use the unpadded, original search pixels.
    constexpr int closingRadius = 3;
    constexpr int maxExtent = (std::numeric_limits<int>::max)() - 2 * closingRadius;
    if (mask.cols > maxExtent || mask.rows > maxExtent)
        throw std::overflow_error("Padded SFR search region exceeds OpenCV dimensions.");
    cv::Mat paddedMask, closedMask;
    cv::copyMakeBorder(mask, paddedMask, closingRadius, closingRadius, closingRadius, closingRadius, cv::BORDER_CONSTANT, cv::Scalar(0));
    cv::morphologyEx(paddedMask, closedMask, cv::MORPH_CLOSE, cv::getStructuringElement(cv::MORPH_ELLIPSE, {7,7}));
    cv::Mat joined = closedMask(cv::Rect(closingRadius, closingRadius, mask.cols, mask.rows));
    std::vector<std::vector<cv::Point>> contours;
    std::vector<cv::Vec4i> hierarchy;
    // A dark wall can enclose the bright chart paper. Include foreground islands
    // inside those holes, while excluding the hole boundaries themselves.
    cv::findContours(joined, contours, hierarchy, cv::RETR_CCOMP, cv::CHAIN_APPROX_SIMPLE);
    std::vector<BmwLocatedTarget> candidates;
    for (size_t index = 0; index < contours.size(); ++index) {
        if (hierarchy[index][3] >= 0) continue;
        cv::Rect box = cv::boundingRect(contours[index]);
        double rx = box.width * .5, ry = box.height * .5, radius = std::min(rx, ry);
        // Test actual foreground containment, not an extra safety margin: a
        // complete sector with real background pixels beside it is admissible.
        // A sector reaching any search boundary may be cut and remains invalid.
        if (radius < 55 || rx/ry < .65 || rx/ry > 1.55 || box.x == 0 || box.y == 0 ||
            box.br().x == gray.cols || box.br().y == gray.rows) continue;
        cv::Point2d center(box.x+rx, box.y+ry);
        // Vote for axes at a bounded detection scale. At full camera resolution,
        // small contour bends and threshold stair-steps split a physical straight
        // segment between one-pixel Hough bins, making localization depend on the
        // search crop. Keep contour/sector validation and SFR on original pixels.
        constexpr int axisDetectionExtent = 256;
        const double scale = std::min(1.0, axisDetectionExtent / static_cast<double>(std::max(box.width, box.height)));
        cv::Mat axisMask;
        cv::resize(mask(box), axisMask, {cvRound(box.width * scale), cvRound(box.height * scale)}, 0, 0, cv::INTER_AREA);
        const double scaleX = axisMask.cols / static_cast<double>(box.width), scaleY = axisMask.rows / static_cast<double>(box.height);
        const double axisRadius = std::min(axisMask.cols, axisMask.rows) * .5;
        cv::Mat edge;
        cv::Canny(axisMask, edge, 40, 100);
        std::vector<cv::Vec4i> lines;
        cv::HoughLinesP(edge, lines, 1, PI/720, static_cast<int>(axisRadius*.3), axisRadius*.55, 5);
        cv::Point2d origins[2], directions[2];
        double lengths[2]{};
        for (auto l : lines) {
            cv::Point2d p(box.x+(l[0]+.5)/scaleX-.5,box.y+(l[1]+.5)/scaleY-.5),
                d((l[2]-l[0])/scaleX,(l[3]-l[1])/scaleY);
            double length = cv::norm(d); d *= 1/length;
            int axis = std::abs(d.x) > std::abs(d.y) ? 0 : 1;
            if (std::min(std::abs(d.x),std::abs(d.y)) > .27 || length <= lengths[axis]) continue;
            cv::Point2d delta = center-p;
            if (std::abs(delta.x*d.y-delta.y*d.x) > radius*.12) continue;
            lengths[axis]=length; origins[axis]=p; directions[axis]=d;
        }
        if (lengths[0]==0 || lengths[1]==0) continue;
        auto u=directions[0], v=directions[1];
        if (u.x<0) u=-u; if(v.y<0) v=-v;
        if (std::abs(u.dot(v))>.12) continue;
        auto delta=origins[1]-origins[0];
        double cross=u.x*v.y-u.y*v.x;
        center=origins[0]+u*((delta.x*v.y-delta.y*v.x)/cross);
        // Validate opposed dark quadrants and a bright exterior; text, borders and
        // ordinary rectangles must not become BMW targets simply by having lines.
        int matches[2]{}, total=0, outsideDark=0, outsideTotal=0;
        for(int a=0;a<360;a+=10) {
            double t=a*PI/180, cx=std::cos(t), sy=std::sin(t);
            if(std::abs(cx)<.22 || std::abs(sy)<.22) continue;
            for(double r : {.30,.50,.72}) {
                auto p=center+u*(rx*r*cx)+v*(ry*r*sy);
                int x=cvRound(p.x), y=cvRound(p.y);
                if(x<0||y<0||x>=mask.cols||y>=mask.rows) continue;
                bool dark=mask.at<uchar>(y,x)>0, expected=cx*sy>0;
                matches[0]+=dark==expected; matches[1]+=dark!=expected; ++total;
            }
            auto p=center+u*(rx*1.12*cx)+v*(ry*1.12*sy);
            int x=cvRound(p.x),y=cvRound(p.y);
            if(x>=0&&y>=0&&x<mask.cols&&y<mask.rows) { outsideDark+=mask.at<uchar>(y,x)>0; ++outsideTotal; }
        }
        if(total<60 || std::max(matches[0],matches[1])<total*.95 || outsideTotal<16 || outsideDark>outsideTotal*.12) continue;
        BmwLocatedTarget found;
        found.located=true; found.reason=""; found.center=center; found.target=box;
        std::array<cv::Point2d,4> centers{center-u*(rx*.53),center-v*(ry*.53),center+u*(rx*.53),center+v*(ry*.53)};
        for(int id=0;id<4;++id) {
            bool horizontal=id%2==0;
            int along=static_cast<int>((horizontal?rx:ry)*.42);
            int normal=std::max(40,static_cast<int>(radius*.28));
            found.edges[id]=makeCenteredRoi(centers[id],horizontal?along:normal,horizontal?normal:along,gray.size());
        }
        candidates.push_back(found);
    }
    if(candidates.size()==1) return candidates.front();
    if(candidates.size()>1) output.reason="multiple_targets_in_search_roi";
    return output;
}
}
