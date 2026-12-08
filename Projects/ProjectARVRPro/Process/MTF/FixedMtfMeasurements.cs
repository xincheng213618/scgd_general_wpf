using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Recipe;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Process.MTF;

internal static class FixedMtfMeasurements
{
    internal static MTFDetailViewReslut? Read(IProcessExecutionContext context, string collectionName,
        Func<string, bool> matches, Action<string, JObject, MtfRecipeCorrection> populate)
    {
        MTFDetailViewReslut? lastDetail = null;
        foreach (var master in context.ReadMasterResults().Where(item => item.ImgFileType == ViewResultAlgType.MTF && item.version == "2.0"))
        {
            var details = context.ReadDetails(DeatilCommonDao.Instance, master.Id);
            if (details.Count != 1) continue;

            var detail = details[0];
            string? path = JsonConvert.DeserializeObject<ResultFile>(detail.ResultJson)?.ResultFileName;
            if (path == null || !File.Exists(path)) continue;

            var payload = JObject.Parse(File.ReadAllText(path));
            var collection = payload.GetValue(collectionName, StringComparison.OrdinalIgnoreCase);
            if (collection == null || collection.Type == JTokenType.Null) continue;
            if (collection is not JArray rows)
                throw new InvalidDataException($"MTF 结果 {master.Id} 的 {collectionName} 不是列表。");

            var correction = new MtfRecipeCorrection(master, context.Log);
            bool contributed = false;
            foreach (JToken entry in rows)
            {
                if (entry is not JObject row)
                    throw new InvalidDataException($"MTF 结果 {master.Id} 的 {collectionName} 包含无效测量点。");

                string? name = row.GetValue(nameof(MTFItem.name), StringComparison.OrdinalIgnoreCase)?.Value<string>();
                if (string.IsNullOrWhiteSpace(name) || !matches(name)) continue;
                if (master.ResultCode is int status && status != 0)
                    throw new InvalidDataException($"MTF 结果 {master.Id} 的测量点 [{name}] 执行失败，ResultCode={status}。");

                populate(name, row, correction);
                contributed = true;
            }

            if (contributed)
            {
                lastDetail = new MTFDetailViewReslut
                {
                    DetailCommonModel = detail,
                    ResultFileName = path,
                    MTFResult = payload.ToObject<MTFResult>(),
                };
            }
        }
        return lastDetail;
    }

    internal static double ReadValue(JObject row, string field, string pointName)
    {
        if (TryReadValue(row, field, out double value)) return value;
        throw new InvalidDataException($"MTF 测量点 [{pointName}] 缺少有限的实测字段 {field}。");
    }

    internal static bool TryReadValue(JObject row, string field, out double value)
    {
        var token = row.GetValue(field, StringComparison.OrdinalIgnoreCase);
        if (token?.Type is JTokenType.Float or JTokenType.Integer)
        {
            value = token.Value<double>();
            return double.IsFinite(value);
        }
        value = default;
        return token?.Type == JTokenType.String && double.TryParse(token.Value<string>(), NumberStyles.Float | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    internal static bool Populate(ObjectiveTestItem item, RecipeBase recipe, double measured, MtfRecipeCorrection correction)
    {
        item.Value = correction.Apply(measured, recipe, item.Name);
        item.TestValue = item.Value.ToString();
        item.LowLimit = correction.ToRatio(recipe.Min);
        item.UpLimit = correction.ToRatio(recipe.Max);
        return item.TestResult;
    }

    internal static void RequireComplete(IEnumerable<string> pointNames, HashSet<string> measured)
    {
        string[] missing = pointNames.Where(name => !measured.Contains(name)).ToArray();
        if (missing.Length > 0)
            throw new InvalidDataException($"MTF 缺少测量点：{string.Join("、", missing)}。");
    }

    internal static void MarkFailed(IProcessExecutionContext context, string message)
    {
        context.Result.Result = false;
        context.Result.Msg = message;
        context.Result.ViewResultJson = string.Empty;
        context.ObjectiveTestResult.TotalResult = false;
    }
}
