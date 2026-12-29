using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using Microsoft.Win32;
using ScottPlot;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.Engine.Services.Devices.Spectrum.Correction;

public partial class SpectrumCorrectionWindow : Window
{
    private readonly SpectrumCorrectionHost _host;
    private readonly CancellationTokenSource _lifetimeCts;
    private SpectrumMeasurementSnapshot? _snapshot;
    private ServiceSpectrumMeasurement? _measurement;
    private MagnitudeCalibrationFile? _currentFile;
    private bool _showingPreview;
    private string? _generatedFilePath;
    private string? _generatedMagnitudeSha256;
    private string _sourceMagnitudeSha256 = string.Empty;
    private bool _operationInProgress;

    public ObservableCollection<SpectrumTableRow> StandardRows { get; } = [];
    public ObservableCollection<SpectrumTableRow> MeasuredRows { get; } = [];

    public SpectrumCorrectionWindow(SpectrumCorrectionHost host, CancellationToken cancellationToken)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        InitializeComponent();
        ThemeManagerExtensions.ApplyCaption(this);
        if (host.IsLocal)
        {
            ApplyButton.Content = EngineLocalization.Get("应用 DAT");
            ApplyButton.ToolTip = null;
        }
        DataContext = this;
        StandardRows.CollectionChanged += StandardRows_CollectionChanged;
        InitializePlot();
        SetBusy(false);
    }

    private void InitializePlot()
    {
        string fontName = Fonts.Detect(EngineLocalization.Get("标准光谱 / 实测光谱 / 校正预测"));
        PreviewPlot.Plot.XLabel(EngineLocalization.Get("波长 (nm)"));
        PreviewPlot.Plot.YLabel(Properties.Resources.AbsoluteSpectrum);
        PreviewPlot.Plot.Axes.Left.Label.FontName = fontName;
        PreviewPlot.Plot.Axes.Bottom.Label.FontName = fontName;
        PreviewPlot.Plot.Axes.Left.Label.FontSize = 14;
        PreviewPlot.Plot.Legend.FontName = fontName;
        PreviewPlot.Plot.Legend.FontSize = 15;
        ApplyPlotTheme(ThemeManager.Current.CurrentUITheme);
        ThemeManager.Current.CurrentUIThemeChanged += ApplyPlotTheme;
    }

    private void ApplyPlotTheme(Theme theme)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => ApplyPlotTheme(theme));
            return;
        }
        SpectrumPlotStyle.ApplyTheme(PreviewPlot.Plot, theme == Theme.Dark);
        PreviewPlot.Refresh();
    }

    private async void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;

        try
        {
            ClearCapturedMeasurement();
            SetBusy(true, EngineLocalization.Get("正在采集实测光谱……"));
            SpectrumMeasurementSnapshot snapshot = await _host.CaptureAsync(_lifetimeCts.Token);
            _lifetimeCts.Token.ThrowIfCancellationRequested();

            ServiceSpectrumMeasurement measurement = new(
                snapshot.StartWavelength,
                snapshot.EndWavelength,
                snapshot.Interval,
                snapshot.RelativeSpectrum,
                snapshot.AbsoluteScale);

            if (string.IsNullOrWhiteSpace(snapshot.MagnitudeFilePath))
                throw new InvalidOperationException(EngineLocalization.Get("当前标定组没有幅值标定文件路径。"));
            if (!File.Exists(snapshot.MagnitudeFilePath))
                throw new FileNotFoundException(EngineLocalization.Get("找不到服务本次测量使用的幅值标定文件。"), snapshot.MagnitudeFilePath);

            using var source = new FileStream(snapshot.MagnitudeFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            MagnitudeCalibrationFile currentFile = MagnitudeCalibrationFile.Load(snapshot.MagnitudeFilePath);
            string actualHash = Convert.ToHexString(SHA256.HashData(source));
            if (!string.IsNullOrWhiteSpace(snapshot.MagnitudeFileSha256)
                && !string.Equals(actualHash, snapshot.MagnitudeFileSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(EngineLocalization.Get("当前 DAT 已在采集后发生变化。请重新采集，确保实测数据和旧系数来自同一份文件。"));
            }

            SpectrumSeries measured = measurement.ToAbsoluteSpectrum();
            _snapshot = snapshot;
            _measurement = measurement;
            _currentFile = currentFile;
            _sourceMagnitudeSha256 = actualHash;

            DeviceText.Text = EmptyAsDash(snapshot.DeviceCode);
            SerialNumberText.Text = EmptyAsDash(snapshot.SerialNumber);
            CalibrationGroupText.Text = EmptyAsDash(snapshot.CalibrationGroupName);
            ResultText.Text = $"#{snapshot.ResultId} · {snapshot.MeasuredAt:yyyy-MM-dd HH:mm:ss}";
            MagnitudeFileText.Text = Path.GetFileName(snapshot.MagnitudeFilePath);
            MagnitudeFileText.ToolTip = snapshot.MagnitudeFilePath;
            MeasuredBrightnessTextBox.Text = double.IsFinite(snapshot.PhotometricValue)
                ? snapshot.PhotometricValue.ToString("G10", CultureInfo.CurrentCulture)
                : "—";
            UpdateBrightnessRatio();
            PopulateMeasuredRows(measured);
            PlotMeasurementOnly(measured, measurement.Interval);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            StatusText.Text = EngineLocalization.Get("采集已取消。");
        }
        catch (Exception ex)
        {
            ShowError("采集实测数据失败", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void PopulateMeasuredRows(SpectrumSeries spectrum)
    {
        MeasuredRows.Clear();
        for (int index = 0; index < spectrum.Count; index++)
            MeasuredRows.Add(new SpectrumTableRow(spectrum.Wavelengths[index], spectrum.Values[index]));
    }

    private void ImportStandardButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = EngineLocalization.Get("导入标准绝对光谱"),
            Filter = EngineLocalization.Get("光谱数据 (*.csv;*.txt;*.dat)|*.csv;*.txt;*.dat|所有文件 (*.*)|*.*"),
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            SetStandardSpectrum(SpectrumTextParser.Parse(File.ReadAllText(dialog.FileName)));
            StatusText.Text = EngineLocalization.Format($"已导入 {StandardRows.Count} 个标准谱点：{dialog.FileName}");
        }
        catch (Exception ex)
        {
            ShowError("导入标准光谱失败", ex);
        }
    }

    private void StandardDataGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control)
            return;

        e.Handled = true;
        PasteStandardSpectrum();
    }

    private void PasteStandardButton_Click(object sender, RoutedEventArgs e) => PasteStandardSpectrum();

    private void PasteStandardSpectrum()
    {
        try
        {
            if (!Clipboard.ContainsText())
                throw new FormatException(EngineLocalization.Get("剪贴板中没有文本数据。"));
            SetStandardSpectrum(SpectrumTextParser.Parse(Clipboard.GetText()));
            StatusText.Text = EngineLocalization.Format($"已从剪贴板粘贴 {StandardRows.Count} 个标准谱点。");
        }
        catch (Exception ex)
        {
            ShowError("粘贴标准光谱失败", ex);
        }
    }

    private void SetStandardSpectrum(SpectrumSeries spectrum)
    {
        StandardRows.Clear();
        for (int index = 0; index < spectrum.Count; index++)
            StandardRows.Add(new SpectrumTableRow(spectrum.Wavelengths[index], spectrum.Values[index]));
        InvalidateCorrectionOutput();
    }

    private void StandardRows_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (SpectrumTableRow row in e.OldItems)
                row.PropertyChanged -= StandardRow_PropertyChanged;
        }
        if (e.NewItems != null)
        {
            foreach (SpectrumTableRow row in e.NewItems)
                row.PropertyChanged += StandardRow_PropertyChanged;
        }
        InvalidateCorrectionOutput();
    }

    private void StandardRow_PropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        InvalidateCorrectionOutput();

    private void ClearStandardButton_Click(object sender, RoutedEventArgs e)
    {
        StandardRows.Clear();
        InvalidateCorrectionOutput();
        StatusText.Text = EngineLocalization.Get("标准光谱已清空。");
    }

    private void PreviewButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ShowPreview();
        }
        catch (Exception ex)
        {
            ShowError("无法计算校正预览", ex);
        }
    }

    private void GenerateButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SpectrumCorrectionResult result = ShowPreview();

            string sourcePath = _snapshot!.MagnitudeFilePath;
            string sourceDirectory = Path.GetDirectoryName(sourcePath) ?? AppContext.BaseDirectory;
            string sourceName = Path.GetFileNameWithoutExtension(sourcePath);
            string suffix = result.Mode == SpectrumCorrectionMode.BrightnessOnly ? "brightness" : "spectrum";
            var dialog = new SaveFileDialog
            {
                Title = EngineLocalization.Get("保存新幅值标定文件"),
                Filter = EngineLocalization.Get("幅值标定文件 (*.dat)|*.dat"),
                InitialDirectory = sourceDirectory,
                FileName = $"{sourceName}_{suffix}_{DateTime.Now:yyyyMMdd_HHmmss}.dat",
                AddExtension = true,
                DefaultExt = ".dat",
                OverwritePrompt = false,
            };
            if (dialog.ShowDialog(this) != true)
                return;

            string savedPath = result.CorrectedFile.SaveNew(dialog.FileName, out string sha256);
            _generatedFilePath = savedPath;
            _generatedMagnitudeSha256 = sha256;
            GeneratedFileText.Text = EngineLocalization.Format($"已生成：{savedPath}");
            UpdateActions();
            StatusText.Text = EngineLocalization.Get("新 DAT 已生成，原文件未修改。") + BuildFilledPointWarning(result);
        }
        catch (Exception ex)
        {
            ShowError("生成新 DAT 失败", ex);
        }
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress || _snapshot == null || string.IsNullOrWhiteSpace(_generatedFilePath))
            return;

        try
        {
            SetBusy(true, EngineLocalization.Get("正在应用新 DAT……"));
            SpectrumCorrectionApplyResult result = await _host.ApplyMagnitudeFileAsync(
                new SpectrumCorrectionApplyRequest(
                    _generatedFilePath,
                    _snapshot.CalibrationGroupName,
                    _sourceMagnitudeSha256) { ExpectedGeneratedMagnitudeSha256 = _generatedMagnitudeSha256 },
                _lifetimeCts.Token);

            if (!result.IsAccepted)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Message) ? EngineLocalization.Get("服务未能应用新 DAT。") : result.Message);

            bool restartRequested = result.Status == SpectrumCorrectionApplyStatus.RestartRequested;
            ClearCapturedMeasurement();
            GeneratedFileText.Text = string.IsNullOrWhiteSpace(result.AppliedMagnitudeFilePath)
                ? restartRequested ? EngineLocalization.Get("已应用，服务正在重启。") : EngineLocalization.Get("已应用。")
                : EngineLocalization.Format($"当前 DAT：{result.AppliedMagnitudeFilePath}");
            StatusText.Text = string.IsNullOrWhiteSpace(result.Message)
                ? restartRequested
                    ? EngineLocalization.Get("服务恢复后请重新采集验证。")
                    : EngineLocalization.Get("新 DAT 已应用。")
                : result.Message;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            StatusText.Text = EngineLocalization.Get("应用已取消。");
        }
        catch (Exception ex)
        {
            ShowError("应用新 DAT 失败", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private SpectrumCorrectionResult ShowPreview()
    {
        SpectrumCorrectionResult result = CalculateCorrection();
        PlotPreview(result);
        _showingPreview = true;
        StatusText.Text = BuildPreviewStatus(result);
        UpdateActions();
        return result;
    }

    private SpectrumCorrectionResult CalculateCorrection()
    {
        MagnitudeCalibrationFile currentFile = _currentFile
            ?? throw new InvalidOperationException(EngineLocalization.Get("请先点击“采集实测”，获取本次服务结果和当前 DAT。"));
        ServiceSpectrumMeasurement measurement = _measurement
            ?? throw new InvalidOperationException(EngineLocalization.Get("请先点击“采集实测”。"));

        if (BrightnessMode.IsChecked == true)
        {
            double target = ParsePositiveNumber(TargetBrightnessTextBox.Text, EngineLocalization.Get("目标亮度/光度值"));
            double measured = _snapshot?.PhotometricValue ?? 0;
            return SpectrumMagnitudeCorrector.CorrectBrightness(currentFile, target, measured);
        }

        CommitStandardGridEdits();
        if (StandardRows.Count < 2)
            throw new InvalidOperationException(EngineLocalization.Get("请导入、粘贴或编辑至少两个标准绝对光谱点。"));

        SpectrumSeries standard = new(
            StandardRows.Select(row => row.Wavelength).ToArray(),
            StandardRows.Select(row => row.Value).ToArray());
        return SpectrumMagnitudeCorrector.CorrectFullSpectrum(currentFile, measurement, standard);
    }

    private void CommitStandardGridEdits()
    {
        StandardDataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        StandardDataGrid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private void PlotMeasurementOnly(SpectrumSeries measured, double interval)
    {
        PreviewPlot.Plot.Clear();
        AddLine(measured.Wavelengths, measured.Values, EngineLocalization.Get("实测光谱"), System.Drawing.Color.DodgerBlue);
        FinishPlot();
        StatusText.Text = EngineLocalization.Format($"采集完成：{measured.Count} 点，{measured.StartWavelength:G6}–{measured.EndWavelength:G6} nm，间隔 {interval:G6} nm。");
    }

    private void PlotPreview(SpectrumCorrectionResult result)
    {
        if (_currentFile == null || _measurement == null)
            return;

        PreviewPlot.Plot.Clear();

        if (result.Mode == SpectrumCorrectionMode.BrightnessOnly)
        {
            SpectrumSeries measured = _measurement.ToAbsoluteSpectrum();
            double factor = result.UniformCorrectionFactor!.Value;
            double[] predicted = measured.Values.Select(value => value * factor).ToArray();
            AddLine(measured.Wavelengths, measured.Values, EngineLocalization.Get("实测光谱"), System.Drawing.Color.DodgerBlue);
            AddLine(measured.Wavelengths, predicted, EngineLocalization.Get("校正预测"), System.Drawing.Color.OrangeRed, dashed: true);
        }
        else
        {
            double[] predicted = new double[result.MeasuredValues.Count];
            for (int index = 0; index < predicted.Length; index++)
                predicted[index] = result.MeasuredValues[index] * result.CorrectionFactors[index];

            var wavelengths = _currentFile.Wavelengths;
            AddLine(wavelengths, result.MeasuredValues, EngineLocalization.Get("实测光谱"), System.Drawing.Color.DodgerBlue);
            AddLine(wavelengths, result.StandardValues, EngineLocalization.Get("标准光谱"), System.Drawing.Color.ForestGreen);
            AddLine(wavelengths, predicted, EngineLocalization.Get("校正预测"), System.Drawing.Color.OrangeRed, dashed: true);
        }

        FinishPlot();
    }

    private void AddLine(IReadOnlyList<double> xs, IReadOnlyList<double> ys, string label, System.Drawing.Color color, bool dashed = false)
    {
        var scatter = PreviewPlot.Plot.Add.Scatter(xs.ToArray(), ys.ToArray());
        scatter.LegendText = label;
        scatter.Color = ScottPlot.Color.FromColor(color);
        scatter.LineWidth = 1.7f;
        if (dashed) scatter.LinePattern = LinePattern.Dashed;
        scatter.MarkerSize = 0;
    }

    private void FinishPlot()
    {
        PreviewPlot.Plot.ShowLegend(Alignment.UpperRight);
        PreviewPlot.Plot.Axes.AutoScale();
        PreviewPlot.Refresh();
    }

    private static string BuildPreviewStatus(SpectrumCorrectionResult result)
    {
        if (result.Mode == SpectrumCorrectionMode.BrightnessOnly)
            return EngineLocalization.Get("已按目标值等比缩放，光谱形状不变。");
        return EngineLocalization.Format($"已预览 {result.CorrectionFactors.Count} 点。") + BuildFilledPointWarning(result);
    }

    private static string BuildFilledPointWarning(SpectrumCorrectionResult result) =>
        result.FilledFactorCount == 0
            ? string.Empty
            : " " + EngineLocalization.Format($"已为 {result.FilledFactorCount} 个低信号点补齐倍率。");

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;
        InvalidateCorrectionOutput();
    }

    private void CorrectionInput_Changed(object sender, TextChangedEventArgs e)
    {
        UpdateBrightnessRatio();
        InvalidateCorrectionOutput();
    }

    private void UpdateBrightnessRatio()
    {
        if (_snapshot != null
            && TryParseNumber(TargetBrightnessTextBox.Text, out double target)
            && target > 0
            && _snapshot.PhotometricValue > 0)
        {
            BrightnessRatioTextBox.Text = (target / _snapshot.PhotometricValue).ToString("G10", CultureInfo.CurrentCulture);
        }
        else
        {
            BrightnessRatioTextBox.Text = "—";
        }
    }

    private void InvalidateCorrectionOutput()
    {
        if (!_showingPreview)
            return;

        _showingPreview = false;
        _generatedFilePath = null;
        _generatedMagnitudeSha256 = null;
        GeneratedFileText.Text = string.Empty;
        if (_measurement != null)
            PlotMeasurementOnly(_measurement.ToAbsoluteSpectrum(), _measurement.Interval);
        UpdateActions();
    }

    private void ClearCapturedMeasurement()
    {
        _snapshot = null;
        _measurement = null;
        _currentFile = null;
        _sourceMagnitudeSha256 = string.Empty;
        InvalidateCorrectionOutput();
        GeneratedFileText.Text = string.Empty;
        MeasuredRows.Clear();
        MeasuredBrightnessTextBox.Text = "—";
        BrightnessRatioTextBox.Text = "—";
        ResultText.Text = string.Empty;
        PreviewPlot.Plot.Clear();
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _operationInProgress = busy;
        Modes.IsEnabled = !busy;
        MeasurementDetails.Visibility = PreviewPlot.Visibility = _measurement == null ? Visibility.Collapsed : Visibility.Visible;
        EmptyPlot.Visibility = _measurement == null && !busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateActions();
        if (status != null)
            StatusText.Text = status;
    }

    private void UpdateActions()
    {
        CaptureButton.IsEnabled = !_operationInProgress;
        PreviewButton.IsEnabled = GenerateButton.IsEnabled = !_operationInProgress && _measurement != null;
        ApplyButton.IsEnabled = !_operationInProgress && _generatedFilePath != null;
        Button next = _measurement == null ? CaptureButton : !_showingPreview ? PreviewButton
            : _generatedFilePath == null ? GenerateButton : ApplyButton;
        foreach (var button in new[] { CaptureButton, PreviewButton, GenerateButton, ApplyButton })
            button.Style = (Style)FindResource(button == next ? "PrimaryAction" : "Action");
    }

    private void ShowError(string title, Exception exception)
    {
        string localizedTitle = EngineLocalization.Get(title);
        string message = exception.GetBaseException().Message;
        StatusText.Text = EngineLocalization.Format($"{localizedTitle}：{message}");
        MessageBox.Show(this, message, localizedTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
    }


    private static double ParsePositiveNumber(string text, string fieldName)
    {
        if (!TryParseNumber(text, out double value) || !double.IsFinite(value) || value <= 0)
            throw new FormatException(EngineLocalization.Format($"{fieldName}必须是有限正数。"));
        return value;
    }

    private static bool TryParseNumber(string text, out double value) =>
        double.TryParse(text?.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out value)
        || double.TryParse(text?.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value);

    private static string EmptyAsDash(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_operationInProgress)
        {
            e.Cancel = true;
            StatusText.Text = EngineLocalization.Get("当前操作完成前不能关闭窗口。");
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        ThemeManager.Current.CurrentUIThemeChanged -= ApplyPlotTheme;
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        base.OnClosed(e);
    }
}

public sealed class SpectrumTableRow : INotifyPropertyChanged
{
    private double _wavelength;
    private double _value;

    public SpectrumTableRow()
    {
    }

    public SpectrumTableRow(double wavelength, double value)
    {
        _wavelength = wavelength;
        _value = value;
    }

    public double Wavelength
    {
        get => _wavelength;
        set
        {
            if (_wavelength.Equals(value))
                return;
            _wavelength = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Wavelength)));
        }
    }

    public double Value
    {
        get => _value;
        set
        {
            if (_value.Equals(value))
                return;
            _value = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
