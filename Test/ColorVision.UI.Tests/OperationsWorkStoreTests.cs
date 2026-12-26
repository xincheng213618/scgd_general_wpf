using ColorVision.UI.Desktop.Operations;
using System.IO;
using System.Text.Json;

namespace ColorVision.UI.Tests
{
    public sealed class OperationsWorkStoreTests
    {
        [Fact]
        public void FixedMqttRestartExecutesAfterMobileDecisionWithoutLocalCoSign()
        {
            string path = NewPath();
            try
            {
                OperationsWorkStore store = new(path);
                OperationsJob job = store.CreateJob("ops.service.restart", "phone-1", "Restart broker",
                    JsonSerializer.SerializeToElement(new { serviceId = "mosquitto" }), "correlation-1");

                Assert.Equal("awaiting_mobile_approval", job.Status);
                Assert.Null(store.LocalCoSign(job.JobId, true));

                OperationsJob decided = Assert.IsType<OperationsJob>(store.DecideJob(
                    job.JobId, "phone-1", true, "credential verified", "correlation-2"));
                Assert.Equal("approved_mobile", decided.Status);
                Assert.Null(decided.LocalCoSignedAt);

                OperationsJob executing = Assert.IsType<OperationsJob>(store.BeginExecution(job.JobId));
                Assert.Equal("executing", executing.Status);
                Assert.Null(store.BeginExecution(job.JobId));
                OperationsJob complete = Assert.IsType<OperationsJob>(store.CompleteJob(job.JobId, true, "servicehost:req-1"));
                Assert.Equal("completed", complete.Status);
                Assert.NotNull(complete.CompletedAt);
                Assert.DoesNotContain(store.GetAudit(), item => item.Action == "job.local_cosign");
                Assert.Contains(store.GetAudit(), item => item.Action == "job.execution.start");

                OperationsJobSummary summary = OperationsJobSummaryFactory.Create(complete);
                Assert.False(summary.RequiresLocalCoSign);
                Assert.Equal("service-host-receipt", summary.Evidence.Kind);
                Assert.Equal("success", summary.Evidence.Outcome);
                Assert.Contains(summary.Timeline, item => item.Stage == "mobile_approval" && item.State == "approved");
                Assert.Contains(summary.Timeline, item => item.Stage == "local_cosign" && item.State == "not_required");
                Assert.Contains(summary.Timeline, item => item.Stage == "execution" && item.State == "completed");
            }
            finally
            {
                DeletePath(path);
            }
        }

        [Fact]
        public void FlowCancellationCompletesAfterMobileApprovalWithoutLocalCoSign()
        {
            string path = NewPath();
            try
            {
                OperationsWorkStore store = new(path);
                OperationsJob job = store.CreateJob("ops.flow.cancel", "phone-1", "Cancel current flow",
                    JsonSerializer.SerializeToElement(new { }), "correlation-1");

                Assert.Equal("awaiting_mobile_approval", job.Status);
                Assert.Null(store.LocalCoSign(job.JobId, true));

                OperationsJob approved = Assert.IsType<OperationsJob>(store.DecideJob(
                    job.JobId, "phone-1", true, "confirmed", "correlation-2"));
                Assert.Equal("approved_mobile", approved.Status);
                Assert.Null(approved.LocalCoSignedAt);

                OperationsJob executing = Assert.IsType<OperationsJob>(store.BeginExecution(job.JobId));
                Assert.Equal("executing", executing.Status);
                Assert.Contains(OperationsJobSummaryFactory.Create(executing).Timeline,
                    item => item.Stage == "execution" && item.State == "in_progress");
                OperationsJob completed = Assert.IsType<OperationsJob>(store.CompleteJob(
                    job.JobId, true, "flow_cancel:flow_cancel_requested"));
                OperationsJobSummary summary = OperationsJobSummaryFactory.Create(completed);
                Assert.Equal("completed", completed.Status);
                Assert.False(summary.RequiresLocalCoSign);
                Assert.Equal("flow-cancel-request-receipt", summary.Evidence.Kind);
                Assert.Contains(summary.Timeline, item => item.Stage == "local_cosign" && item.State == "not_required");
                Assert.Contains(summary.Timeline, item => item.Stage == "execution" && item.State == "completed");
            }
            finally
            {
                DeletePath(path);
            }
        }

        [Fact]
        public void ApplicationRestartRejectsInputFromEverySource()
        {
            string path = NewPath();
            try
            {
                OperationsWorkStore store = new(path);
                InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                    store.CreateJob("ops.application.restart", "web-relay", "restart",
                        JsonSerializer.SerializeToElement(new { path = "remote.exe" }), "task"));

                Assert.Equal("job_input_not_allowed", error.Message);
                Assert.Empty(store.GetJobs());
            }
            finally
            {
                DeletePath(path);
            }
        }

        [Fact]
        public void WebRelayTaskIsIdempotentAndStillNeedsHumanApproval()
        {
            string path = NewPath();
            try
            {
                OperationsWorkStore store = new(path);
                JsonElement input = JsonSerializer.SerializeToElement(new { reason = "support" });
                OperationsJob first = store.CreateJob("ops.diagnostics.bundle.create", "web-relay", "support", input, "web-task-1");
                OperationsJob second = store.CreateJob("ops.diagnostics.bundle.create", "web-relay", "support", input, "web-task-1");

                Assert.Equal(first.JobId, second.JobId);
                Assert.Equal("awaiting_mobile_approval", second.Status);
                OperationsJob approved = Assert.IsType<OperationsJob>(store.DecideJob(
                    first.JobId, "phone-1", true, "confirmed", "decision"));
                Assert.Equal("awaiting_local_cosign", approved.Status);
                Assert.True(OperationsJobSummaryFactory.Create(approved).RequiresLocalCoSign);
            }
            finally
            {
                DeletePath(path);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void InterruptedSignedDiagnosticIsMarkedFailedWithoutRepeatingExecution(bool executing)
        {
            string path = NewPath();
            try
            {
                OperationsWorkStore original = new(path);
                OperationsJob job = original.GetOrCreateRelayDiagnosticBundleJob(
                    "phone-1", "support", "relay-task-1", "idem-1", DateTimeOffset.UtcNow);
                Assert.NotNull(original.LocalCoSign(job.JobId, true));
                if (executing)
                    Assert.NotNull(original.BeginExecution(job.JobId));

                OperationsWorkStore restored = new(path);
                OperationsJob interrupted = Assert.IsType<OperationsJob>(restored.GetJob(job.JobId));
                Assert.Equal("failed", interrupted.Status);
                Assert.Equal("diagnostic_bundle_interrupted", interrupted.ResultEvidenceId);
                Assert.Null(restored.BeginExecution(job.JobId));
                Assert.True(restored.MarkRelayDiagnosticReceiptSent(job.JobId, "relay-task-1", "idem-1", "failed"));
                Assert.Equal("failed", new OperationsWorkStore(path).GetJob(job.JobId)?.RelayDiagnosticReceiptStatus);
            }
            finally
            {
                DeletePath(path);
            }
        }

        private static string NewPath() => Path.Combine(Path.GetTempPath(), "ColorVision.Tests", Guid.NewGuid().ToString("N"), "work.json");

        private static void DeletePath(string path)
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }
}
