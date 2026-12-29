using System;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Engine.Services.Devices.Spectrum.Local;

internal sealed class SpectrumBackendState
{
    private static readonly object OwnershipSync = new();
    internal object Sync => OwnershipSync;
    public event Action? Changed;
    private bool preferLocal;
    private bool serviceMayOwn;
    private int serviceCommands;
    private int localCommands;
    private CancellationTokenSource? localCancellation;
    private TaskCompletionSource? localCompletion;
    public CancellationToken LocalCancellationToken { get { lock (Sync) return localCancellation?.Token ?? CancellationToken.None; } }
    private DeviceStatusType serviceStatus = DeviceStatusType.UnInit;
    private DeviceStatusType localStatus = DeviceStatusType.Closed;
    internal DeviceStatusType LocalStatus { get { lock (Sync) return localStatus; } }
    public bool LocalOwned { get; private set; }
    internal bool IsLocalIdle { get { lock (Sync) return LocalOwned && localStatus == DeviceStatusType.Opened && localCommands == 0; } }
    public bool OpensLocally { get { lock (Sync) return LocalOwned || (preferLocal && !serviceMayOwn && serviceCommands == 0); } }
    internal bool CanAutoConnect
    {
        get
        {
            lock (Sync)
                return OpensLocally && !LocalOwned && localCommands == 0 && serviceStatus is not (DeviceStatusType.Busy or DeviceStatusType.LiveOpened);
        }
    }
    public DeviceStatusType Status { get { lock (Sync) return LocalOwned ? localStatus : OpensLocally ? DeviceStatusType.Closed : serviceStatus; } }

    public SpectrumBackendState(bool preference) => preferLocal = preference;
    public void SetPreference(bool value) { lock (Sync) preferLocal = value; Changed?.Invoke(); }
    public void ObserveService(DeviceStatusType value)
    {
        lock (Sync)
        {
            serviceStatus = value;
            if (value == DeviceStatusType.Closed && serviceCommands == 0) serviceMayOwn = false;
            else if (value is DeviceStatusType.Opening or DeviceStatusType.Opened or DeviceStatusType.Free or DeviceStatusType.Closing or DeviceStatusType.SP_Continuous_Mode) serviceMayOwn = true;
        }
        Changed?.Invoke();
    }

    public void SetLocalStatus(DeviceStatusType value)
    {
        lock (Sync) { localStatus = value; LocalOwned = value != DeviceStatusType.Closed; }
        Changed?.Invoke();
    }

    public void BeginLocalCommand()
    {
        lock (Sync)
        {
            EnsureLocalAvailable();
            if (localCommands != 0) throw new InvalidOperationException("本地光谱仪正在操作，请完成或停止当前采集后再试。");
            localCancellation = new CancellationTokenSource();
            localCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            localCommands++;
        }
    }
    public void EndLocalCommand()
    {
        CancellationTokenSource? cancellation;
        TaskCompletionSource? completion;
        lock (Sync)
        {
            localCommands--;
            cancellation = localCancellation;
            completion = localCompletion;
            localCancellation = null;
            localCompletion = null;
        }
        cancellation?.Dispose();
        completion?.TrySetResult();
    }
    public Task StopLocalCommandAsync()
    {
        lock (Sync)
        {
            Task completion = localCompletion?.Task ?? Task.CompletedTask;
            localCancellation?.Cancel();
            return completion;
        }
    }
    public void BeginServiceCommand(string eventName)
    {
        lock (Sync)
        {
            EnsureServiceAvailable();
            serviceCommands++;
            if (eventName == "Open") serviceMayOwn = true;
        }
    }
    public void EndServiceCommand()
    {
        bool backendChanged;
        lock (Sync)
        {
            bool wasLocal = OpensLocally;
            serviceCommands--;
            backendChanged = wasLocal != OpensLocally;
        }
        if (backendChanged) Changed?.Invoke();
    }
    public void EnsureLocalAvailable()
    {
        lock (Sync)
            if (!LocalOwned && (serviceMayOwn || serviceCommands != 0)) throw new InvalidOperationException("服务正在占用光谱仪，请先关闭服务连接后再使用本地光谱仪。");
    }
    public void EnsureServiceAvailable()
    {
        lock (Sync)
            if (LocalOwned || localCommands != 0) throw new InvalidOperationException("本地光谱仪正在使用，不能发送服务指令。");
    }
}
