using LocalizedText = global::ProjectARVRPro.DisplayText;
using ColorVision.Common.Utilities;
using ColorVision.UI;
using ColorVision.UI.Marketplace;
using log4net;
using ProjectARVRPro.PluginConfig;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace ProjectARVRPro.Integration;

public partial class IntegrationDemoPanel : UserControl
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(IntegrationDemoPanel));
    private readonly IntegrationDemoReleaseClient _releaseClient = new();
    private readonly string _downloadDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "ColorVision",
        "ProjectARVRPro.IntegrationDemo");
    private CancellationTokenSource? _metadataCancellation;
    private IntegrationDemoReleaseInfo? _latestRelease;
    private bool _metadataLoaded;
    private bool _isDownloading;

    public IntegrationDemoPanel()
    {
        InitializeComponent();
    }

    private void UserControl_Loaded(object sender, RoutedEventArgs e)
    {
        Version? version = typeof(ProjectARVRLitePlugin).Assembly.GetName().Version;
        CurrentPluginVersionText.Text = version?.ToString() ?? LocalizedText.Get("未知");
        OutputModeText.Text = ViewResultManager.GetInstance().Config.UseLegacyARVROutput ? LocalizedText.Get("Legacy 扁平结果") : LocalizedText.Get("标准嵌套结果");
        ServiceUrlText.Text = MarketplaceConfig.ServiceBaseUrl;
        RunAllCommandTextBox.Text = "ProjectARVRPro.IntegrationDemo.exe --host <ColorVision-IP> --port 6666 --sn SN001 --mode runall";
        ParseCommandTextBox.Text = "ProjectARVRPro.IntegrationDemo.exe --parse-file Samples\\project-arvr-result.json";
        if (IsVisible)
            _ = RefreshReleaseAsync(force: false);
    }

    private void UserControl_Unloaded(object sender, RoutedEventArgs e)
    {
        _metadataCancellation?.Cancel();
        _metadataCancellation = null;
        CommandFeedback.Text = string.Empty;
    }

    private void UserControl_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded && IsVisible)
            _ = RefreshReleaseAsync(force: false);
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshReleaseAsync(force: true);
    }

    private async Task RefreshReleaseAsync(bool force)
    {
        if (_metadataCancellation != null || _isDownloading || (!force && _metadataLoaded))
            return;

        using var request = new CancellationTokenSource();
        _metadataCancellation = request;
        _metadataLoaded = false;
        _latestRelease = null;
        Activity.Visibility = Visibility.Visible;
        RefreshButton.IsEnabled = false;
        DownloadButton.IsEnabled = false;
        CopyDownloadLinkButton.IsEnabled = false;
        LatestVersionText.Text = string.Empty;
        ReleaseDetails.Visibility = Visibility.Collapsed;
        SetStatus(LocalizedText.Get("正在检查 Demo 最新版本…"));

        try
        {
            IntegrationDemoReleaseInfo release = await _releaseClient.GetLatestAsync(request.Token);
            if (request.IsCancellationRequested) return;
            _latestRelease = release;
            _metadataLoaded = true;
            LatestVersionText.Text = release.Version;
            VerifiedPluginVersionText.Text = string.IsNullOrWhiteSpace(release.VerifiedProjectARVRProVersion) ? LocalizedText.Get("未注明") : release.VerifiedProjectARVRProVersion;
            ProtocolVersionText.Text = release.ProtocolVersion;
            RuntimeText.Text = string.IsNullOrWhiteSpace(release.RequiresDotNetFramework) ? ".NET Framework 4.8" : ".NET Framework " + release.RequiresDotNetFramework;
            ReleaseNotesText.Text = string.IsNullOrWhiteSpace(release.ReleaseNotes) ? LocalizedText.Get("本版本未提供更新说明。") : release.ReleaseNotes;
            ReleaseDetails.Visibility = Visibility.Visible;
            SetStatus(LocalizedText.Format($"可下载 {release.FileName}（{FormatBytes(release.SizeBytes)}），下载后将自动校验 SHA-256。"));
            DownloadButton.IsEnabled = !_isDownloading;
            CopyDownloadLinkButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            // 仅离开页面会主动取消。下载服务超时也会抛出 OperationCanceledException，需要显示重试提示。
            if (request.IsCancellationRequested) return;
            LatestVersionText.Text = LocalizedText.Get("暂不可用");
            SetStatus(LocalizedText.Get("未能获取 Demo 发布信息。可能尚未发布，或当前无法连接下载服务。"), error: true);
            Log.Warn("获取 ProjectARVRPro IntegrationDemo 发布信息失败。", ex);
        }
        finally
        {
            if (_metadataCancellation == request)
            {
                _metadataCancellation = null;
                Activity.Visibility = Visibility.Hidden;
                RefreshButton.IsEnabled = true;
            }
        }
    }

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
            return;
        if (_latestRelease == null)
        {
            await RefreshReleaseAsync(force: true);
            if (_latestRelease == null)
                return;
        }

        IntegrationDemoReleaseInfo release = _latestRelease;
        string downloadUrl = _releaseClient.GetDownloadUrl(release);
        IDownloadService? downloadService = AssemblyHandler.GetInstance().LoadImplementations<IDownloadService>().FirstOrDefault();
        if (downloadService == null)
        {
            SetStatus(LocalizedText.Get("下载服务不可用，请复制下载链接后在浏览器中打开。"), error: true);
            return;
        }

        SetDownloading(true);
        SetStatus(LocalizedText.Format($"正在下载 {release.FileName}…"));
        try
        {
            Directory.CreateDirectory(_downloadDirectory);
            downloadService.ShowDownloadWindow();
            downloadService.Download(downloadUrl, _downloadDirectory, DownloadFileConfig.Instance.Authorization, filePath =>
            {
                _ = Dispatcher.InvokeAsync(async () => await HandleDownloadCompletedAsync(filePath, release));
            });
        }
        catch (Exception ex)
        {
            SetDownloading(false);
            SetStatus(LocalizedText.Get("启动 Demo 下载失败：") + ex.Message, error: true);
            Log.Error("启动 ProjectARVRPro IntegrationDemo 下载失败。", ex);
        }
    }

    private async Task HandleDownloadCompletedAsync(string? filePath, IntegrationDemoReleaseInfo release)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                SetStatus(LocalizedText.Get("Demo 下载失败，请检查下载窗口和网络状态后重试。"), error: true);
                return;
            }

            SetStatus(LocalizedText.Get("下载完成，正在校验文件…"));
            (bool IsValid, string Error) verification = await Task.Run(() =>
            {
                bool isValid = IntegrationDemoReleaseClient.VerifyPackage(filePath, release, out string error);
                return (isValid, error);
            });
            if (!verification.IsValid)
            {
                TryDeleteInvalidDownload(filePath);
                SetStatus(LocalizedText.Get("Demo 文件校验失败：") + verification.Error, error: true);
                return;
            }

            SetStatus(LocalizedText.Format($"Demo {release.Version} 下载并校验完成：{filePath}"));
            PlatformHelper.OpenFolder(Path.GetDirectoryName(filePath));
        }
        catch (Exception ex)
        {
            SetStatus(LocalizedText.Get("处理 Demo 下载文件失败：") + ex.Message, error: true);
            Log.Error("处理 ProjectARVRPro IntegrationDemo 下载文件失败。", ex);
        }
        finally
        {
            SetDownloading(false);
        }
    }

    private void SetDownloading(bool busy)
    {
        _isDownloading = busy;
        Activity.Visibility = busy ? Visibility.Visible : Visibility.Hidden;
        RefreshButton.IsEnabled = !busy;
        DownloadButton.IsEnabled = !busy && _latestRelease != null;
    }

    private void SetStatus(string message, bool error = false)
    {
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "CV.Status.Error" : "CV.Text.Secondary");
        StatusText.Text = message;
    }

    private void CopyDownloadLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_latestRelease == null)
            return;

        CopyText(_releaseClient.GetDownloadUrl(_latestRelease), LocalizedText.Get("Demo 下载链接已复制。"), StatusText);
    }

    private void OpenDownloadDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_downloadDirectory);
        PlatformHelper.OpenFolder(_downloadDirectory);
    }

    private void CopyCommandButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: string command })
            CopyText(command, LocalizedText.Get("命令已复制。"), CommandFeedback);
    }

    private static void CopyText(string text, string confirmation, TextBlock feedback)
    {
        try
        {
            Clipboard.SetText(text);
            feedback.SetResourceReference(TextBlock.ForegroundProperty, "CV.Status.Success");
            feedback.Text = confirmation;
        }
        catch (ExternalException)
        {
            feedback.SetResourceReference(TextBlock.ForegroundProperty, "CV.Status.Error");
            feedback.Text = LocalizedText.Get("无法写入剪贴板，请稍后重试。");
        }
    }

    private static void TryDeleteInvalidDownload(string filePath)
    {
        try
        {
            File.Delete(filePath);
        }
        catch (Exception ex)
        {
            Log.Warn($"删除校验失败的 Demo 下载文件失败：{filePath}", ex);
        }
    }

    private static string FormatBytes(long sizeBytes)
    {
        if (sizeBytes >= 1024L * 1024L)
            return $"{sizeBytes / (1024d * 1024d):0.##} MB";
        if (sizeBytes >= 1024L)
            return $"{sizeBytes / 1024d:0.##} KB";
        return $"{sizeBytes} B";
    }
}
