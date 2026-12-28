using ColorVision.Rbac.CloudDrive;
using ProjectARVRPro.AlgorithmEvidence;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ProjectARVRPro;

internal static class ResultImageUploadMenu
{
    internal static MenuItem Create(Selector results)
    {
        var upload = new MenuItem { Header = DisplayText.Get("上传原图并分享（公开 24 小时）"), IsEnabled = false };
        ToolTipService.SetShowOnDisabled(upload, true);
        int version = 0;
        EvidenceFile? sourceFile = null;

        // A live result can change SelectedItem while the operator is looking at the menu.
        results.ContextMenuOpening += async (_, e) =>
        {
            int current = ++version;
            sourceFile = null;
            upload.IsEnabled = false;
            upload.ToolTip = DisplayText.Get("这条记录的原图和备用原图均不可用。");
            object? target = results.SelectedItem;
            if (e.CursorLeft >= 0)
            {
                if (e.OriginalSource is not DependencyObject source) return;
                target = (ItemsControl.ContainerFromElement(results, source) as FrameworkElement)?.DataContext;
            }
            if (target is not ProjectARVRReuslt record) return;
            var sources = ArvrEvidenceImages.GetSources(record, static _ => true);
            if (sources.Count == 0) return;
            var file = await Task.Run(() => sources.Select(source => EvidenceFile.Find(source.FilePath)).FirstOrDefault(f => f != null));
            if (current != version || file == null) return;
            if (!file.LastWriteTicks.HasValue)
            {
                upload.ToolTip = DisplayText.Get("当前为缓存图像，磁盘文件缺失或版本不符，无法上传。");
                return;
            }
            sourceFile = file;
            upload.ToolTip = file.Path + Environment.NewLine + DisplayText.Get("只上传当前原图，生成有效期 24 小时的公开分享链接");
            upload.IsEnabled = true;
        };

        upload.Click += async (_, _) =>
        {
            if (sourceFile is not { LastWriteTicks: long ticks } file) return;
            try
            {
                if (await Task.Run(() => EvidenceFile.Find(file.Path)) != file)
                    throw new IOException(DisplayText.Get("当前原图文件不存在或已变化，请重新选择图像。"));
                var manager = CloudDriveManager.Instance;
                var item = manager.QueueFile(file.Path, file.Length, ticks);
                CloudDriveWindow.ShowTransfer(item);
                await manager.UploadAsync(item);
                // Keep a hidden transfer in the background when it finishes.
                if (item.IsComplete && !manager.IsBusy && Application.Current != null)
                    Application.Current.Windows.OfType<CloudDriveWindow>().FirstOrDefault(w => w.IsActive)?.SelectTransfer(item);
            }
            catch (Exception ex)
            {
                MessageBox.Show(Window.GetWindow(results), DisplayText.Format($"上传原图失败：{ex.Message}"), "ColorVision",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        return upload;
    }
}
