using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Copilot
{
    public sealed partial class CopilotToolExecutor
    {
        private async Task PublishToolQueueProgressAsync(
            CopilotToolInvocation invocation,
            DateTimeOffset startedAt,
            TimeSpan timeout,
            Stopwatch queueStopwatch,
            Stopwatch totalStopwatch,
            Action<CopilotAgentEvent> onEvent,
            CancellationToken cancellationToken)
        {
            try
            {
                using var timer = new PeriodicTimer(DefaultProgressInterval);
                while (await timer.WaitForNextTickAsync(cancellationToken))
                {
                    var queueDurationMs = Math.Max(0, queueStopwatch.ElapsedMilliseconds);
                    var execution = CreateExecutionInfo(
                        invocation,
                        CopilotToolExecutionState.Pending,
                        startedAt,
                        completedAt: null,
                        Math.Max(0, totalStopwatch.ElapsedMilliseconds),
                        timeout,
                        queueDurationMs: queueDurationMs);
                    onEvent(CopilotAgentEvent.ToolProgress(
                        execution,
                        $"{invocation.Tool.Name} is waiting for an execution slot · {FormatElapsed(queueDurationMs)} queued."));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Log.Warn($"Copilot tool queue progress reporting stopped unexpectedly. Tool={invocation.Tool.Name} CallId={invocation.CallId}", ex);
            }
        }

        private async Task PublishToolProgressAsync(
            CopilotToolInvocation invocation,
            Stopwatch stopwatch,
            CopilotToolProgressContext progressContext,
            Func<CopilotToolProgressUpdate?, bool> publishProgress,
            CancellationToken cancellationToken)
        {
            try
            {
                var hasPublishedStructuredProgress = false;
                var lastStructuredProgressAt = TimeSpan.Zero;
                var lastPublishedProgressVersion = 0L;
                while (true)
                {
                    var waitResult = await progressContext.WaitForUpdateAsync(
                        DefaultProgressInterval,
                        cancellationToken);
                    if (waitResult == CopilotToolProgressWaitResult.Completed)
                        return;

                    CopilotToolProgressUpdate? reportedProgress;
                    if (waitResult == CopilotToolProgressWaitResult.Updated)
                    {
                        if (hasPublishedStructuredProgress)
                        {
                            var remainingDelay = MinimumStructuredProgressInterval
                                - (stopwatch.Elapsed - lastStructuredProgressAt);
                            if (remainingDelay > TimeSpan.Zero)
                                await Task.Delay(remainingDelay, cancellationToken);
                        }

                        progressContext.DrainUpdateNotifications();
                        var progressSnapshot = progressContext.GetLatestSnapshot();
                        reportedProgress = progressSnapshot.Update;
                        if (reportedProgress == null
                            || progressSnapshot.Version <= lastPublishedProgressVersion)
                            continue;
                        lastStructuredProgressAt = stopwatch.Elapsed;
                        hasPublishedStructuredProgress = true;
                        lastPublishedProgressVersion = progressSnapshot.Version;
                    }
                    else
                    {
                        var progressSnapshot = progressContext.GetLatestSnapshot();
                        reportedProgress = progressSnapshot.Update;
                        lastPublishedProgressVersion = Math.Max(
                            lastPublishedProgressVersion,
                            progressSnapshot.Version);
                    }

                    if (!publishProgress(reportedProgress))
                        return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Log.Warn($"Copilot tool progress reporting stopped unexpectedly. Tool={invocation.Tool.Name} CallId={invocation.CallId}", ex);
            }
        }

        private static string FormatReportedProgress(CopilotToolProgressUpdate? progress)
        {
            if (progress == null)
                return string.Empty;

            var count = progress.Completed.HasValue && progress.Total.HasValue
                ? $"{progress.Completed.Value}/{progress.Total.Value}"
                : progress.Completed?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(count) && !string.IsNullOrWhiteSpace(progress.Unit))
                count += " " + progress.Unit;
            if (string.IsNullOrWhiteSpace(progress.Message))
                return count;
            return string.IsNullOrWhiteSpace(count)
                ? progress.Message
                : $"{count} · {progress.Message}";
        }
    }
}
