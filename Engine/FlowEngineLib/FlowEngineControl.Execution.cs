using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using FlowEngineLib.Base;

namespace FlowEngineLib;

public partial class FlowEngineControl
{
	private CancellationTokenSource activeCancellation;

	public event PropertyChangedEventHandler PropertyChanged;

	public static void ValidateExecutionTimeout(TimeSpan? executionTimeout)
	{
		if (executionTimeout is { } timeout && timeout != Timeout.InfiniteTimeSpan
			&& (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1)))
			throw new ArgumentOutOfRangeException(nameof(executionTimeout));
	}

	/// <summary>Reserves this engine from readiness through completion of the exact dispatched run.</summary>
	public async Task<FlowEngineRun> StartAsync(string startNodeName, string serialNumber,
		TimeSpan? executionTimeout = null, CancellationToken cancellationToken = default,
		Action<FlowRuntimeResources> initializeRuntimeResources = null,
		Func<List<MQTTServiceInfo>> serviceTokensProvider = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
		ValidateExecutionTimeout(executionTimeout);

		serialNumber = ColorVision.Common.Utilities.Tool.SanitizeFileName(serialNumber);
		FlowEngineRun Rejected(string message, FlowStatus status = FlowStatus.Failed) =>
			new(false, Task.FromResult(new FlowRunResult(startNodeName, serialNumber, status, 0, message)));

		CancellationTokenSource execution;
		lock (stateLock)
		{
			ThrowIfDisposedLocked();
			if (activeCancellation != null || IsGraphBusyLocked)
				return Rejected("A flow execution is already active.");
			activeCancellation = execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		}

		CVStartCFC action = null;
		try
		{
			NotifyRunningChanged();
			CancellationToken token = execution.Token;
			token.ThrowIfCancellationRequested();
			if (ExecutionBlockReason is { } reason)
				return Rejected(reason);

			bool ready = await EnsureStartNodeReadyAsync(startNodeName, TimeSpan.FromSeconds(5), token);
			token.ThrowIfCancellationRequested();
			if (!ready)
				return Rejected("The selected start node did not become ready.");

			if (serviceTokensProvider != null && FindRemoteServiceNode(startNodeName) != null
				&& serviceTokensProvider() is { } services)
				FlowServiceManager.Instance.AddMQTTService(services);

			token.ThrowIfCancellationRequested();
			action = TryStartRun(startNodeName, serialNumber, token, initializeRuntimeResources);
			if (action == null)
				return Rejected("Flow start was rejected.");

			return new FlowEngineRun(true, WaitForCompletionAsync(action, execution, executionTimeout));
		}
		catch (OperationCanceledException) when (execution.IsCancellationRequested)
		{
			return Rejected("Flow execution was canceled before it started.", FlowStatus.Canceled);
		}
		finally
		{
			if (action == null)
				ReleaseExecution(execution);
		}
	}

	/// <summary>Request cancellation of this run only. Its completion task owns the outcome.</summary>
	public void Stop()
	{
		CancellationTokenSource execution;
		lock (stateLock)
			execution = activeCancellation;

		try { execution?.Cancel(); }
		catch (ObjectDisposedException) { } // Completion may have released the captured run.
	}

	private async Task<FlowRunResult> WaitForCompletionAsync(CVStartCFC action,
		CancellationTokenSource execution, TimeSpan? executionTimeout)
	{
		try
		{
			return await action.Completion
				.WaitAsync(executionTimeout ?? Timeout.InfiniteTimeSpan, execution.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (execution.IsCancellationRequested)
		{
			return StopRun(action, timedOut: false);
		}
		catch (TimeoutException)
		{
			return StopRun(action, timedOut: true);
		}
		finally
		{
			ReleaseExecution(execution);
		}
	}

	private static FlowRunResult StopRun(CVStartCFC action, bool timedOut)
	{
		if (action.TerminalResult is { } committed)
			return committed;
		action.StartNode.TryStopRun(action, timedOut);
		return action.TerminalResult ?? throw new InvalidOperationException("The active flow stopped without an outcome.");
	}

	private void ReleaseExecution(CancellationTokenSource execution)
	{
		lock (stateLock)
			activeCancellation = null;
		execution.Dispose();
		NotifyRunningChanged();
	}

	private void NotifyRunningChanged()
	{
		foreach (PropertyChangedEventHandler handler in PropertyChanged?.GetInvocationList() ?? Array.Empty<Delegate>())
		{
			try { handler(this, new PropertyChangedEventArgs(nameof(IsRunning))); }
			catch (Exception ex) { logger.Error("Flow state subscriber failed.", ex); }
		}
	}
}
