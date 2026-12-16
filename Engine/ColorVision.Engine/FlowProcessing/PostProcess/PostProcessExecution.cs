using FlowEngineLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ColorVision.Engine.FlowProcessing.PostProcess
{
    public enum PostProcessFailurePolicy
    {
        Warning,
        Required
    }

    public enum PostProcessExecutionStatus
    {
        Succeeded,
        ReturnedFalse,
        ThrewException,
        Unavailable
    }

    public enum FlowFinalOutcome
    {
        Succeeded,
        SucceededWithWarnings,
        Failed,
        Canceled,
        TimedOut
    }

    public sealed class PostProcessExecutionResult
    {
        internal PostProcessExecutionResult(
            string name,
            string processTypeName,
            PostProcessFailurePolicy failurePolicy,
            PostProcessExecutionStatus status,
            string message,
            DateTime startedTimeUtc,
            DateTime completedTimeUtc,
            Exception? exception = null)
        {
            Name = name;
            ProcessTypeName = processTypeName;
            FailurePolicy = failurePolicy;
            Status = status;
            Message = message;
            StartedTimeUtc = startedTimeUtc;
            CompletedTimeUtc = completedTimeUtc;
            Exception = exception;
        }

        public string Name { get; }

        public string ProcessTypeName { get; }

        public PostProcessFailurePolicy FailurePolicy { get; }

        public PostProcessExecutionStatus Status { get; }

        public bool Succeeded => Status == PostProcessExecutionStatus.Succeeded;

        public string Message { get; }

        public DateTime StartedTimeUtc { get; }

        public DateTime CompletedTimeUtc { get; }

        public Exception? Exception { get; }
    }

    public sealed class FlowRunFinalizedData
    {
        public FlowRunFinalizedData(
            FlowRunResult engineResult,
            FlowFinalOutcome finalOutcome,
            IReadOnlyList<PostProcessExecutionResult> postProcessResults,
            DateTime finalizedTimeUtc)
        {
            EngineResult = engineResult ?? throw new ArgumentNullException(nameof(engineResult));
            FinalOutcome = finalOutcome;
            PostProcessResults = postProcessResults?.ToArray()
                ?? throw new ArgumentNullException(nameof(postProcessResults));
            FinalizedTimeUtc = finalizedTimeUtc;
        }

        public FlowRunResult EngineResult { get; }

        public string FlowName { get; internal init; } = string.Empty;

        public FlowFinalOutcome FinalOutcome { get; }

        /// <summary>Workspace success includes required post-processing. Warnings remain visible.</summary>
        [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public bool Succeeded => FinalOutcome is FlowFinalOutcome.Succeeded or FlowFinalOutcome.SucceededWithWarnings;

        [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public string Message
        {
            get
            {
                string message = EngineResult.Message ?? string.Empty;
                if (FinalOutcome == FlowFinalOutcome.Succeeded || PostProcessResults.Count == 0)
                    return message;

                string failures = string.Join("; ", PostProcessResults.Where(item => !item.Succeeded)
                    .Select(item => string.IsNullOrWhiteSpace(item.Message) ? item.Name : $"{item.Name}: {item.Message}"));
                if (string.IsNullOrWhiteSpace(failures))
                    return message;

                string detail = $"{EngineLocalization.Get("后处理")}: {failures}";
                return string.IsNullOrWhiteSpace(message) ? detail : $"{message} | {detail}";
            }
        }

        public IReadOnlyList<PostProcessExecutionResult> PostProcessResults { get; }

        public DateTime FinalizedTimeUtc { get; }
    }

    internal static class PostProcessExecutionRunner
    {
        public static async Task<IReadOnlyList<PostProcessExecutionResult>> ExecuteAsync(
            IEnumerable<PostProcessMeta> metas,
            PostProcessContext context,
            bool ambiguousLegacyBinding = false)
        {
            ArgumentNullException.ThrowIfNull(metas);
            ArgumentNullException.ThrowIfNull(context);

            var results = new List<PostProcessExecutionResult>();
            foreach (PostProcessMeta meta in metas)
            {
                DateTime startedTimeUtc = DateTime.UtcNow;
                string name = meta.Name;
                PostProcessFailurePolicy failurePolicy = meta.FailurePolicy;
                IPostProcessor? processor = meta.PostProcessor;
                string? bindingFailure = ambiguousLegacyBinding && meta.FlowKey == null
                    ? EngineLocalization.Get("流程名称重复，请编辑后处理项并重新选择绑定模板。")
                    : null;
                if (processor == null || bindingFailure != null)
                {
                    results.Add(new PostProcessExecutionResult(
                        name,
                        meta.ProcessTypeFullName,
                        failurePolicy,
                        PostProcessExecutionStatus.Unavailable,
                        bindingFailure ?? (meta.HasUnreadableConfiguration ? meta.ProcessDescription : "后处理器不可用。"),
                        startedTimeUtc,
                        DateTime.UtcNow));
                    continue;
                }

                try
                {
                    bool succeeded = await processor.ProcessAsync(context);
                    results.Add(new PostProcessExecutionResult(
                        name,
                        processor.GetType().FullName ?? processor.GetType().Name,
                        failurePolicy,
                        succeeded
                            ? PostProcessExecutionStatus.Succeeded
                            : PostProcessExecutionStatus.ReturnedFalse,
                        succeeded ? string.Empty : "处理器返回 false。",
                        startedTimeUtc,
                        DateTime.UtcNow));
                }
                catch (Exception ex)
                {
                    results.Add(new PostProcessExecutionResult(
                        name,
                        processor.GetType().FullName ?? processor.GetType().Name,
                        failurePolicy,
                        PostProcessExecutionStatus.ThrewException,
                        ex.Message,
                        startedTimeUtc,
                        DateTime.UtcNow,
                        ex));
                }
            }

            return results;
        }
    }

    internal static class FlowFinalOutcomeResolver
    {
        internal static string GetDisplayName(string status) => status switch
        {
            nameof(FlowFinalOutcome.Succeeded) => EngineLocalization.Get("成功"),
            nameof(FlowFinalOutcome.SucceededWithWarnings) => EngineLocalization.Get("完成（有警告）"),
            nameof(FlowFinalOutcome.Failed) => Properties.Resources.ExecutionFailed,
            nameof(FlowFinalOutcome.Canceled) => EngineLocalization.Get("已取消"),
            nameof(FlowFinalOutcome.TimedOut) => EngineLocalization.Get("已超时"),
            _ => status
        };

        internal static FlowFinalOutcome FromEngineStatus(FlowStatus status) => status switch
        {
            FlowStatus.Completed => FlowFinalOutcome.Succeeded,
            FlowStatus.Canceled => FlowFinalOutcome.Canceled,
            FlowStatus.OverTime => FlowFinalOutcome.TimedOut,
            _ => FlowFinalOutcome.Failed
        };

        public static FlowFinalOutcome Resolve(
            FlowRunResult engineResult,
            IEnumerable<PostProcessExecutionResult> postProcessResults)
        {
            ArgumentNullException.ThrowIfNull(engineResult);
            ArgumentNullException.ThrowIfNull(postProcessResults);

            FlowFinalOutcome outcome = FromEngineStatus(engineResult.Status);
            if (outcome != FlowFinalOutcome.Succeeded)
                return outcome;

            foreach (var result in postProcessResults)
            {
                if (result.Succeeded) continue;
                if (result.FailurePolicy == PostProcessFailurePolicy.Required)
                    return FlowFinalOutcome.Failed;
                outcome = FlowFinalOutcome.SucceededWithWarnings;
            }
            return outcome;
        }
    }
}
