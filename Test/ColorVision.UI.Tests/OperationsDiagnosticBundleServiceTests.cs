using ColorVision.UI.Desktop.Operations;
using System.Text.Json;

namespace ColorVision.UI.Tests
{
    public sealed class OperationsDiagnosticBundleServiceTests
    {
        [Fact]
        public void SafeSnapshotUsesAnAllowlistInsteadOfForwardingLanIdentityFields()
        {
            OperationsSafeSnapshot snapshot = OperationsSafeSnapshotFactory.Create(new
            {
                app = "ColorVision",
                version = "1.2.3",
                machine = "private-machine",
                user = "private-user",
                endpoint = "https://10.0.0.8:8788",
                selectedAddress = "10.0.0.8",
                addresses = new[] { "10.0.0.8" },
                isRunning = true,
                uptimeSeconds = 42,
                process = new { id = 1234, name = "private-process", memoryMb = 12.5 },
                mainWindow = new { exists = true, title = "private-title", state = "Normal", isVisible = true },
                secureOperations = new
                {
                    isRunning = true,
                    endpoint = "https://10.0.0.8:8788",
                    pairedDeviceCount = 2,
                    relayConfigured = true,
                    relayRunning = false,
                    relayStatus = "private-relay-status",
                },
            });

            string json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });
            Assert.DoesNotContain("private-machine", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-user", json, StringComparison.Ordinal);
            Assert.DoesNotContain("10.0.0.8", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-process", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-title", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-relay-status", json, StringComparison.Ordinal);
            Assert.Equal("1.2.3", snapshot.Version);
            Assert.Equal(12.5, snapshot.Process.MemoryMb);
            Assert.True(snapshot.MainWindow.IsVisible);
            Assert.Equal(2, snapshot.SecureOperations.PairedDeviceCount);
        }
    }
}
