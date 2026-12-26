using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process.KeyedResults;
using System.IO;

namespace ProjectARVRPro.Process.MTF;

internal static class MtfMeasurementSource
{
    internal static (AlgResultMasterModel Master, JObject Payload) ReadSource(IProcessExecutionContext ctx, string resultName,
        Func<string, bool> matches, string collection, string chart)
    {
        var masters = ctx.ReadMasterResults().Where(master => master.ImgFileType == ViewResultAlgType.MTF && master.version == "2.0").ToList();
        if (resultName.Length > 0)
        {
            var matching = masters.Where(master => KeyedTestResultDictionary.IsKey(master.TName, resultName)).ToList();
            if (matching.Count != 1)
                throw new InvalidDataException($"当前批次需要唯一的 MTF 2.0 结果 [{resultName}]，实际 {matching.Count} 条。");
            var master = matching[0];
            EnsureSucceeded(master);
            return (master, ReadPayload(ctx, master));
        }

        (AlgResultMasterModel Master, JObject Payload)? selected = null;
        foreach (var master in masters)
        {
            JObject payload;
            try
            {
                payload = ReadPayload(ctx, master);
            }
            catch (Exception error) when (error is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                ctx.Log.Warn($"无法读取待匹配的 MTF 结果 {master.Id}。", error);
                continue;
            }
            if (GetGroups(payload, collection) is not { } groups || !groups.OfType<JObject>().Any(group => GetGroupName(group) is { } name && matches(name)))
                continue;
            if (selected != null)
                throw new InvalidDataException($"当前批次包含多个匹配 {chart}点位的 MTF 结果，请配置唯一的 MTF 结果名称。");
            selected = (master, payload);
        }
        if (selected is not { } source)
            throw new InvalidDataException($"当前批次找不到含 {chart}点位的 MTF 2.0 实测结果。");

        EnsureSucceeded(source.Master);
        string? selectedName = source.Master.TName?.Trim();
        if (!string.IsNullOrEmpty(selectedName) && masters.Any(master => master.Id != source.Master.Id && KeyedTestResultDictionary.IsKey(master.TName, selectedName)))
            throw new InvalidDataException($"当前批次包含多条同名的 MTF 结果 [{selectedName}]，请为 {chart}设置独立结果名称。");
        return source;
    }

    private static void EnsureSucceeded(AlgResultMasterModel master)
    {
        if (master.ResultCode is int code && code != 0)
            throw new InvalidDataException($"MTF 结果 {master.Id} 算法执行失败（ResultCode={code}）。");
    }

    private static JObject ReadPayload(IProcessExecutionContext ctx, AlgResultMasterModel master)
    {
        var details = ctx.ReadDetails(DeatilCommonDao.Instance, master.Id);
        if (details.Count != 1)
            throw new InvalidDataException($"MTF 结果 {master.Id} 需要唯一明细，实际 {details.Count} 条。");
        if (string.IsNullOrWhiteSpace(details[0].ResultJson))
            throw new InvalidDataException($"MTF 结果 {master.Id} 的明细未记录测量文件。");
        string? path = JsonConvert.DeserializeObject<ResultFile>(details[0].ResultJson)?.ResultFileName;
        if (!File.Exists(path))
            throw new FileNotFoundException($"MTF 结果 {master.Id} 的测量文件不存在。", path);
        return JObject.Parse(File.ReadAllText(path));
    }

    internal static JArray? GetGroups(JObject payload, string collection) => payload.GetValue(collection, StringComparison.OrdinalIgnoreCase) as JArray;

    internal static string? GetGroupName(JObject group) => group.GetValue(nameof(ResultChildItem.name), StringComparison.OrdinalIgnoreCase)
        is JValue { Type: JTokenType.String, Value: string name } ? name.Trim() : null;

    internal static List<MTFItem> ReadOverlays(JObject payload, IProcessExecutionContext ctx)
    {
        try
        {
            return payload.GetValue(nameof(MTFResult.result), StringComparison.OrdinalIgnoreCase)?.ToObject<List<MTFItem>>() ?? [];
        }
        catch (JsonException error)
        {
            ctx.Log.Warn("MTF 无法读取叠图数据。", error);
            return [];
        }
    }
}
