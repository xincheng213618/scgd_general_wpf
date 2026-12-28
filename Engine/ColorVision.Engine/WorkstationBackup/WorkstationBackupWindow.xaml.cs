using ColorVision.Common.Utilities;
using Text = ColorVision.Engine.EngineLocalization;
using ColorVision.Database;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Authorizations;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine.Backup;

[FileExtension(WorkstationArchive.Extension)]
public sealed class WorkstationBackupFileProcessor : IFileOpenActionProcessor
{
    public int Order => 1;
    public FileOpenRouteResult OpenFile(string filePath)
    {
        try
        {
            WorkstationBackupWindow.ShowRestore(filePath);
            return new FileOpenRouteResult(true, true);
        }
        catch (Exception ex)
        {
            return new FileOpenRouteResult(true, false, ex.Message);
        }
    }
}

internal sealed class BackupItem(IWorkstationBackupProvider? provider, BackupPart? part, string? exportIssue = null)
{
    public IWorkstationBackupProvider? Provider => provider;
    private string? Issue { get; } = part == null ? exportIssue : WorkstationBackup.RestoreIssue(part, provider);
    public bool Available => Issue == null;
    public string Notice => Available ? "" : part == null ? Text.Get("未纳入备份") : Text.Get("无法恢复");
    public string Title => provider?.Title ?? part!.Id;
    public string ModuleId => provider?.Id ?? part!.Id;
    public string Size => part == null ? "" : MemorySize.MemorySizeText(part.Size);
    public string Description => Issue ?? (part == null && provider is MySqlBackupProvider
        ? Text.Get("迁移流程、产品、模板、设备资源和相机授权。")
        : provider!.Description);
    public string Detail => part == null ? "" : string.IsNullOrWhiteSpace(part.ProducerVersion)
        ? part.Summary : $"{part.Summary}  ·  v{part.ProducerVersion}";
    public Visibility DetailVisibility => Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    internal static BackupItem ForExport(IWorkstationBackupProvider provider, ConfigHandler.SectionTransfer settings) =>
        new(provider, null, provider.GetExportIssue(settings));
}

public partial class WorkstationBackupWindow : Window
{
    private readonly WorkstationArchive? archive;
    private readonly MySqlLocalServicesManager? manager;
    private readonly string filePath;
    private readonly BackupItem[] items;
    private readonly IWorkstationBackupProvider[] modules;
    private bool CanRun => modules.Length > 0 && (archive == null || modules.Length == items.Length);
    private readonly BackupPart? sql;
    private MySqlLocalServicesManager.ServiceRecoveryException? serviceFailure;
    private bool busy;

    private WorkstationBackupWindow(string path, WorkstationArchive? backup, MySqlLocalServicesManager? owner)
    {
        InitializeComponent();
        this.ApplyCaption();
        filePath = path;
        archive = backup;
        manager = owner;
        var providers = WorkstationBackup.Providers();
        if (backup == null)
        {
            var settings = new ConfigHandler.SectionTransfer(ConfigHandler.GetInstance());
            items = providers.Select(p => BackupItem.ForExport(p, settings)).ToArray();
            Heading.Text = Text.Get("创建工位备份");
            Subtitle.Text = Text.Get("打包所有可用内容。请先保存正在编辑的配置，备份期间暂停修改。");
            StartButton.Content = Text.Get("创建备份");
        }
        else
        {
            var lookup = providers.ToDictionary(p => p.Id, StringComparer.Ordinal);
            items = backup.Manifest.Parts.Select(p => new BackupItem(lookup.GetValueOrDefault(p.Id), p)).ToArray();
            sql = backup.Manifest.Parts.SingleOrDefault(p => p.Id == MySqlBackupProvider.Key);
            Heading.Text = backup.IsLegacy ? Text.Get("恢复 SQL 备份") : Text.Get("恢复工位备份");
            Subtitle.Text = backup.IsLegacy ? Text.Get("旧版备份仅恢复 MySQL 数据库，不更改项目与主程序设置。") :
                Text.Format($"备份时间  {backup.Manifest.Created.ToLocalTime():yyyy-MM-dd HH:mm:ss}    ·    ColorVision {backup.Manifest.ApplicationVersion}");
            StartButton.Content = backup.IsLegacy ? Text.Get("开始恢复") : Text.Get("全部恢复");
            CautionIcon.Text = "\uE7BA";
            PreviewButton.Visibility = Visibility.Visible;
            if (!backup.IsLegacy && sql != null) ExtractButton.Visibility = Visibility.Visible;
        }

        Title = Heading.Text;
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        if (items.Length > 1) MinHeight = Math.Min(490, MaxHeight);
        BackupName.Text = Path.GetFileName(path);
        BackupDirectory.Text = "    " + Path.GetDirectoryName(path);
        Location.ToolTip = path;
        FormatLabel.Text = backup?.IsLegacy == true ? "SQL" : "XBAK";
        modules = items.Where(item => item.Available).Select(item => item.Provider!).ToArray();
        BackupItems.ItemsSource = items;
        UpdateOverview();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (SizeToContent != SizeToContent.Height) return;
        // Fit translated labels and installed providers once, then retain the available space for progress and logs.
        Height = ActualHeight;
        SizeToContent = SizeToContent.Manual;
        MaxHeight = double.PositiveInfinity;
    }

    internal static void ShowCreate(MySqlLocalServicesManager manager)
    {
        if (ActivateCurrent()) return;
        string name = $"ColorVision_Res_{DateTime.Now:yyyyMMdd_HHmmss_fff}.xbak";
        try
        {
            var view = new WorkstationBackupWindow(Path.Combine(manager.BackupPath, name), null, manager);
            view.ShowOwned();
        }
        catch (Exception ex)
        {
            MessageBox.Show(WindowHelpers.GetActiveWindow(), ex.Message, Text.Get("创建工位备份"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal static void ShowRestore(string path)
    {
        if (ActivateCurrent()) return;
        using var opened = new WorkstationArchive(path);
        new WorkstationBackupWindow(path, opened, null).ShowOwned();
    }

    private static bool ActivateCurrent()
    {
        var active = Application.Current.Windows.OfType<WorkstationBackupWindow>().FirstOrDefault(w => w.IsVisible);
        if (active == null) return false;
        active.Activate();
        return true;
    }

    private void ShowOwned()
    {
        if (WindowHelpers.GetActiveWindow() is Window { IsVisible: true } owner && owner != this)
            Owner = owner;
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
        }
        ShowDialog();
    }

    private void UpdateOverview()
    {
        StartButton.IsEnabled = PreviewButton.IsEnabled = CanRun;
        int unavailable = items.Length - modules.Length;
        CountLabel.Text = archive == null ? Text.Format($"将备份 {modules.Length} 项") : Text.Format($"共 {items.Length} 项");
        Status.Visibility = unavailable == 0 ? Visibility.Collapsed : Visibility.Visible;
        Status.Text = unavailable == 0 ? "" : archive == null ? Text.Format($"{unavailable} 项无可用内容")
            : Text.Format($"有 {unavailable} 项无法恢复，请安装兼容版本后重新打开备份。");
        string warning = "";
        var mysql = modules.OfType<MySqlBackupProvider>().SingleOrDefault();
        Endpoint.Visibility = mysql == null ? Visibility.Collapsed : Visibility.Visible;
        if (mysql != null)
        {
            var target = mysql.Target;
            Endpoint.Text = $"{(archive == null ? Text.Get("备份来源") : Text.Get("恢复目标"))}    {target.Host}:{target.Port}  /  {target.Database}";
            if (archive != null)
            {
                warning += archive.Manifest.DatabaseScope switch
                {
                    "full" => Text.Get("全盘 SQL 可能覆盖历史结果和全部基础表。"),
                    "migration" => Text.Get("迁移 SQL 包括共享模板、设备资源和相机授权。"),
                    _ => Text.Get("旧 SQL 脚本可以指定自己的目标库。")
                };
                warning += Text.Get("请确认目标库并暂停写入。共用此库的其他工位也会受到影响。");
            }
        }
        else if (archive != null && sql == null)
            warning = Text.Get("此备份不含 SQL，请核对本机是否已有对应的 Flow 和模板。");
        if (archive != null) warning += "\n" + Text.Get("保留本机数据库连接与账号。请核对设备编号、模板和校正。");
        else warning += Text.Get("不含本地数据库、历史图片、外部脚本及校正文件。请妥善保管备份。");
        if (modules.Any(p => p is ProcessingBackupProvider))
            warning += "\n" + Text.Get("前后处理可包含命令和文件清理规则。只使用可信备份，运行前核对脚本与目录。");
        if (archive != null && modules.Any(p => p is DeviceRuntimeBackupProvider))
            warning += "\n" + Text.Get("设备运行设置将整份替换。本机独有的设备项和字段会被清除，重启前请核对自动连接。");
        if (sql != null && archive?.Manifest.Parts.Any(p => p is { Id: "application", Schema: 1 }) == true)
            warning += "\n" + Text.Get("旧版备份没有设备布局，恢复后默认显示全部控制项。");
        Caution.Text = warning.Trim();
    }

    private string Impact => Endpoint.Visibility == Visibility.Visible ? Endpoint.Text + "\n" + Caution.Text : Caution.Text;

    private bool ConfirmRestore()
    {
        var included = items.Select(item => item.Title);
        string prompt = Text.Format($"将恢复 {string.Join("、", included)}。") + "\n\n" + Impact;
        if (modules.Any(p => p is ProcessingBackupProvider))
            prompt += "\n" + Text.Get("将整体替换备份中的规则。空列表会清空原规则，启用的动作可在下次运行流程时执行命令或删除文件。");
        if (modules.Any(p => p is MySqlBackupProvider))
            prompt += archive!.IsLegacy
                ? "\n" + Text.Get("旧 SQL 将按原流程执行，脚本可自行指定数据库。请确认已有可恢复副本。")
                : "\n" + Text.Get("执行 SQL 前将备份目标库已有基础表。SQL 和服务操作不能整体撤销。");
        return MessageBox.Show(this, prompt + "\n\n" + Text.Get("确认继续？"), Text.Get("确认恢复"), MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await RunAsync(previewOnly: false);
    private async void Preview_Click(object sender, RoutedEventArgs e) => await RunAsync(previewOnly: true);

    private async Task RunAsync(bool previewOnly, MySqlLocalServicesManager.ServiceRecoveryException? retry = null)
    {
        if (busy || !CanRun) return;
        if (archive != null && !previewOnly && retry == null && !ConfirmRestore()) return;
        try
        {
            if (AutomaticBackupService.Instance.IsRunning)
                throw new InvalidOperationException(Text.Get("自动备份正在进行，请稍后再试。"));
            WorkstationBackup.DemandAccess(modules, restore: archive != null);
            busy = true;
            serviceFailure = null;
            RetryServiceButton.Visibility = Visibility.Collapsed;
            Status.Visibility = Visibility.Visible;
            Status.Text = archive == null ? Text.Get("正在备份…") : previewOnly ? Text.Get("正在检查…") : Text.Get("正在恢复…");
            ExitButton.IsEnabled = false;
            StartButton.Visibility = Overview.Visibility = PreviewButton.Visibility = ExtractButton.Visibility = Visibility.Collapsed;
            Log.Visibility = Progress.Visibility = Visibility.Visible;
            if (archive == null)
            {
                await WorkstationBackup.CreateAsync(filePath, modules, ConfigHandler.GetInstance(), Report);
                manager!.Backups.Add(new MysqlBack(filePath));
                Report(Text.Format($"已生成 {filePath}"));
                Status.Text = Text.Format($"备份完成，已保存 {modules.Length} 项");
                LocateButton.Visibility = Visibility.Visible;
            }
            else
            {
                Report(Text.Format($"将恢复 {string.Join("、", items.Select(item => item.Title))}。"));
                Report(Impact);
                await WorkstationBackup.RestoreAsync(archive, modules, ConfigHandler.GetInstance(), Report, previewOnly, retry);
                if (previewOnly)
                {
                    Status.Text = Text.Get("检查完成。请核对外部依赖，返回概览后再确认恢复。");
                    return;
                }
                Status.Text = Text.Get("备份内容已全部恢复");
                Report(Text.Get("请重启 ColorVision，并核对设备、校正、模板和服务状态后再开测。"));
                RestartButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            if (!busy)
            {
                MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            Report(ex.Message);
            if (previewOnly)
            {
                Status.Text = Text.Get("检查未通过，本次没有执行恢复。");
                return;
            }
            if (ex is MySqlLocalServicesManager.ServiceRecoveryException failure)
            {
                serviceFailure = failure;
                RetryServiceButton.Visibility = Visibility.Visible;
                Report(Text.Get("重试将先恢复服务，再继续写入剩余设置，不会重复执行 SQL。"));
            }
            Status.Text = archive == null ? Text.Get("备份未完成") : Text.Get("恢复未完成，请先检查以上记录，已完成的操作不会自动撤销。");
        }
        finally
        {
            if (busy)
            {
                busy = false;
                Progress.Visibility = Visibility.Collapsed;
                CopyButton.Visibility = Visibility.Visible;
                ExitButton.IsEnabled = true;
                ExitButton.Content = Text.Get("关闭");
                if (previewOnly) BackButton.Visibility = Visibility.Visible;
            }
        }
    }

    private static void DemandDatabaseAccess() =>
        AccessControl.Demand("maintenance.database.open", PermissionMode.Administrator, "application");

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (busy || archive == null) return;
        Log.Clear();
        Log.Visibility = CopyButton.Visibility = BackButton.Visibility = Visibility.Collapsed;
        Overview.Visibility = PreviewButton.Visibility = StartButton.Visibility = Visibility.Visible;
        if (!archive.IsLegacy && sql != null) ExtractButton.Visibility = Visibility.Visible;
        ExitButton.Content = Text.Get("取消");
        UpdateOverview();
    }

    private async void RetryService_Click(object sender, RoutedEventArgs e)
    {
        if (serviceFailure is { } failure) await RunAsync(false, failure);
    }

    private void Report(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => Report(message));
            return;
        }
        Log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        Log.ScrollToEnd();
    }

    private async void Extract_Click(object sender, RoutedEventArgs e)
    {
        if (busy || archive == null || sql == null) return;
        var dialog = new SaveFileDialog { OverwritePrompt = false, Filter = "SQL (*.sql)|*.sql", FileName = Path.GetFileNameWithoutExtension(filePath) + ".sql" };
        if (dialog.ShowDialog(this) != true) return;
        if (File.Exists(dialog.FileName))
        {
            MessageBox.Show(this, Text.Get("为保留已有文件，请选择一个新的 SQL 文件名。"), Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            DemandDatabaseAccess();
            busy = true;
            ExtractButton.IsEnabled = ExitButton.IsEnabled = PreviewButton.IsEnabled = StartButton.IsEnabled = Overview.IsEnabled = false;
            Status.Visibility = Visibility.Visible;
            Status.Text = Text.Get("正在校验并提取 SQL…");
            string path = dialog.FileName;
            await Task.Run(() => archive.Extract(sql, path));
            MessageBox.Show(this, Text.Format($"SQL 已提取到 {path}"), Title);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            busy = false;
            ExtractButton.IsEnabled = ExitButton.IsEnabled = Overview.IsEnabled = true;
            UpdateOverview();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (busy) e.Cancel = true;
    }

    private void Restart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Process.Start(Path.ChangeExtension(Application.ResourceAssembly.Location, ".exe"), "-r") == null)
                throw new InvalidOperationException(Text.Get("无法启动 ColorVision。"));
            Application.Current.Shutdown();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void Locate_Click(object sender, RoutedEventArgs e) => PlatformHelper.OpenFolderAndSelectFile(filePath);
    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Log.Text); }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
}
