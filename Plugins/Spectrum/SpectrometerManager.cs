#pragma warning disable CA1051,CA1805,CA1806,CA1822
using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.UI;
using cvColorVision;
using log4net;
using Newtonsoft.Json;
using SpectrumResources = Spectrum.Properties.Resources;
using Spectrum.Calibration;
using Spectrum.Configs;
using Spectrum.Data;
using Spectrum.License;
using Spectrum.Models;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

#pragma warning disable CA1001 // App-lifetime singleton owns the device gate.

namespace Spectrum
{
    internal sealed record SpectrumCalibrationSnapshot(
        string GroupName,
        string WavelengthPath,
        string WavelengthSha256,
        string MagnitudePath,
        string MagnitudeSha256)
    {
        internal bool MatchesConfigured(string groupName, string wavelengthPath, string magnitudePath)
        {
            try
            {
                return string.Equals(GroupName, groupName, StringComparison.Ordinal)
                    && string.Equals(WavelengthPath, Path.GetFullPath(wavelengthPath), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(MagnitudePath, Path.GetFullPath(magnitudePath), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public sealed record SpectrumCalibrationApplyResult(bool IsSuccess, string ErrorMessage)
    {
        public static SpectrumCalibrationApplyResult Success { get; } = new(true, string.Empty);

        internal int RequestVersion { get; init; }
    }

    public partial class SpectrometerManager : ViewModelBase,IConfig
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(SpectrometerManager));
        private readonly SemaphoreSlim deviceOperationGate = new(1, 1);
        private readonly object measurementStateLock = new();
        private readonly object calibrationStateLock = new();
        private int measurementPauseCount;
        private TaskCompletionSource<bool>? measurementsDrained;
        private SpectrumCalibrationSnapshot? loadedCalibration;
        private SpectrumAdaptiveDarkTable? adaptiveDarkTable;
        private SpectrumAdaptiveDarkStore? adaptiveDarkStore;
        private int calibrationRequestVersion;
        private bool calibrationLoadInProgress;
        private int pendingCalibrationConfigurationVersion;
        private int suppressFilterWheelCalibrationSwitchCount;

        public const int CalibrationUnavailable = int.MinValue + 1;
        internal const int LicenseUnavailable = int.MinValue + 6;
        internal const int GaolitongUsbSerialNumberRequired = int.MinValue + 7;

        public SpectrumConfig Config => ConfigService.Instance.GetRequiredService<SpectrumConfig>();

        public static SpectrometerManager Instance => ConfigService.Instance.GetRequiredService<SpectrometerManager>();

        public static ViewResultManager ViewResultManager => ViewResultManager.GetInstance();

        private ShutterController shutter = new();
        private FilterWheelController wheel = new();

        [JsonIgnore]
        public ShutterController ShutterController
        {
            get => shutter;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                shutter.Device = null;
                shutter = value;
                shutter.Device = this;
            }
        }

        [JsonIgnore]
        public FilterWheelController FilterWheelController
        {
            get => wheel;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                wheel.Device = null;
                wheel.PositionChanged -= OnFilterWheelPositionChanged;
                wheel = value;
                wheel.Device = this;
                wheel.PositionChanged += OnFilterWheelPositionChanged;
            }
        }

        [JsonIgnore]
        public SmuController SmuController { get; set; } = new SmuController();

        public static SetEmissionSP100Config SetEmissionSP100Config => SetEmissionSP100Config.Instance;

        [JsonIgnore]
        public IntPtr Handle { get; private set; } = IntPtr.Zero;

        [JsonIgnore]
        public bool IsDeviceBusy => deviceOperationGate.CurrentCount == 0;

        [JsonIgnore]
        public bool IsMeasurementActive => Volatile.Read(ref activeMeasurementCount) > 0;

        [JsonIgnore]
        public bool IsBusy => IsDeviceBusy || IsMeasurementActive || SmuController.IsBusy || ShutterController.IsBusy || FilterWheelController.IsBusy;
        private int activeMeasurementCount;

        [JsonIgnore]
        public bool IsCalibrationConfigurationPending => Volatile.Read(ref pendingCalibrationConfigurationVersion) != 0;

        [JsonIgnore]
        public bool IsCalibrationReady => IsConnected
            && !Volatile.Read(ref calibrationLoadInProgress)
            && !IsCalibrationConfigurationPending
            && loadedCalibration?.MatchesConfigured(ActiveCalibrationGroupName, WavelengthFile, MaguideFile) == true;

        [JsonIgnore]
        public string CalibrationStatus
        {
            get => _CalibrationStatus;
            private set { _CalibrationStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsCalibrationReady)); }
        }
        private string _CalibrationStatus = "标定文件尚未加载";

        [JsonIgnore]
        public string LastOperationError
        {
            get => _LastOperationError;
            internal set { _LastOperationError = value; OnPropertyChanged(); }
        }
        private string _LastOperationError = string.Empty;

        public const int ShutterOperationFailed = int.MinValue + 2;
        public const int FilterWheelOperationFailed = int.MinValue + 3;
        private const int InvalidAdaptiveDarkSettings = int.MinValue + 4;
        private const int AdaptiveDarkSaveFailed = int.MinValue + 5;

        public string GetOperationErrorMessage(int resultCode)
        {
            if (resultCode == GaolitongUsbSerialNumberRequired)
                return DisplayText.Get("请选择或输入高利通 USB 序列号。");
            return resultCode is CalibrationUnavailable or ShutterOperationFailed or FilterWheelOperationFailed or InvalidAdaptiveDarkSettings or AdaptiveDarkSaveFailed or LicenseUnavailable
                ? LastOperationError
                : Spectrometer.GetErrorMessage(resultCode);
        }

        internal MeasurementAdmissionPause StopAcceptingMeasurements()
        {
            lock (measurementStateLock)
            {
                measurementPauseCount++;
                Task whenDrained;
                if (activeMeasurementCount == 0)
                {
                    whenDrained = Task.CompletedTask;
                }
                else
                {
                    measurementsDrained ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    whenDrained = measurementsDrained.Task;
                }

                return new MeasurementAdmissionPause(this, whenDrained);
            }
        }

        internal void ReleaseMeasurementPause()
        {
            lock (measurementStateLock)
            {
                if (measurementPauseCount > 0)
                    measurementPauseCount--;
            }
        }

        private bool TryStartMeasurement()
        {
            lock (measurementStateLock)
            {
                if (measurementPauseCount > 0)
                    return false;

                activeMeasurementCount++;
                return true;
            }
        }

        private void FinishMeasurement()
        {
            TaskCompletionSource<bool>? drained = null;
            lock (measurementStateLock)
            {
                activeMeasurementCount--;
                if (activeMeasurementCount == 0)
                {
                    drained = measurementsDrained;
                    measurementsDrained = null;
                }
            }

            drained?.TrySetResult(true);
        }
        
        [JsonIgnore]
        public bool IsConnected { get => _IsConnected; private set { _IsConnected = value; OnPropertyChanged(); OnPropertyChanged(nameof(ConnectionTypeDisplay)); OnPropertyChanged(nameof(HardwareModel)); OnPropertyChanged(nameof(IsCalibrationReady)); } }
        private bool _IsConnected = false;

        /// <summary>
        /// 硬件型号，连接后显示
        /// </summary>
        [JsonIgnore]
        public string HardwareModel { get => _IsConnected ? _HardwareModel : "---"; set { _HardwareModel = value; OnPropertyChanged(); } }
        private string _HardwareModel = "SP-100";

        /// <summary>
        /// 当前测量模式文本
        /// </summary>
        [JsonIgnore]
        public string MeasurementMode { get => _MeasurementMode; set { _MeasurementMode = value; OnPropertyChanged(); } }
        private string _MeasurementMode = SpectrumResources.BrightnessChromaticityMode;

        /// <summary>
        /// The serial number of the currently connected spectrometer.
        /// </summary>
        [JsonIgnore]
        public string SerialNumber { get => _SerialNumber; private set { _SerialNumber = value; OnPropertyChanged(); } }
        private string _SerialNumber = string.Empty;

        /// <summary>
        /// Readable connection type string for the status bar.
        /// </summary>
        [JsonIgnore]
        public string ConnectionTypeDisplay
        {
            get
            {
                if (!IsConnected) return SpectrumResources.未连接;
                return Config.IsComPort ? $"COM: {Config.SzComName}" : "USB";
            }
        }

        /// <summary>
        /// Calibration group config, loaded per-SN from Documents/Spectrometer/{SN}/
        /// </summary>
        [JsonIgnore]
        public CalibrationGroupConfig CalibrationGroupConfig { get => _CalibrationGroupConfig; set { _CalibrationGroupConfig = value; OnPropertyChanged(); OnPropertyChanged(nameof(CalibrationGroupNames)); } }
        private CalibrationGroupConfig _CalibrationGroupConfig = CreateDefaultCalibrationGroupConfig();

        private static CalibrationGroupConfig CreateDefaultCalibrationGroupConfig()
        {
            var config = new CalibrationGroupConfig();
            config.Groups.Add(new CalibrationGroup { GroupName = "Default" });
            return config;
        }

        /// <summary>
        /// The group names for ComboBox binding.
        /// </summary>
        [JsonIgnore]
        public IEnumerable<string> CalibrationGroupNames => CalibrationGroupConfig.Groups.Select(g => g.GroupName);

        /// <summary>
        /// The active calibration group name. Changing this triggers file reload when connected.
        /// </summary>
        [JsonIgnore]
        public string ActiveCalibrationGroupName
        {
            get => CalibrationGroupConfig.ActiveGroupName;
            set
            {
                lock (calibrationStateLock)
                {
                    if (CalibrationGroupConfig.ActiveGroupName == value) return;
                    string previousGroupName = CalibrationGroupConfig.ActiveGroupName;
                    CalibrationGroupConfig.ActiveGroupName = value;
                    OnPropertyChanged();
                    ApplyActiveGroup(previousGroupName);
                    if (!IsConnected)
                        SaveCalibrationConfig();
                }
            }
        }

        [JsonIgnore]
        public RelayCommand ApplyActiveGroupCommand { get; set; }

        /// <summary>
        /// Loads calibration config for the current SN.
        /// </summary>
        public void LoadCalibrationConfig()
        {
            if (string.IsNullOrEmpty(SerialNumber)) return;
            CalibrationGroupConfig = CalibrationGroupConfig.Load(SerialNumber);
            OnPropertyChanged(nameof(CalibrationGroupNames));
            OnPropertyChanged(nameof(ActiveCalibrationGroupName));
            ApplyActiveGroup();
        }

        /// <summary>
        /// Saves calibration config for the current SN.
        /// </summary>
        public bool SaveCalibrationConfig()
        {
            lock (calibrationStateLock)
            {
                if (string.IsNullOrEmpty(SerialNumber))
                {
                    LastOperationError = "设备序列号未知，无法保存标定配置";
                    return false;
                }

                CalibrationGroupConfig configuration = CalibrationGroupConfig.Clone();
                if (configuration.TrySave(SerialNumber, out string errorMessage))
                    return true;

                LastOperationError = $"保存标定配置失败：{errorMessage}";
                return false;
            }
        }

        /// <summary>
        /// Applies the active calibration group: updates WavelengthFile/MaguideFile and reloads if connected.
        /// </summary>
        private void ApplyActiveGroup(string? rollbackGroupName = null)
        {
            var group = CalibrationGroupConfig.ActiveGroup;
            if (group == null) return;

            WavelengthFile = group.WavelengthFile;
            MaguideFile = group.MaguideFile;

            if (IsConnected && Handle != IntPtr.Zero)
            {
                string? lastLoadedGroupName = loadedCalibration?.GroupName;
                CalibrationGroupConfig requestedConfiguration = CalibrationGroupConfig.Clone();
                int requestVersion = BeginCalibrationRequest("正在加载标定文件…", requiresConfigurationCommit: true);
                _ = ReloadActiveGroupAsync(
                    requestVersion,
                    requestedConfiguration,
                    rollbackGroupName,
                    lastLoadedGroupName);
            }
            else
            {
                loadedCalibration = null;
                CalibrationStatus = "连接光谱仪后加载标定文件";
            }
        }

        private async Task ReloadActiveGroupAsync(
            int requestVersion,
            CalibrationGroupConfig requestedConfiguration,
            string? rollbackGroupName,
            string? lastLoadedGroupName)
        {
            CalibrationGroup requestedGroup = requestedConfiguration.ActiveGroup
                ?? throw new InvalidOperationException("标定配置中没有活动分组");
            SpectrumCalibrationApplyResult result = await ReloadCalibrationFilesAsync(
                requestVersion,
                requestedGroup.GroupName,
                requestedGroup.WavelengthFile,
                requestedGroup.MaguideFile).ConfigureAwait(false);

            if (requestVersion != Volatile.Read(ref calibrationRequestVersion))
                return;

            if (result.IsSuccess)
            {
                if (CommitCalibrationConfiguration(requestedConfiguration, requestVersion))
                    return;

                if (requestVersion != Volatile.Read(ref calibrationRequestVersion))
                    return;

                string saveError = LastOperationError;
                if (TryRestoreConfiguredCalibration(lastLoadedGroupName, requestVersion))
                {
                    SpectrumCalibrationApplyResult restore = await RestoreConfiguredCalibrationAsync(requestVersion).ConfigureAwait(false);
                    string restoreStatus = restore.IsSuccess
                        ? $"标定切换未保存，已恢复：{ActiveCalibrationGroupName}（{saveError}）"
                        : $"标定切换未保存且恢复失败：{restore.ErrorMessage}";
                    TrySetCalibrationStatus(restore.RequestVersion, restoreStatus);
                }
                else
                {
                    ClearPendingCalibrationConfiguration(requestVersion);
                    SpectrumCalibrationSnapshot? loadedSnapshot = GetLoadedCalibrationSnapshot();
                    if (loadedSnapshot != null)
                        InvalidateLoadedCalibration(loadedSnapshot, $"标定配置保存失败：{saveError}");
                    TrySetCalibrationStatus(requestVersion, $"标定已加载但配置保存失败：{saveError}");
                }
                return;
            }

            string? restoredGroupName = loadedCalibration?.GroupName ?? rollbackGroupName;
            if (TryRestoreConfiguredCalibration(restoredGroupName, requestVersion))
            {
                ClearPendingCalibrationConfiguration(requestVersion);
                string failureStatus = IsCalibrationReady
                    ? $"标定切换失败，继续使用：{restoredGroupName}"
                    : $"标定切换失败，原标定也不可用：{result.ErrorMessage}";
                TrySetCalibrationStatus(requestVersion, failureStatus);
            }
            else
            {
                ClearPendingCalibrationConfiguration(requestVersion);
            }
        }

        private bool TryRestoreConfiguredCalibration(string? groupName, int expectedRequestVersion)
        {
            lock (calibrationStateLock)
            {
                if (expectedRequestVersion != calibrationRequestVersion)
                    return false;

                CalibrationGroup? group = CalibrationGroupConfig.Groups.FirstOrDefault(item =>
                    string.Equals(item.GroupName, groupName, StringComparison.Ordinal));
                if (group == null)
                    return false;

                CalibrationGroupConfig.ActiveGroupName = group.GroupName;
                _WavelengthFile = group.WavelengthFile;
                _MaguideFile = group.MaguideFile;
                OnPropertyChanged(nameof(ActiveCalibrationGroupName));
                OnPropertyChanged(nameof(WavelengthFile));
                OnPropertyChanged(nameof(MaguideFile));
                OnPropertyChanged(nameof(IsCalibrationReady));
                return true;
            }
        }

        private int BeginCalibrationRequest(
            string status,
            bool requiresConfigurationCommit = false,
            bool rejectWhenConfigurationPending = false)
        {
            lock (calibrationStateLock)
            {
                if (rejectWhenConfigurationPending && pendingCalibrationConfigurationVersion != 0)
                    return 0;

                int requestVersion = ++calibrationRequestVersion;
                calibrationLoadInProgress = true;
                if (requiresConfigurationCommit)
                {
                    pendingCalibrationConfigurationVersion = requestVersion;
                    OnPropertyChanged(nameof(IsCalibrationConfigurationPending));
                }
                CalibrationStatus = status;
                LastOperationError = string.Empty;
                return requestVersion;
            }
        }

        private void ClearPendingCalibrationConfiguration(int requestVersion)
        {
            lock (calibrationStateLock)
            {
                if (pendingCalibrationConfigurationVersion != requestVersion)
                    return;

                pendingCalibrationConfigurationVersion = 0;
                OnPropertyChanged(nameof(IsCalibrationConfigurationPending));
                OnPropertyChanged(nameof(IsCalibrationReady));
            }
        }

        internal bool IsCalibrationRequestCurrent(int requestVersion)
        {
            lock (calibrationStateLock)
                return requestVersion != 0 && requestVersion == calibrationRequestVersion;
        }

        private bool TrySetCalibrationStatus(int expectedRequestVersion, string status)
        {
            lock (calibrationStateLock)
            {
                if (expectedRequestVersion == 0 || expectedRequestVersion != calibrationRequestVersion)
                    return false;

                CalibrationStatus = status;
                return true;
            }
        }

        public Task<SpectrumCalibrationApplyResult> ApplyConfiguredCalibrationAsync(CancellationToken cancellationToken = default)
            => ApplyCalibrationRequestAsync(
                ActiveCalibrationGroupName,
                WavelengthFile,
                MaguideFile,
                requiresConfigurationCommit: false,
                rejectWhenConfigurationPending: true,
                cancellationToken);

        internal async Task<SpectrumCalibrationApplyResult> ApplyCalibrationAsync(
            string groupName,
            string wavelengthFile,
            string magnitudeFile,
            CancellationToken cancellationToken = default)
            => await ApplyCalibrationRequestAsync(
                groupName,
                wavelengthFile,
                magnitudeFile,
                requiresConfigurationCommit: true,
                rejectWhenConfigurationPending: false,
                cancellationToken).ConfigureAwait(false);

        internal async Task<SpectrumCalibrationApplyResult> RestoreConfiguredCalibrationAsync(
            int pendingRequestVersion,
            CancellationToken cancellationToken = default)
        {
            if (!TryBeginCalibrationRestore(
                pendingRequestVersion,
                out int restoreRequestVersion,
                out string groupName,
                out string wavelengthFile,
                out string magnitudeFile))
            {
                return new SpectrumCalibrationApplyResult(false, "标定恢复请求已被更新的选择替代");
            }

            try
            {
                SpectrumCalibrationApplyResult result = await ReloadCalibrationFilesAsync(
                    restoreRequestVersion,
                    groupName,
                    wavelengthFile,
                    magnitudeFile,
                    cancellationToken).ConfigureAwait(false);
                return result with { RequestVersion = restoreRequestVersion };
            }
            finally
            {
                ClearPendingCalibrationConfiguration(pendingRequestVersion);
            }
        }

        private bool TryBeginCalibrationRestore(
            int pendingRequestVersion,
            out int restoreRequestVersion,
            out string groupName,
            out string wavelengthFile,
            out string magnitudeFile)
        {
            lock (calibrationStateLock)
            {
                if (pendingRequestVersion == 0
                    || calibrationRequestVersion != pendingRequestVersion
                    || pendingCalibrationConfigurationVersion != pendingRequestVersion)
                {
                    restoreRequestVersion = 0;
                    groupName = string.Empty;
                    wavelengthFile = string.Empty;
                    magnitudeFile = string.Empty;
                    return false;
                }

                restoreRequestVersion = ++calibrationRequestVersion;
                groupName = ActiveCalibrationGroupName;
                wavelengthFile = WavelengthFile;
                magnitudeFile = MaguideFile;
                calibrationLoadInProgress = true;
                CalibrationStatus = "正在恢复上一组标定文件…";
                LastOperationError = string.Empty;
                return true;
            }
        }

        private async Task<SpectrumCalibrationApplyResult> ApplyCalibrationRequestAsync(
            string groupName,
            string wavelengthFile,
            string magnitudeFile,
            bool requiresConfigurationCommit,
            bool rejectWhenConfigurationPending,
            CancellationToken cancellationToken)
        {
            int requestVersion = BeginCalibrationRequest(
                "正在加载标定文件…",
                requiresConfigurationCommit,
                rejectWhenConfigurationPending);
            if (requestVersion == 0)
                return new SpectrumCalibrationApplyResult(false, "标定配置正在提交，请稍候");

            try
            {
                SpectrumCalibrationApplyResult result = await ReloadCalibrationFilesAsync(
                    requestVersion,
                    groupName,
                    wavelengthFile,
                    magnitudeFile,
                    cancellationToken).ConfigureAwait(false);
                if (requiresConfigurationCommit && !result.IsSuccess)
                    ClearPendingCalibrationConfiguration(requestVersion);
                return result with { RequestVersion = requestVersion };
            }
            catch
            {
                if (requiresConfigurationCommit)
                    ClearPendingCalibrationConfiguration(requestVersion);
                throw;
            }
        }

        private async Task<SpectrumCalibrationApplyResult> ReloadCalibrationFilesAsync(
            int requestVersion,
            string groupName,
            string wavelengthFile,
            string magnitudeFile,
            CancellationToken cancellationToken = default)
        {
            SpectrumCalibrationSnapshot? previousSnapshot = loadedCalibration;
            bool candidateLoadStarted = false;
            try
            {
                if (!TryCreateCalibrationSnapshot(groupName, wavelengthFile, magnitudeFile, out SpectrumCalibrationSnapshot? candidate, out string validationError))
                {
                    SpectrumCalibrationApplyResult invalid = new(false, validationError);
                    CommitCalibrationResult(requestVersion, previousSnapshot, invalid);
                    return invalid;
                }

                SpectrumCalibrationApplyResult result = await RunExclusiveAsync(token => Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (requestVersion != Volatile.Read(ref calibrationRequestVersion))
                        return new SpectrumCalibrationApplyResult(false, "标定加载请求已被更新的选择替代");
                    if (!IsConnected || Handle == IntPtr.Zero)
                        return new SpectrumCalibrationApplyResult(false, "光谱仪未连接");

                    candidateLoadStarted = true;
                    SpectrumCalibrationApplyResult loadResult;
                    try
                    {
                        loadResult = LoadCalibrationFilesCore(candidate!);
                    }
                    catch (Exception ex)
                    {
                        log.Error("加载候选标定时发生异常", ex);
                        loadResult = new SpectrumCalibrationApplyResult(false, ex.GetBaseException().Message);
                    }
                    if (loadResult.IsSuccess)
                        return CompleteCalibrationLoadWithinDeviceGate(requestVersion, candidate, loadResult);

                    if (previousSnapshot != null)
                    {
                        SpectrumCalibrationApplyResult restoreResult;
                        try
                        {
                            restoreResult = LoadCalibrationFilesCore(previousSnapshot);
                        }
                        catch (Exception ex)
                        {
                            log.Error("恢复上一组标定时发生异常", ex);
                            restoreResult = new SpectrumCalibrationApplyResult(false, ex.GetBaseException().Message);
                        }
                        if (restoreResult.IsSuccess)
                        {
                            SpectrumCalibrationApplyResult restoredFailure = loadResult with
                            {
                                ErrorMessage = $"{loadResult.ErrorMessage}；已恢复上一组标定"
                            };
                            return CompleteCalibrationLoadWithinDeviceGate(requestVersion, previousSnapshot, restoredFailure);
                        }

                        SpectrumCalibrationApplyResult restoreFailed = loadResult with
                        {
                            ErrorMessage = $"{loadResult.ErrorMessage}；恢复上一组标定也失败：{restoreResult.ErrorMessage}"
                        };
                        return CompleteCalibrationLoadWithinDeviceGate(requestVersion, null, restoreFailed);
                    }

                    return CompleteCalibrationLoadWithinDeviceGate(requestVersion, null, loadResult);
                }, CancellationToken.None), cancellationToken).ConfigureAwait(false);

                return result;
            }
            catch (OperationCanceledException)
            {
                SpectrumCalibrationApplyResult cancelled = new(false, "标定文件加载已取消");
                CommitCalibrationResult(requestVersion, previousSnapshot, cancelled);
                throw;
            }
            catch (Exception ex)
            {
                log.Warn("切换校准组时重新加载标定文件失败", ex);
                SpectrumCalibrationApplyResult failed = new(false, ex.GetBaseException().Message);
                CommitCalibrationResult(requestVersion, candidateLoadStarted ? null : previousSnapshot, failed);
                return failed;
            }
        }

        private bool CommitCalibrationResult(
            int requestVersion,
            SpectrumCalibrationSnapshot? snapshot,
            SpectrumCalibrationApplyResult result)
        {
            lock (calibrationStateLock)
            {
                if (requestVersion != calibrationRequestVersion)
                    return false;

                loadedCalibration = snapshot;
                calibrationLoadInProgress = false;
                LastOperationError = result.ErrorMessage;
                if (result.IsSuccess)
                    CalibrationStatus = $"标定已加载：{snapshot!.GroupName}";
                else if (snapshot != null)
                    CalibrationStatus = $"标定切换失败，已恢复：{snapshot.GroupName}";
                else
                    CalibrationStatus = $"标定不可用：{result.ErrorMessage}";
                return true;
            }
        }

        internal SpectrumCalibrationSnapshot? GetLoadedCalibrationSnapshot()
        {
            lock (calibrationStateLock)
                return loadedCalibration;
        }

        private SpectrumCalibrationApplyResult CompleteCalibrationLoadWithinDeviceGate(
            int requestVersion,
            SpectrumCalibrationSnapshot? effectiveSnapshot,
            SpectrumCalibrationApplyResult result)
        {
            if (CommitCalibrationResult(requestVersion, effectiveSnapshot, result))
                return result;

            SpectrumCalibrationSnapshot? declaredSnapshot = GetLoadedCalibrationSnapshot();
            if (declaredSnapshot != null && declaredSnapshot != effectiveSnapshot)
            {
                SpectrumCalibrationApplyResult restoreResult;
                try
                {
                    restoreResult = LoadCalibrationFilesCore(declaredSnapshot);
                }
                catch (Exception ex)
                {
                    log.Error("恢复被替代请求之前的标定时发生异常", ex);
                    restoreResult = new SpectrumCalibrationApplyResult(false, ex.GetBaseException().Message);
                }

                if (!restoreResult.IsSuccess)
                {
                    InvalidateLoadedCalibration(
                        declaredSnapshot,
                        $"被替代的标定请求已改变硬件，恢复失败：{restoreResult.ErrorMessage}");
                }
            }

            return new SpectrumCalibrationApplyResult(false, "标定加载请求已被更新的选择替代");
        }

        private void InvalidateLoadedCalibration(SpectrumCalibrationSnapshot expectedSnapshot, string errorMessage)
        {
            lock (calibrationStateLock)
            {
                if (loadedCalibration != expectedSnapshot)
                    return;

                loadedCalibration = null;
                LastOperationError = errorMessage;
                if (calibrationLoadInProgress)
                    OnPropertyChanged(nameof(IsCalibrationReady));
                else
                    CalibrationStatus = $"标定不可用：{errorMessage}";
            }
        }

        internal bool CommitCalibrationConfiguration(CalibrationGroupConfig configuration, int expectedRequestVersion = 0)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            lock (calibrationStateLock)
            {
                if (expectedRequestVersion != 0 && expectedRequestVersion != calibrationRequestVersion)
                {
                    LastOperationError = "标定加载请求已被更新的选择替代";
                    return false;
                }

                CalibrationGroupConfig committedConfiguration = configuration.Clone();
                CalibrationGroup? activeGroup = committedConfiguration.ActiveGroup;
                if (activeGroup == null)
                    throw new InvalidOperationException("标定配置中没有活动分组");

                if (string.IsNullOrEmpty(SerialNumber))
                {
                    LastOperationError = "设备序列号未知，无法保存标定配置";
                    return false;
                }
                if (!committedConfiguration.TrySave(SerialNumber, out string saveError))
                {
                    LastOperationError = $"保存标定配置失败：{saveError}";
                    return false;
                }

                CalibrationGroupConfig = committedConfiguration;
                activeGroup = CalibrationGroupConfig.ActiveGroup
                    ?? throw new InvalidOperationException("标定配置中没有活动分组");
                _WavelengthFile = activeGroup.WavelengthFile;
                _MaguideFile = activeGroup.MaguideFile;
                pendingCalibrationConfigurationVersion = 0;
                OnPropertyChanged(nameof(IsCalibrationConfigurationPending));
                OnPropertyChanged(nameof(ActiveCalibrationGroupName));
                OnPropertyChanged(nameof(WavelengthFile));
                OnPropertyChanged(nameof(MaguideFile));
                OnPropertyChanged(nameof(IsCalibrationReady));

                if (IsCalibrationReady)
                    CalibrationStatus = $"标定已加载：{activeGroup.GroupName}";
                else if (!IsConnected)
                    CalibrationStatus = "连接光谱仪后加载标定文件";

                LastOperationError = string.Empty;
                return true;
            }
        }

        internal static bool TryCreateCalibrationSnapshot(
            string groupName,
            string wavelengthFile,
            string magnitudeFile,
            out SpectrumCalibrationSnapshot? snapshot,
            out string errorMessage)
        {
            snapshot = null;
            errorMessage = string.Empty;
            try
            {
                string wavelengthPath = Path.GetFullPath(wavelengthFile);
                CalibrationFileValidationResult wavelengthValidation = CalibrationFileValidator.ValidateWavelengthFile(wavelengthPath);
                if (!wavelengthValidation.IsValid)
                {
                    errorMessage = $"波长文件无效：{wavelengthValidation.Message}";
                    return false;
                }

                string magnitudePath = Path.GetFullPath(magnitudeFile);
                CalibrationFileValidationResult magnitudeValidation = CalibrationFileValidator.ValidateMaguideFile(magnitudePath);
                if (!magnitudeValidation.IsValid)
                {
                    errorMessage = $"幅值文件无效：{magnitudeValidation.Message}";
                    return false;
                }

                snapshot = new SpectrumCalibrationSnapshot(
                    groupName,
                    wavelengthPath,
                    ComputeFileSha256(wavelengthPath),
                    magnitudePath,
                    ComputeFileSha256(magnitudePath));
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                errorMessage = $"无法读取标定文件：{ex.GetBaseException().Message}";
                return false;
            }
        }

        private static string ComputeFileSha256(string filePath)
        {
            using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        /// <summary>
        /// Called when the CFW (filter wheel) switches to a position. If a calibration group
        /// matches the ND position name, it auto-switches.
        /// </summary>
        public void OnNDPositionChanged(string ndPositionName)
        {
            string? groupName;
            lock (calibrationStateLock)
                groupName = CalibrationGroupConfig.FindGroupForNDPosition(ndPositionName)?.GroupName;

            if (groupName != null)
            {
                log.Debug($"ND 位置切换至 '{ndPositionName}'，自动切换校准组 '{groupName}'");
                ActiveCalibrationGroupName = groupName;
            }
            else
            {
                log.Debug($"ND 位置切换至 '{ndPositionName}'，无匹配校准组");
            }
        }

        /// <summary>
        /// Called when the filter wheel controller changes position.
        /// Auto-switches calibration group if a mapping exists (by FilterWheelPosition or by ND name).
        /// </summary>
        private void OnFilterWheelPositionChanged(int position)
        {
            if (Volatile.Read(ref suppressFilterWheelCalibrationSwitchCount) > 0)
            {
                log.Debug($"滤光轮临时切换至 {position}，保持当前测量标定组不变");
                return;
            }

            // First try to find a group by FilterWheelPosition
            string? groupName;
            string? ndName;
            lock (calibrationStateLock)
            {
                groupName = CalibrationGroupConfig.FindGroupForFilterWheelPosition(position)?.GroupName;
                ndName = groupName == null ? FilterWheelConfig.GetHoleName(position) : null;
            }

            if (groupName != null)
            {
                log.Debug($"滤光轮位置切换至 {position}，自动切换校准组 '{groupName}'");
                ActiveCalibrationGroupName = groupName;
                return;
            }

            // Fallback: try to find by ND name
            if (!string.IsNullOrEmpty(ndName))
            {
                OnNDPositionChanged(ndName);
            }
            else
            {
                log.Debug($"滤光轮位置切换至 {position}，无匹配校准组");
            }
        }

        public SpectrometerManager()
        {
            MaguideFile = "Magiude.dat";
            ApplyActiveGroupCommand = new RelayCommand(a => ApplyActiveGroup());

            shutter.Device = this;
            wheel.Device = this;
            wheel.PositionChanged += OnFilterWheelPositionChanged;
        }
        public FilterWheelConfig FilterWheelConfig => Config.FilterWheelConfig;

        public async Task<(int Result, string Json)> GetSpectrometerSerialNumbersAsync(CancellationToken cancellationToken = default)
        {
            SpectrometerType type = Config.SpectrometerType;
            bool gaolitongUsb = Config.IsGaolitongUsb;
            int port = type == SpectrometerType.Gaolitong ? 0 : GetConfiguredComPort();
            (int Result, string Json) discovery = await RunExclusiveAsync(token => Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                using var lease = gaolitongUsb ? SpectrometerDriverLease.TryAcquire() : null;
                if (gaolitongUsb && lease == null) return (OperationBusy, string.Empty);
                const int bufferLength = 1024;
                StringBuilder result = new(bufferLength);
                int nativeResult = Spectrometer.CM_Emission_GetAllSN((int)type, port, result, bufferLength);
                return (nativeResult, result.ToString());
            }, token), cancellationToken).ConfigureAwait(false);

            if (!HasDeviceList(discovery.Result, discovery.Json))
                log.Warn($"获取光谱仪设备列表失败: Type={type}, NativeResult={discovery.Result}");
            return discovery;
        }

        internal static bool HasDeviceList(int result, string json) => result == 1 || (result == 0 && !string.IsNullOrWhiteSpace(json));


        public class SpectrometerSnResult
        {
            [JsonProperty("number")]
            public int Number { get; set; }

            [JsonProperty("ID")]
            public List<string> IDs { get; set; }
        }
        internal static string[] ReadSerialNumberList(string raw)
        {
            var result = JsonConvert.DeserializeObject<SpectrometerSnResult>(raw);
            if (result?.IDs == null)
                throw new JsonSerializationException("Missing spectrum discovery serial numbers.");
            return result.IDs.Where(sn => !string.IsNullOrWhiteSpace(sn)).ToArray();
        }

        internal static string FormatSerialNumberResult(string raw)
        {
            string[] serials = ReadSerialNumberList(raw);
            if (serials.Length == 0)
                return DisplayText.Get("未检测到光谱仪。请检查设备是否通电，以及连接方式是否正确。");
            if (serials.Length == 1)
                return DisplayText.Format($"设备序列号：{serials[0]}");

            var formattedList = serials.Select((sn, index) => $"{index + 1}. {sn}");
            return DisplayText.Format($"检测到 {serials.Length} 台光谱仪") + Environment.NewLine + string.Join(Environment.NewLine, formattedList);
        }


        public MeasurementDataConfig MeasurementDataConfig { get; set; } = new MeasurementDataConfig();
        public IntTimeConfig IntTimeConfig => MeasurementDataConfig.IntTimeConfig;

        public GetDataConfig GetDataConfig => MeasurementDataConfig.GetDataConfig;



        /// <summary>
        /// 连续测试时间
        /// </summary>
        public int MeasurementInterval { get => _MeasurementInterval; set { if (value <= 0) return;  _MeasurementInterval = value;  OnPropertyChanged(); } }
        private int _MeasurementInterval = 30;
        /// <summary>
        /// 连续测试次数
        /// </summary>
        public int MeasurementNum { get => _MeasurementNum; set { if (value <= 0) return; _MeasurementNum = value; OnPropertyChanged(); } }
        private int _MeasurementNum = 30;
        /// <summary>
        /// 当前测试数
        /// </summary>
        public int LoopMeasureNum { get => _LoopMeasureNum; set { _LoopMeasureNum = value; OnPropertyChanged(); } }
        private int _LoopMeasureNum;


        private static int MyCallback(IntPtr strText, int nLen)
        {
            string text = Marshal.PtrToStringAnsi(strText, nLen);
            log.Debug("光谱仪回调: " + text);
            return 0;
        }

        /// <summary>
        /// Runs one device operation after all earlier operations have completed.
        /// </summary>
        public T RunExclusive<T>(Func<T> operation, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(operation);
            deviceOperationGate.Wait(cancellationToken);
            try
            {
                return operation();
            }
            finally
            {
                deviceOperationGate.Release();
            }
        }

        /// <summary>
        /// Runs one asynchronous device operation after all earlier operations have completed.
        /// </summary>
        public async Task<T> RunExclusiveAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(operation);
            await deviceOperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await operation(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                deviceOperationGate.Release();
            }
        }

        /// <summary>
        /// Attempts to start an operation immediately instead of queuing another measurement.
        /// </summary>
        public async Task<(bool Entered, T? Result)> TryRunExclusiveAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(operation);
            if (!await deviceOperationGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return (false, default);
            }

            try
            {
                // Direct controller callers may already be in flight. Do not collect light through a moving path.
                if (ShutterController.IsBusy || FilterWheelController.IsBusy) return (false, default);
                return (true, await operation(cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                deviceOperationGate.Release();
            }
        }

        // Manual commands share the capture gate. Automatic dark operations already own it.
        internal async Task<bool> TryRunOpticalControlAsync(Func<Task<bool>> action)
        {
            var operation = await TryRunExclusiveAsync(_ => action()).ConfigureAwait(false);
            return operation.Entered && operation.Result;
        }

        public int Connect(CancellationToken cancellationToken = default) => RunExclusive(ConnectCore, cancellationToken);

        public Task<int> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.Run(() => Connect(cancellationToken), cancellationToken);

        private int ConnectCore()
        {
            if (IsConnected && Handle != IntPtr.Zero)
            {
                return 1;
            }

            SpectrumConfig config = Config;
            SpectrometerType type = config.SpectrometerType;
            string? gaolitongUsbSerialNumber = config.IsGaolitongUsb ? config.GaolitongUsbSerialNumber.Trim() : null;
            if (gaolitongUsbSerialNumber is { Length: 0 })
                return GaolitongUsbSerialNumberRequired;

            if (Handle != IntPtr.Zero && DisconnectCore() == Spectrometer.CloseFailedErrorCode)
                return Spectrometer.CloseFailedErrorCode;

            if (!SpectrometerNativeSession.TryAcquire(SpectrometerNativeSessionOwner.Main))
            {
                log.Warn("光谱仪驱动已被其他会话占用，或上次释放失败，主光谱仪暂时不能连接");
                return OperationBusy;
            }

            try
            {
                Handle = Spectrometer.CM_CreateEmission((int)type, MyCallback);
                if (Handle == IntPtr.Zero)
                {
                    ResetConnectionState();
                    log.Error("创建光谱仪实例失败");
                    return -1;
                }

                int result = gaolitongUsbSerialNumber != null
                    ? Spectrometer.CM_Emission_InitGaolitongUsb(Handle, gaolitongUsbSerialNumber)
                    : Spectrometer.CM_Emission_Init(Handle, GetConfiguredComPort(), config.BaudRate);
                if (result != 1)
                {
                    string errorMessage = Spectrometer.GetErrorMessage(result);
                    log.Error($"光谱仪连接失败: {errorMessage}");
                    return DisconnectCore() == Spectrometer.CloseFailedErrorCode ? Spectrometer.CloseFailedErrorCode : result;
                }

                ReadSerialNumberCore();
                try
                {
                    var license = SpectrumLicenseFiles.ReadForSerial(SerialNumber);
                    if (license.IsExpired(DateTime.Now))
                        throw new InvalidOperationException(DisplayText.Format($"光谱仪 {SerialNumber} 的许可证已过期。请导入新的许可证。"));
                }
                catch (InvalidOperationException ex)
                {
                    if (DisconnectCore() == Spectrometer.CloseFailedErrorCode)
                        return Spectrometer.CloseFailedErrorCode;
                    LastOperationError = ex.Message;
                    log.Warn($"光谱仪许可证校验未通过: {LastOperationError}");
                    return LicenseUnavailable;
                }
                RestoreAdaptiveDarkForSerialNumber();

                // Loading the group updates both file paths. IsConnected remains false here,
                // so ApplyActiveGroup does not load the same files a second time.
                LoadCalibrationConfig();
                HardwareModel = type switch
                {
                    SpectrometerType.CMvSpectra => "SP-100",
                    SpectrometerType.LightModule => "SP-10",
                    SpectrometerType.Gaolitong => "高利通",
                    _ => type.ToString()
                };
                IsConnected = true;

                if (!TryCreateCalibrationSnapshot(ActiveCalibrationGroupName, WavelengthFile, MaguideFile, out SpectrumCalibrationSnapshot? calibration, out string calibrationError))
                {
                    LastOperationError = calibrationError;
                    CalibrationStatus = $"标定不可用：{calibrationError}";
                    log.Error(CalibrationStatus);
                }
                else
                {
                    SpectrumCalibrationApplyResult calibrationResult = LoadCalibrationFilesCore(calibration!);
                    if (!calibrationResult.IsSuccess)
                    {
                        LastOperationError = calibrationResult.ErrorMessage;
                        CalibrationStatus = $"标定不可用：{calibrationResult.ErrorMessage}";
                        log.Error(CalibrationStatus);
                    }
                    else
                    {
                        loadedCalibration = calibration;
                        LastOperationError = string.Empty;
                        CalibrationStatus = $"标定已加载：{calibration!.GroupName}";
                    }
                }

                int sp100Result = ApplySp100ConfigurationCore();
                if (sp100Result != 1)
                {
                    log.Warn($"SP100 参数设置失败: {Spectrometer.GetErrorMessage(sp100Result)}");
                }

                log.Info($"光谱仪连接成功，型号 {HardwareModel}，序列号 {SerialNumber}");
                return 1;
            }
            catch
            {
                DisconnectCore();
                throw;
            }
        }

        public Task<bool> ReconnectAsync(int maxAttempts = 6, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);

            return RunExclusiveAsync(async token =>
            {
                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    log.Warn($"尝试重连光谱仪 ({attempt}/{maxAttempts})");
                    if (DisconnectCore() == Spectrometer.CloseFailedErrorCode)
                        return false;
                    await Task.Delay(200, token).ConfigureAwait(false);

                    int result = ConnectCore();
                    if (result == 1)
                    {
                        log.Info("光谱仪重连成功");
                        return true;
                    }
                    if (result is LicenseUnavailable or GaolitongUsbSerialNumberRequired or Spectrometer.CloseFailedErrorCode)
                        return false;

                    log.Debug($"重连尝试 {attempt} 失败: {GetOperationErrorMessage(result)}");
                    if (attempt < maxAttempts)
                    {
                        await Task.Delay(200, token).ConfigureAwait(false);
                    }
                }

                return false;
            }, cancellationToken);
        }

        public int Disconnect(CancellationToken cancellationToken = default) => RunExclusive(DisconnectCore, cancellationToken);

        public Task<int> DisconnectAsync(CancellationToken cancellationToken = default) =>
            Task.Run(() => Disconnect(cancellationToken), cancellationToken);

        private int DisconnectCore()
        {
            IntPtr handle = Handle;
            if (handle == IntPtr.Zero)
            {
                ResetConnectionState();
                return 1;
            }

            int closeResult = -1;
            int releaseResult = -1;
            try
            {
                closeResult = Spectrometer.CM_Emission_Close(handle);
            }
            finally
            {
                try
                {
                    releaseResult = Spectrometer.CM_ReleaseEmission(handle);
                }
                finally
                {
                    // Deleting the wrapper can succeed even if the SDK failed to close the FTDI device.
                    if (closeResult == Spectrometer.CloseFailedErrorCode || releaseResult != 1)
                        SpectrometerNativeSession.Quarantine(SpectrometerNativeSessionOwner.Main);
                    ResetConnectionState();
                }
            }

            if (closeResult != 1)
            {
                log.Warn($"关闭光谱仪失败: {Spectrometer.GetErrorMessage(closeResult)}");
            }
            if (releaseResult != 1)
            {
                log.Warn($"释放光谱仪失败: {Spectrometer.GetErrorMessage(releaseResult)}");
            }

            return closeResult != 1 ? closeResult : releaseResult;
        }

        private void ResetConnectionState()
        {
            lock (calibrationStateLock)
            {
                calibrationRequestVersion++;
                calibrationLoadInProgress = false;
                pendingCalibrationConfigurationVersion = 0;
                OnPropertyChanged(nameof(IsCalibrationConfigurationPending));
                loadedCalibration = null;
                adaptiveDarkTable = null;
                session = new SpectrumMeasurementSession();
                Handle = IntPtr.Zero;
                IsConnected = false;
                SerialNumber = string.Empty;
                CalibrationStatus = "标定文件尚未加载";
            }
            SpectrometerNativeSession.Release(SpectrometerNativeSessionOwner.Main);
        }

        private int GetConfiguredComPort()
        {
            if (!Config.IsComPort)
            {
                return 0;
            }

            string value = Config.SzComName.Replace("COM", string.Empty, StringComparison.OrdinalIgnoreCase);
            if (int.TryParse(value, out int comPort))
            {
                return comPort;
            }

            throw new FormatException($"无效串口名称: {Config.SzComName}");
        }

        private void ReadSerialNumberCore()
        {
            try
            {
                StringBuilder serialNumber = new(1024);
                int result = Spectrometer.CM_GetSpectrSerialNumber(Handle, serialNumber);
                if (result == 1 && !string.IsNullOrWhiteSpace(serialNumber.ToString()))
                {
                    SerialNumber = serialNumber.ToString().Trim();
                    return;
                }

                log.Warn($"获取序列号失败: {Spectrometer.GetErrorMessage(result)}");
            }
            catch (Exception ex)
            {
                log.Warn("读取序列号异常", ex);
            }

            SerialNumber = "Unknown";
        }

        private static bool IsKnownSerialNumber(string serialNumber) =>
            !string.IsNullOrWhiteSpace(serialNumber) && !string.Equals(serialNumber, "Unknown", StringComparison.OrdinalIgnoreCase);

        internal SpectrumAdaptiveDarkStore AdaptiveDarkStore
        {
            get => adaptiveDarkStore ??= new();
            init => adaptiveDarkStore = value;
        }

        private void RestoreAdaptiveDarkForSerialNumber()
        {
            adaptiveDarkTable = null;
            string serialNumber = SerialNumber;
            if (!IsKnownSerialNumber(serialNumber))
                return;

            try
            {
                adaptiveDarkTable = AdaptiveDarkStore.Load(serialNumber);
                if (adaptiveDarkTable == null)
                    log.Debug($"未找到光谱仪 {serialNumber} 的自适应暗表");
                else
                    log.Info($"已加载光谱仪 {serialNumber} 的自适应暗表");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                log.Warn($"无法加载光谱仪 {serialNumber} 的自适应暗表，请重新初始化", ex);
            }
        }

        private SpectrumCalibrationApplyResult LoadCalibrationFilesCore(SpectrumCalibrationSnapshot snapshot)
        {
            int wavelengthResult = Spectrometer.CM_Emission_LoadWavaLengthFile(Handle, snapshot.WavelengthPath);
            if (wavelengthResult != 1)
            {
                string message = $"加载波长文件失败：{Spectrometer.GetErrorMessage(wavelengthResult)}";
                log.Warn($"{message}，文件: {snapshot.WavelengthPath}");
                return new SpectrumCalibrationApplyResult(false, message);
            }

            log.Info($"加载波长文件成功: {snapshot.WavelengthPath}");
            int magnitudeResult = Spectrometer.CM_Emission_LoadMagiudeFile(Handle, snapshot.MagnitudePath);
            if (magnitudeResult != 1)
            {
                string message = $"加载幅值文件失败：{Spectrometer.GetErrorMessage(magnitudeResult)}";
                log.Warn($"{message}，文件: {snapshot.MagnitudePath}");
                return new SpectrumCalibrationApplyResult(false, message);
            }

            log.Info($"加载幅值文件成功: {snapshot.MagnitudePath}");
            return SpectrumCalibrationApplyResult.Success;
        }

        private int ApplySp100ConfigurationCore()
        {
            if (Handle == IntPtr.Zero)
                return -1;

            log.Debug($"设置 SP100 参数: IsEnabled={SetEmissionSP100Config.IsEnabled}, nStartPos={SetEmissionSP100Config.nStartPos}, nEndPos={SetEmissionSP100Config.nEndPos}, dMeanThreshold={SetEmissionSP100Config.dMeanThreshold}");
            return Spectrometer.CM_SetEmissionSP100(Handle, SetEmissionSP100Config.IsEnabled, SetEmissionSP100Config.nStartPos, SetEmissionSP100Config.nEndPos, SetEmissionSP100Config.dMeanThreshold);
        }

        public Task<int> ApplySp100ConfigurationAsync(CancellationToken cancellationToken = default) =>
            Task.Run(() => RunExclusive(ApplySp100ConfigurationCore, cancellationToken), cancellationToken);

        /// <summary>
        /// 执行校零操作，按配置自动处理快门或滤色轮遮光控制
        /// 可被定时任务和Socket指令共享调用
        /// </summary>
        /// <returns>校零结果：1=成功，其他=失败</returns>
        public async Task<int> PerformDarkCalibrationAsync(
            bool requireAutomaticControl = false,
            CancellationToken cancellationToken = default)
        {
            float requestedTime = IntTime;
            int requestedAverage = Average;
            bool sync = GetDataConfig.IsSyncFrequencyEnabled;
            double frequency = GetDataConfig.Syncfreq;
            int factor = GetDataConfig.SyncfreqFactor;
            var operation = await TryRunExclusiveAsync(
                token => Task.Run(async () =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsConnected || Handle == IntPtr.Zero)
                        return -1;

                    var (integralTime, average) = sync
                        ? SpectrumSyncTiming.Calculate(requestedTime, requestedAverage, frequency, factor)
                        : (requestedTime, requestedAverage);

                    float[] dark = new float[CalibrationSampleCapacity];
                    int sampleCount = 0;
                    (int result, string error) = await ExecuteDarkOperationWithConfiguredControlCoreAsync(
                        requireAutomaticControl,
                        token,
                        () => CaptureRaw(Handle, integralTime, average, dark, out sampleCount)).ConfigureAwait(false);
                    if (result == 1)
                    {
                        token.ThrowIfCancellationRequested();
                        if (sampleCount <= 0 || sampleCount > dark.Length)
                        {
                            LastOperationError = $"暗数据有效点数 {sampleCount} 无效";
                            return CalibrationUnavailable;
                        }
                        Session.Dark = new(dark, sampleCount, Source: "Zero", IntegralTime: integralTime, Average: average);
                    }
                    LastOperationError = error;
                    return result;
                }, CancellationToken.None),
                cancellationToken).ConfigureAwait(false);

            return operation.Entered ? operation.Result : OperationBusy;
        }

        public bool TryGetAutomaticDarkControlReady(out string errorMessage)
        {
            if (AutodarkParam.ControlMode == AutoDarkControlMode.FilterWheel)
            {
                if (!FilterWheelController.IsConnected)
                {
                    errorMessage = "滤色轮未连接，无法自动校零";
                    return false;
                }
                if (AutodarkParam.FilterWheelDarkPosition is < 0 or > 4)
                {
                    errorMessage = "请在自动校零参数中设置滤色轮遮光孔位（0-4）";
                    return false;
                }

                errorMessage = string.Empty;
                return true;
            }

            if (!ShutterController.IsConnected)
            {
                errorMessage = Properties.Resources.NoShutterAutoZero;
                return false;
            }

            errorMessage = string.Empty;
            return true;
        }

        private Task<(int Result, string Error)> ExecuteDarkOperationWithConfiguredControlCoreAsync(
            bool requireAutomaticControl,
            CancellationToken cancellationToken,
            Func<int> darkOperation)
        {
            return AutodarkParam.ControlMode == AutoDarkControlMode.FilterWheel
                ? ExecuteDarkOperationWithFilterWheelCoreAsync(requireAutomaticControl, cancellationToken, darkOperation)
                : ExecuteDarkOperationWithShutterCoreAsync(requireAutomaticControl, cancellationToken, darkOperation);
        }

        internal async Task<(int Result, string Error)> ExecuteDarkOperationWithShutterCoreAsync(
            bool requireAutomaticControl,
            CancellationToken cancellationToken,
            Func<int> darkOperation)
        {
            var shutter = ShutterController;
            bool shouldControlShutter = shutter.IsConnected;
            if (requireAutomaticControl && !shouldControlShutter)
                return (ShutterOperationFailed, Properties.Resources.NoShutterAutoZero);

            // Restore with the same direction used for blocking, even on cancellation or a settings reload.
            bool reverse = shouldControlShutter && shutter.Config.ReverseShutter;
            Task<bool> SetLightAsync(bool transmitting) => shutter.SendLetterAsync(SpectrumShutterProtocol.Command(transmitting, reverse));

            if (shouldControlShutter)
            {
                log.Debug("按光闸配置遮光，进行校零");
                if (!await SetLightAsync(false).ConfigureAwait(false))
                {
                    string blockError = string.IsNullOrWhiteSpace(shutter.LastErrorMessage)
                        ? "光闸未能确认遮光"
                        : shutter.LastErrorMessage;
                    log.Warn($"{blockError}，校零已取消；尝试恢复通光");
                    bool recovered = await SetLightAsync(true).ConfigureAwait(false);
                    string recoveryError = recovered
                        ? string.Empty
                        : string.IsNullOrWhiteSpace(shutter.LastErrorMessage)
                            ? "；恢复通光也失败，请检查光路"
                            : $"；{shutter.LastErrorMessage}，请检查光路";
                    return (ShutterOperationFailed, $"{blockError}，校零已取消{recoveryError}");
                }
            }

            int result;
            bool lightRestored = true;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                result = darkOperation();
            }
            finally
            {
                if (shouldControlShutter)
                {
                    log.Debug("按光闸配置恢复通光");
                    lightRestored = await SetLightAsync(true).ConfigureAwait(false);
                }
            }

            if (!lightRestored)
                return (ShutterOperationFailed, string.IsNullOrWhiteSpace(shutter.LastErrorMessage)
                    ? "校零后光闸未能恢复通光，请检查光路"
                    : $"{shutter.LastErrorMessage}，请检查光路");
            if (shouldControlShutter && reverse != shutter.Config.ReverseShutter)
                return (ShutterOperationFailed, DisplayText.Get("自动校零设置已更改，请重新测量。"));
            return result == 1
                ? (1, string.Empty)
                : (result, $"校零失败: {Spectrometer.GetErrorMessage(result)}");
        }

        internal async Task<(int Result, string Error)> ExecuteDarkOperationWithFilterWheelCoreAsync(
            bool requireAutomaticControl,
            CancellationToken cancellationToken,
            Func<int> darkOperation)
        {
            bool shouldControlFilterWheel = FilterWheelController.IsConnected;
            if (requireAutomaticControl && !shouldControlFilterWheel)
                return (FilterWheelOperationFailed, "滤色轮未连接，无法自动校零");
            if (!shouldControlFilterWheel)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int manualResult = darkOperation();
                return manualResult == 1
                    ? (1, string.Empty)
                    : (manualResult, $"校零失败: {Spectrometer.GetErrorMessage(manualResult)}");
            }

            int darkPosition = AutodarkParam.FilterWheelDarkPosition;
            if (darkPosition is < 0 or > 4)
                return (FilterWheelOperationFailed, "请在自动校零参数中设置滤色轮遮光孔位（0-4）");

            int originalPosition = FilterWheelController.CurrentPosition;
            if (originalPosition < 0)
                originalPosition = await FilterWheelController.QueryPositionAsync().ConfigureAwait(false);
            if (originalPosition is < 0 or > 4)
                return (FilterWheelOperationFailed, "无法读取滤色轮当前孔位，校零已取消");
            if (requireAutomaticControl && originalPosition == darkPosition)
                return (FilterWheelOperationFailed, "滤色轮当前已在遮光孔位，无法确定校零后要恢复的测量孔位");

            bool restoreRequired = originalPosition != darkPosition;
            bool switchedToDark = !restoreRequired;
            bool restored = true;
            int result = FilterWheelOperationFailed;
            string error = string.Empty;

            Interlocked.Increment(ref suppressFilterWheelCalibrationSwitchCount);
            try
            {
                if (restoreRequired)
                {
                    log.Debug($"滤色轮从测量孔位 {originalPosition} 切换到遮光孔位 {darkPosition} 进行校零");
                    switchedToDark = await FilterWheelController.SetPositionAsync(darkPosition).ConfigureAwait(false);
                    if (!switchedToDark)
                    {
                        error = string.IsNullOrWhiteSpace(FilterWheelController.LastErrorMessage)
                            ? $"滤色轮未能切换到遮光孔位 {darkPosition}"
                            : FilterWheelController.LastErrorMessage;
                    }
                }

                if (switchedToDark)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    result = darkOperation();
                    if (result != 1)
                        error = $"校零失败: {Spectrometer.GetErrorMessage(result)}";
                }
            }
            finally
            {
                if (restoreRequired)
                {
                    log.Debug($"滤色轮恢复测量孔位 {originalPosition}");
                    restored = await FilterWheelController.SetPositionAsync(originalPosition).ConfigureAwait(false);
                    if (!restored)
                        log.Error($"滤色轮未能恢复测量孔位 {originalPosition}: {FilterWheelController.LastErrorMessage}");
                }
                Interlocked.Decrement(ref suppressFilterWheelCalibrationSwitchCount);
            }

            if (!restored)
            {
                string restoreError = string.IsNullOrWhiteSpace(FilterWheelController.LastErrorMessage)
                    ? $"滤色轮未能恢复测量孔位 {originalPosition}，请检查光路"
                    : $"{FilterWheelController.LastErrorMessage}，请检查光路";
                return (FilterWheelOperationFailed, string.IsNullOrWhiteSpace(error) ? restoreError : $"{error}；{restoreError}");
            }
            if (!switchedToDark)
                return (FilterWheelOperationFailed, $"{error}，校零已取消");
            return result == 1 ? (1, string.Empty) : (result, error);
        }

        /// <summary>
        /// Event raised when dark data or light data has been acquired, for chart refresh.
        /// </summary>
        public event EventHandler DataAcquired;

        private const int CalibrationSampleCapacity = SpectrumMeasurementSession.Capacity;
        private volatile SpectrumMeasurementSession session = new();
        internal SpectrumMeasurementSession Session => session;
        internal SpectrumSamples DarkSamples => Session.Dark;
        internal void NotifyCalibrationPreview() => DataAcquired?.Invoke(this, EventArgs.Empty);

        // Programmatic callers share a preview for the connection. Each dialog has its own.
        internal AmplitudeCalibration Amplitude => Session.GetAmplitude(this);
        internal SpectrumSamples LightSamples => Amplitude.Light;
        public Task<int> CaptureLightDataAsync(CancellationToken cancellationToken = default) => Amplitude.CaptureAsync(false, cancellationToken);
        public Task<int> CaptureDarkDataAsync(CancellationToken cancellationToken = default) => Amplitude.CaptureAsync(true, cancellationToken);
        public Task<(int CaptureResult, int GenerateResult)> GenerateAmplitudeAsync(string outputPath, CancellationToken cancellationToken = default)
            => Amplitude.GenerateAsync(outputPath, cancellationToken);

        public float IntTime { get => _IntTime; set { _IntTime = value; OnPropertyChanged(); } }
        private float _IntTime = 100;

        public int Average { get => _Average; set { _Average = value; OnPropertyChanged(); } }
        private int _Average = 1;

        public string WavelengthFile
        {
            get => _WavelengthFile;
            set
            {
                if (string.Equals(_WavelengthFile, value, StringComparison.Ordinal)) return;
                _WavelengthFile = value;
                OnPropertyChanged();
                OnCalibrationPathChanged();
            }
        }
        private string _WavelengthFile = "WavaLength.dat";

        public string CSFile { get => _CSFile; set { _CSFile = value; OnPropertyChanged(); } }
        private string _CSFile;

        public string MaguideFile
        {
            get => _MaguideFile;
            set
            {
                if (string.Equals(_MaguideFile, value, StringComparison.Ordinal)) return;
                _MaguideFile = value;
                OnPropertyChanged();
                OnCalibrationPathChanged();
            }
        }
        private string _MaguideFile;

        private void OnCalibrationPathChanged()
        {
            OnPropertyChanged(nameof(IsCalibrationReady));
            if (IsConnected && !IsCalibrationReady)
                CalibrationStatus = "标定配置已改变，等待重新加载";
        }

        public string MaguideFileOutput { get => _MaguideFileOutput; set { _MaguideFileOutput = value; OnPropertyChanged(); } }
        private string _MaguideFileOutput;



        public AutodarkParam AutodarkParam { get => _AutodarkParam; set { _AutodarkParam = value; OnPropertyChanged(); } }
        private AutodarkParam _AutodarkParam = new AutodarkParam();

        /// <summary>
        /// 自动校零
        /// </summary>
        public bool EnableAutodark { get => _EnableAutodark; set { _EnableAutodark = value; OnPropertyChanged(); if (value) EnableAdaptiveAutoDark = false;  } }
        private bool _EnableAutodark;

        /// <summary>
        /// 自适应校零
        /// </summary>
        public bool EnableAdaptiveAutoDark { get => _EnableAdaptiveAutoDark; set { _EnableAdaptiveAutoDark = value; OnPropertyChanged();  if (value) EnableAutodark = false;  } }
        private bool _EnableAdaptiveAutoDark;



        /// <summary>
        /// 启动自动积分
        /// </summary>
        public bool EnableAutoIntegration { get => _EnableAutoIntegration; set { _EnableAutoIntegration = value; OnPropertyChanged(); } }
        private bool _EnableAutoIntegration;


        public const int OperationBusy = int.MinValue;

        public async Task<(bool Entered, float? IntegrationTime)> TryGetAutoIntegrationTimeAsync(CancellationToken cancellationToken = default)
        {
            var operation = await TryRunExclusiveAsync(token =>
            {
                var settings = new AutoIntegrationSettings(IntTimeConfig);
                bool sync = GetDataConfig.IsSyncFrequencyEnabled;
                double syncFrequency = GetDataConfig.Syncfreq;
                int syncFactor = GetDataConfig.SyncfreqFactor, average = Average;
                float requestedTime = IntTime;
                return Task.Run<float?>(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsConnected || Handle == IntPtr.Zero) return null;
                    (int returnCode, float integrationTime) = ReadAutoIntegrationTime(Handle, settings);
                    token.ThrowIfCancellationRequested();
                    if (returnCode != 1)
                    {
                        log.Warn($"自动积分时间获取失败: {Spectrometer.GetErrorMessage(returnCode)}");
                        return null;
                    }

                    float effectiveTime = sync
                        ? SpectrumSyncTiming.Calculate(integrationTime, average, syncFrequency, syncFactor).IntegralTime
                        : integrationTime;
                    // Store the unadjusted time so the next measurement uses the original number of samples per period.
                    if (IntTime == requestedTime) IntTime = integrationTime;
                    return effectiveTime;
                }, CancellationToken.None);
            }, cancellationToken).ConfigureAwait(false);

            return (operation.Entered, operation.Result);
        }

        public async Task<int> PerformAdaptiveDarkCalibrationAsync(CancellationToken cancellationToken = default)
        {
            var settings = AutodarkParam;
            float start = settings.fTimeStart;
            int step = settings.nStepTime, count = settings.nStepCount, average = Average;
            var operation = await TryRunExclusiveAsync(
                token => Task.Run(async () =>
                {
                    token.ThrowIfCancellationRequested();
                    IntPtr handle = Handle;
                    string serialNumber = SerialNumber;
                    if (!IsConnected || handle == IntPtr.Zero)
                        return -1;

                    // Sample both endpoints and keep the configured number of intervals.
                    float last = start + (long)step * count;
                    string? validationError = null;
                    if (step < 1)
                        validationError = "自适应校零步进至少为 1 ms。";
                    else if (average < 1)
                        validationError = "自适应校零平均次数至少为 1。";
                    else if (!IsAdaptiveDarkIntegrationTimeInRange(start) || !IsAdaptiveDarkIntegrationTimeInRange(last))
                        validationError = "自适应校零的起始和末次积分时间须在 0.001 至 2,147,483.5 ms 范围内。";
                    if (validationError != null)
                    {
                        LastOperationError = validationError;
                        return InvalidAdaptiveDarkSettings;
                    }
                    if (!IsKnownSerialNumber(serialNumber))
                    {
                        LastOperationError = SpectrumResources.AdaptiveAutoDarkSerialNumberRequired;
                        return AdaptiveDarkSaveFailed;
                    }

                    SpectrumAdaptiveDarkTable? replacement = null;
                    (int result, string error) = await ExecuteDarkOperationWithConfiguredControlCoreAsync(
                        requireAutomaticControl: false,
                        token,
                        () => SpectrumAdaptiveDarkTable.Capture(start, step, count, average,
                            (float time, int averages, float[] samples, out int sampleCount) => CaptureRaw(handle, time, averages, samples, out sampleCount),
                            out replacement, token,
                            time => log.Debug($"自适应校零采样，积分时间 {time:F3} ms"))).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (!IsConnected || Handle != handle || !string.Equals(SerialNumber, serialNumber, StringComparison.Ordinal))
                        return -1;
                    if (result != 1)
                    {
                        LastOperationError = error;
                        return result;
                    }

                    try
                    {
                        AdaptiveDarkStore.Save(serialNumber, replacement!, token);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                    {
                        LastOperationError = string.Format(CultureInfo.CurrentCulture, SpectrumResources.AdaptiveAutoDarkSaveFailed, ex.Message);
                        log.Warn($"无法保存光谱仪 {serialNumber} 的自适应暗表", ex);
                        return AdaptiveDarkSaveFailed;
                    }

                    adaptiveDarkTable = replacement;
                    LastOperationError = string.Empty;
                    return result;
                }, CancellationToken.None),
                cancellationToken).ConfigureAwait(false);

            return operation.Entered ? operation.Result : OperationBusy;
        }

        private static bool IsAdaptiveDarkIntegrationTimeInRange(float milliseconds)
        {
            double microseconds = milliseconds * 1000f;
            return microseconds >= 1 && microseconds <= int.MaxValue;
        }

        public async Task<SpectrumMeasurementResult> MeasureAsync(CancellationToken cancellationToken = default)
        {
            if (!TryStartMeasurement())
                return new SpectrumMeasurementResult(null, ErrorMessage: "光谱测量服务正在停止", IsBusy: true);

            try
            {
                return await SpectrumMeasurement.RunAsync(this, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                FinishMeasurement();
            }
        }

        internal Func<IntPtr, SpectrumSmoothingMethod, int, int> ConfigureMeasurementSmoothing { get; init; } = SpectrumSmoothing.Configure;
        internal Func<IntPtr, AutoIntegrationSettings, (int Code, float IntegralTime)> ReadAutoIntegrationTime { get; init; } = ReadAutoIntegrationTimeCore;
        internal delegate int CaptureRawSamples(IntPtr handle, float integrationTime, int average, float[] samples, out int sampleCount);
        internal CaptureRawSamples CaptureRaw { get; init; } = Spectrometer.CaptureRawSamples;
        internal Func<IntPtr, float, int, int, float[], float, float, (int Code, COLOR_PARA Data)> CaptureLight { get; init; } = CaptureLightCore;

        internal async Task<MeasurementCapture> CaptureMeasurementCoreAsync(
            SpectrumMeasurementRequest input, SpectrumMeasurementProfile profile, CancellationToken cancellationToken)
        {
            MeasurementCapture Failure(int? code, string message)
            {
                profile.ErrorCode = code;
                profile.ErrorMessage = message;
                return new MeasurementCapture(null, null, null, code, message);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!IsConnected || Handle == IntPtr.Zero)
                return Failure(null, "光谱仪未连接");
            if (!TryGetCalibrationNotReadyReason(out string calibrationError))
                return Failure(CalibrationUnavailable, calibrationError);

            if (input.Calibration != loadedCalibration)
                return Failure(CalibrationUnavailable, "标定文件已切换，请重新测量");

            profile.MeasurementMode = input.IsSyncFrequencyEnabled ? "sync-frequency" : "standard";
            profile.InputParametersJson = JsonConvert.SerializeObject(input);
            int smoothingResult = ConfigureMeasurementSmoothing(Handle, input.SmoothingMethod, input.FilterBW);
            if (smoothingResult != 1)
                return Failure(smoothingResult, $"设置光谱平滑算法失败: {Spectrometer.GetErrorMessage(smoothingResult)}");

            bool refreshDark = input.EnableAutodark || input.EnableAdaptiveAutoDark;
            var appliedDark = Session.Dark;
            float[] dark = refreshDark ? new float[CalibrationSampleCapacity] : appliedDark.Values;
            float darkTime = 0;
            int darkAverage = 0;
            int sampleCount = 0;
            bool hasKnownSampleCount = true;

            (float Time, int Average) Timing(float time) => input.IsSyncFrequencyEnabled
                ? SpectrumSyncTiming.Calculate(time, input.Average, input.Syncfreq, input.SyncfreqFactor)
                : (time, input.Average);

            bool ControlChanged() => input.ControlMode != AutodarkParam.ControlMode
                || (input.ControlMode == AutoDarkControlMode.FilterWheel && input.FilterWheelDarkPosition != AutodarkParam.FilterWheelDarkPosition)
                || (input.ControlMode == AutoDarkControlMode.Shutter && ShutterController.IsConnected && input.ReverseShutter != ShutterController.Config.ReverseShutter);

            async Task<MeasurementCapture?> CaptureDarkAsync(float time, int average)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ControlChanged())
                    return Failure(ShutterOperationFailed, DisplayText.Get("自动校零设置已更改，请重新测量。"));
                Stopwatch stepStopwatch = Stopwatch.StartNew();
                (int darkResult, string darkError) = await ExecuteDarkOperationWithConfiguredControlCoreAsync(
                    requireAutomaticControl: true,
                    cancellationToken,
                    () => CaptureRaw(Handle, time, average, dark, out sampleCount)).ConfigureAwait(false);
                profile.AutoDarkDurationMs = stepStopwatch.ElapsedMilliseconds;
                (darkTime, darkAverage) = (time, average);
                if (darkResult != 1)
                    return Failure(darkResult, darkError);
                cancellationToken.ThrowIfCancellationRequested();
                return ControlChanged() ? Failure(ShutterOperationFailed, DisplayText.Get("自动校零设置已更改，请重新测量。")) : null;
            }

            // Match LocalSpectrumSession: zero once at the current settings, then find the light exposure.
            bool zeroBeforeSearch = input.EnableAutoIntegration && input.EnableAutodark && !input.EnableAdaptiveAutoDark
                && input.ControlMode == AutoDarkControlMode.Shutter;
            float integrationTime = input.RequestedIntTime;
            if (zeroBeforeSearch)
            {
                SpectrumSyncTiming.ValidateIntegralTime(integrationTime);
                if (input.Average < 1) return Failure(null, DisplayText.Get("平均次数至少为 1。"));
                var current = Timing(integrationTime);
                var failure = await CaptureDarkAsync(current.Time, current.Average).ConfigureAwait(false);
                if (failure != null) return failure;
            }
            if (input.EnableAutoIntegration)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Stopwatch stepStopwatch = Stopwatch.StartNew();
                (int returnCode, float value) = ReadAutoIntegrationTime(Handle, input.AutoIntegration);
                profile.AutoIntegrationDurationMs = stepStopwatch.ElapsedMilliseconds;
                if (returnCode != 1)
                    return Failure(returnCode, $"自动积分时间获取失败: {Spectrometer.GetErrorMessage(returnCode)}");
                integrationTime = value;
            }

            cancellationToken.ThrowIfCancellationRequested();
            (float effectiveTime, int effectiveAverage) = Timing(integrationTime);
            if (input.EnableAutodark && !zeroBeforeSearch)
            {
                var failure = await CaptureDarkAsync(effectiveTime, effectiveAverage).ConfigureAwait(false);
                if (failure != null) return failure;
            }
            if (input.EnableAdaptiveAutoDark)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var table = adaptiveDarkTable;
                if (table == null)
                    return Failure(0, SpectrumResources.PleaseRunAdaptiveAutoDarkFirst);

                Stopwatch stepStopwatch = Stopwatch.StartNew();
                int adaptiveDarkResult = table.Read(effectiveTime, dark, out sampleCount);
                profile.AdaptiveAutoDarkDurationMs = stepStopwatch.ElapsedMilliseconds;
                if (adaptiveDarkResult == 0)
                    return Failure(adaptiveDarkResult, string.Format(CultureInfo.CurrentCulture, SpectrumResources.AdaptiveAutoDarkTimeOutOfRange, effectiveTime));
                if (adaptiveDarkResult != 1)
                    return Failure(adaptiveDarkResult, $"自适应校零数据获取失败: {Spectrometer.GetErrorMessage(adaptiveDarkResult)}");
                hasKnownSampleCount = table.HasKnownSampleCount;
                (darkTime, darkAverage) = (effectiveTime, effectiveAverage);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (refreshDark && hasKnownSampleCount && (sampleCount <= 0 || sampleCount > dark.Length))
                return Failure(CalibrationUnavailable, $"暗数据有效点数 {sampleCount} 无效");
            Stopwatch acquireStopwatch = Stopwatch.StartNew();
            (int acquireResult, COLOR_PARA colorParam) = CaptureLight(
                Handle, effectiveTime, effectiveAverage, input.FilterBW, dark, input.SetWL1, input.SetWL2);
            if (!input.IsSyncFrequencyEnabled && acquireResult == -13007)
            {
                cancellationToken.ThrowIfCancellationRequested();
                log.Warn($"采集数据超时，正在重试: {Spectrometer.GetErrorMessage(acquireResult)}");
                (acquireResult, colorParam) = CaptureLight(
                    Handle, effectiveTime, effectiveAverage, input.FilterBW, dark, input.SetWL1, input.SetWL2);
            }

            profile.AcquireDurationMs = acquireStopwatch.ElapsedMilliseconds;
            if (acquireResult != 1)
                return Failure(acquireResult, $"光谱数据采集失败: {Spectrometer.GetErrorMessage(acquireResult)}");
            cancellationToken.ThrowIfCancellationRequested();
            if (refreshDark)
            {
                appliedDark = new(dark, sampleCount, hasKnownSampleCount,
                    input.EnableAdaptiveAutoDark ? "Adaptive" : "Automatic", darkTime, darkAverage);
                Session.Dark = appliedDark;
            }
            if (input.EnableAutoIntegration && IntTime == input.RequestedIntTime)
                IntTime = integrationTime;

            colorParam.fPh = colorParam.fPh < 1 ? (float)Math.Round(colorParam.fPh, 4) : (float)Math.Round(colorParam.fPh, 2);

            SmuMeasurementSnapshot? reading = null;
            if (input.Smu != null)
            {
                var measured = await SmuController.TryCaptureAsync(input.Smu, true, cancellationToken).ConfigureAwait(false);
                reading = measured.Snapshot;
            }
            var (eqeVoltage, eqeCurrent, source) = input.ResolveElectrical(reading);

            profile.StepDetailsJson = JsonConvert.SerializeObject(new
            {
                ActualIntTime = effectiveTime, ActualAverage = effectiveAverage, Dark = appliedDark.Describe(),
                EqeVoltage = eqeVoltage, EqeCurrentMA = eqeCurrent,
                EqeMeasurement = input.Electrical.Enabled, EqeSource = source
            });
            return new MeasurementCapture(colorParam, eqeVoltage, eqeCurrent, null, null)
            {
                SmuReading = reading, Timing = (effectiveTime, effectiveAverage)
            };
        }

        internal sealed record MeasurementCapture(
            COLOR_PARA? ColorParam,
            float? EqeVoltage,
            float? EqeCurrent,
            int? ErrorCode,
            string? ErrorMessage)
        {
            internal SmuMeasurementSnapshot? SmuReading { get; init; }
            internal (float IntegralTime, int Average) Timing { get; init; }
        }

        private static (int Code, float IntegralTime) ReadAutoIntegrationTimeCore(IntPtr handle, AutoIntegrationSettings config)
        {
            float integrationTime = 0;
            int result = config.IsOldVersion
                ? Spectrometer.CM_Emission_GetAutoTimeCancelable(handle, ref integrationTime, config.IntLimitTime, config.AutoIntTimeB, (int)config.MaxPercent, null)
                : Spectrometer.CM_Emission_GetAutoTimeEx(handle, ref integrationTime, config.IntLimitTime, config.AutoIntTimeB, config.Max, null);
            return (result, integrationTime);
        }

        private static (int Code, COLOR_PARA Data) CaptureLightCore(
            IntPtr handle, float integrationTime, int average, int filterWidth, float[] dark, float startWavelength, float endWavelength)
        {
            COLOR_PARA data = new();
            int code = Spectrometer.CM_Emission_GetData(handle, 0, integrationTime, average, filterWidth, dark, 0, 0, startWavelength, endWavelength, ref data);
            return (code, data);
        }

        private bool TryGetCalibrationNotReadyReason(out string errorMessage)
        {
            if (Volatile.Read(ref calibrationLoadInProgress))
            {
                errorMessage = "标定文件正在加载，请稍候";
                return false;
            }
            if (Volatile.Read(ref pendingCalibrationConfigurationVersion) != 0)
            {
                errorMessage = "标定配置正在提交，请稍候";
                return false;
            }

            SpectrumCalibrationSnapshot? snapshot = loadedCalibration;
            if (snapshot == null || !snapshot.MatchesConfigured(ActiveCalibrationGroupName, WavelengthFile, MaguideFile))
            {
                errorMessage = string.IsNullOrWhiteSpace(CalibrationStatus)
                    ? "标定文件尚未成功加载"
                    : CalibrationStatus;
                return false;
            }

            try
            {
                if (!string.Equals(snapshot.WavelengthSha256, ComputeFileSha256(snapshot.WavelengthPath), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(snapshot.MagnitudeSha256, ComputeFileSha256(snapshot.MagnitudePath), StringComparison.OrdinalIgnoreCase))
                {
                    loadedCalibration = null;
                    CalibrationStatus = "标定文件在加载后发生变化，请重新加载";
                    errorMessage = CalibrationStatus;
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                loadedCalibration = null;
                CalibrationStatus = $"无法验证已加载的标定文件：{ex.GetBaseException().Message}";
                errorMessage = CalibrationStatus;
                return false;
            }

            errorMessage = string.Empty;
            return true;
        }
    }
}
