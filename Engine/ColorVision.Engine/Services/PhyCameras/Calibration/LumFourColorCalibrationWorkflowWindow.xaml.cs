using LocalizedText = global::ColorVision.Engine.EngineLocalization;
#pragma warning disable CA1001
using ColorVision.Engine.Media;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.POI;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.POI;
using ColorVision.Themes;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using ColorVision.UI;

namespace ColorVision.Engine.Services.PhyCameras.Calibration
{
    public partial class LumFourColorCalibrationWorkflowWindow : Window
    {
        private readonly LumFourColorCalibrationSession session = new();
        private CancellationTokenSource? captureCancellation;
        private CVRawManualCieConfig? correctedConfig;
        private LumFourColorSourceSnapshot? sourceSnapshot;
        private bool closed;
        private LumFourColorPoiEditor? poiEditor;
        private readonly LumFourColorPoiOptions poiOptions;
        private bool sourceFromTemplate;
        private bool busy;
        private bool replacing;

        private LumFourColorCalibrationSample? SelectedSample => SampleList.SelectedItem as LumFourColorCalibrationSample;
        private LumFourColorCalibrationSample? NextIncomplete => session.Samples.FirstOrDefault(item => item != SelectedSample && !item.IsComplete);

        public LumFourColorCalibrationWorkflowWindow(string? sourcePath = null) : this(sourcePath, null) { }

        private LumFourColorCalibrationWorkflowWindow(string? sourcePath, DeviceCamera? camera)
        {
            var devices = ServiceManager.GetInstance().DeviceServices;
            var cameras = devices.OfType<DeviceCamera>().ToList();
            var spectrums = devices.OfType<DeviceSpectrum>().ToList();
            poiOptions = ConfigService.Instance?.GetRequiredService<LumFourColorPoiOptions>() ?? new LumFourColorPoiOptions();
            InitializeComponent();
            Width = Math.Min(Width, SystemParameters.WorkArea.Width * 0.96);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height * 0.96);
            poiEditor = new LumFourColorPoiEditor(CieImageView, poiOptions, message => StatusText.Text = message);
            poiEditor.TemplateRequested += OpenPoiTemplates;
            poiEditor.DrawRequested += ChoosePoiShape;
            poiEditor.ManualPoiChanged += RememberManualPoi;
            PoiTemplateCombo.ItemsSource = TemplatePoi.Params;
            PoiShapeCombo.SelectedIndex = poiOptions.UseRectangle ? 1 : 0;
            this.ApplyCaption();
            SampleList.ItemsSource = session.Samples;
            SetMode(LumFourColorCorrectionMode.SinglePoint);
            CameraCombo.ItemsSource = cameras;
            SpectrumCombo.ItemsSource = spectrums;
            var last = poiOptions.LastSelection;
            if (camera != null) SelectCamera(camera);
            else CameraCombo.SelectedItem = InitialDevice(cameras, item => !string.IsNullOrWhiteSpace(last?.CameraCode) &&
                item.Config.Code == last.CameraCode && item.Config.CameraCode == last.PhysicalCameraCode);
            SpectrumCombo.SelectedItem = InitialDevice(spectrums, item => !string.IsNullOrWhiteSpace(last?.SpectrumCode) && item.Config.Code == last.SpectrumCode);
            RestoreSelection(sourcePath);
        }

        private static T? InitialDevice<T>(List<T> devices, Func<T, bool> matches) where T : DeviceService
        {
            if (devices.Count == 1) return devices[0];
            var candidates = devices.Where(matches).Take(2).ToArray();
            return candidates.Length == 1 ? candidates[0] : null;
        }

        private DeviceCamera? SelectedCamera => CameraCombo.SelectedItem as DeviceCamera;

        private void RestoreSelection(string? sourcePath)
        {
            var last = poiOptions.LastSelection;
            var camera = SelectedCamera?.Config;
            if (last != null && last.CameraCode == camera?.Code && last.PhysicalCameraCode == camera?.CameraCode)
            {
                PoiTemplateCombo.SelectedItem = last.PoiTemplate?.Find(TemplatePoi.Params);
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    CalibrationCombo.SelectedItem = last.Calibration?.Find(CalibrationCombo.Items.OfType<TemplateModel<CalibrationParam>>());
                    // A template owns its current file. Never fall back to a previous template's path.
                    if (last.Calibration == null || CalibrationCombo.SelectedItem != null) sourcePath = last.ManualSource;
                }
            }
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                sourceFromTemplate = false;
                SourcePathBox.Text = sourcePath;
            }
            RefreshActions();
        }

        private void SaveSelection()
        {
            var camera = SelectedCamera?.Config;
            poiOptions.LastSelection = new(camera?.Code, camera?.CameraCode, (SpectrumCombo.SelectedItem as DeviceSpectrum)?.Config.Code,
                CalibrationTemplateChoice.From(CalibrationCombo.SelectedItem), sourceFromTemplate ? null : sourceSnapshot?.Path,
                CalibrationTemplateChoice.From(PoiTemplateCombo.SelectedItem));
            ConfigService.Instance?.Save<LumFourColorPoiOptions>();
        }

        public static void ShowWindow(string? sourcePath = null, DeviceCamera? camera = null)
        {
            LumFourColorCalibrationWorkflowWindow? existing = Application.Current.Windows
                .OfType<LumFourColorCalibrationWorkflowWindow>()
                .FirstOrDefault();
            if (existing != null)
            {
                if (!existing.busy && camera != null) existing.SelectCamera(camera);
                if (!existing.busy && !string.IsNullOrWhiteSpace(sourcePath))
                {
                    existing.sourceFromTemplate = false;
                    existing.SourcePathBox.Text = sourcePath;
                }
                if (existing.WindowState == WindowState.Minimized)
                    existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }

            Window? owner = Application.Current.GetActiveWindow();
            LumFourColorCalibrationWorkflowWindow window = new(sourcePath, camera)
            {
                Owner = owner,
                WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            };
            window.Show();
        }

        internal void SelectCamera(DeviceCamera camera) => CameraCombo.SelectedItem = CameraCombo.Items.Cast<DeviceCamera>()
            .FirstOrDefault(item => string.Equals(item.Config.Code, camera.Config.Code, StringComparison.Ordinal));

        private void BrowseSource_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dialog = new()
            {
                Title = LocalizedText.Get("选择原色度校正文件"),
                Filter = "四色 / 多色校正文件 (*.dat;*.json)|*.dat;*.json|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false,
            };
            if (OpenFilePicker.ShowDialog(dialog, this, SourcePathBox.Text, LumFourColorCorrectionWindow.SourceFileHistoryKey) is string selectedPath)
            {
                sourceFromTemplate = false;
                if (string.Equals(SourcePathBox.Text, selectedPath, StringComparison.OrdinalIgnoreCase))
                    ReloadSource();
                else
                    SourcePathBox.Text = selectedPath;
            }
        }

        private void SourcePathBox_TextChanged(object sender, TextChangedEventArgs e) => ReloadSource();

        private ComboBox? SetupSelector => CameraCombo.HasItems && CameraCombo.SelectedItem == null ? CameraCombo
            : CalibrationCombo.HasItems && CalibrationCombo.SelectedItem == null ? CalibrationCombo : null;

        private void Setup_Click(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            if (SetupSelector is { } selector)
            {
                selector.Focus();
                selector.IsDropDownOpen = true;
            }
            else BrowseSource_Click(sender, e);
        }

        private void ReloadSource()
        {
            if (SourceStateText == null)
                return;
            CancelDrawMode();
            StatusText.Text = "";
            InvalidateCalculation();
            sourceSnapshot = null;
            foreach (var sample in session.Samples)
                sample.ClearCamera();
            try
            {
                if (string.IsNullOrWhiteSpace(SourcePathBox.Text))
                    SourceStateText.Text = "";
                else
                {
                    sourceSnapshot = LumFourColorSourceSnapshot.Load(SourcePathBox.Text.Trim());
                    SourceStateText.Text = LocalizedText.Format($"已读取{LocalizedText.Get(sourceSnapshot.CalibrationFile.FormatDescription)}");
                }
            }
            catch (Exception ex)
            {
                SourceStateText.Text = ex.Message;
            }
            SourceStateText.SetResourceReference(ForegroundProperty, sourceSnapshot == null ? "CV.Status.Error" : "UpdateDialog.TextSecondary");
            RefreshSelectedSample();
        }

        private void CorrectionMode_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized || SampleList == null)
                return;
            SetMode(SinglePointMode.IsChecked == true ? LumFourColorCorrectionMode.SinglePoint : LumFourColorCorrectionMode.MatlabRgbw);
        }

        private void SetMode(LumFourColorCorrectionMode mode)
        {
            foreach (var sample in session.Samples)
                sample.Changed -= Sample_Changed;
            CancelDrawMode();
            session.SetMode(mode);
            foreach (var sample in session.Samples)
                sample.Changed += Sample_Changed;
            InvalidateCalculation();
            SampleList.SelectedIndex = 0;
            StatusText.Text = "";
            RefreshSelectedSample();
        }

        private void CameraCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CalibrationCombo == null)
                return;
            if (sourceFromTemplate) SourcePathBox.Text = string.Empty;
            sourceFromTemplate = false;
            RecentToggle.IsChecked = false;
            RecentImagesCombo.ItemsSource = null;
            DeviceCamera? camera = CameraCombo.SelectedItem as DeviceCamera;
            CalibrationCombo.ItemsSource = camera?.PhyCamera?.CalibrationParams;
            // Never substitute the first template: it may belong to another calibration group.
            CalibrationCombo.SelectedIndex = -1;
            PoiTemplateCombo.SelectedIndex = -1;
            ClearCameraSamples();
        }

        private void CalibrationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ClearCameraSamples();
            if (CameraCombo.SelectedItem is not DeviceCamera camera || CalibrationCombo.SelectedItem is not TemplateModel<CalibrationParam> template) return;
            try
            {
                string? path = ResolveTemplateSource(camera, template.Value);
                if (path != null)
                {
                    sourceFromTemplate = true;
                    if (string.Equals(SourcePathBox.Text, path, StringComparison.OrdinalIgnoreCase)) ReloadSource();
                    else SourcePathBox.Text = path;
                }
                else
                {
                    if (sourceFromTemplate) SourcePathBox.Text = string.Empty;
                    sourceFromTemplate = false;
                    StatusText.Text = LocalizedText.Get("该模板未配置四色 / 多色校正文件，可手动选择原文件。");
                }
            }
            catch (Exception ex)
            {
                if (sourceFromTemplate) SourcePathBox.Text = string.Empty;
                sourceFromTemplate = false;
                ShowError(ex.Message);
            }
        }

        internal static string? ResolveTemplateSource(DeviceCamera camera, CalibrationParam template)
        {
            string key = template.Color.LumMultiColor.IsSelected
                || (!template.Color.LumFourColor.IsSelected && string.IsNullOrWhiteSpace(template.Color.LumFourColor.FilePath))
                ? nameof(GroupResource.LumMultiColor) : nameof(GroupResource.LumFourColor);
            var slot = CalibrationSlotDefinitions.ByKey[key];
            if (string.IsNullOrWhiteSpace(slot.ParamGetter(template).FilePath)) return null;
            var resource = camera.GetCalibrationTemplateResource(template, slot);
            if (resource == null || !camera.TryResolveCalibrationFilePath(resource, out string path, out _))
                throw new InvalidOperationException("模板的色度校正文件不存在或尚未同步，请检查模板，或手动选择文件。");
            return path;
        }

        private void ClearCameraSamples()
        {
            if (CieImageView == null)
                return;
            CancelDrawMode();
            foreach (var sample in session.Samples)
                sample.ClearCamera();
            InvalidateCalculation();
            RefreshSelectedSample();
        }

        private void SpectrumCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SpectrumGrid == null)
                return;
            foreach (var sample in session.Samples)
                sample.ClearSpectrum();
            InvalidateCalculation();
            RefreshSelectedSample();
        }

        private void Sample_Changed(object? sender, EventArgs e)
        {
            InvalidateCalculation();
            RefreshActions();
        }

        private void RestoreReference_Click(object sender, RoutedEventArgs e)
        {
            if (busy || SelectedSample?.CanRestoreReference != true) return;
            SelectedSample.RestoreReference();
            StatusText.Text = LocalizedText.Get("已恢复光谱原值");
        }

        private void RestoreCamera_Click(object sender, RoutedEventArgs e)
        {
            if (busy || SelectedSample?.CanRestoreCamera != true) return;
            SelectedSample.RestoreCamera();
            StatusText.Text = LocalizedText.Get("已恢复相机原值");
        }

        private void OpenPoiTemplates()
        {
            if (busy) return;
            PoiTemplateCombo.Focus();
            PoiTemplateCombo.IsDropDownOpen = true;
        }

        private LumFourColorRegion? PreviousRegion =>
            session.IsSinglePoint && sourceSnapshot != null && PoiTemplateCombo.SelectedItem == null &&
            poiOptions.LastRegion is { } region && region.Matches(SelectedCamera?.Config.Code, SelectedCamera?.Config.CameraCode, sourceSnapshot.Path)
                ? region : null;

        private void RememberManualPoi(PoiMeasurementPoint? point)
        {
            if (!session.IsSinglePoint || PoiTemplateCombo.SelectedItem != null || sourceSnapshot == null || SelectedSample?.Frame is not { } frame) return;
            var camera = SelectedCamera?.Config;
            poiOptions.LastRegion = point == null ? null : new(camera?.Code, camera?.CameraCode, sourceSnapshot.Path, frame.Width, frame.Height, point.Value);
            RefreshActions();
        }

        private void PoiTemplateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PoiTemplateCombo.SelectedItem != null) poiOptions.LastRegion = null;
            RefreshActions();
        }

        private void ForgetPoi_Click(object sender, RoutedEventArgs e)
        {
            poiOptions.LastRegion = null;
            PoiTemplateCombo.SelectedIndex = -1;
            RefreshActions();
        }

        private void ChoosePoiShape(bool useRectangle)
        {
            if (busy) return;
            int index = useRectangle ? 1 : 0;
            if (PoiShapeCombo.SelectedIndex != index) PoiShapeCombo.SelectedIndex = index;
            else BeginDrawMode();
        }

        private async void ApplyPoiTemplate_Click(object sender, RoutedEventArgs e)
        {
            if (busy || SelectedSample?.HasImage != true || PoiTemplateCombo.SelectedItem == null) return;
            SetBusy(true, "读取 POI 模板…");
            try { await ApplySelectedPoiTemplateAsync(); }
            catch (Exception ex) { if (!closed) ShowError(ex.Message); }
            finally { if (!closed) SetBusy(false, null); }
        }

        private async Task ApplySelectedPoiTemplateAsync()
        {
            if (PoiTemplateCombo.SelectedItem is not TemplateModel<PoiParam> selected)
            {
                if (PreviousRegion is { } region && SelectedSample?.Frame is { } frame)
                {
                    if (!region.Fits(frame.Width, frame.Height))
                    {
                        StatusText.Text = LocalizedText.Get("上次区域与当前图像不匹配，请重新绘制 POI。");
                        return;
                    }
                    poiEditor!.ApplyPoint(region.Point);
                    StatusText.Text = LocalizedText.Get("已用上次的 POI 重新测量，请核对位置。");
                }
                return;
            }
            poiEditor!.ClearPoi();
            PoiParam source = selected.Value;
            var points = source.Id > 0 ? await Task.Run(() => (source.Storage ?? PoiTemplateStorage.Default).ReadPoints(source.Id)) : source.PoiPoints.ToList();
            if (closed) return;
            PoiParam snapshot = new() { Width = source.Width, Height = source.Height };
            if (points.Count > 0) snapshot.PoiPoints.Add(points[0]);
            poiEditor.ApplyTemplate(snapshot);
            StatusText.Text = LocalizedText.Format($"{selected.Key} · 第一个 POI");
        }

        private void SampleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            CancelDrawMode();
            StatusText.Text = "";
            RefreshSelectedSample();
            if (!busy && SelectedSample is { HasImage: true, HasCameraMeasurement: false }) BeginDrawMode();
        }

        private async void CaptureCamera_Click(object sender, RoutedEventArgs e)
        {
            if (busy || sourceSnapshot == null)
                return;
            LumFourColorCalibrationSample? sample = SelectedSample;
            if (sample == null || CameraCombo.SelectedItem is not DeviceCamera camera
                || CalibrationCombo.SelectedItem is not TemplateModel<CalibrationParam> calibration)
            {
                ShowError("请选择相机和校正模板。");
                return;
            }

            await RunCaptureAsync($"正在采集 {sample.Name} 的 CIE 图像...", async token =>
            {
                sourceSnapshot.EnsureUnchanged();
                sample.ClearCamera();
                RefreshSelectedSample();
                LumFourColorCieCapture frame = await new LocalLumFourColorCameraCaptureProvider(camera, calibration.Value)
                    .CaptureAsync(sample.Target, token);
                token.ThrowIfCancellationRequested();
                sample.SetFrame(frame, LumFourColorCieService.Render(frame));
                InvalidateCalculation();
                StatusText.Text = "";
                RefreshSelectedSample();
                await ApplySelectedPoiTemplateAsync();
            });
        }

        private async void LoadCie_Click(object sender, RoutedEventArgs e)
        {
            if (busy)
                return;
            LumFourColorCalibrationSample? sample = SelectedSample;
            if (sample == null)
                return;

            OpenFileDialog dialog = new()
            {
                Title = LocalizedText.Format($"加载 {sample.Name} 的 CVRAW / CVCIE 图像"),
                Filter = "CVRAW / CVCIE (*.cvraw;*.cvcie)|*.cvraw;*.cvcie|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false,
            };
            if (dialog.ShowDialog(this) != true)
                return;

            await ImportImageAsync(() => LumFourColorCieService.Load(dialog.FileName));
        }

        private async Task ImportImageAsync(Func<LumFourColorCieCapture> load)
        {
            if (busy || closed || SelectedSample is not { } sample) return;
            SetBusy(true, "加载图像…");
            try
            {
                CancelDrawMode();
                sample.ClearCamera();
                RefreshSelectedSample();
                LumFourColorCieCapture frame = await Task.Run(load);
                if (closed) return;
                sample.SetFrame(frame, LumFourColorCieService.Render(frame));
                InvalidateCalculation();
                StatusText.Text = "";
                RefreshSelectedSample();
                await ApplySelectedPoiTemplateAsync();
            }
            catch (Exception ex)
            {
                if (!closed) ShowError(ex.Message);
            }
            finally { if (!closed) SetBusy(false, null); }
        }

        private void RecentImages_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshActions();

        private async void RecentToggle_Checked(object sender, RoutedEventArgs e)
        {
            if (!RecentImagesCombo.HasItems) await RefreshRecentImagesAsync();
        }

        private async void RefreshRecentImages_Click(object sender, RoutedEventArgs e) => await RefreshRecentImagesAsync();

        internal async Task RefreshRecentImagesAsync()
        {
            if (busy || closed || CameraCombo.SelectedItem is not DeviceCamera camera) return;
            RecentImagesCombo.ItemsSource = null;
            SetBusy(true, "读取最近图像…");
            try
            {
                var images = await LumFourColorRecentImages.QueryAsync(camera.Config.Code);
                if (closed) return;
                RecentImagesCombo.ItemsSource = images.Where(image => string.Equals(image.DeviceCode, camera.Config.Code, StringComparison.Ordinal)).ToArray();
                RecentImagesCombo.SelectedIndex = -1;
                StatusText.Text = RecentImagesCombo.Items.Count == 0 ? LocalizedText.Get("当前相机暂无拍摄记录") : "";
            }
            catch (Exception ex) { if (!closed) StatusText.Text = ex.Message; }
            finally { if (!closed) SetBusy(false, null); }
        }

        private async void LoadLatestImage_Click(object sender, RoutedEventArgs e) => await ImportLatestImageAsync();

        internal async Task ImportLatestImageAsync()
        {
            if (busy || closed || CameraCombo.SelectedItem == null) return;
            CancelDrawMode();
            SelectedSample?.ClearCamera();
            InvalidateCalculation();
            RefreshSelectedSample();
            await RefreshRecentImagesAsync();
            if (closed || RecentImagesCombo.Items.Count == 0) return;
            RecentImagesCombo.SelectedIndex = 0;
            await ImportRecentImageAsync();
        }

        private async void ImportRecentImage_Click(object sender, RoutedEventArgs e) => await ImportRecentImageAsync();

        internal Task ImportRecentImageAsync()
        {
            if (CameraCombo.SelectedItem is not DeviceCamera camera || RecentImagesCombo.SelectedItem is not LumFourColorRecentImage image)
                return Task.CompletedTask;
            string code = camera.Config.Code;
            return ImportImageAsync(() => LumFourColorRecentImages.Load(image, code));
        }

        private void DrawPoi_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedSample?.Frame == null)
                return;

            BeginDrawMode();
        }

        private void BeginDrawMode() => poiEditor?.Begin(poiOptions.UseRectangle);

        private void PoiShapeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PoiShapeCombo == null) return;
            poiOptions.UseRectangle = PoiShapeCombo.SelectedIndex == 1;
            if (!busy) BeginDrawMode();
        }

        private async void CaptureSpectrum_Click(object sender, RoutedEventArgs e)
        {
            if (busy)
                return;
            LumFourColorCalibrationSample? sample = SelectedSample;
            if (sample == null)
                return;
            if (SpectrumCombo.SelectedItem is not DeviceSpectrum spectrum)
            {
                ShowError("请选择光谱仪。");
                return;
            }

            var configurationTarget = spectrum.CaptureConfigurationTarget();
            var spectrumService = spectrum.DService;
            var resultDatabase = spectrum.ResultDatabaseEndpoint;
            bool local = spectrum.SpectrumBackend.OpensLocally;
            await RunCaptureAsync($"正在采集 {sample.Name} 的光谱...", async token =>
            {
                sample.ClearSpectrum();
                RefreshSelectedSample();
                LumFourColorSpectrumCapture result = await new DeviceLumFourColorSpectrumCaptureProvider(spectrum)
                    .CaptureAsync(sample.Target, token);
                token.ThrowIfCancellationRequested();
                if (!IsSelectedSpectrum(sample, spectrum)) return;
                if (!spectrum.IsConfigurationTargetCurrent(configurationTarget) || !spectrumService.OwnsDevice(spectrum)
                    || local != spectrum.SpectrumBackend.OpensLocally
                    || (!local && (resultDatabase?.IsCurrent != true || !ReferenceEquals(spectrum.ResultDatabaseEndpoint, resultDatabase))))
                    throw new InvalidOperationException(DeviceSpectrum.CorrectionCaptureSourceChangedMessage);
                sample.SetSpectrumMeasurement(result);
                InvalidateCalculation();
                StatusText.Text = LocalizedText.Get("采集完成");
                RefreshSelectedSample();
            });
        }

        private async Task RunCaptureAsync(string message, Func<CancellationToken, Task> action)
        {
            if (busy || closed)
                return;
            CancelDrawMode();
            InvalidateCalculation();
            captureCancellation?.Dispose();
            captureCancellation = new CancellationTokenSource();
            SetBusy(true, message);
            try
            {
                await action(captureCancellation.Token);
            }
            catch (OperationCanceledException)
            {
                if (!closed) StatusText.Text = LocalizedText.Get("操作已取消。");
            }
            catch (Exception ex)
            {
                if (!closed) ShowError(ex.Message);
            }
            finally
            {
                if (!closed) SetBusy(false, null);
            }
        }

        private void Calculate_Click(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            InvalidateCalculation();
            try
            {
                if (sourceSnapshot == null)
                    throw new InvalidOperationException("请先选择有效的原色度校正文件。");
                sourceSnapshot.EnsureUnchanged();
                if (!session.IsComplete)
                    throw new InvalidOperationException("请先完成全部色块的相机 POI 和光谱数据。");
                string[] warnings = session.Samples.SelectMany(sample => sample.GetWarnings(sourceSnapshot.Hash)).ToArray();
                if (warnings.Length > 0 && MessageBox.Show(this,
                    string.Join(Environment.NewLine + Environment.NewLine, warnings) + LocalizedText.Get("\n\n这些数据可能导致错误的校正结果。建议取消并重新采集。仍要使用本次数据继续计算吗？"),
                    LocalizedText.Get("校正数据待复核"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    StatusText.Text = LocalizedText.Get("已取消计算，请处理待复核的数据。");
                    return;
                }
                sourceSnapshot.EnsureUnchanged();
                correctedConfig = session.Calculate(sourceSnapshot.Config);
                StatusText.Text = LocalizedText.Get("计算完成");
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
            finally { RefreshActions(); }
        }

        private void SaveAs_Click(object sender, RoutedEventArgs e)
        {
            if (busy || correctedConfig == null)
                return;

            string sourcePath = SourcePathBox.Text.Trim();
            string sourceDirectory = Path.GetDirectoryName(sourcePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string sourceName = Path.GetFileNameWithoutExtension(sourcePath);
            string extension = Path.GetExtension(sourcePath);
            if (string.IsNullOrWhiteSpace(extension))
                extension = ".dat";

            SaveFileDialog dialog = new()
            {
                Title = LocalizedText.Get("保存修正后的校正文件（保持原格式）"),
                Filter = "校正文件 (*.dat)|*.dat|JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
                InitialDirectory = Directory.Exists(sourceDirectory) ? sourceDirectory : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                FileName = $"{sourceName}_Corrected{extension}",
                AddExtension = true,
                DefaultExt = extension.TrimStart('.'),
            };
            if (dialog.ShowDialog(this) != true)
                return;

            try
            {
                sourceSnapshot!.SaveCopy(dialog.FileName, correctedConfig);
                StatusText.Text = LocalizedText.Format($"已保存：{dialog.FileName}");
            }
            catch (Exception ex)
            {
                ShowError($"保存失败：{ex.Message}");
            }
        }

        private async void ReplaceCurrent_Click(object sender, RoutedEventArgs e)
        {
            if (busy || correctedConfig == null || sourceSnapshot == null) return;
            replacing = true;
            CancelDrawMode();
            SetBusy(true, "正在替换文件并重启服务…");
            try
            {
                var result = await LumFourColorCalibrationReplacement.ReplaceAndRestartAsync(sourceSnapshot, correctedConfig, DisplayFlow.RestartColorVisionServicesAsync);
                // The old camera values were measured against the previous matrix, even if restarting failed.
                ReloadSource();
                BackupPathText.Text = LocalizedText.Format($"备份：{result.BackupPath}");
                BackupPathText.Visibility = Visibility.Visible;
                StatusText.Text = result.Message;
            }
            catch (Exception ex) { ShowError($"替换失败，未重启服务：{ex.Message}"); }
            finally
            {
                replacing = false;
                SetBusy(false, null);
            }
        }

        private void RefreshSelectedSample()
        {
            if (MeasurementPanel == null || SampleList == null)
                return;
            LumFourColorCalibrationSample? sample = SelectedSample;
            MeasurementPanel.DataContext = sample;
            poiEditor?.ShowSample(sample);
            CurrentTargetText.Text = sample == null || session.IsSinglePoint ? LocalizedText.Get("相机图像与 POI") : LocalizedText.Format($"{sample.Name} · 相机图像与 POI");
            MeasurementTitle.Text = sample == null || session.IsSinglePoint ? LocalizedText.Get("测量数据") : LocalizedText.Format($"{sample.Name} · 测量数据");
            CameraRecordQuality.Text = CameraQualityText.Text = sample?.Frame == null ? "" :
                sample.Frame.CalibrationHash == null ? LocalizedText.Get("模板待核对：导入图像未记录所用校正文件的内容指纹。") :
                sample.Frame.CalibrationHash == sourceSnapshot?.Hash ? LocalizedText.Get("图像所用色度校正文件与原文件一致。") : LocalizedText.Get("模板不一致：当前图像使用了另一份色度校正文件。");
            EmptyImagePanel.Visibility = sample?.HasImage == true ? Visibility.Collapsed : Visibility.Visible;
            SpectrumGrid.ItemsSource = sample?.Spectrum;
            SpectrumCountText.Text = sample == null ? string.Empty : LocalizedText.Format($"{sample.Spectrum.Count} 点");
            RefreshActions();
        }

        private void RefreshActions()
        {
            if (CaptureCameraButton == null)
                return;

            LumFourColorCalibrationSample? sample = SelectedSample;
            CaptureCameraButton.IsEnabled = !busy && sourceSnapshot != null && sample != null && CameraCombo.SelectedItem != null && CalibrationCombo.SelectedItem != null;
            LoadCieButton.IsEnabled = !busy && sourceSnapshot != null && sample != null;
            bool canReadRecent = !busy && CameraCombo.SelectedItem != null;
            RecentToggle.IsEnabled = canReadRecent;
            RecentImagesCombo.IsEnabled = canReadRecent;
            RefreshRecentImagesButton.IsEnabled = canReadRecent;
            LoadLatestImageButton.IsEnabled = canReadRecent && sourceSnapshot != null && sample != null;
            ImportRecentImageButton.IsEnabled = LoadLatestImageButton.IsEnabled && RecentImagesCombo.SelectedItem != null;
            DrawPoiButton.IsEnabled = !busy && sample?.HasImage == true;
            CaptureSpectrumButton.IsEnabled = !busy && sample != null && SpectrumCombo.SelectedItem != null;
            SelectSpectrumButton.IsEnabled = !busy && sample != null && SpectrumCombo.SelectedItem != null;
            ReferenceInputsPanel.IsEnabled = !busy && sample != null;
            CameraInputsPanel.IsEnabled = !busy && sample != null;
            ApplyPoiTemplateButton.IsEnabled = !busy && sample?.HasImage == true && PoiTemplateCombo.SelectedItem != null;
            var previousRegion = PreviousRegion;
            PoiPlaceholder.Visibility = PoiTemplateCombo.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
            PoiPlaceholder.Text = previousRegion == null ? LocalizedText.Get("手动绘制") :
                LocalizedText.Format($"上次区域 · ({previousRegion.Point.X}, {previousRegion.Point.Y}) · {previousRegion.Point.Width} × {previousRegion.Point.Height} px");
            ForgetPoiButton.Visibility = previousRegion != null || PoiTemplateCombo.SelectedItem != null ? Visibility.Visible : Visibility.Collapsed;
            ForgetPoiButton.IsEnabled = !busy;
            var next = NextIncomplete;
            NextSampleButton.Visibility = next == null ? Visibility.Collapsed : Visibility.Visible;
            NextSampleButton.IsEnabled = !busy && next != null;
            NextSampleButton.Content = next == null ? "" : LocalizedText.Format($"转到 {next.Name} →");
            CalculateButton.IsEnabled = !busy && session.IsComplete && sourceSnapshot != null;
            SaveButton.IsEnabled = !busy && correctedConfig != null;
            ReplaceButton.IsEnabled = !busy && correctedConfig != null;
            int complete = session.Samples.Count(item => item.IsComplete);
            ProgressText.Text = LocalizedText.Format($"已完成 {complete} / {session.Samples.Count}");
            if (sample != null) RefreshGuidance(sample, next);
        }

        private void RefreshGuidance(LumFourColorCalibrationSample sample, LumFourColorCalibrationSample? next)
        {
            bool hasSource = sourceSnapshot != null;
            bool needsTemplate = CameraCombo.SelectedItem == null || CalibrationCombo.SelectedItem == null;
            string chooseFile = LocalizedText.Get("请先选择校正模板或原校正文件");
            string chooseTemplate = LocalizedText.Get("相机取图需要选择相机和校正模板");
            CaptureCameraButton.ToolTip = !hasSource ? chooseFile : needsTemplate ? chooseTemplate : null;
            LoadCieButton.ToolTip = hasSource ? "CVRAW / CVCIE" : chooseFile;
            LoadLatestImageButton.ToolTip = !hasSource ? chooseFile : CameraCombo.SelectedItem == null ? LocalizedText.Get("请先选择相机。") : null;
            CaptureSpectrumButton.ToolTip = SelectSpectrumButton.ToolTip = SpectrumCombo.SelectedItem == null ? LocalizedText.Get("请选择光谱仪。") : null;
            SetupButton.Visibility = hasSource ? Visibility.Collapsed : Visibility.Visible;
            SetupButton.IsEnabled = !busy;
            var selector = SetupSelector;
            SetupButton.Content = LocalizedText.Get(selector == CameraCombo ? "选择相机" : selector == CalibrationCombo ? "选择校正模板" : "选择文件");
            EmptyTitle.Text = !hasSource ? chooseFile : sample.HasCameraMeasurement ? LocalizedText.Get("已录入相机数值")
                : session.IsSinglePoint ? LocalizedText.Get("相机取图或导入图像") : LocalizedText.Format($"为 {sample.Name} 取图或导入图像");
            EmptyHint.Text = !hasSource && SourceStateText.Text.Length > 0 ? SourceStateText.Text
                : !hasSource ? LocalizedText.Get("校正模板可带入原文件，也可以从本地选择文件。")
                : sample.HasCameraMeasurement ? LocalizedText.Get("重新取图或导入将替换当前相机数值。")
                : PoiTemplateCombo.SelectedItem is TemplateModel<PoiParam> selected ? LocalizedText.Format($"取图或导入后自动应用 POI 模板“{selected.Key}”。")
                : PreviousRegion != null ? LocalizedText.Get("图像尺寸相同时将自动使用上次的 POI。")
                : LocalizedText.Get("在图像上拖动绘制 POI，或应用下方的 POI 模板。");

            RefreshMeasurementSummary(sample);
            // Use the same review conditions as Calculate, only for finished samples.
            string[] pending = sourceSnapshot == null || correctedConfig != null ? [] : session.Samples
                .Where(item => item.IsComplete && item.GetWarnings(sourceSnapshot.Hash).Count != 0)
                .Select(item => item.Name).ToArray();
            ReviewText.Visibility = pending.Length == 0 || busy ? Visibility.Collapsed : Visibility.Visible;
            ReviewText.Text = LocalizedText.Format($"待复核：{string.Join(" / ", pending)}");
            GuidanceText.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            GuidanceText.Text = GetNextStep(sample, next);
            CalculateButton.ToolTip = CalculateButton.IsEnabled ? null : !hasSource ? chooseFile : GuidanceText.Text;
        }

        private string GetNextStep(LumFourColorCalibrationSample sample, LumFourColorCalibrationSample? next)
        {
            if (sourceSnapshot == null)
                return session.Samples.Any(item => item.IsCameraEdited)
                    ? LocalizedText.Get("更换原文件会清空所有色块的相机数据。")
                    : LocalizedText.Get("选择原校正文件后，即可取图或导入图像。");
            if (correctedConfig != null) return LocalizedText.Get("可另存为新文件，或替换原文件并重启服务。");
            if (session.IsComplete) return LocalizedText.Get("数据已齐全，请核对后计算校正。");
            if (sample.IsComplete && next != null) return LocalizedText.Format($"{sample.Name} 数据已齐全，可继续测量 {next.Name}。");
            if (sample.CameraInputError.Length > 0 || sample.ReferenceInputError.Length > 0) return LocalizedText.Get("请检查测量数据中的输入。");
            if (sample.HasCameraMeasurement) return LocalizedText.Get("采集光谱、选择已有记录或直接录入光谱数值。");
            return sample.HasImage ? LocalizedText.Get("在图像上拖动绘制 POI，或应用下方的 POI 模板。")
                : LocalizedText.Get("取图、导入图像或直接录入相机数值。");
        }

        private void RefreshMeasurementSummary(LumFourColorCalibrationSample sample)
        {
            CameraSummary.Text = sample.IsCameraEdited ? LocalizedText.Format($"相机 · {sample.CameraQuality}")
                : sample.HasCameraMeasurement ? sample.PoiDescription
                : LocalizedText.Get(sample.HasImage ? "相机 · 待绘制 POI" : "相机 · 待取图或录入");
            CameraSummary.SetResourceReference(ForegroundProperty, sample.CameraInputError.Length > 0 ? "CV.Status.Error" : "UpdateDialog.TextSecondary");
            CameraQualityText.Visibility = sample.Frame != null && sample.Frame.CalibrationHash != sourceSnapshot?.Hash && !sample.IsCameraEdited
                ? Visibility.Visible : Visibility.Collapsed;

            string? warning = null;
            if (sample.IsReferenceEdited) SpectrumSummary.Text = LocalizedText.Format($"光谱 · {sample.SpectrumQuality}");
            else if (!sample.HasSpectrumMeasurement) SpectrumSummary.Text = LocalizedText.Get("光谱 · 待采集或录入");
            else
            {
                warning = LumFourColorDataChecks.SpectrumWarning(sample.SpectrumPeakAd);
                string summary = warning ?? sample.SpectrumQuality;
                if (sample.SpectrumIntegrationTime is double time) summary += $"  ·  {time:G7} ms";
                if (sample.SpectrumNdPort is int port) summary += $"  ·  {LocalizedText.Get("SpectrumNdIndex")} {port}";
                SpectrumSummary.Text = summary;
            }
            SpectrumSummary.SetResourceReference(ForegroundProperty, warning != null || sample.ReferenceInputError.Length > 0
                ? "CV.Status.Error" : "UpdateDialog.TextSecondary");
        }

        private void SetBusy(bool value, string? message)
        {
            busy = value;
            FourColorMode.IsEnabled = !value;
            SinglePointMode.IsEnabled = !value;
            CameraCombo.IsEnabled = !value;
            CalibrationCombo.IsEnabled = !value;
            SpectrumCombo.IsEnabled = !value;
            SampleList.IsEnabled = !value;
            BrowseSourceButton.IsEnabled = !value;
            SourcePathBox.IsEnabled = !value;
            CieImageView.IsEnabled = !value;
            PoiShapeCombo.IsEnabled = !value;
            PoiTemplateCombo.IsEnabled = !value;
            ManualInputButton.IsEnabled = !value;
            CloseButton.IsEnabled = !replacing;
            if (message != null)
                StatusText.Text = message;
            RefreshActions();
            if (!value && SelectedSample is { HasImage: true, HasCameraMeasurement: false }) BeginDrawMode();
        }

        private void CancelDrawMode() => poiEditor?.Cancel();

        private void InvalidateCalculation()
        {
            bool hadResult = correctedConfig != null;
            correctedConfig = null;
            if (SaveButton != null) SaveButton.IsEnabled = false;
            if (ReplaceButton != null) ReplaceButton.IsEnabled = false;
            if (hadResult && StatusText != null) StatusText.Text = LocalizedText.Get("数据已变化，请重新计算。");
        }

        private void OpenManual_Click(object sender, RoutedEventArgs e) => LumFourColorCorrectionWindow.ShowWindow(SourcePathBox.Text.Trim(), session.Mode);

        private void ShowError(string message)
        {
            InvalidateCalculation();
            StatusText.Text = message;
            RefreshActions();
        }

        private void NextSample_Click(object sender, RoutedEventArgs e)
        {
            if (NextIncomplete is { } next) SampleList.SelectedItem = next;
        }

        private async void SelectSpectrum_Click(object sender, RoutedEventArgs e)
        {
            if (busy || SelectedSample is not LumFourColorCalibrationSample sample || SpectrumCombo.SelectedItem is not DeviceSpectrum device)
                return;
            SetBusy(true, "正在读取所选光谱仪的历史数据…");
            CancelDrawMode();
            try
            {
                var history = SpectrumColorMeasurementHistory.Capture(device);
                var results = await history.ReadRecentAsync();
                if (!CanApplySpectrumHistory(sample, device, history)) return;
                StatusText.Text = "";
                var dialog = new LumFourColorSpectrumSelectionWindow(device.Name, sample.Name, results) { Owner = this };
                if (dialog.ShowDialog() != true || dialog.SelectedResult == null) return;
                if (!CanApplySpectrumHistory(sample, device, history)) return;
                sample.ClearSpectrum();
                RefreshSelectedSample();
                var result = await history.LoadAsync(dialog.SelectedResult.ResultId);
                if (!CanApplySpectrumHistory(sample, device, history)) return;
                sample.SetSpectrumMeasurement(LumFourColorSpectrumCapture.FromMeasurement(result));
                StatusText.Text = LocalizedText.Get("已选择光谱");
                RefreshSelectedSample();
            }
            catch (Exception ex)
            {
                if (!closed) ShowError(ex.Message);
            }
            finally
            {
                if (!closed) SetBusy(false, null);
            }
        }

        private bool CanApplySpectrumHistory(LumFourColorCalibrationSample sample, DeviceSpectrum device, SpectrumColorMeasurementHistory history)
        {
            if (!IsSelectedSpectrum(sample, device)) return false;
            history.RequireCurrent();
            return true;
        }

        private bool IsSelectedSpectrum(LumFourColorCalibrationSample sample, DeviceSpectrum device) =>
            !closed && ReferenceEquals(SelectedSample, sample) && ReferenceEquals(SpectrumCombo.SelectedItem, device);

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (replacing) e.Cancel = true;
        }

        private void Window_Closed(object? sender, EventArgs e)
        {
            closed = true;
            poiEditor?.Dispose();
            foreach (var sample in session.Samples) sample.Changed -= Sample_Changed;
            captureCancellation?.Cancel();
            captureCancellation?.Dispose();
            SaveSelection();
        }
    }
}
