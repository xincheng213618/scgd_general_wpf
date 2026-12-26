using LocalizedText = global::Spectrum.DisplayText;
#pragma warning disable CA1822
using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.Spectrum;
using log4net;
using Spectrum.TimedButtons;
using System.Diagnostics;
using System.IO.Ports;
using System.Text;
using System.Windows.Input;

namespace Spectrum.Configs
{
    public class ShutterController : ViewModelBase, IDisposable
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ShutterController));

        private SerialPort? _serialPort;
        private string? confirmedCommand;
        private int activeOperationCount;
        private readonly SemaphoreSlim commandGate = new(1, 1);

        public bool IsBusy => Volatile.Read(ref activeOperationCount) > 0;
        internal bool? IsTransmitting => !IsConnected || IsBusy || confirmedCommand == null
            ? null : confirmedCommand == SpectrumShutterProtocol.Command(true, Config.ReverseShutter);

        // 绑定到界面的配置
        public virtual ShutterConfig Config => SpectrumConfig.Instance.ShutterConfig;

        // 连接状态
        private bool _isConnected;
        public bool IsConnected
        {
            get => _isConnected;
            set
            {
                if (_isConnected == value) return;
                _isConnected = value;
                confirmedCommand = null;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
            }
        }

        public string StatusText => IsConnected ? LocalizedText.Get("已连接 (Connected)") : LocalizedText.Get("未连接 (Disconnected)");

        public string LastErrorMessage
        {
            get => _lastErrorMessage;
            private set { _lastErrorMessage = value; OnPropertyChanged(); }
        }
        private string _lastErrorMessage = string.Empty;

        // 命令
        public ICommand ConnectCommand { get; }
        public ICommand DisconnectCommand { get; }
        public ICommand BlockLightCommand { get; }
        public ICommand TransmitLightCommand { get; }

        // Keep the old command bindings available to existing consumers.
        public ICommand OpenShutterCommand => BlockLightCommand;
        public ICommand CloseShutterCommand => TransmitLightCommand;

        internal SpectrometerManager? Device { get; set; }
        private Task<bool> RunManualAsync(Func<Task<bool>> operation) =>
            Device?.TryRunOpticalControlAsync(operation) ?? operation();

        public ShutterController()
        {
            ConnectCommand = new TimedButtonCommand(
                _ => RunManualAsync(() => ConnectAsync(Config.Port)),
                _ => !IsConnected && !IsBusy && Device?.IsDeviceBusy != true,
                SpectrumTimedButtonHost.GetOwner,
                SpectrumTimedButtonHost.BuildOperationKey,
                "shutter-connect");

            DisconnectCommand = new TimedButtonCommand(
                _ => RunManualAsync(DisconnectAsync),
                _ => IsConnected && !IsBusy && Device?.IsDeviceBusy != true,
                SpectrumTimedButtonHost.GetOwner,
                SpectrumTimedButtonHost.BuildOperationKey,
                "shutter-disconnect");

            BlockLightCommand = new TimedButtonCommand(
                _ => RunManualAsync(() => SetTransmitting(false)),
                _ => IsConnected && !IsBusy && Device?.IsDeviceBusy != true,
                SpectrumTimedButtonHost.GetOwner,
                SpectrumTimedButtonHost.BuildOperationKey,
                "shutter-open");

            TransmitLightCommand = new TimedButtonCommand(
                _ => RunManualAsync(() => SetTransmitting(true)),
                _ => IsConnected && !IsBusy && Device?.IsDeviceBusy != true,
                SpectrumTimedButtonHost.GetOwner,
                SpectrumTimedButtonHost.BuildOperationKey,
                "shutter-close");
        }

        private bool ConnectCore(OpticalPort port)
        {
            try
            {
                if (_serialPort != null)
                    _serialPort.Dispose();

                _serialPort = new SerialPort(port.Name, port.BaudRate)
                {
                    DtrEnable = true,
                    ReadTimeout = 1000,
                    WriteTimeout = 1000
                };
                log.Info($"尝试连接到串口 {port.Name}，波特率 {port.BaudRate}");
                _serialPort.Open();
                IsConnected = true;
                LastErrorMessage = string.Empty;
                log.Info($"连接成功");
                return true;

            }
            catch (Exception ex)
            {
                LastErrorMessage = $"打开串口失败: {ex.Message}";
                log.Warn(LastErrorMessage, ex);
                IsConnected = false;
                SerialPort? serialPort = _serialPort;
                _serialPort = null;
                try
                {
                    serialPort?.Dispose();
                }
                catch (Exception disposeException)
                {
                    log.Warn("释放打开失败的快门串口失败", disposeException);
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
                LastErrorMessage = $"关闭串口失败: {ex.Message}";
                log.Warn(LastErrorMessage, ex);
                success = false;
            }
            finally
            {
                IsConnected = false;
                SerialPort? serialPort = _serialPort;
                _serialPort = null;
                try
                {
                    serialPort?.Dispose();
                }
                catch (Exception ex)
                {
                    log.Warn("释放快门串口失败", ex);
                    success = false;
                }
            }

            return success;
        }

        internal Task<bool> ConnectAsync(OpticalPort port) =>
            RunSerializedAsync(() => Task.Run(() => IsConnected || ConnectCore(port)));

        private Task<bool> DisconnectAsync() => RunSerializedAsync(() => Task.Run(DisconnectCore));

        public Task<bool> SetTransmitting(bool transmitting) =>
            SendLetterAsync(SpectrumShutterProtocol.Command(transmitting, Config.ReverseShutter));

        // A reply precedes blade movement. Publish only the settled command, inside the serial gate.
        internal Task<bool> SendLetterAsync(string command) => RunSerializedAsync(async () =>
        {
            confirmedCommand = null;
            bool confirmed = await SendCommand(command, SpectrumShutterProtocol.Acknowledgement(command));
            if (confirmed && IsConnected) confirmedCommand = command;
            return confirmed;
        });

        protected virtual async Task<bool> SendCommand(string cmd, string expectedResponse)
        {
            if (_serialPort != null && _serialPort.IsOpen)
            {
                try
                {
                    // Drop delayed responses from the previous operation before sending a
                    // new command. Otherwise a stale acknowledgement can invert dark/light.
                    int delay = Config.DelayTime > 0 ? Config.DelayTime : 1000;
                    // Older settings below 160 ms allowed roughly one second for the serial reply.
                    int timeout = delay < 160 ? 1000 : delay;
                    _serialPort.DiscardInBuffer();
                    _serialPort.Write(cmd);
                    log.Info($"快门 {_serialPort.PortName} 发送={cmd}");

                    string receiveBuffer = "";
                    string unexpectedResponse = expectedResponse.Equals("turn on", StringComparison.OrdinalIgnoreCase)
                        ? "turn off"
                        : "turn on";

                    var elapsed = Stopwatch.StartNew();
                    do
                    {
                        await Task.Delay(10).ConfigureAwait(false);

                        if (_serialPort == null || !_serialPort.IsOpen) break;

                        int bytesread = _serialPort.BytesToRead;
                        if (bytesread > 0)
                        {
                            byte[] buff = new byte[bytesread];
                            int received = _serialPort.Read(buff, 0, bytesread);

                            // 将新读到的数据拼接到缓存中，防止数据包被从中间截断
                            string msg = Encoding.UTF8.GetString(buff, 0, received);
                            receiveBuffer += msg;

                            if (receiveBuffer.Contains(unexpectedResponse, StringComparison.OrdinalIgnoreCase))
                            {
                                LastErrorMessage = $"快门返回了相反状态：{unexpectedResponse}";
                                log.Warn(LastErrorMessage);
                                return false;
                            }

                            if (receiveBuffer.Contains(expectedResponse, StringComparison.OrdinalIgnoreCase))
                            {
                                // The controller acknowledges before the blade finishes moving.
                                log.Info($"快门 {_serialPort.PortName} 指令={cmd} 回执={expectedResponse} 等待到位={delay} ms");
                                await Task.Delay(delay).ConfigureAwait(false);
                                LastErrorMessage = string.Empty;
                                return true;
                            }
                        }
                    } while (elapsed.ElapsedMilliseconds < timeout);
                    LastErrorMessage = "快门未在规定时间内返回确认";
                    return false;
                }
                catch (Exception ex)
                {
                    LastErrorMessage = $"快门通信失败: {ex.Message}";
                    log.Error(LastErrorMessage, ex);
                    // The operation already owns commandGate, so disconnect the port directly
                    // instead of trying to enter the same gate recursively.
                    DisconnectCore();
                    return false;
                }
            }

            LastErrorMessage = "快门未连接";
            return false;
        }

        private async Task<T> RunSerializedAsync<T>(Func<Task<T>> operation)
        {
            Interlocked.Increment(ref activeOperationCount);
            try
            {
                OnPropertyChanged(nameof(IsBusy));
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
            Interlocked.Increment(ref activeOperationCount);
            try
            {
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
                Interlocked.Decrement(ref activeOperationCount);
            }
        }

        public void Dispose()
        {
            RunSerialized(DisconnectCore);
            GC.SuppressFinalize(this);
        }
    }
}
