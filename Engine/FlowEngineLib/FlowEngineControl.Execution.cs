using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using FlowEngineLib.Base;
using FlowEngineLib.Start;

namespace FlowEngineLib;

public partial class FlowEngineControl
{
	private sealed record Execution(BaseStartNode Start, string SerialNumber, CancellationTokenSource Cancellation)
	{
		public TaskCompletionSource<FlowRunResult> Stopping;
	}
	private Execution activeExecution;

	/// <summary>Host reservation outside graph execution. Only read thread-safe state here, under the engine lock.</summary>
	public Func<bool> CanStartFromCommand { get; set; }

	/// <summary>Read the host's current service snapshot only for a reachable remote node.</summary>
	public Func<List<MQTTServiceInfo>> ServiceTokensProvider { get; set; }
	internal FlowServiceManager RuntimeServices { get; } = new();

	public bool IsStopping
	{
		get { lock (stateLock) return activeExecution?.Stopping != null; }
	}

	public event PropertyChangedEventHandler PropertyChanged;

	public static void ValidateExecutionTimeout(TimeSpan? executionTimeout)
	{
		if (executionTimeout is { } timeout && timeout != Timeout.InfiniteTimeSpan
			&& (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1)))
			throw new ArgumentOutOfRangeException(nameof(executionTimeout));
	}

	/// <summary>Reserves this engine from readiness through completion of the exact dispatched run.</summary>
	public Task<FlowEngineRun> StartAsync(string startNodeName, string serialNumber,
		TimeSpan? executionTimeout = null, CancellationToken cancellationToken = default,
		Action<FlowRuntimeResources> initializeRuntimeResources = null) =>
		StartCoreAsync(startNodeName, serialNumber, executionTimeout, cancellationToken, initializeRuntimeResources);

	internal async Task StartFromCommandAsync(BaseStartNode source, string serialNumber)
	{
		try
		{
			FlowEngineRun run = await StartCoreAsync(source.NodeName, serialNumber, null, default, null, source).ConfigureAwait(false);
			FlowRunResult result = await run.Completion.ConfigureAwait(false);
			if (!run.Started)
				logger.Warn($"Flow command rejected for {source.NodeName}: {result.Message}");
		}
		catch (Exception ex)
		{
			logger.Error($"Flow command failed for {source.NodeName}.", ex);
		}
	}

	private async Task<FlowEngineRun> StartCoreAsync(string startNodeName, string serialNumber, TimeSpan? executionTimeout,
		CancellationToken cancellationToken, Action<FlowRuntimeResources> initializeRuntimeResources,
		BaseStartNode commandSource = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
		ValidateExecutionTimeout(executionTimeout);

		serialNumber = ColorVision.Common.Utilities.Tool.SanitizeFileName(serialNumber);
		FlowRunResult rejection = null;
		FlowEngineRun Rejected(string message, FlowStatus status = FlowStatus.Failed)
		{
			rejection = new FlowRunResult(startNodeName, serialNumber, status, 0, message);
			return new(false, Task.FromResult(rejection));
		}

		Execution execution;
		lock (stateLock)
		{
			ThrowIfDisposedLocked();
			if (activeExecution != null || IsGraphBusyLocked)
				return Rejected("A flow execution is already active.");
			BaseStartNode start = null;
			if (startNodeName != null)
				startNodeNames.TryGetValue(startNodeName, out start);
			if (commandSource != null && !ReferenceEquals(start, commandSource))
				return Rejected("The selected start node is unavailable.");
			if (commandSource != null && CanStartFromCommand?.Invoke() == false)
				return Rejected("The host is processing a flow.");
			activeExecution = execution = new(start, serialNumber, CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
		}

		CVStartCFC action = null;
		try
		{
			NotifyStateChanged(nameof(IsRunning));
			CancellationToken token = execution.Cancellation.Token;
			token.ThrowIfCancellationRequested();
			if (ExecutionBlockReason is { } reason)
				return Rejected(reason);

			bool ready = execution.Start != null && await EnsureStartNodeReadyAsync(startNodeName, TimeSpan.FromSeconds(5), token);
			token.ThrowIfCancellationRequested();
			if (!ready)
				return Rejected("The selected start node did not become ready.");

			if (ServiceTokensProvider is { } provider && FindRemoteServiceNode(startNodeName) != null
				&& provider() is { } services)
				RuntimeServices.Replace(services);

			token.ThrowIfCancellationRequested();
			action = TryStartRun(startNodeName, execution, initializeRuntimeResources);
			if (action == null)
				return Rejected("Flow start was rejected.");

			return new FlowEngineRun(true, WaitForCompletionAsync(action, execution, executionTimeout));
		}
		catch (OperationCanceledException) when (execution.Cancellation.IsCancellationRequested)
		{
			return Rejected("Flow execution was canceled before it started.", FlowStatus.Canceled);
		}
		finally
		{
			if (action == null)
				ReleaseExecution(execution, rejection);
		}
	}

	/// <summary>Request cancellation of this run only. Its completion task owns the outcome.</summary>
	public void Stop() => _ = StopAsync();

	/// <summary>Wait for the captured run to release the graph. Returns its actual result, or null if none.</summary>
	public Task<FlowRunResult> StopAsync() => GetStopRequest(null, null)?.Invoke() ?? Task.FromResult<FlowRunResult>(null);

	/// <summary>Bind a delayed UI action to the run displayed now, even if its serial number is reused.</summary>
	public Action CaptureStop()
	{
		var stop = GetStopRequest(null, null);
		return stop == null ? null : () => _ = stop();
	}

	internal void StopFromCommand(BaseStartNode source, string serialNumber) =>
		_ = GetStopRequest(source, serialNumber)?.Invoke();

	private Func<Task<FlowRunResult>> GetStopRequest(BaseStartNode source, string serialNumber)
	{
		lock (stateLock)
		{
			if (source != null && !attachedStartNodes.Contains(source))
				return null;
			if (activeExecution is { } execution)
			{
				if (source != null && (!ReferenceEquals(execution.Start, source)
					|| execution.SerialNumber != ColorVision.Common.Utilities.Tool.SanitizeFileName(serialNumber)))
					return null;
				return () => RequestStop(execution);
			}

			// A graph can be attached with a run already in progress.
			var existing = source == null ? attachedStartNodes.Find(node => node.Running)?.ActiveAction : source.GetCFC(serialNumber);
			if (existing == null) return null;
			return () =>
			{
				existing.StartNode.TryStopRun(existing);
				return existing.Completion;
			};
		}
	}

	private Task<FlowRunResult> RequestStop(Execution execution)
	{
		lock (stateLock)
		{
			if (!ReferenceEquals(activeExecution, execution)) return Task.FromResult<FlowRunResult>(null);
			if (execution.Stopping != null) return execution.Stopping.Task;
			execution.Stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
		}
		NotifyStateChanged(nameof(IsStopping));
		try { execution.Cancellation.Cancel(); }
		catch (ObjectDisposedException) { } // Completion may have released the captured run.
		return execution.Stopping.Task;
	}

	private async Task<FlowRunResult> WaitForCompletionAsync(CVStartCFC action,
		Execution execution, TimeSpan? executionTimeout)
	{
		try
		{
			return await action.Completion
				.WaitAsync(executionTimeout ?? Timeout.InfiniteTimeSpan, execution.Cancellation.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (execution.Cancellation.IsCancellationRequested)
		{
			return StopRun(action, timedOut: false);
		}
		catch (TimeoutException)
		{
			return StopRun(action, timedOut: true);
		}
		finally
		{
			ReleaseExecution(execution, action.TerminalResult);
		}
	}

	private static FlowRunResult StopRun(CVStartCFC action, bool timedOut)
	{
		// A deferred node notification may be waiting for synchronous downstream UI input.
		// Stop and timeout honor the committed result without waiting for that callback to return.
		if (action.TerminalResult is { } committed)
			return committed;
		action.StartNode.TryStopRun(action, timedOut);
		return action.TerminalResult ?? throw new InvalidOperationException("The active flow stopped without an outcome.");
	}

	private void ReleaseExecution(Execution execution, FlowRunResult result)
	{
		lock (stateLock)
			activeExecution = null;
		execution.Cancellation.Dispose();
		execution.Stopping?.TrySetResult(result);
		if (execution.Stopping != null)
			NotifyStateChanged(nameof(IsStopping));
		NotifyStateChanged(nameof(IsRunning));
	}

	private void NotifyStateChanged(string propertyName)
	{
		foreach (PropertyChangedEventHandler handler in PropertyChanged?.GetInvocationList() ?? Array.Empty<Delegate>())
		{
			try { handler(this, new PropertyChangedEventArgs(propertyName)); }
			catch (Exception ex) { logger.Error("Flow state subscriber failed.", ex); }
		}
	}
}
