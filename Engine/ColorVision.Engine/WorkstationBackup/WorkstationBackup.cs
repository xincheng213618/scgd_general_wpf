using ColorVision.Database;
using ColorVision.UI;
using ColorVision.UI.Authorizations;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace ColorVision.Engine.Backup;

/// <summary>Installed components own their format, preflight and recovery. No package-supplied code is loaded.</summary>
public interface IWorkstationBackupProvider
{
    string Id { get; }
    string Title { get; }
    string Description { get; }
    int SchemaVersion => 1;
    bool SupportsSchema(int schema) => schema == SchemaVersion;
    /// <summary>Display order only. Restore preflight and database-first execution are independent.</summary>
    int Order => 100;
    /// <summary>Return an explanation when the installed module has no exportable data.</summary>
    string? GetExportIssue(ConfigHandler.SectionTransfer settings) => null;

    /// <summary>Write one payload to the assigned file and return its human-readable summary.</summary>
    Task<string> ExportAsync(WorkstationBackupRequest request);

    /// <summary>Validate the packaged payload and register work. This phase must not change the target.</summary>
    void PrepareRestore(string payloadPath, WorkstationRestorePlan plan);
}

public sealed record WorkstationBackupRequest(string Destination, bool FullDatabase, ConfigHandler.SectionTransfer Settings);

/// <summary>Settings providers publish their sections in one write to the shared file.</summary>
public abstract class SettingsBackupProvider : IWorkstationBackupProvider
{
    public abstract string Id { get; }
    public abstract string Title { get; }
    public abstract string Description { get; }
    public virtual int SchemaVersion => 1;
    public virtual bool SupportsSchema(int schema) => schema == SchemaVersion;
    public virtual int Order => 100;
    protected abstract IReadOnlyDictionary<Type, string[]> Sections { get; }
    protected virtual IReadOnlyCollection<Type> AmbiguousShortNames => [];
    protected virtual string CaptureAdditionalData(JObject data) => "";
    protected virtual void PrepareSettings(JObject settings, WorkstationRestorePlan plan) => plan.Settings.Stage(settings, Sections);
    protected virtual void PrepareAdditionalData(JObject data, WorkstationRestorePlan plan) { }

    // Drop only the retired field from older packages. Stage must still reject any unknown siblings.
    protected static void RemoveObsoleteSetting<T>(JObject settings, string field) where T : IConfig
    {
        string section = ConfigSectionNames.GetSectionName(typeof(T));
        if (settings[section] is JObject values && values.Remove(field) && !values.HasValues)
            settings.Remove(section);
    }

    public virtual string? GetExportIssue(ConfigHandler.SectionTransfer settings)
    {
        if (settings.Capture(Sections, AmbiguousShortNames, out var unresolved).HasValues) return null;
        return unresolved.Count == 0 ? EngineLocalization.Get("没有可备份的已保存设置。") : EngineLocalization.Get("旧设置归属不明确，请打开对应项目并保存设置。");
    }

    public async Task<string> ExportAsync(WorkstationBackupRequest request)
    {
        JObject settings = request.Settings.Capture(Sections, AmbiguousShortNames, out var unresolved);
        // An unusable local value must be detected on A, not after copying the file to B.
        settings = request.Settings.Stage(settings, Sections);
        var content = new JObject { ["settings"] = settings };
        string summary = CaptureAdditionalData(content);
        if (settings.Count == 0 && content.Count == 1)
            throw new InvalidOperationException(EngineLocalization.Format($"{Title} 没有可备份的内容，请检查配置后重新打开备份窗口。"));
        await File.WriteAllTextAsync(request.Destination, content.ToString(Formatting.None));
        string result = EngineLocalization.Format($"{settings.Count} 个设置节");
        if (!string.IsNullOrEmpty(summary)) result += $" · {summary}";
        if (unresolved.Count > 0) result += $" · 未收集归属不明的旧设置 {string.Join("、", unresolved)}";
        return result;
    }

    public void PrepareRestore(string payloadPath, WorkstationRestorePlan plan)
    {
        var content = BackupJson.Read<JObject>(payloadPath);
        if (content["settings"] is not JObject settings || (!settings.HasValues && content.Count == 1))
            throw new InvalidDataException($"{Title} 设置文件无效。");
        PrepareSettings(settings, plan);
        if (settings.HasValues)
            plan.Describe(EngineLocalization.Format($"{Title}将更新 {string.Join("、", settings.Properties().Select(p => p.Name))} 中的 {settings.Properties().Sum(p => ((JObject)p.Value).Count)} 个字段。"));
        content.Remove("settings");
        PrepareAdditionalData(content, plan);
        if (content.HasValues) throw new InvalidDataException($"{Title} 包含未识别的数据。");
    }
}

public sealed class WorkstationRestorePlan
{
    private readonly ConfigHandler configuration;
    private readonly Action<string> report;
    private readonly HashSet<string> protectedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Title, Func<Action<string>, Task> Apply)> operations = [];
    internal bool IsLegacySql { get; }
    public bool RestoresDatabase { get; }
    public ConfigHandler.SectionTransfer Settings { get; }

    internal WorkstationRestorePlan(ConfigHandler configuration, bool isLegacySql, bool restoresDatabase, Action<string> report)
    {
        this.configuration = configuration;
        this.report = report;
        Settings = new(configuration);
        IsLegacySql = isLegacySql;
        RestoresDatabase = restoresDatabase;
    }

    public void Describe(string message) => report(message);

    public void ProtectFile(string path) => protectedFiles.Add(Path.GetFullPath(path));

    public void AddOperation(string title, Func<Action<string>, Task> apply) => operations.Add((title, apply));

    internal async Task CompleteAsync(bool previewOnly)
    {
        if (!Settings.HasChanges && operations.Count == 0) throw new InvalidDataException("没有可恢复的内容。");
        if (Settings.HasChanges)
        {
            Settings.ValidateTarget();
            ProtectFile(configuration.ConfigFilePath);
        }
        foreach (string path in protectedFiles)
        {
            if (Directory.Exists(path) || File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                throw new IOException($"目标配置路径是目录或文件只读，请先检查 {path}。");
        }
        if (previewOnly)
        {
            report(EngineLocalization.Get("全部内容已通过文件及格式检查。本次未写入配置、执行 SQL 或操作服务。"));
            return;
        }
        var existing = protectedFiles.Where(File.Exists).ToArray();
        if (existing.Length != 0)
        {
            string directory = Path.Combine(configuration.BackupFolderPath, "BeforeRestore", $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            foreach (string path in existing)
                File.Copy(path, Path.Combine(directory, Path.GetFileName(path)));
            report(EngineLocalization.Format($"原配置已保留在 {directory}"));
        }
        else if (protectedFiles.Count != 0)
            report(EngineLocalization.Get("本机尚无对应的设置文件，将创建新文件。"));

        foreach (var (title, apply) in operations)
        {
            report(EngineLocalization.Format($"正在恢复 {title}"));
            await apply(report);
            report(EngineLocalization.Format($"{title} 已恢复"));
        }
        if (Settings.HasChanges)
        {
            report(EngineLocalization.Get("正在写入备份中的设置"));
            Settings.Commit();
            report(EngineLocalization.Get("设置已保存，请重启 ColorVision 使全部设置生效。"));
        }
    }
}

internal static class WorkstationBackup
{
    internal static void DemandAccess(IReadOnlyList<IWorkstationBackupProvider> modules, bool restore)
    {
        if (modules.Any(p => p.Id == MySqlBackupProvider.Key))
            AccessControl.Demand("maintenance.database.open", PermissionMode.Administrator, "application");
        if (modules.Any(p => p.Id != MySqlBackupProvider.Key))
            AccessControl.Demand(restore ? "maintenance.settings.reset" : "maintenance.settings.backup", PermissionMode.Administrator, "application");
    }

    internal static IReadOnlyList<IWorkstationBackupProvider> Providers()
    {
        var providers = AssemblyHandler.GetInstance().LoadImplementations<IWorkstationBackupProvider>();
        if (providers.Any(p => !WorkstationArchive.ValidId(p.Id)) ||
            providers.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != providers.Count)
            throw new InvalidOperationException("备份模块标识无效或重复，请检查插件。");
        return providers.OrderBy(p => p.Order).ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static async Task CreateAsync(string destination, IReadOnlyList<IWorkstationBackupProvider> providers,
        ConfigHandler settings, Action<string> report)
    {
        using var staging = new StagingDirectory();
        var entries = new List<(IWorkstationBackupProvider, FileStream, string)>();
        var transfer = new ConfigHandler.SectionTransfer(settings);
        foreach (var provider in providers)
        {
            report(EngineLocalization.Format($"正在备份 {provider.Title}"));
            string file = staging.Allocate(provider.Id);
            // Preserve the request contract for installed providers built against the first .xbak release.
            string summary = await provider.ExportAsync(new WorkstationBackupRequest(file, FullDatabase: false, transfer));
            entries.Add((provider, staging.OpenForPacking(file), summary));
            report($"{provider.Title} · {summary}");
        }

        report(EngineLocalization.Get("正在打包并生成校验信息"));
        string version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "";
        await Task.Run(() => WorkstationArchive.Create(destination, version, entries));
    }

    internal static string? RestoreIssue(BackupPart part, IWorkstationBackupProvider? provider)
    {
        if (provider == null) return EngineLocalization.Get("未安装或未加载此备份模块。请安装兼容版本后重新打开备份。");
        return provider.SupportsSchema(part.Schema) ? null : EngineLocalization.Format($"当前模块不支持数据版本 {part.Schema}。");
    }

    internal static async Task RestoreAsync(WorkstationArchive backup, IReadOnlyList<IWorkstationBackupProvider> providers,
        ConfigHandler settings, Action<string> report, bool previewOnly = false, MySqlLocalServicesManager.ServiceRecoveryException? retry = null)
    {
        var lookup = providers.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var parts = backup.Manifest.Parts;
        foreach (var part in parts)
            if (RestoreIssue(part, lookup.GetValueOrDefault(part.Id)) is string issue)
                throw new InvalidDataException($"{part.Id} · {issue}");

        using var staging = new StagingDirectory();
        var plan = new WorkstationRestorePlan(settings, backup.IsLegacy, parts.Any(p => p.Id == MySqlBackupProvider.Key), report);
        if (!backup.IsLegacy) report(EngineLocalization.Format($"工位备份编号 {backup.Manifest.BackupId}"));
        foreach (var part in parts.OrderBy(p => p.Id == MySqlBackupProvider.Key ? 0 : 1))
        {
            // SQL already completed on a service retry. Validate all remaining payloads again before resuming.
            if (part.Id == MySqlBackupProvider.Key && retry != null)
            {
                plan.AddOperation(EngineLocalization.Get("同步服务配置并重启注册中心"), retry.RetryServicesAsync);
                continue;
            }
            var provider = lookup[part.Id];
            report(EngineLocalization.Format($"正在校验 {provider.Title}"));
            string file = staging.Allocate(provider.Id);
            await Task.Run(() => backup.Extract(part, file));
            staging.HoldForReading(file);
            provider.PrepareRestore(file, plan);
        }
        await plan.CompleteAsync(previewOnly);
    }

    private sealed class StagingDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ColorVision-xbak-");
        private readonly List<string> files = [];
        private readonly List<FileStream> openFiles = [];

        // Keep the exact exported bytes stable through compression. A process exit while packing
        // closes these handles and removes the exported SQL and configuration payloads.
        public FileStream OpenForPacking(string path)
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            openFiles.Add(file);
            return file;
        }

        // SQL may sit in the staging directory for the duration of the recovery dump.
        // Prevent replacement or mutation between verification and mysql.exe reading it.
        public void HoldForReading(string path) => openFiles.Add(File.OpenRead(path));

        public string Allocate(string id)
        {
            if (!WorkstationArchive.ValidId(id)) throw new InvalidDataException("备份模块名称无效。");
            string path = Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + (id == MySqlBackupProvider.Key ? ".sql" : ".json"));
            files.Add(path);
            return path;
        }

        public void Dispose()
        {
            foreach (var file in openFiles) file.Dispose();
            try
            {
                foreach (string path in files) File.Delete(path);
                directory.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log4net.LogManager.GetLogger(typeof(WorkstationBackup)).Warn("清理工位备份临时文件失败。", ex);
            }
        }
    }
}
