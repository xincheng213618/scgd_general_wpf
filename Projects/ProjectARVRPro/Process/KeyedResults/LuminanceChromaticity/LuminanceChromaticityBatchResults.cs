using ColorVision.Engine;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using MQTTMessageLib.Algorithm;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process.Uniformity;
using ProjectARVRPro.Recipe;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;

internal static class LuminanceChromaticityBatchResults
{
    private static readonly string[] UniformityFields = [nameof(POIResultDataCIExyuv.Y), nameof(POIResultDataCIExyuv.u), nameof(POIResultDataCIExyuv.v)];
    private static readonly string[] CenterFields =
    [
        nameof(POIResultDataCIExyuv.Y), nameof(POIResultDataCIExyuv.x), nameof(POIResultDataCIExyuv.y),
        nameof(POIResultDataCIExyuv.u), nameof(POIResultDataCIExyuv.v), nameof(POIResultDataCIExyuv.CCT),
    ];

    internal static List<PoiPointResultModel> ReadPoiRecord(IProcessExecutionContext context, AlgResultMasterModel master)
    {
        RequireSuccessfulRecord(master, "亮色度 POI");
        return context.ReadDetails(PoiPointResultDao.Instance, master.Id);
    }

    internal static LuminanceChromaticityUniformityCalculationResult CalculateUniformity(
        IReadOnlyList<PoiResultCIExyuvData> points, bool useCorrectedPoi)
    {
        var source = useCorrectedPoi ? points : points.Select(point => new PoiResultCIExyuvData(point.POIPointResultModel)).ToArray();
        var calculation = LuminanceChromaticityUniformityCalculator.Calculate(source);
        if (!calculation.Success)
            throw new InvalidDataException(calculation.ErrorMessage);

        return calculation;
    }

    private static void RequireSuccessfulRecord(AlgResultMasterModel master, string name)
    {
        if (master.ResultCode is int code && code != 0)
            throw new InvalidDataException($"{name}记录 {master.Id} 执行失败（执行码 {code}）。");
    }

    internal static void RequirePoiValues(PoiPointResultModel point, bool isCenter)
    {
        string label = isCenter ? "中心点" : "点位";
        if (string.IsNullOrWhiteSpace(point.Value))
            throw new InvalidDataException($"{label} [{point.PoiName}] 缺少实测数据。");

        var json = JObject.Parse(point.Value);
        foreach (string field in isCenter ? CenterFields : UniformityFields)
        {
            // X/Y and x/y represent different quantities in the same POI payload.
            StringComparison comparison = field is "Y" or "x" or "y" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (!json.TryGetValue(field, comparison, out var token) || !TryReadFiniteMeasurement(token, out _))
                throw new InvalidDataException($"{label} [{point.PoiName}] 缺少有限的实测字段 {field}。");
        }
    }

    internal static double ReadMeasuredLuminance(PoiResultCIExyuvData point)
    {
        if (!double.IsFinite(point.Y))
            throw new InvalidDataException($"点位 [{point.Name}] 缺少有限的实测亮度 Y。");

        return point.Y;
    }

    internal static double ReadRawLuminance(PoiPointResultModel point)
    {
        string? payload = point.Value;
        if (string.IsNullOrWhiteSpace(payload)
            || !JObject.Parse(payload).TryGetValue(nameof(POIResultDataCIExyuv.Y), StringComparison.Ordinal, out var token)
            || !TryReadFiniteMeasurement(token, out double measured))
            throw new InvalidDataException($"点位 [{point.PoiName}] 缺少有限的实测亮度 Y。");

        return measured;
    }

    internal static ObjectiveTestItem CreateLuminanceItem(string name, double value, RecipeBase recipe)
    {
        double corrected = recipe.Apply(value);
        if (!double.IsFinite(corrected))
            throw new InvalidDataException($"亮度统计项 [{name}] 的配方修正值无效。");

        return new ObjectiveTestItem
        {
            Name = name,
            Value = corrected,
            TestValue = corrected.ToString("F4"),
            Unit = "nit",
            LowLimit = recipe.Min,
            UpLimit = recipe.Max
        };
    }

    internal static (ObjectiveTestItem? Efficiency, ObjectiveTestItem? Uniformity) MeasureWaveguide(
        IProcessExecutionContext ctx, IReadOnlyList<PoiResultCIExyuvData> points,
        ObjectiveTestItem average, ObjectiveTestItem uniformity, RecipeBase efficiencyLimits, RecipeBase uniformityLimits)
    {
        var profile = ctx.ObjectiveTestResult.OpticalCalibration;
        bool requireEfficiency = efficiencyLimits.Min != 0 || efficiencyLimits.Max != 0;
        bool requireUniformity = uniformityLimits.Min != 0 || uniformityLimits.Max != 0;
        if (requireEfficiency && profile?.FluxLumens == null)
            throw new InvalidDataException("已设置波导光效限值，请先配置光机光通量。");
        if (requireUniformity && profile?.Uniformity == null)
            throw new InvalidDataException("已设置波导亮度均匀性限值，请先配置光机均匀性。");
        if (profile == null || profile.FluxLumens == null && profile.Uniformity == null) return default;
        if (profile.GetError() is string error) throw new InvalidDataException(error);

        // A group may also contain non-nine-point screens. Never report those as W30 measurements.
        if (points.Count != 9 || points.Any(p => string.IsNullOrWhiteSpace(p.Name)) ||
            points.Select(p => p.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 9)
        {
            const string message = "波导光效和亮度均匀性需要 9 个不同的有效 POI。";
            if (requireEfficiency || requireUniformity) throw new InvalidDataException(message);
            ctx.Log.Warn($"跳过光机扣除，{message}");
            return default;
        }

        var efficiency = profile.FluxLumens is double flux
            ? Measure("WaveguideEfficiency", average.Value / flux, efficiencyLimits, "nit/lm") : null;
        var waveguideUniformity = profile.Uniformity is double baseline
            ? Measure("WaveguideUniformity", uniformity.Value / baseline, uniformityLimits, uniformity.Unit) : null;
        ctx.Result.Result &= (efficiency?.TestResult ?? true) && (waveguideUniformity?.TestResult ?? true);
        return (efficiency, waveguideUniformity);

        static ObjectiveTestItem Measure(string name, double ratio, RecipeBase limits, string unit)
        {
            double value = limits.Apply(ratio);
            double display = unit == "%" ? value * 100 : value;
            if (!double.IsFinite(display)) throw new InvalidDataException($"光机扣除结果 [{name}] 无效。");
            return new ObjectiveTestItem
            {
                Name = name, Value = value, TestValue = display.ToString("F4"), Unit = unit,
                LowLimit = limits.Min, UpLimit = limits.Max
            };
        }
    }

    private static bool TryReadFiniteMeasurement(JToken token, out double numeric)
    {
        if (token.Type is JTokenType.Integer or JTokenType.Float)
        {
            numeric = token.Value<double>();
            return double.IsFinite(numeric);
        }

        numeric = default;
        return token.Type == JTokenType.String && double.TryParse(token.Value<string>(), NumberStyles.Float | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out numeric) && double.IsFinite(numeric);
    }

    internal static void RequireFiniteCenter(PoiResultCIExyuvData center)
    {
        if (!double.IsFinite(center.Y) || !double.IsFinite(center.x) || !double.IsFinite(center.y)
            || !double.IsFinite(center.u) || !double.IsFinite(center.v) || !double.IsFinite(center.CCT))
            throw new InvalidDataException($"中心点 [{center.Name}] 修正后的测量值无效。");
    }

    internal static void RequireMeasuredCenter(bool hasCenter, string? centerKey)
    {
        if (!hasCenter)
            throw new InvalidDataException($"缺少已配置中心点 [{centerKey}] 的实测数据。");
    }

    internal static void Reject(IProcessExecutionContext context, string message)
    {
        context.Result.Result = false;
        context.Result.Msg = message;
        context.Result.ViewResultJson = string.Empty;
        context.ObjectiveTestResult.TotalResult = false;
    }
}
