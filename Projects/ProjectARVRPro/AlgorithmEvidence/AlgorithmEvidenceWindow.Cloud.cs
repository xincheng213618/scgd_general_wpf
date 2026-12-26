using ColorVision.Rbac.CloudDrive;
using System.ComponentModel;
using System.Windows;

namespace ProjectARVRPro.AlgorithmEvidence;

public partial class AlgorithmEvidenceWindow
{
    private CloudDriveManager? _cloud;
    private CloudDriveItem? _transfer;
    private bool _uploading;

    private void UpdateUploadActions()
    {
        bool enabled = !_uploading && _validation == null && _browse == null && HasImage && _file!.LastWriteTicks.HasValue;
        QueueButton.IsEnabled = UploadCurrentImageButton.IsEnabled = enabled;
        string? warning = _file?.CacheVersion.HasValue == true ? DisplayText.Get("当前为缓存图像，磁盘文件缺失或版本不符，无法上传。") : null;
        UploadCurrentImageButton.ToolTip = warning ?? DisplayText.Get("只上传当前原图，生成有效期 24 小时的公开分享链接");
        QueueButton.ToolTip = warning ?? DisplayText.Get("仅加入云盘队列，稍后手动上传");
    }

    private void OpenCloudDrive_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_transfer == null) CloudDriveWindow.ShowCloudDrive();
            else CloudDriveWindow.ShowTransfer(_transfer);
        }
        catch (Exception ex) { StatusText.Text = DisplayText.Format($"打开云盘失败：{ex.Message}"); }
    }

    private void Queue_Click(object sender, RoutedEventArgs e) => QueueCurrentImage();

    private void TransferChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed || _transfer is not { } item) return;
        CopyLinkButton.Visibility = item.CanShare ? Visibility.Visible : Visibility.Collapsed;
        UploadProgress.Visibility = item.HasUploadProgress ? Visibility.Visible : Visibility.Collapsed;
        UploadProgress.Value = item.Progress;
        if (item.IsComplete)
        {
            UploadStatus.Text = $"{item.DisplayName}  ·  {(item.CanShare ? item.Detail : DisplayText.Get("分享已过期"))}";
            return;
        }
        string detail = item.HasUploadMessage ? item.UploadMessage : item.HasUploadProgress
            ? $"{item.ProgressText}  ·  {item.CurrentSpeedText}  {item.RemainingTimeText}" : item.Detail;
        UploadStatus.Text = $"{item.DisplayName}  ·  {item.Status}  ·  {detail}";
    }

    private void DismissUpload_Click(object sender, RoutedEventArgs e) => UploadPanel.Visibility = Visibility.Collapsed;

    private bool QueueCurrentImage()
    {
        if (_uploading || _validation != null || _browse != null) return false;
        if (_file is not { LastWriteTicks: long lastWrite } source || CurrentSourcePath == null)
        {
            StatusText.Text = DisplayText.Get("当前原图文件不存在或已变化，请重新选择图像。");
            return false;
        }
        try
        {
            _cloud ??= CloudDriveManager.Instance;
            CloudDriveItem item = _cloud.QueueFile(source.Path, source.Length, lastWrite);
            if (_transfer != null) _transfer.PropertyChanged -= TransferChanged;
            _transfer = item;
            // Also follow a queued file if the operator starts or resumes it from Cloud Drive.
            item.PropertyChanged += TransferChanged;
            UploadPanel.Visibility = Visibility.Visible;
            UploadProgress.Visibility = CopyLinkButton.Visibility = Visibility.Collapsed;
            UploadStatus.Text = _cloud.IsBusy
                ? DisplayText.Format($"云盘忙，{item.DisplayName} 已在队列中。当前任务结束后可在云盘继续上传。")
                : DisplayText.Format($"已在云盘队列中 · {item.DisplayName}") + $"  ·  {item.SizeText}";
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = DisplayText.Format($"添加原图到云盘失败：{ex.Message}");
            return false;
        }
    }

    private async void UploadCurrentImage_Click(object sender, RoutedEventArgs e)
    {
        if (!QueueCurrentImage() || _cloud is not { IsIdle: true } manager || _transfer is not { } item) return;
        _uploading = true;
        UpdateUploadActions();
        PauseUploadButton.Visibility = Visibility.Visible;
        DismissUploadButton.Visibility = Visibility.Collapsed;
        UploadStatus.Text = DisplayText.Format($"正在连接云盘 · {item.DisplayName}");

        try
        {
            await manager.UploadAsync(item);
            if (_closed) return;
            if (!item.IsComplete && !item.HasUploadMessage) UploadStatus.Text = $"{item.DisplayName}  ·  {manager.Status}";
        }
        catch (Exception ex) { if (!_closed) UploadStatus.Text = ex.Message; }
        finally
        {
            _uploading = false;
            if (!_closed)
            {
                DismissUploadButton.Visibility = Visibility.Visible;
                PauseUploadButton.Visibility = Visibility.Collapsed;
                UpdateUploadActions();
            }
        }
    }

    private void PauseUpload_Click(object sender, RoutedEventArgs e)
    {
        if (_uploading) _cloud?.Pause();
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (_transfer is not { CanShare: true } item)
        {
            CopyLinkButton.Visibility = Visibility.Collapsed;
            UploadStatus.Text = DisplayText.Get("分享已过期");
            return;
        }
        try
        {
            Clipboard.SetText(item.ShareUrl);
            UploadStatus.Text = DisplayText.Format($"已复制分享链接 · {item.DisplayName}");
        }
        catch (Exception ex) { UploadStatus.Text = ex.Message; }
    }
}
