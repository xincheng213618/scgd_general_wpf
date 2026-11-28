#pragma warning disable CS0067,CS4014
using ColorVision.Common.MVVM;
using log4net;
using NModbus;
using System.IO;
using System.Net.Sockets;
using System.Windows;

namespace ProjectKB.Modbus
{
    internal readonly record struct ModbusTarget(string Host, int Port, ushort RegisterAddress)
    {
        internal static ModbusTarget Capture(ModbusConfig config) => new(config.Host, config.Port, config.RegisterAddress);
    }

    internal readonly record struct ModbusStation(ModbusControl Controller, ModbusTarget Target)
    {
        internal Task<bool> WriteAsync(ushort value) => Controller.WriteStationRegisterAsync(value, Target);
    }

    public class ModbusControl : ViewModelBase
    {
        private static ILog log = LogManager.GetLogger(typeof(ModbusControl));
        private static ModbusControl _instance;
        private static readonly object _locker = new();
        private readonly object _connectionGate = new();
        private readonly Func<ModbusTarget, int, Task<ushort[]>> _readRegisters;
        private readonly Func<ModbusTarget, ushort, Task> _writeRegister;
        private readonly Func<ModbusTarget> _configuredTarget;
        private readonly Action<Action> _postToDispatcher;
        private readonly Func<CancellationToken, Task> _waitForPoll;
        private long _connectionGeneration;
        private ModbusTarget? _connectedTarget;
        private bool _connecting;
        private int _polling;
        public static ModbusControl GetInstance() { lock (_locker) { return _instance ??= new ModbusControl(); } }

        public static ModbusConfig Config => ModbusSetting.Instance.ModbusConfig;

        public ModbusControl() : this(ReadRegistersAsync,
            update => Application.Current.Dispatcher.BeginInvoke(update), cancellationToken => Task.Delay(1000, cancellationToken),
            WriteRegisterAsync, () => ModbusTarget.Capture(Config))
        {
            _ = Task.Run(CheckUpdate);
        }

        internal ModbusControl(Func<ModbusTarget, int, Task<ushort[]>> readRegisters, Action<Action> postToDispatcher,
            Func<CancellationToken, Task> waitForPoll, Func<ModbusTarget, ushort, Task> writeRegister, Func<ModbusTarget> configuredTarget)
        {
            _readRegisters = readRegisters;
            _postToDispatcher = postToDispatcher;
            _waitForPoll = waitForPoll;
            _writeRegister = writeRegister;
            _configuredTarget = configuredTarget;
        }

        public event EventHandler StatusChanged;

        public ushort CurrentValue { get => _CurrentValue; set { if (value == _CurrentValue) return; _CurrentValue = value; OnPropertyChanged(); StatusChanged?.Invoke(this, new EventArgs()); } }
        private ushort _CurrentValue;

        public static bool TestConnect(ModbusConfig Config) => Config != null && TestConnectAsync(ModbusTarget.Capture(Config)).GetAwaiter().GetResult();

        internal static async Task<bool> TestConnectAsync(ModbusTarget target, Func<ModbusTarget, int, Task<ushort[]>>? readRegisters = null)
        {
            try
            {
                ushort[] registers = await (readRegisters ?? ReadRegistersAsync)(target, 1000).ConfigureAwait(false);
                return registers.Length > 0;
            }
            catch (Exception ex)
            {
                log.Error($"测试 Modbus 连接失败 {target.Host}:{target.Port} 寄存器 {target.RegisterAddress}", ex);
                return false;
            }
        }

        public Task<bool> Connect() => ConnectToAsync(_configuredTarget());

        internal async Task<bool> ConnectToAsync(ModbusTarget target)
        {
            long generation;
            lock (_connectionGate)
            {
                generation = ++_connectionGeneration;
                _connecting = true;
            }

            try
            {
                ushort value = await ReadHoldingValueAsync(target, 1000);
                lock (_connectionGate)
                {
                    if (generation != _connectionGeneration)
                        return false;

                    // Queue the initial value before the poller can read from this connection.
                    _connectedTarget = target;
                    _connecting = false;
                    IsConnect = true;
                    PostCurrentValue(generation, value);
                    return generation == _connectionGeneration && IsConnect;
                }
            }
            catch (Exception ex)
            {
                ReportReadFailure(generation, ex);
                return false;
            }
        }

        public event EventHandler MySqlConnectChanged;

        public bool IsConnect { get => _IsConnect; private set { _IsConnect = value; OnPropertyChanged(); } }
        private volatile bool _IsConnect;

        private volatile bool IsRun;

        public void CheckUpdate() => _ = RunPollingAsync(CancellationToken.None);

        internal async Task RunPollingAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _polling, 1, 0) != 0)
                return;

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    long generation;
                    ModbusTarget? target;
                    lock (_connectionGate)
                    {
                        generation = _connectionGeneration;
                        target = IsConnect && !_connecting && !IsRun ? _connectedTarget : null;
                    }

                    if (target is ModbusTarget activeTarget)
                    {
                        try
                        {
                            ushort value = await ReadHoldingValueAsync(activeTarget, 3000);
                            lock (_connectionGate)
                            {
                                if (generation == _connectionGeneration && IsConnect)
                                    PostCurrentValue(generation, value);
                            }
                        }
                        catch (Exception ex)
                        {
                            ReportReadFailure(generation, ex);
                        }
                    }

                    // A failed read pauses I/O until an operator connects again.
                    await _waitForPoll(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            finally
            {
                Volatile.Write(ref _polling, 0);
            }
        }

        private void PostCurrentValue(long generation, ushort value)
        {
            _postToDispatcher(() =>
            {
                lock (_connectionGate)
                {
                    if (generation == _connectionGeneration && IsConnect)
                        CurrentValue = value;
                }
            });
        }

        private void ReportReadFailure(long generation, Exception error)
        {
            lock (_connectionGate)
            {
                if (generation != _connectionGeneration)
                    return;

                _connecting = false;
                IsConnect = false;
            }
            log.Error("读取 Modbus 寄存器失败", error);
        }

        private async Task<ushort> ReadHoldingValueAsync(ModbusTarget target, int ioTimeoutMilliseconds)
        {
            ushort[] registers = await _readRegisters(target, ioTimeoutMilliseconds);
            if (registers.Length == 0)
                throw new IOException("Modbus 未返回寄存器值。");

            return registers[0];
        }

        private static async Task<ushort[]> ReadRegistersAsync(ModbusTarget target, int ioTimeoutMilliseconds)
        {
            using var client = await OpenClientAsync(target, ioTimeoutMilliseconds).ConfigureAwait(false);
            var master = new ModbusFactory().CreateMaster(client);
            ushort[] registers = await Task.Run(() => master.ReadHoldingRegisters(1, target.RegisterAddress, 1)).ConfigureAwait(false);
            if (registers.Length > 0)
                log.Debug($"{target.Host}:{target.Port} registerAddress{target.RegisterAddress}: currentValue:{registers[0]}");
            return registers;
        }

        private static async Task WriteRegisterAsync(ModbusTarget target, ushort value)
        {
            using var client = await OpenClientAsync(target, 1000).ConfigureAwait(false);
            var master = new ModbusFactory().CreateMaster(client);
            await Task.Run(() => master.WriteSingleRegister(1, target.RegisterAddress, value)).ConfigureAwait(false);
        }

        private static async Task<TcpClient> OpenClientAsync(ModbusTarget target, int ioTimeoutMilliseconds)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(target.Host, target.Port, timeout.Token).ConfigureAwait(false);
                client.ReceiveTimeout = ioTimeoutMilliseconds;
                client.SendTimeout = ioTimeoutMilliseconds;
                return client;
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
            {
                client.Dispose();
                throw new TimeoutException("Failed to connect within the timeout period.", ex);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        internal ModbusStation CaptureStation()
        {
            lock (_connectionGate)
                return new(this, _connectedTarget ?? _configuredTarget());
        }

        public Task<bool> SetRegisterValue(ushort value) => WriteStationRegisterAsync(value, target: null);

        internal async Task<bool> WriteStationRegisterAsync(ushort value, ModbusTarget? target)
        {
            try
            {
                ModbusTarget writeTarget;
                lock (_connectionGate)
                {
                    IsRun = true;
                    writeTarget = target ?? _connectedTarget ?? _configuredTarget();
                }
                await _writeRegister(writeTarget, value);
                Console.WriteLine($"Register value set to: {value}");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error: {ex.Message}");
                return false;
            }
            finally
            {
                IsRun = false;
            }
        }

    }
}
