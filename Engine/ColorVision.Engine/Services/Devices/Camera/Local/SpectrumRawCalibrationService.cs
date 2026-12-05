using ColorVision.Engine.Services.POI;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.POIGenCali;
using CVCommCore.CVAlgorithm;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal sealed record SpectrumColorCorrection
{
    public required double[] OriginalCoefficients { get; init; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public double[]? ReferenceXyz { get; init; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public double[]? SpectrumXyz { get; init; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public double? ReferenceLuminance { get; init; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public double? SpectrumLuminance { get; init; }
    public required double[] Factors { get; init; }
    public string PointName { get; init; } = string.Empty;
    public GenCalibrationType Mode { get; init; }
    public int PoiMasterId { get; init; }
    public int SpectrumMasterId { get; init; }
    public DateTime CorrectedUtc { get; init; }
}

/// <summary>Composes a luminance or XYZ correction with the executed RAW transform.</summary>
internal static class SpectrumRawCalibrationService
{
    internal static LocalPoiPointResult SelectPoint(LocalPoiResultSet poi, string name)
    {
        LocalPoiPointResult[] matches = string.IsNullOrWhiteSpace(name)
            ? poi.Points.ToArray()
            : poi.Points.Where(point => string.Equals(point.Name, name, StringComparison.Ordinal)).ToArray();
        return matches.Length == 1 ? matches[0]
            : throw new InvalidOperationException("请指定一个与光谱仪测量区域对应的唯一 POI 点名称；仅有一个点时可留空。");
    }

    internal static ColorCalibrationSnapshot Calculate(LocalFlowFrame frame, LocalPoiPointResult point,
        double? x, double? y, double luminance, GenCalibrationType mode, int poiMasterId, int spectrumMasterId)
    {
        ColorCalibrationSnapshot current = frame.ColorCalibration
            ?? throw new InvalidOperationException("输入 RAW 缺少基础亮度或颜色校正参数，请检查本地相机的标定模板。");
        current.Validate();
        bool isMono = current.Channels == 1;
        if (!frame.HasRaw || (!isMono && frame.HasCie) || !current.CanReplay || !frame.IsRawFlipApplied
            || current.Channels != frame.Metadata.Channels
            || current.Width != frame.Metadata.Width || current.Height != frame.Metadata.Height || current.RawBpp != frame.Metadata.SourceBpp)
            throw new InvalidOperationException("光谱参考校正需要已完成基础校正和镜像的可回放 RAW。三通道请使用按需色度路径。");
        if (!IsPositiveFinite(luminance))
            throw new InvalidOperationException("光谱仪亮度必须是有限正数。");
        double chromaX = x.GetValueOrDefault();
        double chromaY = y.GetValueOrDefault();
        if (!isMono && (!IsPositiveFinite(chromaX) || !IsPositiveFinite(chromaY) || chromaX + chromaY >= 1))
            throw new InvalidOperationException("三通道光谱参考校正需要有效的光谱仪 x、y 色度值。");
        if (isMono)
        {
            mode = mode switch
            {
                GenCalibrationType.BrightnessAndChroma or GenCalibrationType.BrightnessOnly => GenCalibrationType.BrightnessOnly,
                GenCalibrationType.ChromaOnly => throw new InvalidOperationException("单通道相机只能修正亮度，请选择“只修亮度”或“亮色度均修正”。"),
                _ => throw new InvalidOperationException("请选择单通道的亮度修正方式。")
            };
        }

        ColorCalibrationSnapshot baseline = current with
        {
            Coefficients = (double[])(current.SpectrumCorrection?.OriginalCoefficients ?? current.Coefficients).Clone(),
            SpectrumCorrection = null
        };
        baseline.Validate();
        PoiMeasurementShape shape = point.PointType switch
        {
            POIPointTypes.SolidPoint => PoiMeasurementShape.Point,
            POIPointTypes.Circle => PoiMeasurementShape.Circle,
            POIPointTypes.Rect => PoiMeasurementShape.Rect,
            _ => throw new InvalidOperationException("参考 POI 的形状不支持本地 RAW 测量。")
        };
        using LocalFlowFrameLease lease = frame.Acquire();
        // Re-measure the original transform so retries and a second correction never reuse already scaled POI values.
        PoiMeasurementResult measured = PoiMeasurementService.CalculateCalibratedRaw(lease.RawPointer, lease.RawLength, baseline,
            [new PoiMeasurementPoint(point.X, point.Y, point.Width, point.Height, shape)])[0];
        double[]? reference = null;
        double[]? target = null;
        double[] factors;
        if (isMono)
        {
            if (!IsPositiveFinite(measured.Y))
                throw new InvalidOperationException("参考 POI 亮度必须是有限正数，请检查光路、曝光和参考区域。");
            factors = [luminance / measured.Y];
        }
        else
        {
            reference = [measured.X, measured.Y, measured.Z];
            target = [chromaX * luminance / chromaY, luminance, (1 - chromaX - chromaY) * luminance / chromaY];
            factors = GetFactors(reference, target, mode);
        }
        double[] coefficients = Compose(baseline, factors);
        return baseline with
        {
            Coefficients = coefficients,
            SpectrumCorrection = new SpectrumColorCorrection
            {
                OriginalCoefficients = baseline.Coefficients, ReferenceXyz = reference, SpectrumXyz = target,
                ReferenceLuminance = isMono ? measured.Y : null, SpectrumLuminance = isMono ? luminance : null,
                Factors = factors, PointName = point.Name, Mode = mode,
                PoiMasterId = poiMasterId, SpectrumMasterId = spectrumMasterId, CorrectedUtc = DateTime.UtcNow
            }
        };
    }

    private static bool IsPositiveFinite(double value) => double.IsFinite(value) && value > 0;

    internal static double[] GetFactors(double[] reference, double[] target, GenCalibrationType mode)
    {
        if (reference.Length != 3 || target.Length != 3
            || !reference.All(IsPositiveFinite) || !target.All(IsPositiveFinite))
            throw new InvalidOperationException("参考 POI 或光谱 XYZ 为零、负值或无效值，请检查光路、曝光和参考区域。");
        double m = target[0] / reference[0], n = target[1] / reference[1], p = target[2] / reference[2];
        double[] factors = mode switch
        {
            GenCalibrationType.BrightnessAndChroma => [m, n, p],
            GenCalibrationType.BrightnessOnly => [n, n, n],
            GenCalibrationType.ChromaOnly => [m / n, 1, p / n],
            _ => throw new InvalidOperationException("请选择亮度、色度或亮色度均修正。")
        };
        if (!factors.All(IsPositiveFinite))
            throw new InvalidOperationException("光谱修正倍率无效。");
        return factors;
    }

    internal static double[] Compose(ColorCalibrationSnapshot baseline, double[] factors)
    {
        baseline.Validate();
        if (factors.Length != baseline.Channels || !factors.All(IsPositiveFinite))
            throw new InvalidOperationException("光谱修正倍率无效或与 RAW 通道数不匹配。");
        double[] matrix = (double[])baseline.Coefficients.Clone();
        if (baseline.TransformKind == 2)
        {
            matrix[0] *= factors[0];
        }
        else if (baseline.TransformKind == 0)
        {
            // XYZ = M * RGB: scale output rows, not the RGB input columns. Exposure/gain are already folded into M.
            for (int i = 0; i < matrix.Length; i++) matrix[i] *= factors[i / 3];
        }
        else
        {
            // One-color layout: X = aR + dB, Y = bG, Z = cB.
            matrix[0] *= factors[0]; matrix[3] *= factors[0];
            matrix[1] *= factors[1]; matrix[2] *= factors[2];
        }
        if (matrix.Any(value => !double.IsFinite(value))) throw new InvalidOperationException("修正后的矩阵超出有效范围。");
        return matrix;
    }

    internal static int Save(LocalFlowFrame frame, ColorCalibrationSnapshot corrected, Func<int> persistResult)
    {
        ColorCalibrationSnapshot input = frame.ColorCalibration ?? throw new InvalidOperationException("RAW 缺少色度矩阵。");
        string path = frame.CvRawFilePath;
        if (string.IsNullOrWhiteSpace(path) || !string.Equals(Path.GetExtension(path), ".cvraw", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("本地相机没有提供 CVRAW 保存路径。");
        // Memory-only camera captures become durable here; existing RAW pixels are never re-written.
        if (!File.Exists(path)) LocalFrameFileService.SaveCapture(frame, path);
        ColorCalibrationSnapshot previous = corrected.UpdateRawFile(path, canReplay: true) ?? input;
        int masterId;
        try
        {
            masterId = persistResult();
            if (masterId <= 0) throw new InvalidOperationException("保存光谱参考校正图像记录失败。");
        }
        catch (Exception saveError)
        {
            try { previous.UpdateRawFile(path, previous.CanReplay); }
            catch (Exception rollbackError) { throw new AggregateException("图像记录保存失败，且 RAW 色度参数恢复失败。", saveError, rollbackError); }
            throw;
        }
        frame.ColorCalibration = corrected;
        frame.CalibrationProvenance = corrected.ToSummary();
        frame.MasterId = masterId;
        return masterId;
    }
}
