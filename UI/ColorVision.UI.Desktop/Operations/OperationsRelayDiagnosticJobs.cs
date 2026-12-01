using System.Net;
using System.Net.Http;

namespace ColorVision.UI.Desktop.Operations
{
    internal sealed class OperationsRelayDiagnosticJobs
    {
        internal const string RequestCapabilityId = "ops.diagnostics.request";
        internal const string BundleCapabilityId = "ops.diagnostics.bundle.create";
        private readonly OperationsWorkStore _workStore;
        private readonly SendReceipt _sendReceipt;

        internal delegate Task SendReceipt(
            string taskId, string status, object evidence, string idempotencyKey,
            CancellationToken cancellationToken);

        internal OperationsRelayDiagnosticJobs(OperationsWorkStore workStore, SendReceipt sendReceipt)
        {
            _workStore = workStore;
            _sendReceipt = sendReceipt;
        }

        internal async Task HandleAsync(OperationsRelayVerifiedTask task, CancellationToken cancellationToken)
        {
            string reason = task.Payload.TryGetProperty("reason", out var reasonElement)
                ? reasonElement.GetString() ?? "远程诊断请求" : "远程诊断请求";
            OperationsJob job;
            try
            {
                job = _workStore.GetOrCreateRelayDiagnosticBundleJob(
                    task.Device.DeviceId, reason, task.TaskId, task.IdempotencyKey, task.Device.ApprovedAt);
            }
            catch (InvalidOperationException ex) when (ex.Message is
                "invalid_relay_diagnostic_job" or "relay_diagnostic_job_conflict")
            {
                await _sendReceipt(task.TaskId, "rejected", new { kind = "diagnostics-request-result-v1" },
                    task.IdempotencyKey, cancellationToken).ConfigureAwait(false);
                return;
            }
            await SendCurrentReceiptAsync(job, cancellationToken).ConfigureAwait(false);
        }

        internal async Task FlushReceiptsAsync(CancellationToken cancellationToken)
        {
            foreach (OperationsJob job in _workStore.GetJobs().Where(
                OperationsWorkStore.IsSignedRelayDiagnosticBundleJob))
            {
                try
                {
                    await SendCurrentReceiptAsync(job, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is
                    HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict)
                {
                    // The relay rejected this locator. Keep the receipt unsent without blocking other jobs.
                }
            }
        }

        private async Task SendCurrentReceiptAsync(OperationsJob job, CancellationToken cancellationToken)
        {
            string? status = OperationsWorkStore.GetRelayDiagnosticReceiptStatus(job);
            if (status == null || status == job.RelayDiagnosticReceiptStatus
                || !IsReceiptIdentifier(job.SourceTaskId)
                || !IsReceiptIdentifier(job.SourceIdempotencyKey))
                return;

            string kind = status == "awaiting_local_consent"
                ? "diagnostics-request-review-v1" : "diagnostics-request-result-v1";
            await _sendReceipt(job.SourceTaskId!, status, new { kind }, job.SourceIdempotencyKey!,
                cancellationToken).ConfigureAwait(false);
            _workStore.MarkRelayDiagnosticReceiptSent(
                job.JobId, job.SourceTaskId!, job.SourceIdempotencyKey!, status);
        }

        private static bool IsReceiptIdentifier(string? value) =>
            value is { Length: >= 1 and <= 64 }
            && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

        internal static bool HasRequestingPairing(OperationsJob job, OperationsPairedDevice? device) =>
            device is { IsActive: true } && device.DeviceId == job.RequestedByDeviceId
            && (job.SourceDeviceApprovedAt is { } approvedAt
                ? device.ApprovedAt == approvedAt
                : device.ApprovedAt <= job.CreatedAt);
    }
}
