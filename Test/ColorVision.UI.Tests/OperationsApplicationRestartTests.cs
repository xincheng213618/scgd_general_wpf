using ColorVision.UI.Desktop.Operations;
using System.IO;
using System.Text.Json;

namespace ColorVision.UI.Tests
{
    public sealed class OperationsApplicationRestartTests
    {
        [Fact]
        public void DisabledRemoteHostRecoversRestartWithoutOpeningCertificateStoreAndCanRetryActivation()
        {
            string directory = NewDirectory();
            try
            {
                var store = new OperationsWorkStore(Path.Combine(directory, "work.json"));
                var handoff = new OperationsApplicationRestartHandoff(Path.Combine(directory, "restart.json"));
                OperationsJob job = CreateExecutingJob(store);
                handoff.Prepare(job.JobId);
                int attempts = 0;
                using var host = new OperationsSecureHostService(
                    new OperationsDeviceRegistry(Path.Combine(directory, "devices.json")), store, () =>
                    {
                        attempts++;
                        throw new InvalidOperationException("Test identity unavailable");
                    });

                Assert.Equal("completed", handoff.CompletePending(host.WorkStore, job.JobId)?.Status);
                host.ConfigureFlowRuntimeStatusProvider(UnavailableOperationsFlowRuntimeStatusProvider.Instance);
                host.ConfigureMqttRestartController(UnavailableOperationsMqttRestartController.Instance);
                host.ConfigureMessageChannelRecoveryController(UnavailableOperationsMessageChannelRecoveryController.Instance);
                host.ConfigureFailureEvidenceProvider(UnavailableOperationsFailureEvidenceProvider.Instance);
                host.ConfigureApplicationRestartController(UnavailableOperationsApplicationRestartController.Instance);
                host.Stop();
                Assert.Equal(0, attempts);

                Assert.Throws<InvalidOperationException>(() => host.Relay);
                Assert.False(host.IsRunning);
                Assert.Equal(0, host.RunningPort);
                Assert.Throws<InvalidOperationException>(() => host.Relay);
                Assert.Equal(2, attempts);
            }
            finally
            {
                DeleteDirectory(directory);
            }
        }

        private static OperationsJob CreateExecutingJob(OperationsWorkStore store)
        {
            OperationsJob job = store.CreateJob(
                "ops.application.restart", "phone-1", "restart",
                JsonSerializer.SerializeToElement(new { }), "request");
            Assert.NotNull(store.DecideJob(job.JobId, "phone-1", true, "confirmed", "decision"));
            return Assert.IsType<OperationsJob>(store.BeginExecution(job.JobId));
        }

        private static string NewDirectory() =>
            Path.Combine(Path.GetTempPath(), "ColorVision.Tests", Guid.NewGuid().ToString("N"));

        private static void DeleteDirectory(string path)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
    }
}
