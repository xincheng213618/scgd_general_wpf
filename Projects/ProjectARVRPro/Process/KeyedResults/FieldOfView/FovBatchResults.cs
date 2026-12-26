using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services.Results.LightArea;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.FOV2;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Recipe;
using ProjectARVRPro.Process.W51;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Process.KeyedResults.FieldOfView;

internal readonly record struct FovAngles(double Horizontal, double Vertical, double Diagonal);

internal static class FovBatchResults
{
    internal static (List<FovAngles> Angles, List<AlgResultLightAreaModel> Corners) Load(IProcessExecutionContext ctx, IEnumerable<AlgResultMasterModel> masters)
    {
        int batchId = ctx.Batch.Id;
        List<FovAngles> angles = [];
        List<AlgResultLightAreaModel> corners = [];
        foreach (var master in masters)
        {
            if (master.ImgFileType == ViewResultAlgType.FindLightArea)
                corners = ctx.ReadDetails(AlgResultLightAreaDao.Instance, master.Id);
            else if (master.ImgFileType == ViewResultAlgType.FOV)
                angles.Add(ReadRecord(ctx, master));
        }

        if (angles.Count == 0)
            throw new InvalidDataException($"批次 {batchId} 缺少水平、垂直和对角视场角测量结果。");
        return (angles, corners);
    }

    internal static FovAngles ReadRecord(IProcessExecutionContext ctx, AlgResultMasterModel master)
    {
        if (master.ResultCode is int resultCode && resultCode != 0)
            throw new InvalidDataException($"视场角记录 {master.Id} 的算法执行失败（执行码 {resultCode}）。");

        var details = ctx.ReadDetails(DeatilCommonDao.Instance, master.Id);
        if (details.Count != 1)
            throw new InvalidDataException($"视场角记录 {master.Id} 需要一条结果明细，实际 {details.Count} 条。");

        return ReadAngles(details[0]);
    }

    private static FovAngles ReadAngles(DetailCommonModel detail)
    {
        string? path = JsonConvert.DeserializeObject<ResultFile>(detail.ResultJson)?.ResultFileName;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException($"视场角明细 {detail.Id} 缺少结果文件路径。");

        var document = JObject.Parse(File.ReadAllText(path));
        if (!document.TryGetValue(nameof(ResDFov.result), StringComparison.OrdinalIgnoreCase, out var payload) || payload is not JObject result)
            throw new InvalidDataException($"视场角明细 {detail.Id} 缺少 result 对象。");

        return new FovAngles(
            ReadAngle(result, nameof(CameraFOV.ClolorVisionH_Fov)),
            ReadAngle(result, nameof(CameraFOV.ClolorVisionV_Fov)),
            ReadAngle(result, nameof(CameraFOV.D_Fov)));
    }

    private static double ReadAngle(JObject result, string field)
    {
        if (result.TryGetValue(field, StringComparison.OrdinalIgnoreCase, out var token))
        {
            if (token.Type is JTokenType.Float or JTokenType.Integer && token.Value<double>() is double numeric && double.IsFinite(numeric))
                return numeric;
            if (token.Type == JTokenType.String && double.TryParse(token.Value<string>(), NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out double text) && double.IsFinite(text))
                return text;
        }
        throw new InvalidDataException($"视场角缺少有限的实测字段 {field}。");
    }

    internal static bool ApplyRecipe(ObjectiveTestItem item, double measured, RecipeBase recipe)
    {
        double value = recipe.Apply(measured);
        if (!double.IsFinite(value))
            throw new InvalidDataException($"视场角 {item.Name} 修正后的数值无效。");

        item.Value = value;
        item.TestValue = value.ToString("F4");
        item.LowLimit = recipe.Min;
        item.UpLimit = recipe.Max;
        return item.TestResult;
    }

    // A measured zero still has formatted text, even when both limits are zero.
    internal static ObjectiveTestItem? KeepMeasuredAngle(ObjectiveTestItem? angle) =>
        angle is { Value: 0, LowLimit: 0, UpLimit: 0 } && string.IsNullOrWhiteSpace(angle.TestValue) ? null : angle;

    internal static void Reject(IProcessExecutionContext context, string outputKey, string message, bool isWhite51 = false)
    {
        context.Result.Result = false;
        context.Result.Msg = message;
        context.Result.ViewResultJson = string.Empty;
        var objective = context.ObjectiveTestResult;
        objective.TotalResult = false;
        // Older W51 results have only the standalone field, without a dictionary entry.
        bool refreshLegacy = isWhite51 && KeyedTestResultDictionary.IsKey(outputKey, W51ProcessConfig.DefaultKey);
        if (objective.FieldOfViewTestResults is { } results)
        {
            foreach (string key in results.Keys.Where(key => KeyedTestResultDictionary.IsKey(key, outputKey)).ToArray())
            {
                refreshLegacy |= FieldOfViewCompatibility.IsProjectionOf(objective.W51TestResult, results[key]);
                results.Remove(key);
            }
        }
        if (refreshLegacy)
            objective.W51TestResult = FieldOfViewCompatibility.FindKeyedWhite(objective) is { } remaining
                ? FieldOfViewCompatibility.ToW51TestResult(remaining) : null!;
    }
}
