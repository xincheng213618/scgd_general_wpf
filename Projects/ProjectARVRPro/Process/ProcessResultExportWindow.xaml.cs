using ColorVision.Themes;
using ColorVision.UI;
using Microsoft.Win32;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace ProjectARVRPro.Process;

public partial class ProcessResultExportWindow : Window
{
    internal ProcessResultExportWindow(ProcessMeta meta, string code)
    {
        InitializeComponent();
        this.ApplyCaption();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        SourceName.Text = string.IsNullOrWhiteSpace(meta.Name) || meta.Name == meta.FlowTemplate
            ? meta.FlowTemplate : $"{meta.Name} · {meta.FlowTemplate}";
        ProcessName.Text = meta.ProcessTypeName;
        CodeBox.Text = code;
        if (ConfigService.Instance?.GetRequiredService<ViewResultManagerConfig>().UseLegacyARVROutput == true)
            LegacyWarning.Visibility = Visibility.Visible;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(CodeBox.Text);
            ShowFeedback(DisplayText.Get("解析代码已复制。"));
        }
        catch (ExternalException)
        {
            ShowFeedback(DisplayText.Get("无法写入剪贴板，请稍后重试。"), error: true);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = $"{ProcessName.Text}Result.cs",
            DefaultExt = ".cs",
            Filter = "C# (*.cs)|*.cs"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            AtomicResultFile.Write(dialog.FileName, path => File.WriteAllText(path, CodeBox.Text, Encoding.UTF8));
            ShowFeedback(DisplayText.Format($"已保存到 {dialog.FileName}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowFeedback(DisplayText.Format($"保存失败：{ex.Message}"), error: true);
        }
    }

    private void ShowFeedback(string message, bool error = false)
    {
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, error ? "CV.Status.Error" : "CV.Status.Success");
        Feedback.Text = message;
    }
}
