using FlowEngineLib;
using ProjectARVRPro.Process.W51;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.Distortion;
using System.Text.RegularExpressions;

namespace ProjectARVRPro.AlgorithmEvidence;

internal enum EvidenceCategory { LuminousArea, RgbCross, Distortion }

internal static partial class ArvrEvidenceImages
{
    public static IReadOnlyList<ProjectARVRReuslt> Select(IEnumerable<ProjectARVRReuslt> records, bool matchingOnly, EvidenceCategory category = EvidenceCategory.LuminousArea) =>
        records.Where(record => !matchingOnly || Matches(record, category)).ToArray();

    public static bool HasExecutionError(ProjectARVRReuslt record) =>
        record.FlowStatus == FlowStatus.OverTime
        || record.FlowStatus == FlowStatus.Failed && record.Msg?.Trim() is not ("测试已取消" or "用户停止测试");

    public static bool Matches(ProjectARVRReuslt record, EvidenceCategory category)
    {
        // Operators can rename a workflow. Prefer its recorded type when it identifies a supported pattern.
        string? type = record.ProcessTypeFullName;
        if (type == typeof(White51Process).FullName) return category == EvidenceCategory.LuminousArea;
        if (type == typeof(RgbCrossProcess).FullName || type == typeof(OpticCenterProcess).FullName
            || type == typeof(OpticCenterDynamicProcess).FullName || type == typeof(OpticCenterLuxProcess).FullName)
            return category == EvidenceCategory.RgbCross;
        if (type == typeof(DistortionProcess).FullName || type == typeof(DistortionDynamicProcess).FullName)
            return category == EvidenceCategory.Distortion;
        string name = record.Model ?? "";
        return category switch
        {
            EvidenceCategory.RgbCross => CrossName().IsMatch(name),
            EvidenceCategory.Distortion => DistortionName().IsMatch(name),
            EvidenceCategory.LuminousArea => W51Name().IsMatch(name),
            _ => false
        };
    }

    public static bool IsW51(ProjectARVRReuslt record) => Matches(record, EvidenceCategory.LuminousArea);

    public static IReadOnlyList<ResultImageFileCandidate> GetSources(ProjectARVRReuslt record, Func<string, bool>? exists = null) =>
        ResultImageFileCandidates.GetExisting(record, exists)
            .Where(candidate => candidate.Kind != ResultImageFileKind.SavedResult).ToArray();

    [GeneratedRegex(@"发光区|發光區|(?:^|[^a-z0-9])(?:white[ _-]?51|w51)(?:$|[^0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex W51Name();

    [GeneratedRegex(@"光[学學]中心|十字|(?:^|[^a-z0-9])(?:optic[ _-]?center|rgb[ _-]?cross|find[ _-]?cross)(?:$|[^a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CrossName();

    [GeneratedRegex(@"点阵畸变|點陣畸變|(?:^|[^a-z0-9])distortion(?:$|[^a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DistortionName();
}
