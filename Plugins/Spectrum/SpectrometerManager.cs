#pragma warning disable CA1051,CA1805,CA1806,CA1822
using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.UI;
using cvColorVision;
using log4net;
using Newtonsoft.Json;
using SpectrumResources = Spectrum.Properties.Resources;
using Spectrum.Configs;
using Spectrum.Data;
using Spectrum.License;
using Spectrum.Measurement;
using Spectrum.Models;
using Spectrum.TimedButtons;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

#pragma warning disable CA1001 // App-lifetime singleton owns the device gate.

namespace Spectrum
{
    public partial class SpectrometerManager : ViewModelBase,IConfig
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(SpectrometerManager));
        private readonly SemaphoreSlim deviceOperationGate = new(1, 1);
        private readonly SpectrumMeasurementLifetime measurements = new();
        internal SpectrumCalibrationState Calibration { get; }
        private volatile bool processExiting;
        private SpectrumAdaptiveDarkStore? adaptiveDarkStore;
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
                NotifyWheelStateChanged();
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
        public bool IsMeasurementActive => measurements.IsActive;

        [JsonIgnore]
        public bool IsBusy => IsDeviceBusy || IsMeasurementActive || SmuController.IsBusy || ShutterController.IsBusy || FilterWheelController.IsBusy;

        [JsonIgnore]
        public bool IsCalibrationConfigurationPending => Calibration.IsPending;

        [JsonIgnore]
        public bool IsCalibrationReady => Calibration.IsReady;

        [JsonIgnore]
        public string CalibrationStatus => Calibration.Status;

        [JsonIgnore]
        public string? CalibrationNotice => Calibration.Notice;

        internal void NotifyCalibrationChanged()
        {
            OnPropertyChanged(nameof(IsCalibrationConfigurationPending));
            OnPropertyChanged(nameof(ActiveCalibrationGroupName));
            OnPropertyChanged(nameof(CalibrationStatus));
            OnPropertyChanged(nameof(CalibrationNotice));
            OnPropertyChanged(nameof(IsCalibrationReady));
        }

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
        private const int DarkSaveFailed = int.MinValue + 5;

        public string GetOperationErrorMessage(int resultCode)
        {
            if (resultCode == GaolitongUsbSerialNumberRequired)
                return DisplayText.Get("请选择或输入高利通 USB 序列号。");
            return resultCode is CalibrationUnavailable or ShutterOperationFailed or FilterWheelOperationFailed or InvalidAdaptiveDarkSettings or DarkSaveFailed or LicenseUnavailable
                ? LastOperationError
                : Spectrometer.GetErrorMessage(resultCode);
        }

        internal MeasurementAdmissionPause StopAcceptingMeasurements() => measurements.Pause();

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
        public CalibrationGroupConfig CalibrationGroupConfig
        {
            get => _CalibrationGroupConfig;
            set
            {
                _CalibrationGroupConfig = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CalibrationGroupNames));
                wheel.RefreshOpenError();
            }
        }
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
            get => Calibration.SelectedGroup;
            set => Calibration.Select(value);
        }

        [JsonIgnore]
        public RelayCommand ApplyActiveGroupCommand { get; set; }

        public void LoadCalibrationConfig()
        {
            if (string.IsNullOrEmpty(SerialNumber)) return;
            var config = CalibrationGroupConfig.Load(SerialNumber);
            if (IsConnected) _ = Calibration.ApplyAsync(config, Session.Id);
            else PublishCalibrationGroup(config);
        }

        internal void PublishCalibrationGroup(CalibrationGroupConfig configuration)
        {
            // A corrupt or orphaned active group must never reuse paths from the last instrument.
            _WavelengthFile = configuration.ActiveGroup?.WavelengthFile ?? string.Empty;
            _MaguideFile = configuration.ActiveGroup?.MaguideFile ?? string.Empty;
            CalibrationGroupConfig = configuration;
            OnPropertyChanged(nameof(WavelengthFile));
            OnPropertyChanged(nameof(MaguideFile));
            OnPropertyChanged(nameof(ActiveCalibrationGroupName));
        }

        public bool SaveCalibrationConfig() => Calibration.SaveCurrent();

        public Task<SpectrumCalibrationApplyResult> ApplyConfiguredCalibrationAsync(CancellationToken cancellationToken = default)
            => Calibration.ApplyAsync(null, Session.Id, cancellationToken);

        /// <summary>
        /// Called when the CFW (filter wheel) switches to a position. If a calibration group
        /// matches the ND position name, it auto-switches.
        /// </summary>
        public void OnNDPositionChanged(string ndPositionName)
        {
            var match = CalibrationGroupConfig.FindGroupForNDPosition(ndPositionName);
            string? groupName = match is { FilterWheelPosition: -1 } || (match != null && match.MatchesWheel(FilterWheelConfig)
                && FilterWheelConfig.IsMappedPosition(match.FilterWheelPosition)) ? match.GroupName : null;

            if (groupName != null)
            {
                log.Debug($"ND 位置切换至 '{ndPositionName}'，自动切换校准组 '{groupName}'");
                Calibration.Select(groupName, fromWheel: true);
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

            if (GroupForWheel(position) is string group)
            {
                log.Debug($"滤光轮位置切换至 {position}，自动切换校准组 '{group}'");
                Calibration.Select(group, fromWheel: true);
            }
        }

        // The calibration transaction already owns the device gate. Do not feed the
        // position event back into Select while the new group is still pending.
        internal async Task<SpectrumCalibrationApplyResult> MoveCalibrationWheelAsync(int position)
        {
            var controller = FilterWheelController;
            if (!controller.Config.IsValidPosition(position))
                return new(false, $"标定组关联的滤色轮孔位 {position} 超出配置范围 0–{(int)controller.Config.Ports - 1}。");
            if (!controller.IsConnected) return new(false, "滤色轮已断开，无法切换标定孔位。");
            if (controller.CurrentPosition == position) return SpectrumCalibrationApplyResult.Success;

            Interlocked.Increment(ref suppressFilterWheelCalibrationSwitchCount);
            try
            {
                if (await controller.SetPositionAsync(position).ConfigureAwait(false)
                    && controller.IsConnected && controller.CurrentPosition == position)
                    return SpectrumCalibrationApplyResult.Success;
                controller.CurrentPosition = -1;
                return new(false, $"滤色轮未确认到达孔位 {position}。{controller.LastErrorMessage}");
            }
            catch (Exception ex)
            {
                controller.CurrentPosition = -1;
                log.Warn($"切换标定孔位 {position} 失败", ex);
                return new(false, $"切换标定孔位 {position} 失败：{ex.GetBaseException().Message}");
            }
            finally
            {
                Interlocked.Decrement(ref suppressFilterWheelCalibrationSwitchCount);
            }
        }

        private string? GroupForWheel(int position) => CalibrationGroupConfig.ResolveWheelGroup(wheel.Config, position)?.GroupName;

        internal string? WheelCalibrationError(string loadedGroup)
        {
            if (!wheel.IsConnected || Volatile.Read(ref suppressFilterWheelCalibrationSwitchCount) > 0) return null;
            int position = wheel.CurrentPosition;
            if (!wheel.Config.IsValidPosition(position)) return "滤色轮孔位未确认，请查询或重新设置测量孔位";
            if (CalibrationGroupConfig.ActiveGroup is { FilterWheelPosition: not -1 } active)
            {
                if (!active.MatchesWheel(wheel.Config)) return $"标定组 {loadedGroup} 关联了其他滤色轮，请检查分组配置。";
                if (!wheel.Config.IsMappedPosition(active.FilterWheelPosition)) return $"标定组 {loadedGroup} 关联的孔位已移除，请重新选择孔位。";
            }
            return GroupForWheel(position) is string group && group != loadedGroup
                ? $"滤色轮孔位 {position} 需要标定组 {group}，当前加载的是 {loadedGroup}，请检查孔位和标定文件"
                : null;
        }

        internal void NotifyWheelStateChanged()
        {
            if (Volatile.Read(ref suppressFilterWheelCalibrationSwitchCount) > 0) return;
            OnPropertyChanged(nameof(CalibrationStatus));
            OnPropertyChanged(nameof(CalibrationNotice));
            OnPropertyChanged(nameof(IsCalibrationReady));
        }

        public SpectrometerManager()
        {
            Calibration = new SpectrumCalibrationState(this);
            ApplyActiveGroupCommand = new RelayCommand(_ => Calibration.Select(ActiveCalibrationGroupName, force: true));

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
                SpectrumTimedButtonHost.RefreshCommands();
                return operation();
            }
            finally
            {
                ReleaseDeviceOperation();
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
                SpectrumTimedButtonHost.RefreshCommands();
                return await operation(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ReleaseDeviceOperation();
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
                SpectrumTimedButtonHost.RefreshCommands();
                return (true, await operation(cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                ReleaseDeviceOperation();
            }
        }

        private void ReleaseDeviceOperation()
        {
            deviceOperationGate.Release();
            SpectrumTimedButtonHost.RefreshCommands();
        }

        // Manual commands share the capture gate. Automatic dark operations already own it.
        internal async Task<bool> TryRunOpticalControlAsync(Func<Task<bool>> action)
        {
            var operation = await TryRunExclusiveAsync(_ => action()).ConfigureAwait(false);
            return operation.Entered && operation.Result;
        }

        // Explicit API and Socket connections can outlive the hosted tool window.
        public int Connect(CancellationToken cancellationToken = default) =>
            RunExclusive(() => ConnectCore(keepForHost: true), cancellationToken);

        internal Task<int> ConnectFromWindowAsync(CancellationToken cancellationToken) =>
            Task.Run(() => RunExclusiveAsync(async token =>
            {
                int result = ConnectCore(keepForHost: false);
                if (result != 1 || token.IsCancellationRequested || processExiting) return result;

                // Keep the device gate through the wheel's initial NOW query. Manual commands
                // would try to take this same gate, so call the serial controllers directly.
                try
                {
                    var ports = Config.GetWindowPorts(GetConfiguredComPort());
                    wheel.ClearAutomaticOpenFailure();
                    Task shutterConnection = ports.Shutter is { } shutterPort && !shutter.IsConnected && !shutter.IsBusy
                        ? shutter.ConnectAsync(shutterPort) : Task.CompletedTask;
                    Task wheelConnection = ports.Wheel is { } wheelPort && !wheel.IsConnected && !wheel.IsBusy
                        ? wheel.ConnectAsync(wheelPort, automatic: true) : Task.CompletedTask;
                    await Task.WhenAll(shutterConnection, wheelConnection).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log.Warn("光谱仪已连接，辅助设备自动连接异常", ex);
                }
                return result;
            }, cancellationToken), cancellationToken);

        public Task<int> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.Run(() => Connect(cancellationToken), cancellationToken);

        private int ConnectCore(bool keepForHost)
        {
            if (processExiting) return OperationBusy;
            if (IsConnected && Handle != IntPtr.Zero)
            {
                Session.KeepForHost |= keepForHost;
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
                Session.DeviceType = type;
                RestoreDarkForSerialNumber();

                LoadCalibrationConfig();
                Session.KeepForHost = keepForHost;
                HardwareModel = type switch
                {
                    SpectrometerType.CMvSpectra => "SP-100",
                    SpectrometerType.LightModule => "SP-10",
                    SpectrometerType.Gaolitong => "高利通",
                    _ => type.ToString()
                };
                Calibration.LoadOnConnect();
                IsConnected = true;

                int sp100Result = ApplySp100ConfigurationCore();
                if (sp100Result != 1)
                {
                    log.Warn($"SP100 参数设置失败: {Spectrometer.GetErrorMessage(sp100Result)}");
                }

                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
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
                bool keepForHost = Session.KeepForHost;
                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    log.Warn($"尝试重连光谱仪 ({attempt}/{maxAttempts})");
                    if (DisconnectCore() == Spectrometer.CloseFailedErrorCode)
                        return false;
                    await Task.Delay(200, token).ConfigureAwait(false);

                    int result = ConnectCore(keepForHost);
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

        // Recheck ownership under the same gate as Connect. A Socket request may have acquired
        // the connection while the closing window was waiting for an in-flight measurement.
        internal Task<int> CloseWindowConnectionAsync(bool exitingApplication) =>
            Task.Run(() => RunExclusive(() => !exitingApplication && Session.KeepForHost ? 1 : DisconnectCore()));

        private void OnProcessExit(object? sender, EventArgs e)
        {
            processExiting = true;
            try
            {
                using var pause = StopAcceptingMeasurements();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                pause.WhenDrained.Wait(timeout.Token);
                Disconnect(timeout.Token);
            }
            catch (Exception ex)
            {
                log.Warn("光谱仪进程退出清理未完成，未强制释放忙碌的设备", ex);
            }
        }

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
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            IsConnected = false;
            Handle = IntPtr.Zero;
            SerialNumber = string.Empty;
            session = new SpectrumMeasurementSession();
            wheel.ClearAutomaticOpenFailure();
            Calibration.Reset();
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

        private SpectrumAdaptiveDarkStore AdaptiveDarkStore => adaptiveDarkStore ??= new();

        private string? GetDarkTableSerialNumber()
        {
            if (!IsConnected || Handle == IntPtr.Zero) throw new InvalidOperationException(SpectrumResources.未连接);
            if (IsMeasurementActive) throw new InvalidOperationException(SpectrumResources.OperationInProgressPleaseWait);
            return IsKnownSerialNumber(SerialNumber) ? SerialNumber : null;
        }

        internal async Task<SpectrumMeasurementSession.DarkTableSnapshot> GetDarkTableAsync(CancellationToken cancellationToken)
        {
            var operation = await TryRunExclusiveAsync(
                _ => Task.FromResult(Session.GetDarkTable(GetDarkTableSerialNumber())), cancellationToken).ConfigureAwait(false);
            return operation.Result ?? throw new InvalidOperationException(SpectrumResources.OperationInProgressPleaseWait);
        }

        internal async Task ClearDarkTableAsync(SpectrumMeasurementSession.DarkTableSnapshot expected, CancellationToken cancellationToken)
        {
            var operation = await TryRunExclusiveAsync(token => Task.Run(() =>
            {
                Session.ClearDarkTable(GetDarkTableSerialNumber(), expected, AdaptiveDarkStore);
                log.Info($"已清空光谱仪 {SerialNumber} 的实采暗谱和自适应暗表。");
                return true;
            }, token), cancellationToken).ConfigureAwait(false);
            if (!operation.Entered) throw new InvalidOperationException(SpectrumResources.OperationInProgressPleaseWait);
        }

        private void RestoreDarkForSerialNumber()
        {
            string serialNumber = SerialNumber;
            if (!IsKnownSerialNumber(serialNumber))
                return;

            try
            {
                if (AdaptiveDarkStore.LoadMeasured(serialNumber) is { } measured && measured.DeviceType == (int)Session.DeviceType)
                {
                    float[] buffer = new float[CalibrationSampleCapacity];
                    measured.Samples.Span.CopyTo(buffer);
                    Session.Dark = Session.MeasuredDark = new(buffer, measured.Samples.Length, Source: "Zero",
                        IntegralTime: measured.IntegralTime, Average: measured.NumberOfAverage);
                    log.Info($"已加载光谱仪 {serialNumber} 的实采暗谱，积分时间={measured.IntegralTime} ms，点数={measured.Samples.Length}");
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or FormatException)
            {
                Session.MeasuredDarkLoadFailed = true;
                log.Warn($"无法加载光谱仪 {serialNumber} 的实采暗谱", ex);
            }

            try
            {
                Session.AdaptiveDarkTable = AdaptiveDarkStore.Load(serialNumber);
                if (Session.AdaptiveDarkTable != null)
                    log.Info($"已加载光谱仪 {serialNumber} 的自适应暗表");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or FormatException)
            {
                Session.AdaptiveDarkLoadFailed = true;
                log.Warn($"无法加载光谱仪 {serialNumber} 的自适应暗表，请重新初始化", ex);
            }
        }

        private string? SaveMeasuredDark(SpectrumSamples dark, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsKnownSerialNumber(SerialNumber))
            {
                try
                {
                    var measured = new SpectrumMeasuredDark((int)Session.DeviceType, dark.IntegralTime!.Value, dark.Average!.Value,
                        dark.Values.AsMemory(0, dark.SampleCount));
                    AdaptiveDarkStore.SaveMeasured(SerialNumber, measured, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                {
                    log.Warn($"无法保存光谱仪 {SerialNumber} 的实采暗谱", ex);
                    return string.Format(CultureInfo.CurrentCulture, SpectrumResources.MeasuredDarkSaveFailed, ex.Message);
                }
            }
            Session.MeasuredDark = dark;
            Session.MeasuredDarkLoadFailed = false;
            return null;
        }

        private int ApplySp100ConfigurationCore()
        {
            if (Handle == IntPtr.Zero)
                return -1;

            if (Session.DeviceType != SpectrometerType.CMvSpectra) return 1;
            var settings = SetEmissionSP100Config;
            int code = Spectrometer.CM_SetEmissionSP100(Handle, settings.IsEnabled, settings.nStartPos, settings.nEndPos, settings.dMeanThreshold);
            Session.Sp100ConfigurationCode = code;
            return code;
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
                        () => Spectrometer.CaptureRawSamples(Handle, integralTime, average, dark, out sampleCount)).ConfigureAwait(false);
                    if (result == 1)
                    {
                        token.ThrowIfCancellationRequested();
                        if (sampleCount <= 0 || sampleCount > dark.Length)
                        {
                            LastOperationError = $"暗数据有效点数 {sampleCount} 无效";
                            return CalibrationUnavailable;
                        }
                        var measured = new SpectrumSamples(dark, sampleCount, Source: "Zero", IntegralTime: integralTime, Average: average);
                        if (SaveMeasuredDark(measured, token) is string saveError)
                        {
                            LastOperationError = saveError;
                            return DarkSaveFailed;
                        }
                        Session.Dark = measured;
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
                if (!FilterWheelConfig.IsMappedPosition(AutodarkParam.FilterWheelDarkPosition))
                {
                    errorMessage = "请从已配置的滤色轮孔位中选择遮光孔位。";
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
            var controller = FilterWheelController;
            bool shouldControlFilterWheel = controller.IsConnected;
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
            if (!controller.Config.IsMappedPosition(darkPosition))
                return (FilterWheelOperationFailed, "请从已配置的滤色轮孔位中选择遮光孔位。");

            int originalPosition = controller.CurrentPosition;
            if (originalPosition < 0)
                originalPosition = await controller.QueryPositionAsync().ConfigureAwait(false);
            if (!controller.Config.IsValidPosition(originalPosition))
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
                    switchedToDark = await controller.SetPositionAsync(darkPosition).ConfigureAwait(false);
                    if (!switchedToDark)
                    {
                        error = string.IsNullOrWhiteSpace(controller.LastErrorMessage)
                            ? $"滤色轮未能切换到遮光孔位 {darkPosition}"
                            : controller.LastErrorMessage;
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
                try
                {
                    if (restoreRequired)
                    {
                        log.Debug($"滤色轮恢复测量孔位 {originalPosition}");
                        restored = await controller.SetPositionAsync(originalPosition).ConfigureAwait(false);
                        if (!restored)
                            log.Error($"滤色轮未能恢复测量孔位 {originalPosition}: {controller.LastErrorMessage}");
                    }
                }
                catch (Exception ex)
                {
                    restored = false;
                    log.Error($"滤色轮恢复测量孔位 {originalPosition} 异常", ex);
                }
                finally
                {
                    Interlocked.Decrement(ref suppressFilterWheelCalibrationSwitchCount);
                    if (!restored) controller.CurrentPosition = -1;
                }
            }

            if (!restored)
            {
                string restoreError = string.IsNullOrWhiteSpace(controller.LastErrorMessage)
                    ? $"滤色轮未能恢复测量孔位 {originalPosition}，请检查光路"
                    : $"{controller.LastErrorMessage}，请检查光路";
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
        internal void NotifyCalibrationPreview() => DataAcquired?.Invoke(this, EventArgs.Empty);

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
                Calibration.PathsChanged();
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
                Calibration.PathsChanged();
            }
        }
        private string _MaguideFile = "Magiude.dat";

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

        internal LocalAdaptiveDarkRun? AdaptiveDarkRun
        {
            get;
            private set { field = value; OnPropertyChanged(nameof(IsAdaptiveDarkRunning)); }
        }

        [Browsable(false), JsonIgnore]
        public bool IsAdaptiveDarkRunning => AdaptiveDarkRun != null;

        public async Task<int> PerformAdaptiveDarkCalibrationAsync(CancellationToken cancellationToken = default) =>
            (await CalibrateAdaptiveDarkAsync(cancellationToken).ConfigureAwait(false)).Result;

        internal async Task<(int Result, AdaptiveDarkProgress Progress)> CalibrateAdaptiveDarkAsync(CancellationToken cancellationToken)
        {
            var settings = AutodarkParam;
            float start = settings.fTimeStart;
            int step = settings.nStepTime, count = settings.nStepCount, average = Average;
            var run = new LocalAdaptiveDarkRun(start, step, count, average);
            var operation = await TryRunExclusiveAsync(async token =>
            {
                AdaptiveDarkRun = run;
                try
                {
                    return await Task.Run(() => CaptureAsync(token), CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    AdaptiveDarkRun = null;
                }
            }, cancellationToken).ConfigureAwait(false);
            return (operation.Entered ? operation.Result : OperationBusy, run.GetProgress());

            async Task<int> CaptureAsync(CancellationToken token)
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
                    return DarkSaveFailed;
                }

                SpectrumAdaptiveDarkTable? replacement = null;
                (int result, string error) = await ExecuteDarkOperationWithConfiguredControlCoreAsync(
                    requireAutomaticControl: false,
                    token,
                    () =>
                    {
                        int code = SpectrumAdaptiveDarkTable.CaptureUntilStopped(start, step, count, average,
                            (float time, int averages, float[] samples, out int sampleCount) => Spectrometer.CaptureRawSamples(handle, time, averages, samples, out sampleCount),
                            out replacement, token, (completed, time) => run.BeginSample(completed, time, token));
                        if (code == 1) run.BeginRestoring();
                        return code;
                    }).ConfigureAwait(false);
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
                    run.BeginSaving();
                    Session.ReplaceAdaptiveDark(serialNumber, replacement, AdaptiveDarkStore, token);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                {
                    LastOperationError = string.Format(CultureInfo.CurrentCulture, SpectrumResources.AdaptiveAutoDarkSaveFailed, ex.Message);
                    log.Warn($"无法保存光谱仪 {serialNumber} 的自适应暗表", ex);
                    return DarkSaveFailed;
                }

                LastOperationError = string.Empty;
                return result;
            }
        }

        private static bool IsAdaptiveDarkIntegrationTimeInRange(float milliseconds)
        {
            double microseconds = milliseconds * 1000f;
            return microseconds >= 1 && microseconds <= int.MaxValue;
        }

        public Task<SpectrumMeasurementResult> MeasureAsync(CancellationToken cancellationToken = default) =>
            measurements.RunAsync(() => SpectrumMeasurement.RunAsync(this, cancellationToken));

        internal Task<SpectrumMeasurementResult> MeasureSingleFromWindowAsync() =>
            measurements.RunAsync(() => SpectrumMeasurement.RunAsync(this, CancellationToken.None, singleMeasurement: true));

        internal async Task<MeasurementCapture> CaptureMeasurementCoreAsync(
            SpectrumMeasurementRequest input, SpectrumMeasurementProfile profile, CancellationToken cancellationToken, bool singleMeasurement)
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
            if (Session.Id != input.ConnectionId || SerialNumber != input.SerialNumber)
                return Failure(CalibrationUnavailable, "设备连接已更换，请重新测量");
            if (!Calibration.CheckReady(input.Calibration, out string calibrationError))
                return Failure(CalibrationUnavailable, calibrationError);
            if (singleMeasurement && wheel.AutomaticOpenError is string openError)
                return Failure(FilterWheelOperationFailed, openError);

            profile.MeasurementMode = input.IsSyncFrequencyEnabled ? "sync-frequency" : "standard";
            profile.InputParametersJson = JsonConvert.SerializeObject(input);
            if (Session.Sp100ConfigurationCode != 1)
                return Failure(Session.Sp100ConfigurationCode, "SP100 参数设置失败，请检查起止位置和均值阈值并重新应用。");
            if (SpectrumCalibrationGrid.ValidateRange(input.SetWL1, input.SetWL2) is string rangeError)
                return Failure(-3, rangeError);

            bool captureDark = input.EnableAutodark && !input.EnableAdaptiveAutoDark;
            var table = Session.AdaptiveDarkTable;
            if (table == null)
            {
                if (input.EnableAdaptiveAutoDark)
                    return Failure(0, Session.AdaptiveDarkLoadFailed ? SpectrumResources.AdaptiveAutoDarkLoadFailed : SpectrumResources.PleaseRunAdaptiveAutoDarkFirst);
                if (!captureDark && Session.MeasuredDarkLoadFailed)
                    return Failure(CalibrationUnavailable, SpectrumResources.MeasuredDarkLoadFailed);
                if (!captureDark && Session.AdaptiveDarkLoadFailed && Session.MeasuredDark.SampleCount == 0)
                    return Failure(CalibrationUnavailable, SpectrumResources.AdaptiveAutoDarkLoadFailed);
            }

            int smoothingResult = SpectrumSmoothing.Configure(Handle, input.SmoothingMethod, input.FilterBW);
            if (smoothingResult != 1)
                return Failure(smoothingResult, $"设置光谱平滑算法失败: {Spectrometer.GetErrorMessage(smoothingResult)}");

            SpectrumSamples? capturedDark = null;
            int wavelengthCount = input.Calibration!.WavelengthCount;

            var controller = ShutterController;
            MeasurementCapture? CheckDarkControl()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (input.ControlMode == AutoDarkControlMode.Shutter && !controller.IsConnected)
                    return Failure(ShutterOperationFailed, SpectrumResources.NoShutterAutoZero);
                if (input.ControlMode != AutodarkParam.ControlMode
                    || (input.ControlMode == AutoDarkControlMode.FilterWheel && input.FilterWheelDarkPosition != AutodarkParam.FilterWheelDarkPosition)
                    || (input.ControlMode == AutoDarkControlMode.Shutter && (!ReferenceEquals(controller, ShutterController)
                        || input.ReverseShutter != controller.Config.ReverseShutter)))
                    return Failure(ShutterOperationFailed, DisplayText.Get("自动校零设置已更改，请重新测量。"));
                return null;
            }

            float integrationTime = input.RequestedIntTime;
            if (input.EnableAutoIntegration)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (captureDark && input.ControlMode == AutoDarkControlMode.Shutter)
                {
                    SpectrumSyncTiming.ValidateIntegralTime(integrationTime);
                    if (input.Average < 1) return Failure(null, DisplayText.Get("平均次数至少为 1。"));
                    if (CheckDarkControl() is { } beforeLight) return beforeLight;
                    string light = SpectrumShutterProtocol.Command(true, input.ReverseShutter == true);
                    if (!await controller.SendLetterAsync(light).ConfigureAwait(false))
                        return Failure(ShutterOperationFailed, DisplayText.Format($"快门指令 {light} 未确认。{controller.LastErrorMessage}"));
                    if (CheckDarkControl() is { } afterLight) return afterLight;
                }
                Stopwatch stepStopwatch = Stopwatch.StartNew();
                (int returnCode, float value) = ReadAutoIntegrationTime(Handle, input.AutoIntegration);
                profile.AutoIntegrationDurationMs = stepStopwatch.ElapsedMilliseconds;
                if (returnCode != 1)
                    return Failure(returnCode, $"自动积分时间获取失败: {Spectrometer.GetErrorMessage(returnCode)}");
                integrationTime = value;
            }

            cancellationToken.ThrowIfCancellationRequested();
            (float effectiveTime, int effectiveAverage) = input.IsSyncFrequencyEnabled
                ? SpectrumSyncTiming.Calculate(integrationTime, input.Average, input.Syncfreq, input.SyncfreqFactor)
                : (integrationTime, input.Average);
            if (captureDark)
            {
                if (CheckDarkControl() is { } beforeDark) return beforeDark;
                float[] samples = new float[CalibrationSampleCapacity];
                int count = 0;
                Stopwatch stepStopwatch = Stopwatch.StartNew();
                (int darkResult, string darkError) = await ExecuteDarkOperationWithConfiguredControlCoreAsync(
                    requireAutomaticControl: true,
                    cancellationToken,
                    () => Spectrometer.CaptureRawSamples(Handle, effectiveTime, effectiveAverage, samples, out count)).ConfigureAwait(false);
                profile.AutoDarkDurationMs = stepStopwatch.ElapsedMilliseconds;
                if (darkResult != 1)
                    return Failure(darkResult, darkError);
                if (CheckDarkControl() is { } afterDark) return afterDark;
                if (count <= 0 || count > samples.Length)
                    return Failure(CalibrationUnavailable, $"暗数据有效点数 {count} 无效");
                if (SpectrumCalibrationFileValidator.ValidateDarkSampleCount(count, wavelengthCount) is string error)
                    return Failure(CalibrationUnavailable, error);
                capturedDark = new(samples, count, Source: "Automatic", IntegralTime: effectiveTime, Average: effectiveAverage);
            }
            SpectrumSamples appliedDark;
            if (table != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Stopwatch stepStopwatch = Stopwatch.StartNew();
                var (dark, code, reason) = Session.ResolveAdaptiveDark(table, effectiveTime, effectiveAverage, wavelengthCount,
                    capturedDark, input.EnableAdaptiveAutoDark, singleMeasurement);
                profile.AdaptiveAutoDarkDurationMs = stepStopwatch.ElapsedMilliseconds;
                if (dark == null) return Failure(code, reason!);
                appliedDark = dark;
                if (reason != null)
                    log.Warn($"光谱仪 {SerialNumber} {reason} 使用实采暗谱，暗谱积分时间={appliedDark.IntegralTime} ms，测量积分时间={effectiveTime} ms。");
            }
            else appliedDark = capturedDark ?? Session.MeasuredDark;

            cancellationToken.ThrowIfCancellationRequested();
            if (SpectrumCalibrationFileValidator.ValidateDarkSampleCount(appliedDark.KnownDarkCount, wavelengthCount) is string darkMismatch)
                return Failure(CalibrationUnavailable, darkMismatch);

            if (WheelCalibrationError(input.Calibration.GroupName) is string wheelError)
                return Failure(CalibrationUnavailable, wheelError);

            Stopwatch acquireStopwatch = Stopwatch.StartNew();
            (int acquireResult, COLOR_PARA colorParam) = CaptureLight(
                Handle, effectiveTime, effectiveAverage, input.FilterBW, appliedDark.Values, input.SetWL1, input.SetWL2);
            if (!input.IsSyncFrequencyEnabled && acquireResult == -13007)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (WheelCalibrationError(input.Calibration.GroupName) is string retryError)
                    return Failure(CalibrationUnavailable, retryError);
                log.Warn($"采集数据超时，正在重试: {Spectrometer.GetErrorMessage(acquireResult)}");
                (acquireResult, colorParam) = CaptureLight(
                    Handle, effectiveTime, effectiveAverage, input.FilterBW, appliedDark.Values, input.SetWL1, input.SetWL2);
            }

            profile.AcquireDurationMs = acquireStopwatch.ElapsedMilliseconds;
            if (acquireResult != 1)
                return Failure(acquireResult, $"光谱数据采集失败: {Spectrometer.GetErrorMessage(acquireResult)}");
            cancellationToken.ThrowIfCancellationRequested();
            if (WheelCalibrationError(input.Calibration.GroupName) is string moved)
                return Failure(CalibrationUnavailable, moved);
            if (capturedDark != null && SaveMeasuredDark(capturedDark, cancellationToken) is string saveError)
                return Failure(DarkSaveFailed, saveError);
            Session.Dark = appliedDark;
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
                Input = input, SmuReading = reading, Timing = (effectiveTime, effectiveAverage)
            };
        }

        internal sealed record MeasurementCapture(
            COLOR_PARA? ColorParam,
            float? EqeVoltage,
            float? EqeCurrent,
            int? ErrorCode,
            string? ErrorMessage)
        {
            internal SpectrumMeasurementRequest? Input { get; init; }
            internal SmuMeasurementSnapshot? SmuReading { get; init; }
            internal (float IntegralTime, int Average) Timing { get; init; }
        }

        private static (int Code, float IntegralTime) ReadAutoIntegrationTime(IntPtr handle, AutoIntegrationSettings config)
        {
            float integrationTime = 0;
            int result = config.IsOldVersion
                ? Spectrometer.CM_Emission_GetAutoTimeCancelable(handle, ref integrationTime, config.IntLimitTime, config.AutoIntTimeB, (int)config.MaxPercent, null)
                : Spectrometer.CM_Emission_GetAutoTimeEx(handle, ref integrationTime, config.IntLimitTime, config.AutoIntTimeB, config.Max, null);
            return (result, integrationTime);
        }

        private static (int Code, COLOR_PARA Data) CaptureLight(
            IntPtr handle, float integrationTime, int average, int filterWidth, float[] dark, float startWavelength, float endWavelength)
        {
            COLOR_PARA data = new();
            int code = Spectrometer.CM_Emission_GetData(handle, 0, integrationTime, average, filterWidth, dark, 0, 0, startWavelength, endWavelength, ref data);
            return (code, data);
        }
    }
}
