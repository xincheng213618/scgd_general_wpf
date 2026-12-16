using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using FlowEngineLib.Base;

namespace FlowEngineLib;

/// <summary>Acceptance is available immediately after dispatch, even when completion takes longer.</summary>
public sealed record FlowEngineRun(bool Started, Task<FlowEngineEventArgs> Completion);

public partial class FlowEngineControl
{
	private CancellationTokenSource activeCancellation;
	private CVStartCFC activeAction;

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
		FlowEngineRun Rejected(string message, StatusTypeEnum status = StatusTypeEnum.Failed) =>
			new(false, Task.FromResult(new FlowEngineEventArgs(startNodeName, serialNumber, status, 0, message)));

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
			action = TryStartRun(startNodeName, serialNumber, execution, initializeRuntimeResources);
			if (action == null)
				return Rejected("Flow start was rejected.");

			lock (stateLock)
				activeAction = action;
			return new FlowEngineRun(true, WaitForCompletionAsync(action, execution, executionTimeout));
		}
		catch (OperationCanceledException) when (execution.IsCancellationRequested)
		{
			return Rejected("Flow execution was canceled before it started.", StatusTypeEnum.Canceled);
		}
		finally
		{
			if (action == null)
				ReleaseExecution(execution);
		}
	}

	/// <summary>Stops only the run captured here. A previously committed result always wins.</summary>
	public FlowEngineEventArgs Stop()
	{
		CancellationTokenSource execution;
		CVStartCFC action;
		lock (stateLock)
		{
			execution = activeCancellation;
			action = activeAction;
		}

		try
		{
			return action == null ? null : StopRun(action, timedOut: false);
		}
		finally
		{
			// Interrupt readiness or a wait for a deferred notification, never a later run.
			try { execution?.Cancel(); }
			catch (ObjectDisposedException) { }
		}
	}

	private async Task<FlowEngineEventArgs> WaitForCompletionAsync(CVStartCFC action,
		CancellationTokenSource execution, TimeSpan? executionTimeout)
	{
		try
		{
			return await action.TrackedCompletion.Task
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

	private static FlowEngineEventArgs StopRun(CVStartCFC action, bool timedOut)
	{
		if (action.TerminalResult is { } committed)
			return committed;
		action.GetStartNode().TryStopRun(action, timedOut);
		return action.TerminalResult;
	}

	private void ReleaseExecution(CancellationTokenSource execution)
	{
		lock (stateLock)
		{
			activeAction = null;
			activeCancellation = null;
		}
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
