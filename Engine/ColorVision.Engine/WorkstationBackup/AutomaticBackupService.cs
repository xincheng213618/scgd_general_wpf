using ColorVision.Database;
using ColorVision.UI;
using ColorVision.UI.Authorizations;
using log4net;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Text = ColorVision.Engine.EngineLocalization;

namespace ColorVision.Engine.Backup;

// These preferences belong to this workstation and are intentionally outside the backup.
internal sealed class AutomaticBackupConfig : IConfig
{
    public bool Enabled { get; set; } = true;
    public int IntervalDays
    {
        get;
        set => field = value is >= 1 and <= 365 ? value : 7;
    } = 7;

    internal DateTime? NextDueUtc(DateTime? lastSuccessUtc) => lastSuccessUtc?.AddDays(IntervalDays);
}

public sealed class WorkstationBackupInitializer : MainWindowInitializedBase, IBackgroundMainWindowInitializer
{
    public override Task Initialize() => AutomaticBackupService.Instance.StartAsync();
}

internal sealed class AutomaticBackupService
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(AutomaticBackupService));
    internal static AutomaticBackupService Instance { get; } = new();
    private DispatcherTimer? timer;
    private DateTime retryAfterUtc;
    internal bool IsRunning { get; private set; }
    internal bool HasFailure => retryAfterUtc != default;
    internal string Status { get; private set; } = "";
    internal event EventHandler? Changed;
    internal static AutomaticBackupConfig Settings => ConfigService.Instance.GetRequiredService<AutomaticBackupConfig>();

    internal static string FilePath(string directory) => Path.Combine(directory, "Auto", "ColorVision_Auto.xbak");

    internal Task StartAsync()
    {
        timer ??= new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, Tick, Application.Current.Dispatcher);
        timer.IsEnabled = Settings.Enabled;
        return timer.IsEnabled ? RunIfDueAsync() : Task.CompletedTask;
    }

    internal void Configure(AutomaticBackupConfig candidate)
    {
        if (IsRunning) throw new InvalidOperationException(Text.Get("自动备份正在进行，请稍后再试。"));
        AccessControl.Demand("maintenance.database.open", PermissionMode.Administrator, "application");
        AccessControl.Demand("maintenance.settings.backup", PermissionMode.Administrator, "application");

        var settings = Settings;
        var owner = ConfigHandler.GetInstance();
        if (owner.TrySaveAndPublish(candidate, () =>
        {
            settings.Enabled = candidate.Enabled;
            settings.IntervalDays = candidate.IntervalDays;
        }, out var error) != ConfigSavePublicationStatus.PersistedAndPublished)
            throw new IOException(error);

        Status = "";
        retryAfterUtc = default;
        _ = StartAsync();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async void Tick(object? sender, EventArgs e) => await RunIfDueAsync();

    private async Task RunIfDueAsync()
    {
        if (IsRunning || DateTime.UtcNow < retryAfterUtc || Application.Current.Dispatcher.HasShutdownStarted) return;
        try
        {
            var settings = Settings;
            if (!settings.Enabled) return;
            retryAfterUtc = default;
            string directory = MySqlLocalServicesManager.CurrentBackupPath;
            string file = FilePath(directory);
            if (File.Exists(file) && settings.NextDueUtc(File.GetLastWriteTimeUtc(file)) > DateTime.UtcNow)
            {
                Status = "";
                return;
            }

            if (Application.Current.Windows.OfType<WorkstationBackupWindow>().Any(w => w.IsVisible) ||
                MySqlLocalServicesManager.IsDatabaseMaintenanceActive)
            {
                Status = Text.Get("等待当前备份或维护完成");
                return;
            }
            if (ProcessingBackupProvider.IsProcessingBusy)
            {
                Status = Text.Get("等待流程或编辑器空闲");
                return;
            }
            if (MySqlControl.GetInstance().ConnectedEndpoint == null)
            {
                Status = Text.Get("等待 MySQL 连接");
                return;
            }

            IsRunning = true;
            Status = Text.Get("正在自动备份…");
            Changed?.Invoke(this, EventArgs.Empty);
            var owner = ConfigHandler.GetInstance();
            var transfer = new ConfigHandler.SectionTransfer(owner);
            var providers = WorkstationBackup.Providers().Where(p => p.GetExportIssue(transfer) == null).ToArray();
            WorkstationBackup.DemandAccess(providers, restore: false);
            await SaveAsync(directory, providers, owner, message => Log.Info(message));
            Status = "";
            Log.Info($"Automatic workstation backup completed: {file}");
        }
        catch (Exception ex)
        {
            retryAfterUtc = DateTime.UtcNow.AddMinutes(15);
            Status = Text.Format($"自动备份未完成，{retryAfterUtc.ToLocalTime():HH:mm} 重试。{ex.Message}");
            Log.Warn("Automatic workstation backup did not complete.", ex);
        }
        finally
        {
            IsRunning = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    internal static async Task SaveAsync(string directory, IReadOnlyList<IWorkstationBackupProvider> providers,
        ConfigHandler settings, Action<string> report)
    {
        if (!providers.Any(p => p.Id == MySqlBackupProvider.Key))
            throw new InvalidOperationException(Text.Get("无法自动备份，未加载 MySQL 备份模块。"));

        string destination = FilePath(directory);
        if (File.Exists(destination))
        {
            // A missing plugin or a temporarily unavailable source must not silently narrow the only recovery copy.
            using var previous = new WorkstationArchive(destination);
            var missing = previous.Manifest.Parts.Select(p => p.Id).Except(providers.Select(p => p.Id), StringComparer.Ordinal).ToArray();
            if (missing.Length != 0)
                throw new InvalidOperationException(Text.Format($"缺少上次的备份项 {string.Join("、", missing)}。已保留原文件，请检查配置或移走旧备份。"));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var started = DateTime.UtcNow;
        string pending = destination + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            await WorkstationBackup.CreateAsync(pending, providers, settings, report);
            await Task.Run(() =>
            {
                // The only published file is replaced on the same volume, after every payload passed verification.
                WorkstationArchive.VerifyPending(pending);
                File.Move(pending, destination, overwrite: true);
                RemoveInterruptedWrites(destination, started);
            });
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }

    private static void RemoveInterruptedWrites(string destination, DateTime started)
    {
        // A terminated process cannot run either finally block. Match only our two temporary names
        // and only after publishing a verified replacement. Never sweep the user's backup directory.
        string prefix = Path.GetFileName(destination) + ".";
        var folder = new DirectoryInfo(Path.GetDirectoryName(destination)!);
        try
        {
            foreach (var file in folder.EnumerateFiles(prefix + "*.pending*"))
            {
                if (!file.Name.StartsWith(prefix, StringComparison.Ordinal) || file.LastWriteTimeUtc >= started ||
                    (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                string[] parts = file.Name[prefix.Length..].Split('.');
                if ((parts is [_, "pending"] || parts is [_, "pending", _, "part"] && Guid.TryParseExact(parts[2], "N", out _)) &&
                    Guid.TryParseExact(parts[0], "N", out _))
                    file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Could not remove an interrupted automatic backup file.", ex);
        }
    }
}
