using System;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Engine.FlowProcessing;

/// <summary>
/// Owns the mutable start/cancel/finish state for one UI execution session.
/// Keeping this state here prevents refresh and event handlers from each
/// implementing subtly different lifecycle checks.
/// </summary>
internal sealed class FlowRunLifecycleGate
{
    private readonly object _sync = new();
    private string? _serialNumber;
    private CancellationTokenSource? _cancellation;
    private TaskCompletionSource? _stopping;

    public bool IsActive
    {
        get
        {
            lock (_sync)
                return _serialNumber != null;
        }
    }

    public bool IsStopRequested
    {
        get
        {
            lock (_sync)
                return _stopping != null;
        }
    }

    public bool TryBegin(
        string serialNumber,
        CancellationTokenSource cancellation,
        bool engineIsRunning)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
        ArgumentNullException.ThrowIfNull(cancellation);

        lock (_sync)
        {
            if (_serialNumber != null || engineIsRunning)
                return false;

            _serialNumber = serialNumber;
            _cancellation = cancellation;
            return true;
        }
    }

    public bool IsActiveRun(string? serialNumber)
    {
        lock (_sync)
        {
            return !string.IsNullOrWhiteSpace(serialNumber)
                && string.Equals(
                    serialNumber,
                    _serialNumber,
                    StringComparison.Ordinal);
        }
    }

    public bool CanContinue(string serialNumber)
    {
        lock (_sync)
        {
            return string.Equals(
                    serialNumber,
                    _serialNumber,
                    StringComparison.Ordinal)
                && _stopping == null
                && _cancellation?.IsCancellationRequested != true;
        }
    }

    public Task? RequestCancellation()
    {
        CancellationTokenSource? cancellation;
        Task settlement;
        lock (_sync)
        {
            if (_serialNumber == null)
                return null;
            if (_stopping != null)
                return _stopping.Task;

            _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
            settlement = _stopping.Task;
            cancellation = _cancellation;
        }
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { } // The captured session already exited.
        return settlement;
    }

    public void DetachCancellationSource(
        string serialNumber,
        CancellationTokenSource cancellation)
    {
        lock (_sync)
        {
            if (string.Equals(
                    serialNumber,
                    _serialNumber,
                    StringComparison.Ordinal)
                && ReferenceEquals(_cancellation, cancellation))
            {
                _cancellation = null;
            }
        }
    }

    public void Complete(string serialNumber)
    {
        lock (_sync)
        {
            if (!string.Equals(
                    serialNumber,
                    _serialNumber,
                    StringComparison.Ordinal))
            {
                return;
            }

            _serialNumber = null;
            _cancellation = null;
            _stopping?.TrySetResult();
            _stopping = null;
        }
    }
}
