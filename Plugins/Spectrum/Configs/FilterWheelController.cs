using LocalizedText = global::Spectrum.DisplayText;
#pragma warning disable CA1822
using ColorVision.Common.MVVM;
using log4net;
using Spectrum.TimedButtons;
using System.IO.Ports;
using System.Text;
using System.Windows.Input;

namespace Spectrum.Configs
{
    /// <summary>
    /// Controller for the filter wheel via serial port.
    /// Protocol:
    ///   - Send one byte ('0' + position) to set a position, or "NOW" to query.
    ///   - The reply uses the same single byte, including 0x3A and 0x3B for positions 10 and 11.
    /// Baud rate: 9600.
    /// </summary>
    public class FilterWheelController : ViewModelBase, IDisposable
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(FilterWheelController));

        private SerialPort? _serialPort;
        private int activeOperationCount;
        private readonly SemaphoreSlim commandGate = new(1, 1);

        public bool IsBusy => Volatile.Read(ref activeOperationCount) > 0;

        public FilterWheelConfig Config => SpectrumConfig.Instance.FilterWheelConfig;

        private bool _isConnected;
        public bool IsConnected
        {
            get => _isConnected;
            set
            {
                if (_isConnected == value) return;
                _isConnected = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
                Device?.NotifyWheelStateChanged();
            }
        }

        public string StatusText => IsConnected ? LocalizedText.Get("已连接 (Connected)") : LocalizedText.Get("未连接 (Disconnected)");

        private string? automaticOpenFailure;
        internal string? AutomaticOpenError => !IsConnected && Device?.CalibrationGroupConfig.IgnoreWheelOpenFailure != true ? automaticOpenFailure : null;
        internal void RefreshOpenError() => OnPropertyChanged(nameof(LastErrorMessage));

        internal void ClearAutomaticOpenFailure()
        {
            if (automaticOpenFailure == null) return;
            automaticOpenFailure = null;
            RefreshOpenError();
        }

        public string LastErrorMessage
        {
            get => AutomaticOpenError ?? _lastErrorMessage;
            private set { automaticOpenFailure = null; _lastErrorMessage = value; OnPropertyChanged(); }
        }
        private string _lastErrorMessage = string.Empty;

        /// <summary>
        /// Current zero-based filter wheel position, or -1 if unknown.
        /// </summary>
        private int _currentPosition = -1;
        public int CurrentPosition
        {
            get => _currentPosition;
            set
            {
                if (_currentPosition == value) return;
                _currentPosition = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CurrentPositionName));
                Device?.NotifyWheelStateChanged();
            }
        }

        /// <summary>
        /// Display name of the current position (e.g., "ND0", "ND10", etc.)
        /// </summary>
        public string CurrentPositionName
        {
            get
            {
                if (CurrentPosition < 0) return "—";
                string? name = Config.GetHoleName(CurrentPosition);
                return string.IsNullOrWhiteSpace(name) ? CurrentPosition.ToString() : name;
            }
        }

        // Only a position reply can update CurrentPosition. This value is for motion feedback.
        public int MovingTo
        {
            get => movingTo;
            private set => SetProperty(ref movingTo, value);
        }
        private int movingTo = -1;

        public ICommand ConnectCommand { get; }
        public ICommand DisconnectCommand { get; }
        public ICommand QueryPositionCommand { get; }
        public ICommand SetPositionCommand { get; }

        /// <summary>
        /// Event raised when the filter wheel position changes successfully.
        /// The int parameter is the new zero-based position.
        /// </summary>
        public event Action<int>? PositionChanged;

        internal SpectrometerManager? Device { get; set; }
        private Task<bool> RunManualAsync(Func<Task<bool>> operation) =>
            Device?.TryRunOpticalControlAsync(operation) ?? operation();

        public FilterWheelController()
        {
            ConnectCommand = new TimedButtonCommand(
                _ => RunManualAsync(() => ConnectAsync(Config.Port)),
                _ => !IsConnected && !IsBusy && Device?.IsDeviceBusy != true,
                SpectrumTimedButtonHost.GetOwner,
                SpectrumTimedButtonHost.BuildOperationKey,
                "filter-wheel-connect");

            DisconnectCommand = new TimedButtonCommand(
                _ => RunManualAsync(DisconnectAsync),
                _ => IsConnected && !IsBusy && Device?.IsDeviceBusy != true,
                SpectrumTimedButtonHost.GetOwner,
                SpectrumTimedButtonHost.BuildOperationKey,
                "filter-wheel-disconnect");

            QueryPositionCommand = new TimedButtonCommand(
                _ => RunManualAsync(async () => await QueryPositionAsync() >= 0),
                _ => IsConnected && !IsBusy && Device?.IsDeviceBusy != true,
                SpectrumTimedButtonHost.GetOwner,
                SpectrumTimedButtonHost.BuildOperationKey,
                "filter-wheel-query");

            SetPositionCommand = new TimedButtonCommand(
                p => RunManualAsync(() => TryGetTarget(p, out int position) ? SetPositionAsync(position) : Task.FromResult(false)),
                p => IsConnected && !IsBusy && Device?.IsDeviceBusy != true && TryGetTarget(p, out _),
                SpectrumTimedButtonHost.GetOwner,
                SpectrumTimedButtonHost.BuildOperationKey,
                "filter-wheel-set-position");
        }

        private bool TryGetTarget(object? parameter, out int position) =>
            int.TryParse(parameter?.ToString(), out position) && Config.IsMappedPosition(position) && position != CurrentPosition;

        private bool ConnectCore(OpticalPort port, bool automatic = false)
        {
            try
            {
                _serialPort?.Dispose();

                _serialPort = new SerialPort(port.Name, port.BaudRate)
                {
                    ReadTimeout = 2000,
                    WriteTimeout = 1000
                };
                log.Info($"FilterWheel: 尝试连接到串口 {port.Name}，波特率 {port.BaudRate}");
                _serialPort.Open();
                IsConnected = true;
                LastErrorMessage = string.Empty;
                log.Info("FilterWheel: 连接成功");
                return true;
            }
            catch (Exception ex)
            {
                string message = $"打开滤色轮串口失败: {ex.Message}";
                log.Error(message, ex);
                IsConnected = false;
                // Only the window's automatic open is optional. Position and motion errors stay visible.
                automaticOpenFailure = automatic ? message : null;
                _lastErrorMessage = automatic ? string.Empty : message;
                RefreshOpenError();
                SerialPort? serialPort = _serialPort;
                _serialPort = null;
                try
                {
                    serialPort?.Dispose();
                }
                catch (Exception disposeException)
                {
                    log.Warn("FilterWheel: 释放打开失败的串口失败", disposeException);
                }
                return false;
            }
        }

        private bool DisconnectCore()
        {
            bool success = true;
            try
            {
                if (_serialPort != null && _serialPort.IsOpen)
                {
                    _serialPort.Close();
                }
            }
            catch (Exception ex)
            {
                LastErrorMessage = $"关闭滤色轮串口失败: {ex.Message}";
                log.Error(LastErrorMessage, ex);
                success = false;
            }
            finally
            {
                IsConnected = false;
                CurrentPosition = -1;
                SerialPort? serialPort = _serialPort;
                _serialPort = null;
                try
                {
                    serialPort?.Dispose();
                }
                catch (Exception ex)
                {
                    log.Warn("FilterWheel: 释放串口失败", ex);
                    success = false;
                }
            }

            return success;
        }

        public bool Connect()
        {
            bool connected = RunSerialized(() => ConnectCore(Config.Port));
            if (connected)
                _ = QueryPositionAsync();
            return connected;
        }

        public bool Disconnect() => RunSerialized(DisconnectCore);

        internal async Task<bool> ConnectAsync(OpticalPort port, bool automatic = false)
        {
            bool connected = await RunSerializedAsync(() => Task.Run(() => IsConnected || ConnectCore(port, automatic)));
            if (connected)
                await QueryPositionAsync();
            return connected;
        }

        private Task<bool> DisconnectAsync() => RunSerializedAsync(() => Task.Run(DisconnectCore));

        /// <summary>
        /// Sends "NOW" to query the current filter wheel position.
        /// </summary>
        public virtual async Task<int> QueryPositionAsync()
        {
            int pos = await ReadPositionAsync();
            if (pos >= 0)
            {
                bool positionChanged = CurrentPosition != pos;
                CurrentPosition = pos;
                log.Info($"FilterWheel: 当前位置 = {pos} ({CurrentPositionName})");
                if (positionChanged)
                    PositionChanged?.Invoke(pos);
            }
            else CurrentPosition = -1;
            return pos;
        }

        // A diagnostic read must not change the selected calibration or consume a position change.
        internal async Task<int> ReadPositionAsync()
        {
            string? response = await SendCommandAsync("NOW");
            int pos = DecodePosition(response, Config);
            if (pos >= 0)
            {
                LastErrorMessage = string.Empty;
                return pos;
            }
            LastErrorMessage = "滤色轮位置查询失败";
            log.Warn($"FilterWheel: 查询位置失败，响应: '{response}'");
            return -1;
        }

        /// <summary>
        /// Sends a position command and waits for that position to be acknowledged.
        /// </summary>
        public virtual async Task<bool> SetPositionAsync(int position)
        {
            if (!Config.IsValidPosition(position))
            {
                LastErrorMessage = $"滤色轮孔位 {position} 超出配置范围 0–{(int)Config.Ports - 1}";
                log.Warn(LastErrorMessage);
                return false;
            }

            MovingTo = position;
            try
            {
                return await MoveAndConfirmAsync(position);
            }
            finally
            {
                MovingTo = -1;
            }
        }

        private async Task<bool> MoveAndConfirmAsync(int position)
        {
            string? response = await SendCommandAsync(PositionCommand(position));
            int confirmedPos = DecodePosition(response, Config);
            if (confirmedPos == position)
            {
                bool positionChanged = CurrentPosition != confirmedPos;
                CurrentPosition = confirmedPos;
                LastErrorMessage = string.Empty;
                log.Info($"FilterWheel: 设置位置成功 = {confirmedPos} ({CurrentPositionName})");
                if (positionChanged)
                    PositionChanged?.Invoke(confirmedPos);
                return true;
            }
            CurrentPosition = -1;
            LastErrorMessage = $"滤色轮位置 {position} 切换失败";
            log.Warn($"FilterWheel: 设置位置 {position} 失败，响应: '{response}'");
            return false;
        }

        private const int PollingIntervalMs = 16;
        private const int CommandTimeoutMs = 10000;

        internal static string PositionCommand(int position) => ((char)('0' + position)).ToString();

        internal static int DecodePosition(string? response, FilterWheelConfig config)
        {
            int position = response is { Length: 1 } ? response[0] - '0' : -1;
            return config.IsValidPosition(position) ? position : -1;
        }

        private async Task<string?> SendCommandAsync(string cmd)
        {
            return await RunSerializedAsync(async () =>
            {
                if (_serialPort == null || !_serialPort.IsOpen)
                    return null;

                try
                {
                    // Clear input buffer
                    _serialPort.DiscardInBuffer();
                    _serialPort.Write(cmd);

                    int maxLoops = CommandTimeoutMs / PollingIntervalMs;

                    for (int i = 0; i < maxLoops; i++)
                    {
                        await Task.Delay(PollingIntervalMs);

                        if (_serialPort == null || !_serialPort.IsOpen) break;

                        int bytesRead = _serialPort.BytesToRead;
                        if (bytesRead > 0)
                        {
                            byte[] buff = new byte[bytesRead];
                            int received = _serialPort.Read(buff, 0, bytesRead);
                            string response = Encoding.ASCII.GetString(buff, 0, received).Trim();
                            if (response.Length > 0) return response;
                        }
                    }

                    return null;
                }
                catch (Exception ex)
                {
                    LastErrorMessage = $"滤色轮通信失败: {ex.Message}";
                    log.Error(LastErrorMessage, ex);
                    // The operation already owns commandGate. Tear down the failed port
                    // directly instead of re-entering the same gate.
                    DisconnectCore();
                    return null;
                }
            });
        }

        private async Task<T> RunSerializedAsync<T>(Func<Task<T>> operation)
        {
            bool started = Interlocked.Increment(ref activeOperationCount) == 1;
            try
            {
                if (started) OnPropertyChanged(nameof(IsBusy));
                await commandGate.WaitAsync();
                try
                {
                    return await operation();
                }
                finally
                {
                    commandGate.Release();
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref activeOperationCount) == 0)
                    OnPropertyChanged(nameof(IsBusy));
            }
        }

        private T RunSerialized<T>(Func<T> operation)
        {
            bool started = Interlocked.Increment(ref activeOperationCount) == 1;
            try
            {
                if (started) OnPropertyChanged(nameof(IsBusy));
                commandGate.Wait();
                try
                {
                    return operation();
                }
                finally
                {
                    commandGate.Release();
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref activeOperationCount) == 0)
                    OnPropertyChanged(nameof(IsBusy));
            }
        }

        public void Dispose()
        {
            RunSerialized(DisconnectCore);
            GC.SuppressFinalize(this);
        }
    }
}
