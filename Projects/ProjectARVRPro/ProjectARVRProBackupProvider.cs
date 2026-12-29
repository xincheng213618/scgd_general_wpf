using ColorVision.Engine.Backup;
using ColorVision.Engine.Templates.Flow;
using ColorVision.UI;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using System.IO;

namespace ProjectARVRPro;

public sealed class ProjectARVRProBackupProvider : SettingsBackupProvider
{
    public override string Id => "ProjectARVRPro";
    public override string Title => DisplayText.Get("ARVRPro 项目设置");
    public override string Description => DisplayText.Get("流程组、步骤、配方、独立解析、光机档案和输出策略。整套替换，请核实相机与校正。");

    protected override IReadOnlyCollection<Type> AmbiguousShortNames { get; } = [typeof(ViewResultManagerConfig)];

    protected override IReadOnlyDictionary<Type, string[]> Sections { get; } = new Dictionary<Type, string[]>
    {
        [typeof(ProjectARVRProConfig)] = ["LogControlVisibility",
            "ResultControlVisibility", "StatusControlVisibility", "ProgressControlVisibility", "TryCountMax",
            "AllowTestFailures", "LuxVidMode", "LuxVidUnit", "LuxVidMin", "LuxVidMax",
            "ResultOverlayShowName", "ResultOverlayShowDetail", "ResultOverlayFontSize", "ResultOverlayAutoRefresh"],
        [typeof(ViewResultManagerConfig)] = ["CodeUseSN", "CodeDateFormat", "SaveByDate", "IsSaveCsv", "IsSaveLink",
            "IsSaveImageReuslt", "SaveVidFocusImages", "UseFlowNameForResultImage", "ResultImageFileNameTemplate",
            "ResultSnapshotFormat", "ResultSnapshotSize", "ResultSnapshotIncludeOverlays", "ResultSnapshotSaveHeatmap",
            "IsSaveSourceImage", "UseFlowNameForSourceImage", "SourceImageFileNameTemplate", "SourceExportFormat",
            "SourceTiffCompressionMode", "UseLegacyARVROutput", "IsSaveCustomXlsx", "CustomOutputProfile",
            "LuxMtfFormat", "LuxLuminanceUniformityFormat", "CustomXlsxProjectName"]
    };

    public override string? GetExportIssue(ConfigHandler.SectionTransfer settings) =>
        ProcessManager.HasWorkstationGroups ? null : ProcessManager.LegacyWorkstationIssue() ?? base.GetExportIssue(settings);

    protected override void PrepareSettings(JObject settings, WorkstationRestorePlan plan)
    {
        RemoveObsoleteSetting<ProjectARVRProConfig>(settings, "ShowOnlyActiveGroupFlowTemplates");
        base.PrepareSettings(settings, plan);
    }

    protected override string CaptureAdditionalData(JObject data)
    {
        ProcessGroupsRoot? root = ProcessManager.CaptureWorkstationGroups();
        if (root == null) return DisplayText.Get("仅项目设置，未找到已保存的流程组");
        var groups = JObject.FromObject(root);
        _ = ProcessManager.ReadWorkstationGroups(groups);
        data.Add("processGroups", groups);
        var flows = ReferencedFlows(root);
        int local = TemplateFlow.Params.Count(t => LocalFlowTemplateStorage.IsLocalId(t.Id) && flows.Contains(t.Key));
        string extra = local == 0 ? "" : " · " + DisplayText.Format($"{local} 个本地 Flow 需另迁");
        return DisplayText.Format($"{root.Groups.Count} 个流程组 · {root.Groups.Sum(g => g.Metas.Count)} 个步骤 · {root.ResultParsers.Count} 条独立解析") + extra;
    }

    protected override void PrepareAdditionalData(JObject data, WorkstationRestorePlan plan)
    {
        ProcessManager.CheckBackupAvailability();
        if (!data.ContainsKey("processGroups")) return;
        if (data["processGroups"] is not JObject groups) throw new InvalidDataException(DisplayText.Get("ARVRPro 流程组内容无效。"));
        var root = ProcessManager.ReadWorkstationGroups(groups);
        data.Remove("processGroups");
        DescribeDependencies(root, plan);
        plan.ProtectFile(ProcessManager.GroupPersistFilePath);
        plan.AddOperation(DisplayText.Get("ARVRPro 流程组"), report =>
        {
            ProcessManager.RestoreWorkstationGroups(root);
            report(DisplayText.Format($"已写入 {root.Groups.Count} 个流程组。开测前请核对 Flow、预处理、相机、光机档案与校正文件。"));
            return Task.CompletedTask;
        });
    }

    private static HashSet<string> ReferencedFlows(ProcessGroupsRoot root) =>
        root.Groups.SelectMany(g => g.Metas).Concat(root.ResultParsers)
            .Select(m => m.FlowTemplate).Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void DescribeDependencies(ProcessGroupsRoot root, WorkstationRestorePlan plan)
    {
        plan.Describe(DisplayText.Format($"整体替换 ARVRPro 的 {root.Groups.Count} 个流程组，活动组为“{root.Groups[root.ActiveGroupIndex].Name}”。"));
        var names = ReferencedFlows(root);
        if (names.Count > 0)
        {
            plan.Describe(DisplayText.Format($"引用的 Flow（含禁用步骤和独立解析）为 {string.Join("、", names)}。"));
            names.ExceptWith(TemplateFlow.Params.Select(t => t.Key));
            if (names.Count > 0)
                plan.Describe(DisplayText.Format($"本机已加载的模板中未找到 {string.Join("、", names)}。") +
                    (plan.RestoresDatabase ? DisplayText.Get("请在导入 SQL 并重启后复核。") : DisplayText.Get("本次没有导入 SQL，请另行核实这些模板。")));
        }
        var lenses = root.Groups.SelectMany(g => g.Metas).Select(m => m.FlowCameraParameterOverrideConfig)
            .Where(c => c?.IsEnabled == true && !string.IsNullOrWhiteSpace(c.CalibrationTemplateName))
            .Select(c => c.CalibrationTemplateName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (lenses.Length > 0) plan.Describe(DisplayText.Format($"需在本机重新核对校正模板 {string.Join("、", lenses)}。"));
        if (root.OpticalCalibrations.Count > 0)
            plan.Describe(DisplayText.Format($"包内有 {root.OpticalCalibrations.Count} 份光机档案。请确认与本机设备匹配后再使用。"));
        plan.Describe(DisplayText.Get("包内的前后处理和设备运行设置会整体替换。外部校正文件和 ColorVision.Local.db 需另迁。"));
    }
}
