using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ColorVision.Engine.Templates.Jsons.RingGhost;

/// <summary>Persisted local waveguide measurement; diagnostics stay out of the customer metric model.</summary>
public sealed class LocalRingGhostResult
{
    public const string ResultVersion = "ring-ghost/1.0";
    public const string SchemaId = "colorvision.local-ring-ghost/v1";
    public const int MaximumJsonBytes = 16 * 1024 * 1024;
    internal const string InitialGMR2Key = nameof(InitialGMR2Percent);
    [JsonRequired] public string Schema { get; set; } = SchemaId;
    [JsonRequired] public double GMR1 { get; set; }
    [JsonRequired] public double GMR2 { get; set; }
    [JsonRequired] public int ImageWidth { get; set; }
    [JsonRequired] public int ImageHeight { get; set; }
    [JsonRequired] public int CandidateCount { get; set; }
    [JsonRequired] public RingGhostOrderMapping OrderMapping { get; set; }
    [JsonRequired] public bool SingleCandidateAssignedToFirst { get; set; }
    [JsonRequired] public string MeasurementStatus { get; set; } = "MEASURED";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SignalUnit { get; set; }

    [JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public bool HasCalibratedLuminance => SignalUnit == "luminance";

    [JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public string MeasurementBasis => SignalUnit switch
    {
        "luminance" => "CIE Y 亮度比",
        "code-8bit" or "code-16bit" or "relative-signal" => "设备相对信号比",
        _ => "历史比例（亮度来源未记录）"
    };

    internal Dictionary<string, double> GetOutputRatios()
    {
        var ratios = new Dictionary<string, double> { [HasCalibratedLuminance ? "GMR1" : "ReferenceRatio1Percent"] = GMR1 };
        if (UnresolvedInnerRing == null)
            ratios[HasCalibratedLuminance ? "GMR2" : "ReferenceRatio2Percent"] = GMR2;
        if (InitialGMR2Percent is double initial)
            ratios[InitialGMR2Key] = initial;
        return ratios;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? InitialGMR2Percent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AlgorithmGeometry? UnresolvedInnerRing { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrimarySaturationWarning { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InnerRingEstimated { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OuterRingEstimated { get; set; }
    public string DiagnosticJson { get; set; } = "";
    [JsonRequired] public AlgorithmGeometry[] Regions { get; set; } = [];

    internal string? ResultWarning
    {
        get
        {
            if (UnresolvedInnerRing != null)
            {
                string review = InitialGMR2Percent is double initial ? $"二阶初测 {initial:0.##}%。"
                    : DisplayMetrologyProvider.UnresolvedInnerRingWarning;
                return PrimarySaturationWarning == null ? review : PrimarySaturationWarning + " " + review;
            }
            if (!InnerRingEstimated && !OuterRingEstimated) return PrimarySaturationWarning;
            string estimate = OuterRingEstimated ? "外侧弱环经偏心跟踪后估计，相关亮度比请结合环带复核。"
                : "内侧弱环经背景分离后估计，相关亮度比请结合环带复核。";
            return PrimarySaturationWarning == null ? estimate : PrimarySaturationWarning + " " + estimate;
        }
    }

    internal static LocalRingGhostResult FromAlgorithm(AlgorithmResult result, int width, int height, RingGhostOrderMapping mapping)
    {
        if (result.AlgorithmId != DisplayMetrologyIds.RingGhost || result.Status != AlgorithmResultStatus.Succeeded)
            throw new InvalidDataException("圆环鬼影算法未成功完成，不能生成零值结果。");
        if (mapping == RingGhostOrderMapping.Unconfirmed || !Enum.IsDefined(mapping))
            throw new InvalidDataException("必须配置鬼影阶次对应规则。");
        var context = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")?.Data;
        string? primarySaturationWarning = context is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("primarySaturationWarning", out var warning) && warning.ValueKind == JsonValueKind.String
            ? warning.GetString() : null;
        var rows = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")?.Rows
            ?? throw new InvalidDataException("圆环鬼影结果缺少候选记录。");
        if (rows.Count > 2) throw new InvalidDataException("存在两个以上鬼影候选，阶次不明确。");
        double Ratio(int index) => rows[index]["平均信号比_%"].GetDouble();
        int firstOrderIndex = rows.Count == 2 ? RingGhostMeasurementParameters.FirstOrderIndex(mapping, Ratio(0), Ratio(1)) : 0;
        var innerContour = result.GetArtifact<AlgorithmGeometryArtifact>(DisplayMetrologyProvider.UnresolvedInnerRingArtifact)
            ?.Geometries.Single();
        // This Flow profile is for the customer's first-order-always-present waveguide test.
        // A sole detected ring is first order; a normally undetected second order is reported as zero.
        var measurement = new LocalRingGhostResult
        {
            GMR1 = rows.Count == 0 ? 0 : Ratio(firstOrderIndex),
            GMR2 = rows.Count < 2 ? 0 : Ratio(1 - firstOrderIndex),
            ImageWidth = width, ImageHeight = height, CandidateCount = rows.Count, OrderMapping = mapping,
            SingleCandidateAssignedToFirst = rows.Count == 1,
            MeasurementStatus = rows.Count == 0 ? "NOT_DETECTED" : rows.Count == 2 ? "MEASURED"
                : innerContour != null ? "SECOND_DETECTED" : "SECOND_NOT_DETECTED",
            UnresolvedInnerRing = innerContour,
            InitialGMR2Percent = context is { ValueKind: JsonValueKind.Object } initial
                && initial.TryGetProperty(DisplayMetrologyProvider.InitialGmr2PercentProperty, out var initialRatio)
                && initialRatio.ValueKind == JsonValueKind.Number ? initialRatio.GetDouble() : null,
            PrimarySaturationWarning = primarySaturationWarning,
            SignalUnit = context is { ValueKind: JsonValueKind.Object } signal
                && signal.TryGetProperty("signalUnit", out var unit) && unit.ValueKind == JsonValueKind.String
                ? unit.GetString() : null,
            InnerRingEstimated = context is { ValueKind: JsonValueKind.Object } metrics
                && metrics.TryGetProperty("innerRingEstimated", out var estimated) && estimated.ValueKind == JsonValueKind.True,
            OuterRingEstimated = context is { ValueKind: JsonValueKind.Object } outerMetrics
                && outerMetrics.TryGetProperty("outerRingEstimated", out var outerEstimated) && outerEstimated.ValueKind == JsonValueKind.True,
            DiagnosticJson = JsonSerializer.Serialize(new
            {
                algorithmId = result.AlgorithmId.Value, algorithmVersion = result.AlgorithmVersion.ToString(),
                context,
                candidates = rows, policy = "first-order-always-present; normal non-detection reported as zero"
            }),
            Regions = result.GetArtifact<AlgorithmGeometryArtifact>("display-regions")?.Geometries.ToArray()
                ?? throw new InvalidDataException("圆环鬼影结果缺少测量区域。")
        };
        measurement.Validate();
        return measurement;
    }

    public void Validate()
    {
        if (Schema != SchemaId || !double.IsFinite(GMR1) || !double.IsFinite(GMR2) || GMR1 < 0 || GMR2 < 0
            || ImageWidth <= 0 || ImageHeight <= 0
            || CandidateCount is < 0 or > 2 || OrderMapping == RingGhostOrderMapping.Unconfirmed || !Enum.IsDefined(OrderMapping))
            throw new InvalidDataException("圆环鬼影结果格式、阶次或数值无效。");
        string expectedStatus = CandidateCount == 0 ? "NOT_DETECTED" : CandidateCount == 2 ? "MEASURED"
            : UnresolvedInnerRing != null ? "SECOND_DETECTED" : "SECOND_NOT_DETECTED";
        bool legacyContourStatus = CandidateCount == 1 && UnresolvedInnerRing != null && MeasurementStatus == "SECOND_NOT_DETECTED";
        if ((MeasurementStatus != expectedStatus && !legacyContourStatus) || SingleCandidateAssignedToFirst != (CandidateCount == 1)
            || CandidateCount < 2 && GMR2 != 0 || CandidateCount == 0 && GMR1 != 0)
            throw new InvalidDataException("圆环鬼影未检出状态与输出值不一致。");
        if (InitialGMR2Percent is double initial && (!double.IsFinite(initial) || initial <= 0
            || !HasCalibratedLuminance || UnresolvedInnerRing == null || CandidateCount != 1))
            throw new InvalidDataException("二阶初测缺少有效的亮度或内环轮廓。");
        if (Regions == null || Regions.Length != 2 + CandidateCount * 2 || Regions.Any(InvalidRegion)
            || UnresolvedInnerRing != null && (CandidateCount != 1 || InvalidRegion(UnresolvedInnerRing)))
            throw new InvalidDataException("圆环鬼影测量区域缺失或越出原图。");
    }

    private bool InvalidRegion(AlgorithmGeometry g) => g == null
        || g.Kind is not AlgorithmGeometryKind.Polyline and not AlgorithmGeometryKind.Polygon
        || g.Points == null || g.Points.Count < 3 || g.Points.Count > 4096 || g.Points.Any(p =>
            !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X < 0 || p.Y < 0 || p.X >= ImageWidth || p.Y >= ImageHeight);

    public static LocalRingGhostResult Read(string path)
    {
        using FileStream stream = File.OpenRead(path);
        if (stream.Length > MaximumJsonBytes) throw new InvalidDataException("圆环鬼影结果文件超过 16 MiB。");
        var result = JsonSerializer.Deserialize<LocalRingGhostResult>(stream)
            ?? throw new InvalidDataException("圆环鬼影结果为空。");
        result.Validate();
        return result;
    }
}
