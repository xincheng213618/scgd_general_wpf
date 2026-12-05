using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;

namespace ProjectARVRPro.Process.MTF;

[Flags]
internal enum MtfResultRole
{
    Unknown = 0,
    Flat = 1,
    Grouped = 2,
}

internal static class MtfRecordStatus
{
    internal static bool SkipFailed(AlgResultMasterModel master, IReadOnlyList<DetailCommonModel> details, MtfResultRole expectedRole, ILog log)
    {
        if (master.ResultCode is not int code || code == 0)
            return false;

        MtfResultRole role = ReadDetailRole(details);
        if (role == MtfResultRole.Unknown)
            role = ReadLocalRole(master.Params);
        if ((role & expectedRole) != 0)
            throw new InvalidDataException($"MTF 结果 ID {master.Id} 的算法执行失败（ResultCode={code}）。");
        if (role == MtfResultRole.Unknown)
            log.Warn($"MTF 结果 ID {master.Id} 的算法执行失败（ResultCode={code}），无法从明细或本地参数确定结果角色。");
        return true;
    }

    private static MtfResultRole ReadDetailRole(IReadOnlyList<DetailCommonModel> details)
    {
        if (details.Count != 1)
            return MtfResultRole.Unknown;

        try
        {
            string? path = JsonConvert.DeserializeObject<ResultFile>(details[0].ResultJson)?.ResultFileName;
            if (!File.Exists(path))
                return MtfResultRole.Unknown;

            var document = JObject.Parse(File.ReadAllText(path));
            MtfResultRole role = MtfResultRole.Unknown;
            if (document.GetValue(nameof(MTFResult.result), StringComparison.OrdinalIgnoreCase) is JArray { Count: > 0 })
                role |= MtfResultRole.Flat;
            if (document.GetValue(nameof(MTFResult.resultChild), StringComparison.OrdinalIgnoreCase) is JArray groups
                && groups.OfType<JObject>().Any(group => group.GetValue(nameof(ResultChildItem.name), StringComparison.OrdinalIgnoreCase) is JValue name
                    && !string.IsNullOrWhiteSpace(name.ToString())))
                role |= MtfResultRole.Grouped;
            return role;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            return MtfResultRole.Unknown;
        }
    }

    private static MtfResultRole ReadLocalRole(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return MtfResultRole.Unknown;

        try
        {
            var snapshot = JObject.Parse(json);
            // Only the local StripeMtf producer records this exact pattern contract.
            if (snapshot["Algorithm"] is JValue { Value: "StripeMtf" }
                && snapshot["Parameters"] is JObject parameters
                && parameters["pattern"] is JValue { Type: JTokenType.Integer } pattern)
            {
                if (JToken.DeepEquals(pattern, new JValue(5)))
                    return MtfResultRole.Flat | MtfResultRole.Grouped;
                if (JToken.DeepEquals(pattern, new JValue(1)) || JToken.DeepEquals(pattern, new JValue(2)))
                    return MtfResultRole.Flat;
            }
        }
        catch (JsonException)
        {
            // Vendor and older records may not contain an attributable parameter snapshot.
        }
        return MtfResultRole.Unknown;
    }
}
