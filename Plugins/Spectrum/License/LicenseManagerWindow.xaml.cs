using LocalizedText = global::Spectrum.DisplayText;
using ColorVision.UI.Menus;
using cvColorVision;
using Microsoft.Win32;
using Spectrum.Menus;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Spectrum.License;

public class MenuLicenseManager : SpectrumMenuIBase
{
    public override string OwnerGuid => MenuItemConstants.Help;
    public override int Order => 10003;
    public override string Header => LocalizedText.Get("许可证管理");

    public override void Execute()
    {
        new LicenseManagerWindow { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
    }
}

internal sealed record LicenseFileItem(string FilePath, long FileSize, DateTime ModifiedAt, SpectrumLicenseContents? Contents, bool IsReadable)
{
    public string FileName => Path.GetFileName(FilePath);
    public string FileSizeDisplay => FileSize < 1024 ? $"{FileSize} B" : $"{FileSize / 1024.0:F1} KB";
    public string ModifiedAtDisplay => ModifiedAt.ToString("yyyy-MM-dd HH:mm:ss");
    public string StatusDisplay
    {
        get
        {
            if (!IsReadable) return LocalizedText.Get("无法读取");
            if (Contents == null) return LocalizedText.Get("格式无效");
            return LocalizedText.Get(Contents.IsExpired(DateTime.Now) ? "已过期" : "未到期");
        }
    }
    public Brush StatusBrush => Contents == null ? Brushes.Gray : Contents.IsExpired(DateTime.Now) ? Brushes.Red : Brushes.Green;
}

public partial class LicenseManagerWindow : Window
{
    private const string LicenseTitle = "许可证管理";

    public LicenseManagerWindow()
    {
        InitializeComponent();
        ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
    }

    private void Window_Initialized(object sender, EventArgs e)
    {
        LicenseDirText.Text = LocalizedText.Format($"许可证目录: {SpectrumLicenseFiles.DirectoryPath}");
        LoadLicenseFiles();
    }

    private void LoadLicenseFiles()
    {
        var items = new List<LicenseFileItem>();
        try
        {
            var folder = new DirectoryInfo(SpectrumLicenseFiles.DirectoryPath);
            if (folder.Exists)
            {
                foreach (var file in folder.EnumerateFiles("*.lic").OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
                {
                    SpectrumLicenseContents? contents = null;
                    bool isReadable = true;
                    try
                    {
                        if (SpectrumLicenseContents.TryParse(File.ReadAllText(file.FullName), out var parsed))
                            contents = parsed;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { isReadable = false; }
                    items.Add(new LicenseFileItem(file.FullName, file.Length, file.LastWriteTime, contents, isReadable));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage(ex.Message, MessageBoxImage.Error);
        }
        LicenseListView.ItemsSource = items;
    }

    private void LicenseListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LicenseListView.SelectedItem is not LicenseFileItem item)
        {
            DetailPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var details = new StringBuilder();
        details.AppendLine(item.FileName);
        if (item.Contents is { } contents)
        {
            details.AppendLine(LocalizedText.Format($"设备型号: {contents.DeviceModel}"));
            if (!string.IsNullOrWhiteSpace(contents.Licensee))
                details.AppendLine(LocalizedText.Format($"被许可人: {contents.Licensee}"));
            if (!string.IsNullOrWhiteSpace(contents.IssuingAuthority))
                details.AppendLine(LocalizedText.Format($"签发机构: {contents.IssuingAuthority}"));
            if (contents.IssueDate is { } issueDate)
                details.AppendLine(LocalizedText.Format($"签发日期: {issueDate.LocalDateTime:yyyy-MM-dd}"));
            details.AppendLine(LocalizedText.Format($"到期时间: {contents.Expiry.LocalDateTime:yyyy-MM-dd HH:mm:ss}"));
        }
        details.Append(LocalizedText.Format($"状态: {item.StatusDisplay}"));
        DetailText.Text = details.ToString();
        DetailPanel.Visibility = Visibility.Visible;
    }

    private void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "License (*.lic;*.zip)|*.lic;*.zip",
            Multiselect = true,
            Title = LocalizedText.Get("选择许可证文件")
        };
        if (dialog.ShowDialog(this) != true) return;

        IReadOnlyList<SpectrumLicenseImport> licenses;
        try { licenses = SpectrumLicenseFiles.ReadImportFiles(dialog.FileNames); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowMessage(ex.Message, MessageBoxImage.Error);
            return;
        }

        int expired = licenses.Count(item => item.Contents.IsExpired(DateTime.Now));
        var preview = LocalizedText.Format($"确认导入 {licenses.Count} 个许可证？同名文件会被替换。");
        if (expired > 0)
            preview += Environment.NewLine + LocalizedText.Format($"其中 {expired} 个许可证已过期。");
        if (MessageBox.Show(this, preview, LocalizedText.Get("导入确认"), MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var failures = new List<string>();
        foreach (var license in licenses)
        {
            try { SpectrumLicenseFiles.Save(license); }
            catch (UnauthorizedAccessException)
            {
                failures.Add(LocalizedText.Format($"无法写入 {license.FileName}。请使用有安装目录写权限的账户运行 Spectrum。"));
            }
            catch (IOException ex)
            {
                failures.Add($"{license.FileName} · {ex.Message}");
            }
        }

        LoadLicenseFiles();
        string summary = LocalizedText.Format($"已保存 {licenses.Count - failures.Count} 个许可证，失败 {failures.Count} 个。");
        if (failures.Count > 0)
            summary += Environment.NewLine + string.Join(Environment.NewLine, failures);
        ShowMessage(summary, failures.Count == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (LicenseListView.SelectedItem is not LicenseFileItem item
            || MessageBox.Show(this, LocalizedText.Format($"确认删除许可证 {item.FileName}?"),
                LocalizedText.Get("删除确认"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;

        try { File.Delete(item.FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage(ex.Message, MessageBoxImage.Error);
        }
        LoadLicenseFiles();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => LoadLicenseFiles();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ShowMessage(string message, MessageBoxImage image) =>
        MessageBox.Show(this, message, LocalizedText.Get(LicenseTitle), MessageBoxButton.OK, image);
}
