using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.FlowProcessing.PreProcess;
using ColorVision.Engine.Templates.Flow;
using ColorVision.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Text = ColorVision.Engine.EngineLocalization;

namespace ColorVision.Engine.Backup;

// Use the managers' saved arrays. Opening the first-run editor would generate an enabled
// cleanup action, and loading a postprocessor manager can rewrite legacy Flow bindings.
internal abstract class ProcessingBackupProvider(string path) : IWorkstationBackupProvider
{
    public abstract string Id { get; }
    public abstract int Order { get; }
    public abstract string Title { get; }
    public abstract string Description { get; }
    protected abstract string Inspect(JArray actions, WorkstationRestorePlan? plan);
    protected abstract void InvalidateManager();

    public string? GetExportIssue(ConfigHandler.SectionTransfer settings) =>
        !File.Exists(path) ? Text.Format($"未保存 {Path.GetFileName(path)}，本次不包含此项。") : null;

    public async Task<string> ExportAsync(WorkstationBackupRequest request)
    {
        CheckIdle();
        var actions = BackupJson.Read<JArray>(path);
        string summary = Inspect(actions, null);
        await File.WriteAllTextAsync(request.Destination, actions.ToString(Formatting.None));
        return summary;
    }

    public void PrepareRestore(string payloadPath, WorkstationRestorePlan plan)
    {
        CheckIdle();
        var actions = BackupJson.Read<JArray>(payloadPath);
        plan.Describe($"{Title} · {Inspect(actions, plan)}");
        plan.ProtectFile(path);
        plan.AddOperation(Title, report =>
        {
            CheckIdle();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(payloadPath, temporary);
                File.Move(temporary, path, overwrite: true);
                InvalidateManager();
                if (!JToken.DeepEquals(actions, BackupJson.Read<JArray>(path)))
                    throw new IOException(Text.Format($"{Title} 写入后回读不一致。"));
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            report(Text.Format($"已替换 {Path.GetFileName(path)}。本次没有执行处理动作。"));
            return Task.CompletedTask;
        });
    }

    internal static bool IsProcessingBusy =>
        Application.Current is { } app && app.Dispatcher.CheckAccess() &&
        (FlowEngineManager.Current?.View.IsExecutionActive == true ||
         app.Windows.OfType<FlowEngineToolWindow>().Any(w => w.View.IsExecutionActive) ||
         app.Windows.OfType<FlowProcessingManagerWindow>().Any(w => w.IsVisible));

    private static void CheckIdle()
    {
        if (IsProcessingBusy)
            throw new InvalidOperationException(Text.Get("请先停止流程并保存关闭前后处理编辑器。"));
    }

    protected static Dictionary<string, Type> GetProcessors<T>() =>
        AssemblyHandler.GetInstance().GetImplementationTypes(typeof(T))
            .Where(t => t.GetConstructor(Type.EmptyTypes) != null && t.FullName != null &&
                (typeof(T) != typeof(IPreProcessor) || PreProcessManager.IsSelectablePreProcessType(t)))
            .ToDictionary(t => t.FullName!, StringComparer.Ordinal);

    protected static (Type Type, object? Config) ValidateProcessor(Dictionary<string, Type> types, string? name, string? json, JsonSerializer serializer)
    {
        if (string.IsNullOrWhiteSpace(name) || !types.TryGetValue(name, out var processor))
            throw new InvalidDataException(Text.Format($"缺少已登记的流程处理器 {name}，请安装兼容插件。"));
        // Validate configuration as data. No assembly loading, processor construction,
        // SetConfig, template binding, command execution or device access from the package.
        var config = string.IsNullOrEmpty(json) || json == "null" ? new JObject() : BackupJson.ParseObject(json);
        if (typeof(IPreProcessor).IsAssignableFrom(processor))
            config.Property("TemplateNames", StringComparison.OrdinalIgnoreCase)?.Remove();
        for (Type? type = processor.BaseType; type != null; type = type.BaseType)
        {
            if (!type.IsGenericType) continue;
            Type definition = type.GetGenericTypeDefinition();
            if (definition != typeof(PreProcessorBase<>) && definition != typeof(PostProcessorBase<>)) continue;
            return (processor, config.ToObject(type.GetGenericArguments()[0], serializer));
        }
        return (processor, null);
    }

    protected static void DescribePath(WorkstationRestorePlan plan, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        // Do not resolve, probe or open a path supplied by a backup.
        plan.Describe(Text.Format($"需核对的路径：{path.ReplaceLineEndings(" ")}"));
    }

    protected static string EmptyList => Text.Get("列表为空。恢复时会清空目标工位的对应规则。");
}

internal sealed class PreProcessBackupProvider() : ProcessingBackupProvider(PreProcessManager.Current?.PersistPath ?? PreProcessManager.PersistFilePath)
{
    public override string Id => "preprocess";
    public override int Order => 20;
    public override string Title => Text.Get("流程预处理");
    public override string Description => Text.Get("整体替换公共动作、顺序、启用状态和参数。外部脚本文件需另备。");
    protected override void InvalidateManager() => PreProcessManager.InvalidateAfterRestore();

    protected override string Inspect(JArray actions, WorkstationRestorePlan? plan)
    {
        if (actions.Count == 0) return EmptyList;
        var types = GetProcessors<IPreProcessor>();
        var serializer = BackupJson.Serializer();
        int enabled = 0, scripts = 0, cleanup = 0;
        foreach (var token in actions)
        {
            if (token is not JObject data)
                throw new InvalidDataException(Text.Get("预处理动作无效。"));
            // TemplateNames was ignored by the runtime after preprocessing became global.
            var fields = (JObject)data.DeepClone();
            fields.Property("TemplateNames", StringComparison.OrdinalIgnoreCase)?.Remove();
            var item = fields.ToObject<PreProcessPersist>(serializer)!;
            var (type, config) = ValidateProcessor(types, item.ProcessTypeFullName, item.ConfigJson, serializer);
            if (type == typeof(ScriptPreProcessor)) scripts++;
            if (type == typeof(FolderSizePreProcessor)) cleanup++;
            if (item.IsEnabled == true) enabled++;
            if (plan != null)
            {
                string state = item.IsEnabled == true ? Text.Get("已启用") : Text.Get("已停用");
                plan.Describe($"{state} · {item.ActionName} ({type.Name})");
                if (config is ScriptPreProcessorConfig script)
                {
                    DescribePath(plan, script.ScriptFile);
                    DescribePath(plan, script.WorkingDirectory);
                    if (!string.IsNullOrWhiteSpace(script.CommandText))
                        plan.Describe(Text.Get("包含内联命令，命令正文与参数不写入日志。"));
                }
                else if (config is FolderSizePreProcessorConfig folders)
                    foreach (string folder in folders.FolderPaths ?? []) DescribePath(plan, folder);
            }
        }
        if (scripts + cleanup > 0)
            plan?.Describe(Text.Get("预处理可能执行外部命令或清理文件。请在运行前核对脚本来源、运行环境和目录。"));
        return Text.Format($"{actions.Count} 个动作 · 启用 {enabled} · 脚本 {scripts} · 目录清理 {cleanup}");
    }
}

internal sealed class PostProcessBackupProvider() : ProcessingBackupProvider(PostProcessManager.CurrentPersistPath)
{
    public override string Id => "postprocess";
    public override int Order => 30;
    public override string Title => Text.Get("流程后处理");
    public override string Description => Text.Get("整体替换公共 Flow 绑定、处理顺序、参数和失败策略。保留本机默认输出目录。");
    protected override void InvalidateManager() => PostProcessManager.InvalidateAfterRestore();

    protected override string Inspect(JArray actions, WorkstationRestorePlan? plan)
    {
        if (actions.Count == 0) return EmptyList;
        var types = GetProcessors<IPostProcessor>();
        var serializer = BackupJson.Serializer();
        int required = 0, cleanup = 0;
        foreach (var token in actions)
        {
            if (token is not JObject data || data.ToObject<PostProcessPersist>(serializer) is not { } item ||
                string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.TemplateName) ||
                !Enum.IsDefined(item.FailurePolicy))
                throw new InvalidDataException(Text.Get("后处理名称、Flow 绑定或失败策略无效。"));
            var (type, config) = ValidateProcessor(types, item.ProcessTypeFullName, item.ConfigJson, serializer);
            if (item.FailurePolicy == PostProcessFailurePolicy.Required) required++;
            if (type == typeof(FileCleanupPostProcessor)) cleanup++;
            if (plan == null) continue;
            string policy = item.FailurePolicy == PostProcessFailurePolicy.Required ? Text.Get("必需") : Text.Get("警告");
            bool legacy = string.IsNullOrWhiteSpace(item.FlowKey);
            int matches = TemplateFlow.Params.Count(t => legacy
                ? string.Equals(t.Key, item.TemplateName, StringComparison.OrdinalIgnoreCase)
                : string.Equals(t.Value?.FlowKey, item.FlowKey, StringComparison.Ordinal));
            plan.Describe($"{item.Name} · {item.TemplateName} · {policy} ({type.Name})");
            if (config is FileCleanupPostProcessorConfig clean) DescribePath(plan, clean.FolderPath);
            if (legacy) plan.Describe(Text.Get("旧后处理仅按 Flow 名称绑定，需核对同名模板。"));
            if (matches != 1)
                plan.Describe(Text.Format($"本机已加载的 Flow 中有 {matches} 项匹配“{item.TemplateName}”，请在恢复后核对绑定。"));
        }
        if (cleanup > 0) plan?.Describe(Text.Get("后处理包含文件清理，请核对保留规则和实际目录。"));
        return Text.Format($"{actions.Count} 条规则 · 必需 {required} · 文件清理 {cleanup}");
    }
}
