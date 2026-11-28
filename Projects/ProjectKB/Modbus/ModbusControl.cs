#pragma warning disable CS0067,CS4014
using ColorVision.Common.MVVM;
using log4net;
using NModbus;
using System.IO;
using System.Net.Sockets;
using System.Windows;

namespace ProjectKB.Modbus
{

    public class ModbusControl : ViewModelBase
    {
        private static ILog log = LogManager.GetLogger(typeof(ModbusControl));
        private static ModbusControl _instance;
        private static readonly object _locker = new();
        private readonly object _connectionGate = new();
        private readonly Func<int, Task<ushort[]>> _readRegisters;
        private readonly Action<Action> _postToDispatcher;
        private readonly Func<CancellationToken, Task> _waitForPoll;
        private long _connectionGeneration;
        private bool _connecting;
        private int _polling;
        public static ModbusControl GetInstance() { lock (_locker) { return _instance ??= new ModbusControl(); } }

        public static ModbusConfig Config => ModbusSetting.Instance.ModbusConfig;

        static ushort registerAddress => Config.RegisterAddress; // 需要监控的寄存器地址


        public ModbusControl() : this(ReadRegistersAsync,
            update => Application.Current.Dispatcher.BeginInvoke(update), cancellationToken => Task.Delay(1000, cancellationToken))
        {
            _ = Task.Run(CheckUpdate);
        }

        internal ModbusControl(Func<int, Task<ushort[]>> readRegisters, Action<Action> postToDispatcher,
            Func<CancellationToken, Task> waitForPoll)
        {
            _readRegisters = readRegisters;
            _postToDispatcher = postToDispatcher;
            _waitForPoll = waitForPoll;
        }

        public event EventHandler StatusChanged;

        public ushort CurrentValue { get => _CurrentValue; set { if (value == _CurrentValue) return; _CurrentValue = value; OnPropertyChanged(); StatusChanged?.Invoke(this, new EventArgs()); } }
        private ushort _CurrentValue;

        public static bool TestConnect(ModbusConfig Config)
        {
            try
            {
                log.Debug($"TestConnet: ModbusConfig:{Config}");

                using (var client = new TcpClient(Config.Host, Config.Port))
                {
                    log.Debug($"TestConnet: TcpConnect");

                    var factory = new ModbusFactory();
                    var master = factory.CreateMaster(client);

                    // 读取从站1的寄存器地址100的值
                    ushort[] registers = master.ReadHoldingRegisters(1, registerAddress, 1);
                    ushort currentValue = registers[0];
                    log.Debug($"TestConnet: currentValue:{currentValue}");
                    return true;
                }

            }
            catch (Exception ex)
            {
                log.Error($"TestConnet: Error: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> Connect()
        {
            long generation;
            lock (_connectionGate)
            {
                generation = ++_connectionGeneration;
                _connecting = true;
            }

            try
            {
                ushort value = await ReadHoldingValueAsync(1000);
                lock (_connectionGate)
                {
                    if (generation != _connectionGeneration)
                        return false;

                    // Queue the initial value before the poller can read from this connection.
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
                    long? generation;
                    lock (_connectionGate)
                        generation = IsConnect && !_connecting && !IsRun ? _connectionGeneration : null;

                    if (generation is long activeGeneration)
                    {
                        try
                        {
                            ushort value = await ReadHoldingValueAsync(3000);
                            lock (_connectionGate)
                            {
                                if (activeGeneration == _connectionGeneration && IsConnect)
                                    PostCurrentValue(activeGeneration, value);
                            }
                        }
                        catch (Exception ex)
                        {
                            ReportReadFailure(activeGeneration, ex);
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

        private async Task<ushort> ReadHoldingValueAsync(int ioTimeoutMilliseconds)
        {
            ushort[] registers = await _readRegisters(ioTimeoutMilliseconds);
            if (registers.Length == 0)
                throw new IOException("Modbus 未返回寄存器值。");

            return registers[0];
        }

        private static async Task<ushort[]> ReadRegistersAsync(int ioTimeoutMilliseconds)
        {
            ModbusConfig config = Config;
            string host = config.Host;
            int port = config.Port;
            ushort address = config.RegisterAddress;
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await client.ConnectAsync(host, port, timeout.Token);
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
            {
                throw new TimeoutException("Failed to connect within the timeout period.", ex);
            }

            client.ReceiveTimeout = ioTimeoutMilliseconds;
            client.SendTimeout = ioTimeoutMilliseconds;
            var master = new ModbusFactory().CreateMaster(client);
            ushort[] registers = await Task.Run(() => master.ReadHoldingRegisters(1, address, 1));
            if (registers.Length > 0)
                log.Debug($"{DateTime.Now} registerAddress{address}: currentValue:{registers[0]}");
            return registers;
        }

        public async Task<bool> SetRegisterValue(ushort value)
        {
            try
            {
                IsRun = true;
                using (var client = new TcpClient())
                {
                    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                    {
                        var connectTask = client.ConnectAsync(Config.Host, Config.Port);

                        if (await Task.WhenAny(connectTask, Task.Delay(Timeout.Infinite, cts.Token)) != connectTask)
                        {
                            throw new TimeoutException("Failed to connect within the timeout period.");
                        }

                        // Set a 3-second timeout for send and receive operations
                        client.ReceiveTimeout = 1000;
                        client.SendTimeout = 1000;

                        var factory = new ModbusFactory();
                        var master = factory.CreateMaster(client);

                        await Task.Run(() => master.WriteSingleRegister(1, registerAddress, value));
                        Console.WriteLine($"Register value set to: {value}");
                    }
                }
                IsRun = false;
                return true;
            }
            catch (Exception ex)
            {
                IsRun = false;
                Console.WriteLine($"Error: {ex.Message}");
                return false;
            }
        }

    }
}
