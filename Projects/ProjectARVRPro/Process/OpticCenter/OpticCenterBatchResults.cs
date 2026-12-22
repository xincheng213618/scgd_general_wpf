using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.BinocularFusion;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Recipe;
using System.Globalization;
using System.IO;
using System.Windows;

namespace ProjectARVRPro.Process.OpticCenter;

internal static class OpticCenterBatchResults
{
    private readonly record struct Angles(double XTilt, double YTilt, double Rotation);

    internal static bool Apply(IProcessExecutionContext context, IEnumerable<AlgResultMasterModel> masters,
        OpticCenterTestResult result, OpticCenterRecipeConfig recipe, string format, string? unit, out Point? center)
    {
        center = null;
        bool hasMeasurement = false;
        bool passed = true;
        foreach (var master in masters)
        {
            bool isFusion = master.ImgFileType == ViewResultAlgType.ARVR_BinocularFusion;
            if (!isFusion && !IsRelevantCross(master))
                continue;

            if (master.ResultCode is int code && code != 0)
                throw new InvalidDataException($"光学中心记录 {master.Id}（{master.TName ?? master.ImgFileType.ToString()}）的算法执行失败（执行码 {code}）。");

            Point? position = null;
            Angles angles = isFusion ? ReadFusion(context, master.Id) : ReadCross(context, master.Id, out position);
            hasMeasurement = true;
            if (!isFusion && master.TName == "ImageCenter")
            {
                result.ImageCenterXTilt = Build(nameof(result.ImageCenterXTilt), angles.XTilt, recipe.ImageCenterXTilt, format, unit);
                result.ImageCenterYTilt = Build(nameof(result.ImageCenterYTilt), angles.YTilt, recipe.ImageCenterYTilt, format, unit);
                result.ImageCenterRotation = Build(nameof(result.ImageCenterRotation), angles.Rotation, recipe.ImageCenterRotation, format, unit);
                passed &= result.ImageCenterXTilt.TestResult && result.ImageCenterYTilt.TestResult && result.ImageCenterRotation.TestResult;
            }
            else
            {
                result.OptCenterXTilt = Build(nameof(result.OptCenterXTilt), angles.XTilt, recipe.OptCenterXTilt, format, unit);
                result.OptCenterYTilt = Build(nameof(result.OptCenterYTilt), angles.YTilt, recipe.OptCenterYTilt, format, unit);
                result.OptCenterRotation = Build(nameof(result.OptCenterRotation), angles.Rotation, recipe.OptCenterRotation, format, unit);
                passed &= result.OptCenterXTilt.TestResult && result.OptCenterYTilt.TestResult && result.OptCenterRotation.TestResult;
                // Fusion has angles only. It must not replace a measured optical cross position.
                if (isFusion) continue;
                center = position;
                result.OptCenterX = Coordinate(nameof(result.OptCenterX), position?.X, recipe.OptCenterX);
                result.OptCenterY = Coordinate(nameof(result.OptCenterY), position?.Y, recipe.OptCenterY);
                passed &= result.OptCenterX?.TestResult != false && result.OptCenterY?.TestResult != false;
            }
        }

        if (!hasMeasurement)
            throw new InvalidDataException($"批次 {context.Batch.Id} 缺少光学中心或图像中心的三轴实测结果。");
        if (!center.HasValue && (HasLimit(recipe.OptCenterX) || HasLimit(recipe.OptCenterY)))
            throw new InvalidDataException("已启用十字中心坐标卡控，FindCross 缺少有效的全图中心坐标 center.x / center.y。");
        return passed;
    }

    private static bool HasLimit(RecipeBase recipe) => recipe.Min != 0 || recipe.Max != 0;

    private static ObjectiveTestItem? Coordinate(string name, double? measured, RecipeBase recipe)
    {
        if (!double.IsFinite(recipe.Min) || !double.IsFinite(recipe.Max)
            || (recipe.Min != 0 && recipe.Max != 0 && recipe.Min > recipe.Max))
            throw new InvalidDataException($"十字中心 {name} 的配方限值无效。");
        return measured.HasValue ? Build(name, measured.Value, recipe, "0.####", "px") : null;
    }

    internal static IEnumerable<ObjectiveTestItem> GetItems(OpticCenterTestResult result)
    {
        ObjectiveTestItem?[] items = [result.OptCenterXTilt, result.OptCenterYTilt, result.OptCenterRotation,
            result.ImageCenterXTilt, result.ImageCenterYTilt, result.ImageCenterRotation, result.OptCenterX, result.OptCenterY];
        return items.OfType<ObjectiveTestItem>();
    }

    internal static bool IsRelevantCross(AlgResultMasterModel master) =>
        master.ImgFileType == ViewResultAlgType.FindCross && master.version != "2.0"
        && (master.TName is "optCenter" or "ImageCenter"
            // The local FindCross producer uses a different TName on failed records.
            || (master.version == "1.0" && master.TName == "LocalFindCross" && master.ResultCode.GetValueOrDefault() != 0));

    private static Angles ReadFusion(IProcessExecutionContext context, int masterId)
    {
        var details = context.ReadDetails(BinocularFusionDao.Instance, masterId);
        if (details.Count == 0)
            throw new InvalidDataException($"双目融合记录 {masterId} 缺少结果明细。");

        var measurement = details[0];
        if (!float.IsFinite(measurement.XDegree) || !float.IsFinite(measurement.YDegree) || !float.IsFinite(measurement.ZDegree))
            throw new InvalidDataException($"双目融合记录 {masterId} 缺少有限的三轴实测值。");
        return new Angles(measurement.XDegree, measurement.YDegree, measurement.ZDegree);
    }

    private static Angles ReadCross(IProcessExecutionContext context, int masterId, out Point? center)
    {
        var details = context.ReadDetails(DeatilCommonDao.Instance, masterId);
        if (details.Count != 1)
            throw new InvalidDataException($"十字定位记录 {masterId} 需要一条结果明细，实际 {details.Count} 条。");

        string? path = JsonConvert.DeserializeObject<ResultFile>(details[0].ResultJson)?.ResultFileName;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException($"十字定位记录 {masterId} 缺少结果文件路径。");

        var json = JObject.Parse(File.ReadAllText(path));
        if (!json.TryGetValue("result", StringComparison.OrdinalIgnoreCase, out var payload)
            || payload is not JArray { Count: > 0 } items || items[0] is not JObject first)
            throw new InvalidDataException($"十字定位记录 {masterId} 缺少首条结果项。");
        if (!first.TryGetValue("tilt", StringComparison.OrdinalIgnoreCase, out var tiltPayload) || tiltPayload is not JObject tilt)
            throw new InvalidDataException($"十字定位记录 {masterId} 缺少倾角实测对象 tilt。");

        center = null;
        if (first.GetValue("center", StringComparison.OrdinalIgnoreCase) is JObject position
            && TryReadNumber(position, "x", out double x) && TryReadNumber(position, "y", out double y))
            center = new Point(x, y);

        return new Angles(ReadAngle(tilt, "tilt_x", masterId), ReadAngle(tilt, "tilt_y", masterId), ReadAngle(first, "rotationAngle", masterId));
    }

    private static double ReadAngle(JObject item, string field, int masterId)
    {
        if (TryReadNumber(item, field, out double value))
            return value;
        throw new InvalidDataException($"十字定位记录 {masterId} 缺少有限的实测字段 {field}。");
    }

    private static bool TryReadNumber(JObject item, string field, out double value)
    {
        value = 0;
        var token = item.GetValue(field, StringComparison.OrdinalIgnoreCase);
        if (token?.Type is JTokenType.Float or JTokenType.Integer)
            value = token.Value<double>();
        else if (token?.Type != JTokenType.String || !double.TryParse(token.Value<string>(), NumberStyles.Float | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out value))
            return false;
        return double.IsFinite(value);
    }

    private static ObjectiveTestItem Build(string name, double measured, RecipeBase recipe, string format, string? unit)
    {
        double value = recipe.Apply(measured);
        if (!double.IsFinite(value))
            throw new InvalidDataException($"光学中心 {name} 修正后的数值无效。");

        return new ObjectiveTestItem
        {
            Name = name,
            LowLimit = recipe.Min,
            UpLimit = recipe.Max,
            Value = value,
            TestValue = value.ToString(format),
            Unit = unit!,
        };
    }

    internal static void Reject(IProcessExecutionContext context, string message)
    {
        context.Result.Result = false;
        context.Result.Msg = message;
        context.Result.ViewResultJson = string.Empty;
        context.ObjectiveTestResult.TotalResult = false;
    }
}
