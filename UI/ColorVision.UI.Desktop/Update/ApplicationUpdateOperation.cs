using log4net;
using System.Diagnostics;
using System.Windows;

namespace ColorVision.Update;

/// <summary>Application-specific checks run on the WPF dispatcher before any external installer is started.</summary>
public interface IUpdateShutdownHost
{
    void PrepareForUpdate(bool restoringSnapshot);
    void ValidateUpdateShutdown();
    void CancelUpdateShutdown();
}

/// <summary>
/// One in-process exit decision shared by the installer, batch updaters and restores.
/// Failed preparation is reversible. Once a process has started it owns the stage until exit.
/// </summary>
public sealed class ApplicationUpdateOperation : IDisposable
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ApplicationUpdateOperation));
    private static readonly Gate Shared = new();
    private readonly Gate _gate;
    private readonly IUpdateShutdownHost? _host;
    private readonly Action _checkPeers;
    private readonly bool _onExit;
    private int _startRequested;
    private bool _prepared;
    private int _disposed;

    public static bool IsCommitted => Shared.Committed;
    public static bool IsPreparing => Shared.Preparing;

    private ApplicationUpdateOperation(Gate gate, IUpdateShutdownHost? host, Action checkPeers, bool onExit)
    {
        _gate = gate;
        _host = host;
        _checkPeers = checkPeers;
        _onExit = onExit;
    }

    public static ApplicationUpdateOperation Begin(bool onExit = false, bool restoringSnapshot = false)
    {
        if (ExitUpdateHandoff.IsUpdateActive(AppDomain.CurrentDomain.BaseDirectory))
            throw new InvalidOperationException("已有更新正在执行，请稍后重试。");
        return Shared.Begin(Application.Current as IUpdateShutdownHost,
            ApplicationUpdateProcessCoordinator.EnsureNoOtherApplicationProcesses, onExit, restoringSnapshot);
    }

    internal sealed class Gate
    {
        private ApplicationUpdateOperation? _owner;
        private volatile bool _committed;
        internal bool Committed => _committed;
        internal bool Preparing => Volatile.Read(ref _owner) != null && !Committed;

        internal ApplicationUpdateOperation Begin(IUpdateShutdownHost? host, Action checkPeers, bool onExit = false, bool restoringSnapshot = false)
        {
            var operation = new ApplicationUpdateOperation(this, onExit ? null : host, checkPeers, onExit);
            if (Interlocked.CompareExchange(ref _owner, operation, null) != null)
                throw new InvalidOperationException("已有更新正在准备或已启动，请勿重复执行。");
            try
            {
                checkPeers();
                if (operation._host != null)
                {
                    operation._prepared = true;
                    operation._host.PrepareForUpdate(restoringSnapshot);
                }
                return operation;
            }
            catch
            {
                operation.Dispose();
                throw;
            }
        }

        internal bool Owns(ApplicationUpdateOperation operation) => ReferenceEquals(Volatile.Read(ref _owner), operation);
        internal void Commit() => _committed = true;
        internal void Release(ApplicationUpdateOperation operation) => Interlocked.CompareExchange(ref _owner, null, operation);
    }

    public void Start(ProcessStartInfo startInfo, ExitUpdateHandoffState? handoff = null, Action? afterLaunch = null)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        Process? process = null;
        StartCore(() =>
        {
            process = handoff != null ? ExitUpdateHandoff.Start(handoff, startInfo)
                : Process.Start(startInfo) ?? throw new InvalidOperationException("未能启动安装程序。");
        }, afterLaunch, ApplicationUpdateShutdown.Request);
        try { process?.Dispose(); }
        catch (Exception ex) { log.Warn("Unable to release the installer process handle.", ex); }
    }

    internal void StartCore(Action launch, Action? afterLaunch, Action shutdown)
    {
        if (!_gate.Owns(this) || Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _startRequested, 1) != 0)
            throw new InvalidOperationException("更新操作已经结束或已启动。");

        // A new peer or flow may have started while packages were staged.
        _host?.ValidateUpdateShutdown();
        _checkPeers();
        launch();
        _gate.Commit();
        try { afterLaunch?.Invoke(); }
        catch (Exception ex) { log.Warn("Post-launch cleanup failed. Keeping the update handoff active.", ex); }
        if (_onExit) return;
        try { shutdown(); }
        catch (Exception ex) { log.Error("Updater started but WPF shutdown failed. Keeping the update handoff active.", ex); }
    }

    public void Dispose()
    {
        if (_gate.Committed || !_gate.Owns(this) || Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (_prepared)
                _host!.CancelUpdateShutdown();
        }
        catch (Exception ex) { log.Warn("Unable to release update preparation.", ex); }
        finally { _gate.Release(this); }
    }
}
