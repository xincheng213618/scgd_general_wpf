// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Algorithms;

public sealed class WhiteFrameChromaticAberrationParameters : StandardAlgorithmParameters
{
    [Category("测量"), DisplayName("水平测量线位置"), Description("以图像高度归一化，0.5 为图像中央。请按图卡规定的水平轴设置。")]
    public double HorizontalAxis { get; set; } = 0.5;

    [Category("测量"), DisplayName("最小线条对比度"), Description("框线扣除局部漏光后的最小满量程比例。平均剖面可恢复较暗线条，但仍须高于实测底噪。")]
    public double MinimumContrast { get; set; } = 0.025;

    [Category("角度标定"), DisplayName("参考跨度 (px)"), Description("与参考视场角成对输入。两项为零时只输出像素结果。")]
    public double FovDist { get; set; }

    [Category("角度标定"), DisplayName("参考视场角 (°)")]
    public double CameraDegrees { get; set; }

    [Category("角度标定"), DisplayName("标定图像宽度 (px)"), Description("填写取得参考跨度时的完整图像宽度。宽度变化时保留像素结果并提示重新标定；0 兼容原流程。")]
    public int CalibrationImageWidth { get; set; }

    [Category("通道标定"), DisplayName("纯红图 B/R"), Description("可选。用同设置、未饱和的线性 RAW 测纯红图，扣暗场后取 B/R。0 表示不扣除此项串扰。")]
    public double RedIntoBlue { get; set; }

    [Category("通道标定"), DisplayName("纯蓝图 R/B"), Description("可选。用同设置、未饱和的线性 RAW 测纯蓝图，扣暗场后取 R/B。0 表示不扣除此项串扰。")]
    public double BlueIntoRed { get; set; }

    [Category("角度标定"), DisplayName("水平光轴位置"), Description("标定光轴的 X 坐标除以（图像宽度 − 1）。0.5 为水平中央。")]
    public double OpticalCenterX { get; set; } = 0.5;

    public override AlgorithmValidationResult Validate()
    {
        var result = AlgorithmValidationResult.Valid();
        Range(result, nameof(HorizontalAxis), HorizontalAxis, 0.02, 0.98);
        Range(result, nameof(MinimumContrast), MinimumContrast, 0.0001, 1);
        Range(result, nameof(OpticalCenterX), OpticalCenterX, 0.05, 0.95);
        Range(result, nameof(RedIntoBlue), RedIntoBlue, 0, 1);
        Range(result, nameof(BlueIntoRed), BlueIntoRed, 0, 1);
        if (RedIntoBlue * BlueIntoRed >= 1) result.Add(nameof(RedIntoBlue), "singular_channel_matrix", "红蓝串扰矩阵不可逆。");
        if (CalibrationImageWidth != 0) Range(result, nameof(CalibrationImageWidth), CalibrationImageWidth, 32, int.MaxValue);
        if (FovDist != 0 || CameraDegrees != 0)
        {
            Range(result, nameof(FovDist), FovDist, 1, 1_000_000);
            Range(result, nameof(CameraDegrees), CameraDegrees, 0.001, 179);
        }
        return result;
    }
}

public sealed record WhiteFrameChannel(double LeftPx, double RightPx, double? LeftDegrees, double? RightDegrees)
{
    public double? HorizontalFovDegrees => RightDegrees - LeftDegrees;
}

public sealed record WhiteFrameChromaticAberrationResult(int ImageWidth, int ImageHeight, double AxisY, int SampleTop,
    int SampleBottom, int ValidRows, double FovDist, double CameraDegrees, double OpticalCenterXPx,
    WhiteFrameChannel Red, WhiteFrameChannel Green, WhiteFrameChannel Blue)
{
    public const string Schema = "colorvision.display.white-frame-chromatic-aberration/v1";
    public string[] QualityWarnings { get; init; } = [];
    public bool UsedBandProfile { get; init; }
    public double LeftSeparationPx => Math.Abs(Red.LeftPx - Blue.LeftPx);
    public double RightSeparationPx => Math.Abs(Red.RightPx - Blue.RightPx);
    public double? LeftSeparationDegrees => Absolute(Red.LeftDegrees - Blue.LeftDegrees);
    public double? RightSeparationDegrees => Absolute(Red.RightDegrees - Blue.RightDegrees);
    public double? HorizontalFovDifferenceDegrees => Absolute(Red.HorizontalFovDegrees - Blue.HorizontalFovDegrees);

    private static double? Absolute(double? value) => value.HasValue ? Math.Abs(value.Value) : null;
}

public sealed partial class DisplayMetrologyProvider
{
    private static int WhiteFrameRadius(int height) => Math.Max(3, (int)Math.Round(height * 0.01));

    private static void AccumulateWhiteFrameRow(ReadOnlySpan<byte> row, int bytesPerPixel, int bytesPerChannel,
        int channel, double leakage, ushort[] original, ushort[] profile, int[] sums)
    {
        bool is16Bit = bytesPerChannel == 2;
        double fullScale = is16Bit ? ushort.MaxValue : byte.MaxValue;
        int offset = channel * bytesPerChannel;
        for (int x = 0; x < profile.Length; x++)
        {
            int pixel = x * bytesPerPixel;
            ushort value = is16Bit ? BinaryPrimitives.ReadUInt16LittleEndian(row[(pixel + offset)..]) : row[pixel + offset];
            original[x] = value;
            if (leakage > 0)
            {
                int otherOffset = pixel + (2 - channel) * bytesPerChannel;
                int other = is16Bit ? BinaryPrimitives.ReadUInt16LittleEndian(row[otherOffset..]) : row[otherOffset];
                // A constant pedestal and positive scale preserve the subpixel center in integer storage.
                value = (ushort)Math.Round((value + leakage * (fullScale - other)) / (1 + leakage));
            }
            profile[x] = value;
            sums[x] += value;
        }
    }

    // The crop starts at SampleTop. Keep the original image's sampling pitch and channel correction.
    internal static double[][] ReadWhiteFrameBand(AlgorithmImageBuffer band, WhiteFrameChromaticAberrationResult result,
        WhiteFrameChromaticAberrationParameters parameters, CancellationToken token)
    {
        int step = Math.Max(1, WhiteFrameRadius(result.ImageHeight) / 10);
        int count = 1 + (band.Height - 1) / step;
        double[] leakage = [parameters.RedIntoBlue, 0, parameters.BlueIntoRed];
        ushort[] original = new ushort[band.Width], profile = new ushort[band.Width];
        var rgb = new double[3][];
        for (int c = 0; c < 3; c++)
        {
            int[] sums = new int[band.Width];
            for (int y = 0; y < band.Height; y += step)
            {
                token.ThrowIfCancellationRequested();
                AccumulateWhiteFrameRow(band.Data.Span[(y * band.Stride)..], band.Format.BytesPerPixel(), band.Format.BitsPerChannel() / 8,
                    c, leakage[c], original, profile, sums);
            }
            rgb[2 - c] = Array.ConvertAll(sums, sum => result.UsedBandProfile ? sum / count : (double)sum / count);
        }
        return rgb;
    }

    private static void MeasureWhiteFrame(AlgorithmImageBuffer image, WhiteFrameChromaticAberrationParameters parameters,
        AlgorithmRoi? roi, List<AlgorithmArtifact> artifacts, CancellationToken cancellationToken)
    {
        int width = image.Width, height = image.Height;
        var (search, hasExplicitRoi) = ResolveWhiteFrameSearchRegion(roi, image);
        double axisY = parameters.HorizontalAxis * (height - 1);
        if (axisY < search.Top || axisY > search.Bottom - 1)
            throw new MeasurementException("axis_outside_roi", "搜索区域须包含原图的水平测量线，请调整 ROI 或测量线位置。");
        int centerY = (int)Math.Round(axisY);
        int radius = WhiteFrameRadius(height);
        int firstRow = Math.Max(search.Top, centerY - radius), lastRow = Math.Min(search.Bottom - 1, centerY + radius);
        int step = Math.Max(1, radius / 10);
        double centerX = parameters.OpticalCenterX * (width - 1);
        int possibleRows = 1 + (lastRow - firstRow) / step;
        int bytesPerChannel = image.Format.BitsPerChannel() / 8;
        bool is16Bit = bytesPerChannel == 2;
        int bytesPerPixel = image.Format.BytesPerPixel();
        bool hasAlpha = image.Format.Channels() == 4;
        double fullScale = is16Bit ? ushort.MaxValue : byte.MaxValue;
        int clipThreshold = is16Bit ? RingGhostNearFullScale16 : byte.MaxValue;
        double contrast = parameters.MinimumContrast * fullScale;
        int maxWidth = Math.Max(4, search.Width / 24);
        var bounds = LocateWhiteFrame(image, search, hasExplicitRoi, centerY, radius, contrast, maxWidth, cancellationToken);
        if (bounds == null) throw new MeasurementException("white_frame_lines_missing", "未找到与测量轴相交的白框，请检查画面、ROI 或曝光设置。");
        var (leftAnchor, rightAnchor) = bounds.Value;
        int split = Math.Clamp((leftAnchor + rightAnchor) / 2, 4, width - 4);
        int padLeft = Math.Max(0, search.Left - 2 * maxWidth);
        int padRight = Math.Min(width, search.Right + 2 * maxWidth);
        int minAllowedPeakX = search.Left;
        int maxAllowedPeakX = search.Right - 1;
        var warnings = new List<string>();
        var profiles = new[] { new ushort[width], new ushort[width], new ushort[width] };
        ushort[] original = new ushort[width];
        double[] leakage = [parameters.RedIntoBlue, 0, parameters.BlueIntoRed];
        var lineLocator = new WhiteFrameProfile(width);
        var sums = new[] { new int[width], new int[width], new int[width] };
        var positions = Enumerable.Range(0, 6).Select(_ => new List<double>(possibleRows)).ToArray();
        var sampleRows = new List<int>(possibleRows);
        double[] edges = new double[6];
        int[] clippedRows = new int[6];
        int validAboveAxis = 0, validBelowAxis = 0;
        for (int y = firstRow; y <= lastRow; y += step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = image.Data.Span.Slice(y * image.Stride, width * bytesPerPixel);
            if (hasAlpha)
            {
                for (int offset = 3 * bytesPerChannel; offset < row.Length; offset += bytesPerPixel)
                    if ((is16Bit ? BinaryPrimitives.ReadUInt16LittleEndian(row[offset..]) : row[offset]) != fullScale)
                        throw TransparentInput();
            }
            for (int c = 0; c < 3; c++)
            {
                ushort[] profile = profiles[c];
                AccumulateWhiteFrameRow(row, bytesPerPixel, bytesPerChannel, c, leakage[c], original, profile, sums[c]);
                edges[2 * c] = padLeft + FindWhiteFrameLine(profile.AsSpan(padLeft, split - padLeft), leftAnchor - padLeft,
                    contrast, maxWidth, lineLocator, out int leftPeak, minAllowedPeakX - padLeft, maxAllowedPeakX - padLeft,
                    original: original.AsSpan(padLeft, split - padLeft));
                edges[2 * c + 1] = split + FindWhiteFrameLine(profile.AsSpan(split, padRight - split), rightAnchor - split,
                    contrast, maxWidth, lineLocator, out int rightPeak, minAllowedPeakX - split, maxAllowedPeakX - split,
                    original: original.AsSpan(split, padRight - split));
                if (leftPeak >= clipThreshold) clippedRows[2 * c]++;
                if (rightPeak >= clipThreshold) clippedRows[2 * c + 1]++;
            }

            if (!FrameChannelsAgree(edges, maxWidth)) continue;
            sampleRows.Add(y);
            if (y < axisY) validAboveAxis++;
            if (y > axisY) validBelowAxis++;
            for (int i = 0; i < positions.Length; i++) positions[i].Add(edges[i]);
        }

        int validRows = positions[0].Count;
        bool bandEstimate = validRows < 3 || validAboveAxis == 0 || validBelowAxis == 0;
        if (bandEstimate)
        {
            // Average the same physical rows for all channels. Lower the contrast floor only inside the located frame.
            for (int c = 0; c < 3; c++)
            {
                var profile = profiles[c];
                for (int x = 0; x < width; x++) profile[x] = (ushort)(sums[c][x] / possibleRows);
                edges[2 * c] = padLeft + FindWhiteFrameLine(profile.AsSpan(padLeft, split - padLeft), leftAnchor - padLeft,
                    contrast / 3, maxWidth, lineLocator, out _, minAllowedPeakX - padLeft, maxAllowedPeakX - padLeft, preserveNarrowLines: true);
                edges[2 * c + 1] = split + FindWhiteFrameLine(profile.AsSpan(split, padRight - split), rightAnchor - split,
                    contrast / 3, maxWidth, lineLocator, out _, minAllowedPeakX - split, maxAllowedPeakX - split, preserveNarrowLines: true);
            }
            if (!FrameChannelsAgree(edges, maxWidth))
                throw new MeasurementException("white_frame_lines_missing", "已定位白框，但测量带缺少可辨认的通道线心，请检查遮挡和曝光。");
            warnings.Add($"有效共同行 {validRows}/{possibleRows}，已用整个采样带的平均剖面估计线位。");
        }
        else if (validRows < (possibleRows * 2 + 2) / 3)
            warnings.Add($"有效共同行 {validRows}/{possibleRows}，使用可辨认的行估计线位。");
        string[] edgeNames = ["左 B", "右 B", "左 G", "右 G", "左 R", "右 R"];
        var clipped = Enumerable.Range(0, 6).Where(i => clippedRows[i] > 0).Select(i => $"{edgeNames[i]} {clippedRows[i]}/{possibleRows}").ToArray();
        if (clipped.Length > 0) warnings.Add($"框线达到或接近满量程（{string.Join("，", clipped)} 行），已保留测量值，削顶可能影响线心。");

        // Recover the focal length of the same centered pinhole model used by FOV V2.
        bool widthMatches = parameters.CalibrationImageWidth == 0 || parameters.CalibrationImageWidth == width;
        if (!widthMatches && parameters.FovDist > 0)
            warnings.Add($"标定图像宽度 {parameters.CalibrationImageWidth} px，当前宽度 {width} px，仅输出像素分离。");
        else if (parameters.CalibrationImageWidth == 0 && parameters.FovDist > 0)
            warnings.Add("标定未绑定图像宽度，请确认相机、镜头、裁切与标定时一致。");
        double? focalLength = parameters.FovDist > 0 && widthMatches
            ? parameters.FovDist / (2 * Math.Tan(parameters.CameraDegrees * Math.PI / 360)) : null;
        double? ToAngle(double x) => focalLength is double focal ? Math.Atan((x - centerX) / focal) * 180 / Math.PI : null;
        WhiteFrameChannel Channel(int index)
        {
            double left = bandEstimate ? edges[2 * index] : AtAxis(positions[2 * index]);
            double right = bandEstimate ? edges[2 * index + 1] : AtAxis(positions[2 * index + 1]);
            return new(left, right, ToAngle(left), ToAngle(right));
        }
        double AtAxis(List<double> values)
        {
            double medianY = (sampleRows[(validRows - 1) / 2] + sampleRows[validRows / 2]) / 2.0;
            if (Math.Abs(medianY - axisY) <= step / 2.0) return MedianPosition(values);
            // A partly obscured tilted edge must still be evaluated at the requested axis.
            var slopes = new List<double>();
            for (int i = 0; i < validRows; i++)
                for (int j = i + 1; j < validRows; j++) slopes.Add((values[j] - values[i]) / (sampleRows[j] - sampleRows[i]));
            double slope = MedianPosition(slopes);
            for (int i = 0; i < validRows; i++) values[i] += slope * (axisY - sampleRows[i]);
            return MedianPosition(values);
        }

        var result = new WhiteFrameChromaticAberrationResult(width, height, axisY, firstRow, lastRow, validRows,
            focalLength.HasValue ? parameters.FovDist : 0, focalLength.HasValue ? parameters.CameraDegrees : 0,
            centerX, Channel(2), Channel(1), Channel(0)) { QualityWarnings = warnings.ToArray(), UsedBandProfile = bandEstimate };
        artifacts.Add(new AlgorithmStructuredDataArtifact("white-frame-chromatic-aberration",
            WhiteFrameChromaticAberrationResult.Schema, AlgorithmJson.ToElement(result)));
        Metrics(artifacts, ("R-B 左侧分离", result.LeftSeparationPx, "px"), ("R-B 右侧分离", result.RightSeparationPx, "px"),
            ("有效扫描行", validRows, ""));
        if (result.LeftSeparationDegrees is double leftDegrees && result.RightSeparationDegrees is double rightDegrees)
            Metrics(artifacts, ("R-B 左侧色差", leftDegrees, "°"), ("R-B 右侧色差", rightDegrees, "°"),
                ("R 水平 FOV", result.Red.HorizontalFovDegrees!.Value, "°"), ("G 水平 FOV", result.Green.HorizontalFovDegrees!.Value, "°"),
                ("B 水平 FOV", result.Blue.HorizontalFovDegrees!.Value, "°"), ("R-B 总 FOV 差", result.HorizontalFovDifferenceDegrees!.Value, "°"));
        Table(artifacts, "白框通道位置", ["通道", "左线像素", "右线像素", "左侧角度", "右侧角度", "水平 FOV"],
            [ChannelRow("R", result.Red), ChannelRow("G", result.Green), ChannelRow("B", result.Blue)]);
        if (warnings.Count > 0) Table(artifacts, "测量提示", ["说明"], warnings.Select(w => (IReadOnlyDictionary<string, System.Text.Json.JsonElement>)Row(("说明", w))).ToList());

        var (geometryArtifact, overlayArtifact) = WhiteFrameChromaticAberrationOverlayRenderer.CreateArtifacts(result);
        artifacts.Add(geometryArtifact);
        artifacts.Add(overlayArtifact);
    }

    internal static (OpenCvSharp.Rect Search, bool HasExplicitRoi) ResolveWhiteFrameSearchRegion(AlgorithmRoi? roi, AlgorithmImageBuffer input)
    {
        if (roi == null) return (new OpenCvSharp.Rect(0, 0, input.Width, input.Height), false);
        if (roi is not RectangleAlgorithmRoi rectangle || !rectangle.Validate().IsValid)
            throw new MeasurementException("rectangle_roi_required", "白框色差仅支持有效的矩形搜索区域。");
        AlgorithmPoint start = AlgorithmCoordinates.ToPixel(new(rectangle.X, rectangle.Y), rectangle.CoordinateSpace, input.DpiX, input.DpiY);
        AlgorithmPoint end = AlgorithmCoordinates.ToPixel(new(rectangle.X + rectangle.Width, rectangle.Y + rectangle.Height), rectangle.CoordinateSpace, input.DpiX, input.DpiY);
        if (start.X < 0 || start.Y < 0 || end.X > input.Width || end.Y > input.Height || !double.IsFinite(end.X) || !double.IsFinite(end.Y))
            throw new MeasurementException("roi_out_of_bounds", "搜索区域必须完全位于原图内，不自动裁切。");
        int left = (int)Math.Floor(start.X), top = (int)Math.Floor(start.Y);
        int right = (int)Math.Ceiling(end.X), bottom = (int)Math.Ceiling(end.Y);
        if (right - left < 32 || bottom - top < 32)
            throw new MeasurementException("roi_too_small", "白框搜索区域至少为 32×32 像素。");
        return (new OpenCvSharp.Rect(left, top, right - left, bottom - top), true);
    }

    private readonly record struct HorizontalBorder(int Left, int Right, int LeftY, int RightY);

    // Follow horizontal/curved borders across columns, then track curved (barrel/pincushion) or
    // corner-clipped side walls to the measurement axis so curved VR frames do not lose side anchors.
    private static (int Left, int Right)? LocateWhiteFrame(AlgorithmImageBuffer image, OpenCvSharp.Rect search,
        bool hasExplicitRoi, int axisY, int bandRadius, double contrast, int maxWidth, CancellationToken token)
    {
        int width = image.Width, height = image.Height;
        int padTop = Math.Max(0, search.Top - 2 * maxWidth);
        int padBottom = Math.Min(height, search.Bottom + 2 * maxWidth);
        int padLeft = Math.Max(0, search.Left - 2 * maxWidth);
        int padRight = Math.Min(width, search.Right + 2 * maxWidth);
        int colHeight = padBottom - padTop;
        int relAxisY = Math.Clamp(axisY - padTop, 0, colHeight);
        int count = Math.Min(129, search.Width);
        int[] xs = new int[count], top = new int[count], bottom = new int[count];
        ushort[] column = new ushort[colHeight];
        ushort[] rowBuffer = new ushort[width];
        var crossbarLocator = new WhiteFrameProfile(Math.Max(width, colHeight));
        var data = image.Data.Span;
        int bytes = image.Format.BitsPerChannel() / 8;
        int pixelBytes = image.Format.BytesPerPixel();
        bool hasAlpha = image.Format.Channels() == 4;
        for (int k = 0; k < count; k++)
        {
            token.ThrowIfCancellationRequested();
            int x = xs[k] = search.Left + (int)((long)k * (search.Width - 1) / (count - 1));
            for (int y = padTop; y < padBottom; y++)
            {
                int i = y * image.Stride + x * pixelBytes + bytes;
                if (hasAlpha && (bytes == 1 ? data[i + 2] != byte.MaxValue
                    : BinaryPrimitives.ReadUInt16LittleEndian(data[(i + 4)..]) != ushort.MaxValue)) throw TransparentInput();
                column[y - padTop] = bytes == 1 ? data[i] : BinaryPrimitives.ReadUInt16LittleEndian(data[i..]);
            }
            int upperPeak = CrossbarPeak(column.AsSpan(0, relAxisY), contrast / 3, crossbarLocator);
            int upperY = upperPeak < 0 ? -1 : padTop + upperPeak;
            top[k] = upperY >= search.Top - maxWidth && upperY <= axisY - 2 ? upperY : -1;

            int lowerPeak = CrossbarPeak(column.AsSpan(relAxisY), contrast / 3, crossbarLocator);
            int lowerY = lowerPeak < 0 ? -1 : axisY + lowerPeak;
            bottom[k] = lowerY >= axisY + 2 && lowerY <= search.Bottom - 1 + maxWidth ? lowerY : -1;
        }

        var upper = BorderSpan(top);
        var lowerBorder = BorderSpan(bottom);
        int minAllowedX = search.Left;
        int maxAllowedX = search.Right - 1;
        int minFrameSpan = Math.Max(8, search.Width / (hasExplicitRoi && upper == null && lowerBorder == null ? 4 : 12));

        if (upper == null && lowerBorder == null)
        {
            if (!hasExplicitRoi) return null;
            int roiMidX = search.Left + search.Width / 2;
            int? roiLeft = FindCoherentWallNearAxis(padLeft, Math.Max(padLeft + 5, roiMidX - maxWidth), preferLeftmost: true);
            int? roiRight = FindCoherentWallNearAxis(Math.Min(padRight - 5, roiMidX + maxWidth), padRight, preferLeftmost: false);
            if (roiLeft == null || roiRight == null || roiRight.Value - roiLeft.Value < minFrameSpan) return null;
            return (roiLeft.Value, roiRight.Value);
        }

        var a = upper ?? lowerBorder!.Value;
        var b = lowerBorder ?? a;
        double tLeft = a.LeftY == b.LeftY ? 0 : Math.Clamp((double)(axisY - a.LeftY) / (b.LeftY - a.LeftY), 0, 1);
        double tRight = a.RightY == b.RightY ? 0 : Math.Clamp((double)(axisY - a.RightY) / (b.RightY - a.RightY), 0, 1);
        int linearLeft = (int)Math.Round(a.Left + (b.Left - a.Left) * tLeft);
        int linearRight = (int)Math.Round(a.Right + (b.Right - a.Right) * tRight);
        int midX = Math.Clamp((linearLeft + linearRight) / 2, search.Left + 4, search.Right - 5);

        int? trackedLeft = CombineTracked(
            upper is { } u1 ? TrackSideToAxis(u1.Left, u1.LeftY, padLeft, midX - maxWidth) : null,
            lowerBorder is { } l1 ? TrackSideToAxis(l1.Left, l1.LeftY, padLeft, midX - maxWidth) : null,
            preferSmaller: true);
        int? trackedRight = CombineTracked(
            upper is { } u2 ? TrackSideToAxis(u2.Right, u2.RightY, midX + maxWidth, padRight) : null,
            lowerBorder is { } l2 ? TrackSideToAxis(l2.Right, l2.RightY, midX + maxWidth, padRight) : null,
            preferSmaller: false);

        int outerLeftLimit = Math.Min(midX - maxWidth, Math.Max(linearLeft + maxWidth, search.Left + 2 * maxWidth));
        int outerRightLimit = Math.Max(midX + maxWidth, Math.Min(linearRight - maxWidth, search.Right - 2 * maxWidth));
        int? outerLeft = outerLeftLimit - padLeft >= 5 ? FindCoherentWallNearAxis(padLeft, outerLeftLimit, preferLeftmost: true) : null;
        int? outerRight = padRight - outerRightLimit >= 5 ? FindCoherentWallNearAxis(outerRightLimit, padRight, preferLeftmost: false) : null;

        int resolvedLeft = trackedLeft is int tl
            ? (outerLeft is int ol && ol < tl - maxWidth ? ol : tl)
            : (outerLeft ?? linearLeft);
        int resolvedRight = trackedRight is int tr
            ? (outerRight is int or && or > tr + maxWidth ? or : tr)
            : (outerRight ?? linearRight);

        if (resolvedRight - resolvedLeft < minFrameSpan) return null;
        return (resolvedLeft, resolvedRight);

        static int? CombineTracked(int? first, int? second, bool preferSmaller) => (first, second) switch
        {
            (int f, int s) => Math.Abs(f - s) <= 6 ? (f + s) / 2 : (preferSmaller ? Math.Min(f, s) : Math.Max(f, s)),
            (int f, null) => f,
            (null, int s) => s,
            _ => null
        };

        void ReadGreenRow(int y, int startX, int endX)
        {
            ReadOnlySpan<byte> rows = image.Data.Span;
            int rowStart = y * image.Stride;
            for (int x = startX; x < endX; x++)
            {
                int i = rowStart + x * pixelBytes + bytes;
                rowBuffer[x] = bytes == 1 ? rows[i] : BinaryPrimitives.ReadUInt16LittleEndian(rows[i..]);
            }
        }

        int? TrackSideToAxis(int startX, int startY, int sideStart, int sideEnd)
        {
            if (sideEnd - sideStart < 5) return null;
            int dyTotal = axisY - startY;
            if (Math.Abs(dyTotal) <= 2) return startX;
            int steps = Math.Clamp(Math.Abs(dyTotal) / 2, 8, 48);
            double currentX = Math.Clamp(startX, sideStart, sideEnd - 1);
            int lastY = startY, hits = 0, consecutiveMisses = 0;
            for (int s = 1; s <= steps; s++)
            {
                token.ThrowIfCancellationRequested();
                int y = Math.Clamp(startY + (int)Math.Round((double)dyTotal * s / steps), 0, height - 1);
                int stepDy = Math.Max(1, Math.Abs(y - lastY));
                int stepWindow = Math.Min(Math.Max(maxWidth + 4, stepDy * 2 + 6), Math.Max(2 * maxWidth, search.Width / 7));
                int center = (int)Math.Round(currentX);
                int prepStart = Math.Max(sideStart, center - Math.Max(2 * maxWidth, stepWindow + maxWidth));
                int prepEnd = Math.Min(sideEnd, center + Math.Max(2 * maxWidth, stepWindow + maxWidth) + 1);
                if (prepEnd - prepStart < 5) break;
                ReadGreenRow(y, prepStart, prepEnd);
                var slice = rowBuffer.AsSpan(prepStart, prepEnd - prepStart);
                int morphRadius = Math.Clamp(maxWidth / 2, 6, 64);
                crossbarLocator.Prepare(slice, morphRadius);
                int minLocal = Math.Max(minAllowedX, center - stepWindow) - prepStart;
                int maxLocal = Math.Min(maxAllowedX, center + stepWindow) - prepStart;
                double found = crossbarLocator.Find(slice, contrast / 3, maxWidth, center - prepStart, out _, minLocal, maxLocal);
                if (!double.IsFinite(found))
                {
                    crossbarLocator.Prepare(slice, morphRadius, preserveNarrowLines: true);
                    found = crossbarLocator.Find(slice, contrast / 3, maxWidth, center - prepStart, out _, minLocal, maxLocal);
                }
                if (double.IsFinite(found))
                {
                    currentX = prepStart + found;
                    lastY = y;
                    hits++;
                    consecutiveMisses = 0;
                }
                else if (++consecutiveMisses > Math.Max(3, steps / 4))
                {
                    break;
                }
            }
            return hits * 2 >= steps && Math.Abs(axisY - lastY) <= Math.Max(4, Math.Abs(dyTotal) / 4)
                ? (int)Math.Round(currentX) : null;
        }

        int? FindCoherentWallNearAxis(int zoneStart, int zoneEnd, bool preferLeftmost)
        {
            if (zoneEnd - zoneStart < 5) return null;
            int bandSpan = Math.Max(bandRadius * 2, Math.Max(4, search.Height / 20));
            int yTop = Math.Max(search.Top, axisY - bandSpan);
            int yBottom = Math.Min(search.Bottom - 1, axisY + bandSpan);
            int rowSamples = Math.Min(11, yBottom - yTop + 1);
            if (rowSamples < 3) return null;
            var candidates = new List<double>(rowSamples);
            int morphRadius = Math.Clamp(maxWidth / 2, 6, 64);
            int minLocal = minAllowedX - zoneStart, maxLocal = maxAllowedX - zoneStart;
            for (int r = 0; r < rowSamples; r++)
            {
                token.ThrowIfCancellationRequested();
                int y = rowSamples == 1 ? axisY : yTop + r * (yBottom - yTop) / (rowSamples - 1);
                ReadGreenRow(y, zoneStart, zoneEnd);
                var slice = rowBuffer.AsSpan(zoneStart, zoneEnd - zoneStart);
                crossbarLocator.Prepare(slice, morphRadius);
                double found = crossbarLocator.FindOuterStroke(slice, contrast / 3, maxWidth, preferLeftmost, minLocal, maxLocal);
                if (!double.IsFinite(found))
                {
                    crossbarLocator.Prepare(slice, morphRadius, preserveNarrowLines: true);
                    found = crossbarLocator.FindOuterStroke(slice, contrast / 3, maxWidth, preferLeftmost, minLocal, maxLocal);
                }
                if (double.IsFinite(found)) candidates.Add(zoneStart + found);
            }
            if (candidates.Count * 2 < rowSamples) return null;
            double median = MedianPosition(candidates);
            int inliers = candidates.Count(v => Math.Abs(v - median) <= maxWidth);
            return inliers * 2 >= rowSamples ? (int)Math.Round(median) : null;
        }

        HorizontalBorder? BorderSpan(int[] peaks)
        {
            int bestStart = 0, bestEnd = 0, bestSupport = 0;
            int start = 0, last = -1, support = 0;
            int maxSlopeStep = Math.Max(4, search.Height / 20);
            for (int k = 0; k < count; k++)
            {
                if (peaks[k] < 0) continue;
                if (last < 0 || k - last > Math.Max(3, count / 12) || Math.Abs(peaks[k] - peaks[last]) > maxSlopeStep * (k - last))
                {
                    start = k;
                    support = 0;
                }
                last = k;
                if (++support <= bestSupport) continue;
                (bestStart, bestEnd, bestSupport) = (start, k, support);
            }
            if (bestSupport < 4 || bestSupport * 2 < bestEnd - bestStart + 1 || xs[bestEnd] - xs[bestStart] < Math.Max(8, search.Width / 12)) return null;
            return new(xs[bestStart], xs[bestEnd], peaks[bestStart], peaks[bestEnd]);
        }
    }

    private static int CrossbarPeak(ReadOnlySpan<ushort> samples, double contrast, WhiteFrameProfile locator)
    {
        if (samples.Length < 5) return -1;
        int radius = Math.Clamp(samples.Length / 40, 6, 64);
        int maxWidth = Math.Max(4, samples.Length / 8);
        locator.Prepare(samples, radius);
        double position = locator.Find(samples, contrast, maxWidth, null, out _);
        if (!double.IsFinite(position))
        {
            // One-pixel horizontal chart strokes still have to agree across many columns.
            locator.Prepare(samples, radius, preserveNarrowLines: true);
            position = locator.Find(samples, contrast, maxWidth, null, out _);
        }
        return double.IsFinite(position) ? (int)Math.Round(position) : -1;
    }

    private static double FindWhiteFrameLine(ReadOnlySpan<ushort> side, int anchor, double minimumContrast, int maxWidth,
        WhiteFrameProfile locator, out int peakValue, int minAllowedIndex, int maxAllowedIndex,
        bool preserveNarrowLines = false, ReadOnlySpan<ushort> original = default)
    {
        int start = Math.Max(0, anchor - 2 * maxWidth), end = Math.Min(side.Length, anchor + 2 * maxWidth + 1);
        if (end - start < 5) { peakValue = 0; return double.NaN; }
        var samples = side[start..end];
        locator.Prepare(samples, Math.Clamp(maxWidth / 2, 6, 64), preserveNarrowLines);
        return start + locator.Find(original.IsEmpty ? samples : original[start..end], minimumContrast, maxWidth, anchor - start,
            out peakValue, minAllowedIndex - start, maxAllowedIndex - start, samples);
    }

    private sealed class WhiteFrameProfile(int capacity)
    {
        private readonly int[] filtered = new int[capacity];
        private readonly int[] eroded = new int[capacity];
        private readonly int[] residual = new int[capacity];
        private readonly int[] deque = new int[capacity];
        private int length;
        private bool narrowLines;

        internal void Prepare(ReadOnlySpan<ushort> raw, int radius, bool preserveNarrowLines = false)
        {
            length = raw.Length;
            narrowLines = preserveNarrowLines;
            filtered[0] = raw[0];
            filtered[length - 1] = raw[^1];
            for (int i = 1; i < length - 1; i++)
            {
                int a = raw[i - 1], b = raw[i], c = raw[i + 1];
                filtered[i] = narrowLines ? b : a + b + c - Math.Min(a, Math.Min(b, c)) - Math.Max(a, Math.Max(b, c));
            }

            // The morphological opening removes thin strokes from the background estimate. Broad leakage
            // and the slope on either side of the stroke remain in the background, not the line profile.
            SlideExtrema(filtered, eroded, radius, maximum: false);
            SlideExtrema(eroded, residual, radius, maximum: true);
            for (int i = 0; i < length; i++) residual[i] = filtered[i] - residual[i];
        }

        internal double Find(ReadOnlySpan<ushort> raw, double minimumContrast, int maxWidth, int? anchor, out int peakValue,
            int minAllowedIndex = int.MinValue, int maxAllowedIndex = int.MaxValue, ReadOnlySpan<ushort> lineProfile = default)
        {
            double noiseFloor = 5 * EstimateNoise();
            double requiredContrast = Math.Max(1, Math.Max(minimumContrast, noiseFloor));
            double threshold = requiredContrast / 2;
            double bestScore = 0, position = double.NaN;
            peakValue = 0;
            for (int i = 0; i < length; i++)
            {
                if (residual[i] < threshold) continue;
                int begin = i, peak = i;
                while (i + 1 < length && residual[i + 1] >= threshold)
                {
                    i++;
                    if (residual[i] > residual[peak]) peak = i;
                }
                if (residual[peak] < requiredContrast) continue;
                double half = residual[peak] / 2.0;
                int left = peak, right = peak;
                while (left > begin && residual[left - 1] >= half) left--;
                while (right < i && residual[right + 1] >= half) right++;
                if (left == 0 || right == length - 1 || (left == right && !narrowLines) || right - left + 1 > maxWidth) continue;
                double xl = left - (residual[left] - half) / (residual[left] - residual[left - 1]);
                double xr = right + (residual[right] - half) / (residual[right] - residual[right + 1]);
                double center = (xl + xr) / 2;
                if (!lineProfile.IsEmpty)
                    center = CenterWithFlankBackgrounds(lineProfile, peak, xl, xr, requiredContrast, maxWidth);
                if (center < minAllowedIndex - 0.5 || center > maxAllowedIndex + 0.5) continue;
                // Once the genuine frame is located, a stronger reflection has no advantage beyond the contrast cap.
                double score = Math.Min(1, (xr - xl) / 3) * Math.Min(1, residual[peak] / (3 * requiredContrast));
                if (anchor is int expected) score /= 1 + Math.Abs(center - expected) / Math.Max(2, maxWidth / 3.0);
                if (score <= bestScore) continue;
                bestScore = score;
                position = center;
                peakValue = raw[left];
                for (int j = left + 1; j <= right; j++) peakValue = Math.Max(peakValue, raw[j]);
            }
            return position;

        }

        private double CenterWithFlankBackgrounds(ReadOnlySpan<ushort> profile, int peak, double xl, double xr, double requiredContrast, int maxWidth)
        {
            double width = xr - xl, center = (xl + xr) / 2;
            int reach = Math.Clamp((int)Math.Ceiling(2 * width), 4, maxWidth);
            int lo = Math.Max(0, (int)xl - reach), hi = Math.Min(length - 1, (int)Math.Ceiling(xr) + reach);
            int leftBase = filtered[lo], rightBase = filtered[hi];
            double amplitude = filtered[peak] - Math.Max(leftBase, rightBase);
            if (amplitude < requiredContrast || Math.Abs(leftBase - rightBase) < Math.Max(requiredContrast, 0.15 * amplitude))
                return center;

            // Opposite flanks of a symmetric stroke cancel at its center. Their remaining difference
            // is the background step, abrupt or blurred. Fit its transition width independently of the
            // stroke width so a gradual leak cannot push the result toward the darker flank.
            double firstDistance = Math.Max(1.5, width / 4);
            double lastDistance = Math.Min(reach, Math.Min(xl - lo, hi - xr));
            if (lastDistance < firstDistance + 1) return center;
            double step = width / 12, bestCenter = center, bestBlur = 0, bestError = double.PositiveInfinity;
            double backgroundStep = rightBase - leftBase;
            Fit(profile, xl, step, 12, 0);
            for (double blur = width / 8; blur <= 4 * width; blur *= Math.Sqrt(2))
                Fit(profile, xl, step, 12, blur);
            double coarseCenter = bestCenter, coarseBlur = bestBlur;
            for (int k = -2; k <= 2; k++)
                Fit(profile, Math.Max(xl, coarseCenter - step), step / 6, 12, coarseBlur * (1 + 0.1 * k));
            return bestCenter;

            void Fit(ReadOnlySpan<ushort> samples, double start, double increment, int steps, double blur)
            {
                const int pairs = 12;
                Span<double> distances = stackalloc double[pairs], offsets = stackalloc double[pairs];
                for (int p = 0; p < pairs; p++)
                {
                    double distance = firstDistance + p * (lastDistance - firstDistance) / (pairs - 1);
                    distances[p] = distance;
                    offsets[p] = blur == 0 ? backgroundStep : backgroundStep * Math.Tanh(distance / blur);
                }
                for (int i = 0; i <= steps; i++)
                {
                    double x = start + i * increment;
                    if (x > xr) break;
                    double error = 0;
                    for (int p = 0; p < pairs; p++)
                    {
                        double d = distances[p];
                        double difference = Interpolate(samples, x + d) - Interpolate(samples, x - d) - offsets[p];
                        error += difference * difference;
                    }
                    if (error >= bestError) continue;
                    bestError = error;
                    bestCenter = x;
                    bestBlur = blur;
                }
            }

            static double Interpolate(ReadOnlySpan<ushort> samples, double x)
            {
                int i = Math.Clamp((int)x, 0, samples.Length - 2);
                return samples[i] + (samples[i + 1] - samples[i]) * (x - i);
            }
        }

        internal double FindOuterStroke(ReadOnlySpan<ushort> raw, double minimumContrast, int maxWidth, bool preferLeftmost,
            int minAllowedIndex, int maxAllowedIndex)
        {
            double noiseFloor = 5 * EstimateNoise();
            double requiredContrast = Math.Max(1, Math.Max(minimumContrast, noiseFloor));
            double threshold = requiredContrast / 2;
            double bestPosition = double.NaN;
            for (int i = 0; i < length; i++)
            {
                if (residual[i] < threshold) continue;
                int begin = i, peak = i;
                while (i + 1 < length && residual[i + 1] >= threshold)
                {
                    i++;
                    if (residual[i] > residual[peak]) peak = i;
                }
                if (residual[peak] < requiredContrast) continue;
                double half = residual[peak] / 2.0;
                int left = peak, right = peak;
                while (left > begin && residual[left - 1] >= half) left--;
                while (right < i && residual[right + 1] >= half) right++;
                if (left == 0 || right == length - 1 || (left == right && !narrowLines) || right - left + 1 > maxWidth) continue;
                double xl = left - (residual[left] - half) / (residual[left] - residual[left - 1]);
                double xr = right + (residual[right] - half) / (residual[right] - residual[right + 1]);
                double center = (xl + xr) / 2;
                if (center < minAllowedIndex - 0.5 || center > maxAllowedIndex + 0.5) continue;
                if (!double.IsFinite(bestPosition) || (preferLeftmost ? center < bestPosition : center > bestPosition))
                    bestPosition = center;
            }
            return bestPosition;
        }

        private double EstimateNoise()
        {
            Span<int> differences = stackalloc int[33];
            for (int i = 0; i < differences.Length; i++)
            {
                int x = 1 + i * (length - 2) / (differences.Length - 1);
                differences[i] = Math.Abs(residual[x] - residual[x - 1]);
            }
            differences.Sort();
            return differences[differences.Length / 2];
        }

        private void SlideExtrema(int[] input, int[] output, int radius, bool maximum)
        {
            int head = 0, tail = 0, next = 0;
            for (int x = 0; x < length; x++)
            {
                while (head < tail && deque[head] < x - radius) head++;
                while (next < length && next <= x + radius)
                {
                    while (head < tail && (maximum ? input[deque[tail - 1]] <= input[next] : input[deque[tail - 1]] >= input[next])) tail--;
                    deque[tail++] = next++;
                }
                output[x] = input[deque[head]];
            }
        }
    }

    private static bool FrameChannelsAgree(ReadOnlySpan<double> edges, int maxWidth)
    {
        double leftSpread = Math.Max(edges[0], Math.Max(edges[2], edges[4])) - Math.Min(edges[0], Math.Min(edges[2], edges[4]));
        double rightSpread = Math.Max(edges[1], Math.Max(edges[3], edges[5])) - Math.Min(edges[1], Math.Min(edges[3], edges[5]));
        return leftSpread <= maxWidth && rightSpread <= maxWidth && edges[3] - edges[2] >= 2 * maxWidth;
    }

    private static double MedianPosition(List<double> values)
    {
        values.Sort();
        return (values[(values.Count - 1) / 2] + values[values.Count / 2]) / 2;
    }

    private static Dictionary<string, System.Text.Json.JsonElement> ChannelRow(string label, WhiteFrameChannel result) => Row(
        ("通道", label), ("左线像素", result.LeftPx), ("右线像素", result.RightPx), ("左侧角度", result.LeftDegrees),
        ("右侧角度", result.RightDegrees), ("水平 FOV", result.HorizontalFovDegrees));
}

/// <summary>Replays saved white-frame RGB line positions through the neutral overlay lifecycle.</summary>
public static class WhiteFrameChromaticAberrationOverlayRenderer
{
    private sealed class Session { public IDisposable? Registration; }
    private static readonly ConditionalWeakTable<ImageView, Session> Sessions = new();

    internal static (AlgorithmGeometryArtifact Geometry, AlgorithmOverlayArtifact Overlay) CreateArtifacts(WhiteFrameChromaticAberrationResult result)
    {
        var geometry = new List<AlgorithmGeometry>(6);
        var overlays = new List<AlgorithmOverlayItem>(6);
        foreach (var (label, channel, color) in new[] { ("R", result.Red, "#FF4848"), ("G", result.Green, "#25D96C"), ("B", result.Blue, "#4B88FF") })
        {
            AddLine(geometry, overlays, label + " 左", channel.LeftPx, result.SampleTop, result.SampleBottom, color);
            AddLine(geometry, overlays, label + " 右", channel.RightPx, result.SampleTop, result.SampleBottom, color);
        }
        return (
            new AlgorithmGeometryArtifact("white-frame-scan-lines", AlgorithmCoordinateSpace.Pixel, geometry),
            new AlgorithmOverlayArtifact("white-frame-chromatic-aberration", AlgorithmOverlayLifetime.Transient, overlays));
    }

    public static void Render(ImageView view, WhiteFrameChromaticAberrationResult? measurement)
    {
        ArgumentNullException.ThrowIfNull(view);
        Session session = Sessions.GetOrCreateValue(view);
        session.Registration?.Dispose();
        session.Registration = null;
        if (measurement == null) return;
        if (view.ViewBitmapSource is not BitmapSource bitmap
            || bitmap.PixelWidth != measurement.ImageWidth || bitmap.PixelHeight != measurement.ImageHeight)
            return;
        var (geometry, overlay) = CreateArtifacts(measurement);
        using AlgorithmResult result = new()
        {
            Status = AlgorithmResultStatus.Succeeded,
            Artifacts = [geometry, overlay]
        };
        session.Registration = AlgorithmOverlayRenderer.Apply(view.EditorContext.ProcessingContext, view.EditorContext.DrawEditorContext, result);
    }

    private static void AddLine(List<AlgorithmGeometry> geometry, List<AlgorithmOverlayItem> overlays,
        string label, double x, int top, int bottom, string color)
    {
        geometry.Add(new(label, AlgorithmGeometryKind.Line, [new(x, top), new(x, bottom)]));
        overlays.Add(new(label, new AlgorithmOverlayStyle(Stroke: color, Label: label)));
    }
}
