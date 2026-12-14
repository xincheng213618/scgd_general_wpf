#pragma warning disable CA1001,CA1822,CA1863 // App-lifetime controller owns the operation gate.
using ColorVision.Common.MVVM;
using cvColorVision;
using log4net;
using Newtonsoft.Json;
using SpectrumResources = Spectrum.Properties.Resources;
using System.ComponentModel;
using System.Text;

namespace Spectrum.Configs
{
    public readonly struct SmuMeasurementSnapshot
    {
        public SmuMeasurementSnapshot(float voltage, float currentMA)
        {
            Voltage = voltage;
            CurrentMA = currentMA;
        }

        public float Voltage { get; }

        public float CurrentMA { get; }
    }

    internal sealed record SmuMeasurementPoint(bool IsChannelA, bool IsSourceV, double MeasureVal, double LimitVal)
    {
        internal int Generation { get; init; }
    }

    public class SmuController : ViewModelBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(SmuController));

        private readonly SemaphoreSlim operationGate = new(1, 1);
        private bool _isBusy;
        private volatile int _deviceId = -1;
        private int outputGeneration;

        internal SmuMeasurementPoint? GetMeasurementPoint()
        {
            int generation = Volatile.Read(ref outputGeneration);
            if (!IsOpen) return null;
            return DisplayConfig.GetMeasurementPoint() with { Generation = generation };
        }

        public SmuConfig Config => SmuConfig.Instance;

        [JsonIgnore]
        public SmuDisplayConfig DisplayConfig { get; } = new();

        [JsonIgnore]
        public bool IsOpen => _deviceId >= 0;

        [JsonIgnore]
        public bool IsBusy
        {
            get => Volatile.Read(ref _isBusy);
            private set
            {
                if (_isBusy == value) return;
                Volatile.Write(ref _isBusy, value);
                OnPropertyChanged();
                RefreshStateProperties();
            }
        }

        [JsonIgnore]
        public bool CanToggleConnection => !IsBusy;

        [JsonIgnore]
        public bool CanMeasure => IsOpen && !IsBusy;

        [JsonIgnore]
        public bool CanCloseOutput => IsOpen && !IsBusy;

        [JsonIgnore]
        public bool CanEditConnectionSettings => !IsOpen && !IsBusy;

        [JsonIgnore]
        public bool CanEditDisplaySettings => !IsBusy;

        [JsonIgnore]
        public string ConnectButtonText => IsOpen ? SpectrumResources.DisconnectSourceMeter : SpectrumResources.ConnectSourceMeter;

        [JsonIgnore]
        public string Version
        {
            get => _version;
            private set
            {
                _version = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusSummary));
            }
        }
        private string _version = string.Empty;

        [JsonIgnore]
        public string StatusText
        {
            get => _statusText;
            private set
            {
                _statusText = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusSummary));
            }
        }
        private string _statusText = SpectrumResources.未连接;

        [JsonIgnore]
        public string StatusSummary => string.IsNullOrWhiteSpace(Version) ? StatusText : $"{StatusText} | {Version}";

        [JsonIgnore]
        public string LastErrorMessage { get => _lastErrorMessage; private set { _lastErrorMessage = value; OnPropertyChanged(); } }
        private string _lastErrorMessage = string.Empty;

        [JsonIgnore]
        public string MeasureValueLabel => DisplayConfig.IsSourceV ? SpectrumResources.SourceValueVoltage : SpectrumResources.SourceValueCurrentMilliamp;

        [JsonIgnore]
        public string LimitValueLabel => DisplayConfig.IsSourceV ? SpectrumResources.LimitMilliamp : SpectrumResources.LimitVoltage;

        [JsonIgnore]
        public string ParameterHint => DisplayConfig.IsSourceV ? SpectrumResources.VoltageSourceModeHint : SpectrumResources.CurrentSourceModeHint;

        [JsonIgnore]
        public double? V => DisplayConfig.V;

        [JsonIgnore]
        public double? I => DisplayConfig.I;

        public SmuController()
        {
            DisplayConfig.PropertyChanged += DisplayConfig_PropertyChanged;
        }

        private void DisplayConfig_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SmuDisplayConfig.IsSourceV))
            {
                OnPropertyChanged(nameof(MeasureValueLabel));
                OnPropertyChanged(nameof(LimitValueLabel));
                OnPropertyChanged(nameof(ParameterHint));
                return;
            }

            if (e.PropertyName == nameof(SmuDisplayConfig.V))
            {
                OnPropertyChanged(nameof(V));
                return;
            }

            if (e.PropertyName == nameof(SmuDisplayConfig.I)) OnPropertyChanged(nameof(I));
        }

        private void RefreshStateProperties()
        {
            OnPropertyChanged(nameof(IsOpen));
            OnPropertyChanged(nameof(CanToggleConnection));
            OnPropertyChanged(nameof(CanMeasure));
            OnPropertyChanged(nameof(CanCloseOutput));
            OnPropertyChanged(nameof(CanEditConnectionSettings));
            OnPropertyChanged(nameof(CanEditDisplaySettings));
            OnPropertyChanged(nameof(ConnectButtonText));
        }

        private static string BuildPassSxError(string operation, int resultCode, string? details = null)
        {
            string errorMessage = Spectrometer.GetErrorMessage(resultCode);
            string message = string.IsNullOrWhiteSpace(errorMessage)
                ? $"{operation} 失败，错误码: {resultCode}"
                : $"{operation} 失败: {errorMessage}";
            return string.IsNullOrWhiteSpace(details)
                ? message
                : $"{message} | {details}";
        }

        private static string NormalizeIdn(string? rawIdn) => string.IsNullOrWhiteSpace(rawIdn) ? string.Empty : rawIdn.TrimEnd('\0', '\r', '\n', ' ');

        private static string DecodeIdnBuffer(byte[] idBuffer, int strLen)
        {
            int actualLength = Math.Max(0, Math.Min(strLen, idBuffer.Length));
            if (actualLength == 0)
            {
                actualLength = Array.IndexOf(idBuffer, (byte)0);
                if (actualLength < 0)
                {
                    actualLength = idBuffer.Length;
                }
            }

            return NormalizeIdn(Encoding.Default.GetString(idBuffer, 0, actualLength));
        }

        private static int OpenLocalDevice(bool network, string deviceName, Pss_Type type, int baudRate)
        {
            try
            {
                byte[] error = new byte[4096];
                int handle = PassSx.OpenNetDeviceWithError(network, deviceName, type, baudRate, out int failure, error, error.Length);
                if (handle >= 0) return handle;
                int end = Array.IndexOf(error, (byte)0);
                string detail = Encoding.UTF8.GetString(error, 0, end < 0 ? error.Length : end).Trim();
                string reason = failure switch
                {
                    1 => DisplayText.Get("连接参数无效，请核对设备类型和连接设置。"),
                    2 => DisplayText.Get("串口打开、配置或读写失败。请检查串口占用和接线。"),
                    3 => DisplayText.Get("等待仪器响应超时。请检查电源、接线和波特率。"),
                    4 => DisplayText.Get("仪器返回 TSP 错误，初始化未完成。"),
                    5 => DisplayText.Get("仪器响应不符合预期。请核对设备型号和连接设置。"),
                    _ => SpectrumResources.SourceMeterConnectFailedCheckSettings
                };
                throw new InvalidOperationException(detail.Length == 0 ? reason : reason + Environment.NewLine + detail);
            }
            catch (EntryPointNotFoundException)
            {
                if (network || baudRate == 9600) return PassSx.OpenNetDevice(network, deviceName, type);
                try { return PassSx.OpenNetDeviceEx(false, deviceName, type, baudRate); }
                catch (EntryPointNotFoundException ex)
                {
                    throw new InvalidOperationException(DisplayText.Get("当前驱动不支持设置串口波特率，请更新原生驱动。"), ex);
                }
            }
        }

        private static void ApplyNplc(int deviceId, Pss_Type type, double nplc)
        {
            if (!SmuConfig.SupportsNplc(type)) return;
            try { CheckNativeResult("设置源表积分时间（NPLC）", PassSx.SetNPLC(deviceId, nplc)); }
            catch (EntryPointNotFoundException) when (nplc == SmuConfig.DefaultNplc(type)) { }
            catch (EntryPointNotFoundException ex)
            {
                throw new InvalidOperationException(DisplayText.Get("当前驱动不支持设置积分时间（NPLC），请更新原生驱动。"), ex);
            }
        }

        private static void CheckNativeResult(string operation, int result)
        {
            if (result != 1) throw new InvalidOperationException(BuildPassSxError(operation, result));
        }

        private bool ApplyDisplaySettingsCore(SmuMeasurementPoint point)
        {
            if (!IsOpen) return false;

            int setSrcAorBCode = PassSx.SetSrcAorB(_deviceId, point.IsChannelA);
            if (setSrcAorBCode != 1)
            {
                log.Warn(BuildPassSxError("选择源表通道", setSrcAorBCode, $"IsChannelA={point.IsChannelA}"));
                return false;
            }

            int setSourceVCode = PassSx.SetSourceV(_deviceId, point.IsSourceV);
            if (setSourceVCode != 1)
            {
                log.Warn(BuildPassSxError("SMU SetSourceV", setSourceVCode, $"IsSourceV={point.IsSourceV}"));
                return false;
            }
            else if (log.IsDebugEnabled)
            {
                log.Debug($"SMU SetSourceV ok: DevID={_deviceId}, Ret={setSourceVCode}, IsSourceV={point.IsSourceV}");
            }

            return true;
        }

        private static string ReadIdnCore(int deviceId)
        {
            byte[] buffer = new byte[1024];
            int length = buffer.Length;
            CheckNativeResult("读取源表仪器标识", PassSx.GetIDN(deviceId, buffer, ref length));
            string idn = DecodeIdnBuffer(buffer, length);
            if (idn.Length == 0) throw new InvalidOperationException(DisplayText.Get("源表未返回仪器标识。请检查连接设置。"));
            return idn;
        }

        private string OpenCore()
        {
            if (IsOpen)
            {
                return Version;
            }

            Pss_Type type = Config.DevType;
            bool isNet = Config.IsNet;
            int baudRate = Config.BaudRate;
            double delay = Config.DelayTime;
            double nplc = Config.Nplc;
            string address = SmuConfig.ValidateConnectionSettings(type, isNet, Config.DevName, baudRate, delay, nplc);
            int devId = OpenLocalDevice(isNet, address, type, isNet ? 9600 : baudRate);
            if (devId < 0) throw new InvalidOperationException(BuildPassSxError("连接源表", devId));

            Interlocked.Increment(ref outputGeneration);
            _deviceId = devId;
            try
            {
                string idn = ReadIdnCore(devId);
                CheckNativeResult("设置源表接线和端子", PassSx.Set4WireFront(devId, Config.Is4Wire, Config.IsFront));
                CheckNativeResult("设置源表测量延时", PassSx.SetDelayTime(devId, delay));
                ApplyNplc(devId, type, nplc);
                return idn;
            }
            catch
            {
                try
                {
                    CloseCore();
                }
                catch (Exception closeException)
                {
                    log.Warn($"SMU cleanup after open failure failed: DevID={devId}", closeException);
                    _deviceId = -1;
                }
                throw;
            }
        }

        private void CloseCore()
        {
            if (_deviceId < 0)
            {
                return;
            }

            int devId = _deviceId;
            try
            {
                int closeOutputCode = PassSx.CloseOutput(devId);
                if (closeOutputCode != 1) log.Warn(BuildPassSxError("SMU close output before close", closeOutputCode, $"DevID={devId}"));
            }
            finally
            {
                int closeDeviceCode = PassSx.CloseDevice(devId);
                _deviceId = -1;
                if (closeDeviceCode != 1) log.Warn(BuildPassSxError("SMU close device", closeDeviceCode, $"DevID={devId}"));
            }
        }

        private SmuMeasurementSnapshot? CaptureMeasurementCore(SmuMeasurementPoint? point)
        {
            if (point == null || point != GetMeasurementPoint())
            {
                return null;
            }

            bool sourceVoltage = point.IsSourceV;
            double source = point.MeasureVal;
            double limit = point.LimitVal;
            try { SmuConfig.ValidatePoint(Config.DevType, sourceVoltage, source, limit); }
            catch (ArgumentException ex) { LastErrorMessage = ex.Message; return null; }

            if (!ApplyDisplaySettingsCore(point))
            {
                log.Warn($"SMU apply display settings before measure failed: DevID={_deviceId}, IsSourceV={point.IsSourceV}, IsChannelA={point.IsChannelA}");
                return null;
            }

            double convertedMeasure = sourceVoltage ? source : source / 1000.0;
            double convertedLimit = sourceVoltage ? limit / 1000.0 : limit;
            if (log.IsDebugEnabled)
            {
                log.Debug($"SMU StepMeasureData request: DevID={_deviceId}, IsSourceV={point.IsSourceV}, IsChannelA={point.IsChannelA}, Measure={point.MeasureVal}, Limit={point.LimitVal}, ConvertedMeasure={convertedMeasure}, ConvertedLimit={convertedLimit}");
            }

            double rstV = 0;
            double rstI = 0;
            int measureDataCode = PassSx.StepMeasureData(_deviceId, convertedMeasure, convertedLimit, ref rstV, ref rstI);
            if (measureDataCode != 1)
            {
                log.Warn(BuildPassSxError("源表 StepMeasureData 失败", measureDataCode, $"IsSourceV={point.IsSourceV}, IsChannelA={point.IsChannelA}, Measure={point.MeasureVal}, Limit={point.LimitVal}, ConvertedMeasure={convertedMeasure}, ConvertedLimit={convertedLimit}"));
                return null;
            }

            float voltage = (float)rstV;
            float currentMilliamp = (float)(rstI * 1000.0);
            if (!float.IsFinite(voltage) || !float.IsFinite(currentMilliamp)) return null;
            return new SmuMeasurementSnapshot(voltage, currentMilliamp);
        }

        private bool TryBeginOperation()
        {
            if (!operationGate.Wait(0))
                return false;

            try
            {
                IsBusy = true;
                return true;
            }
            catch
            {
                Volatile.Write(ref _isBusy, false);
                operationGate.Release();
                throw;
            }
        }

        private async ValueTask<bool> TryBeginOperationAsync(CancellationToken cancellationToken = default)
        {
            if (!await operationGate.WaitAsync(0, cancellationToken))
                return false;

            try
            {
                IsBusy = true;
                return true;
            }
            catch
            {
                Volatile.Write(ref _isBusy, false);
                operationGate.Release();
                throw;
            }
        }

        private void EndOperation()
        {
            // Publish the idle state before releasing the gate. Otherwise a new operation
            // could acquire the gate and set IsBusy=true before this operation writes false.
            try
            {
                IsBusy = false;
            }
            finally
            {
                operationGate.Release();
            }
        }

        public async Task<bool> OpenAsync()
        {
            if (!await TryBeginOperationAsync())
                return false;

            try
            {
                if (IsOpen) return true;
                StatusText = SpectrumResources.ConnectingSourceMeter;
                LastErrorMessage = string.Empty;
                return ReportOpened(await Task.Run(OpenCore));
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                return ReportOpenFailure(ex);
            }
            finally
            {
                EndOperation();
            }
        }

        public bool Open()
        {
            if (!TryBeginOperation()) return false;

            try
            {
                if (IsOpen) return true;
                return ReportOpened(OpenCore());
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                return ReportOpenFailure(ex);
            }
            finally
            {
                EndOperation();
            }
        }

        private static bool IsConnectionError(Exception exception) => exception is ArgumentException or InvalidOperationException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

        private bool ReportOpened(string idn)
        {
            if (Config.DevType != Pss_Type.Keithley_2600) DisplayConfig.IsChannelA = true;
            Version = idn;
            LastErrorMessage = string.Empty;
            StatusText = SpectrumResources.ConnectedStatus;
            RefreshStateProperties();
            log.Info($"SMU opened: DevID={_deviceId}, Version={idn}");
            return true;
        }

        private bool ReportOpenFailure(Exception exception)
        {
            Version = string.Empty;
            StatusText = SpectrumResources.ConnectionFailedTitle;
            LastErrorMessage = exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                ? DisplayText.Get("源表原生驱动无法加载，请检查安装包中的驱动文件。")
                : exception.Message;
            log.Warn($"源表连接失败: Type={Config.DevType}, Address={Config.DevName}, BaudRate={Config.BaudRate}", exception);
            RefreshStateProperties();
            return false;
        }

        public async Task CloseAsync()
        {
            if (!await TryBeginOperationAsync()) return;

            try
            {
                if (!IsOpen) return;

                StatusText = SpectrumResources.DisconnectingSourceMeter;
                await Task.Run(CloseCore);
                DisplayConfig.ClearReadings();
                Version = string.Empty;
                LastErrorMessage = string.Empty;
                StatusText = SpectrumResources.未连接;
                RefreshStateProperties();
                log.Info("SMU closed");
            }
            finally
            {
                EndOperation();
            }
        }

        public void Close()
        {
            if (!TryBeginOperation()) return;

            try
            {
                if (!IsOpen) return;

                CloseCore();
                DisplayConfig.ClearReadings();
                Version = string.Empty;
                LastErrorMessage = string.Empty;
                StatusText = SpectrumResources.未连接;
                RefreshStateProperties();
                log.Info("SMU closed");
            }
            finally
            {
                EndOperation();
            }
        }

        /// <summary>
        /// Attempts an immediate, serialized capture for the spectrometer measurement path.
        /// A null result means that the SMU was unavailable, busy, or the native capture failed.
        /// </summary>
        public SmuMeasurementSnapshot? CaptureMeasurementSnapshot()
        {
            if (!TryBeginOperation()) return null;
            try
            {
                return CaptureMeasurementCore(GetMeasurementPoint());
            }
            finally
            {
                EndOperation();
            }
        }

        /// <summary>
        /// Attempts an immediate asynchronous capture without racing SMU open, close, or UI measurement.
        /// </summary>
        public Task<(bool Entered, SmuMeasurementSnapshot? Snapshot)> TryCaptureMeasurementSnapshotAsync(
            CancellationToken cancellationToken = default) =>
            TryCaptureAsync(GetMeasurementPoint(), false, cancellationToken);

        internal async Task<(bool Entered, SmuMeasurementSnapshot? Snapshot)> TryCaptureAsync(
            SmuMeasurementPoint? point, bool applyReading, CancellationToken cancellationToken)
        {
            if (!await TryBeginOperationAsync(cancellationToken))
                return (false, null);

            try
            {
                // The user may have changed channels, reconnected or explicitly turned off output during light capture.
                SmuMeasurementSnapshot? snapshot = await Task.Run(() => CaptureMeasurementCore(point), CancellationToken.None);
                if (applyReading && snapshot is { } actual) DisplayConfig.ApplyReading(point!.IsChannelA, actual);
                return (true, snapshot);
            }
            finally
            {
                EndOperation();
            }
        }

        public void ApplyMeasurement(SmuMeasurementSnapshot snapshot) =>
            DisplayConfig.ApplyReading(DisplayConfig.IsChannelA, snapshot);

        public async Task<bool> MeasureAndApplyAsync()
        {
            if (!await TryBeginOperationAsync()) return false;

            try
            {
                if (!IsOpen) return false;

                StatusText = SpectrumResources.MeasuringAndReading;
                LastErrorMessage = string.Empty;
                var point = GetMeasurementPoint();
                SmuMeasurementSnapshot? snapshot = await Task.Run(() => CaptureMeasurementCore(point));
                if (snapshot is null)
                {
                    if (LastErrorMessage.Length == 0) LastErrorMessage = SpectrumResources.SourceMeterReadFailed;
                    StatusText = SpectrumResources.ReadFailedTitle;
                    return false;
                }

                DisplayConfig.ApplyReading(point!.IsChannelA, snapshot.Value);
                LastErrorMessage = string.Empty;
                StatusText = string.Format(SpectrumResources.ReadCompletedAt, DateTime.Now.ToString("HH:mm:ss"));
                log.Info($"SMU MeasureData: V={V}, I={I} mA");
                return true;
            }
            finally
            {
                EndOperation();
            }
        }

        public bool MeasureData()
        {
            if (!TryBeginOperation()) return false;

            try
            {
                if (!IsOpen) return false;

                LastErrorMessage = string.Empty;
                var point = GetMeasurementPoint();
                SmuMeasurementSnapshot? snapshot = CaptureMeasurementCore(point);
                if (snapshot is null)
                {
                    if (LastErrorMessage.Length == 0) LastErrorMessage = SpectrumResources.SourceMeterReadFailed;
                    StatusText = SpectrumResources.ReadFailedTitle;
                    return false;
                }

                DisplayConfig.ApplyReading(point!.IsChannelA, snapshot.Value);
                LastErrorMessage = string.Empty;
                StatusText = string.Format(SpectrumResources.ReadCompletedAt, DateTime.Now.ToString("HH:mm:ss"));
                log.Info($"SMU MeasureData: V={V}, I={I} mA");
                return true;
            }
            finally
            {
                EndOperation();
            }
        }

        public (float voltage, float currentMA) GetVI() => ((float)(DisplayConfig.V ?? 0), (float)(DisplayConfig.I ?? 0));

        public bool CloseOutput()
        {
            if (!TryBeginOperation()) return false;

            try
            {
                if (!IsOpen) return false;

                Interlocked.Increment(ref outputGeneration);
                int closeOutputCode = PassSx.SetSrcAorB(_deviceId, DisplayConfig.IsChannelA);
                if (closeOutputCode == 1) closeOutputCode = PassSx.CloseOutput(_deviceId);
                if (closeOutputCode != 1)
                {
                    log.Warn(BuildPassSxError("关闭源表输出失败", closeOutputCode, $"DevID={_deviceId}"));
                    LastErrorMessage = SpectrumResources.SourceMeterCloseOutputFailed;
                    StatusText = SpectrumResources.CloseOutputFailedTitle;
                    return false;
                }

                DisplayConfig.ClearOutput();
                LastErrorMessage = string.Empty;
                StatusText = SpectrumResources.OutputClosed;
                log.Info("SMU output closed");
                return true;
            }
            finally
            {
                EndOperation();
            }
        }
    }
}
