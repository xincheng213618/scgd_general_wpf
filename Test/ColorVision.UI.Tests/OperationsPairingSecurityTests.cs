using ColorVision.UI.Desktop.Operations;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ColorVision.UI.Tests
{
    public class OperationsPairingSecurityTests
    {
        [Fact]
        public void PairingRequiresValidDeviceProofAndExplicitApproval()
        {
            string path = CreateStorePath();
            try
            {
                OperationsDeviceRegistry registry = new(path);
                OperationsPairingService pairing = new(registry);
                OperationsPairingChallenge challenge = pairing.CreateChallenge(
                    "host-1", "https://192.168.1.2:8788", new string('a', 64));
                using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
                string canonical = OperationsPairingService.BuildClaimCanonical(challenge, "device-1", "Field phone");
                string signature = Convert.ToBase64String(key.SignData(
                    Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

                (bool success, _) = pairing.SubmitClaim(
                    challenge.PairingId, "device-1", "Field phone", publicKey, signature);

                Assert.True(success);
                Assert.Null(registry.FindActive("device-1"));
                Assert.True(pairing.Approve(challenge.PairingId));
                OperationsPairedDevice approved = Assert.IsType<OperationsPairedDevice>(registry.FindActive("device-1"));
                Assert.Contains("ops.status.read", approved.Scopes);
            }
            finally
            {
                DeleteStore(path);
            }
        }

        [Fact]
        public void PairingChallengeIsSingleUse()
        {
            string path = CreateStorePath();
            try
            {
                OperationsPairingService pairing = new(new OperationsDeviceRegistry(path));
                OperationsPairingChallenge challenge = pairing.CreateChallenge("host", "https://host:8788", "pin");
                using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                string publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
                string canonical = OperationsPairingService.BuildClaimCanonical(challenge, "device", "Phone");
                string signature = Convert.ToBase64String(key.SignData(
                    Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

                Assert.True(pairing.SubmitClaim(challenge.PairingId, "device", "Phone", publicKey, signature).Success);
                Assert.False(pairing.SubmitClaim(challenge.PairingId, "device", "Phone", publicKey, signature).Success);
            }
            finally
            {
                DeleteStore(path);
            }
        }

        [Fact]
        public void SignedRequestRejectsReplayAndTampering()
        {
            string path = CreateStorePath();
            try
            {
                using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                OperationsDeviceRegistry registry = new(path);
                registry.Approve("device-2", "Phone", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), ["ops.status.read"]);
                OperationsRequestAuthenticator authenticator = new(registry);
                byte[] body = Encoding.UTF8.GetBytes("{}");
                string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
                string nonce = "0123456789abcdef";
                string digest = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
                string canonical = OperationsRequestAuthenticator.BuildCanonical("POST", "/ops/v1/test", timestamp, nonce, digest);
                string signature = Convert.ToBase64String(key.SignData(
                    Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
                Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-CV-Device-Id"] = "device-2",
                    ["X-CV-Timestamp"] = timestamp,
                    ["X-CV-Nonce"] = nonce,
                    ["X-CV-Signature"] = signature,
                };

                Assert.True(authenticator.Authenticate("POST", "/ops/v1/test", headers, body).Success);
                Assert.Equal("replayed_request", authenticator.Authenticate("POST", "/ops/v1/test", headers, body).ErrorCode);

                headers["X-CV-Nonce"] = "fedcba9876543210";
                Assert.Equal("invalid_request_signature", authenticator.Authenticate("POST", "/ops/v1/test", headers, body).ErrorCode);

                string freshCanonical = OperationsRequestAuthenticator.BuildCanonical(
                    "POST", "/ops/v1/test", timestamp, headers["X-CV-Nonce"], digest);
                headers["X-CV-Signature"] = Convert.ToBase64String(key.SignData(
                    Encoding.UTF8.GetBytes(freshCanonical), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
                Assert.True(authenticator.Authenticate("POST", "/ops/v1/test", headers, body).Success);
            }
            finally
            {
                DeleteStore(path);
            }
        }

        [Fact]
        public void RevokedDeviceCannotAuthenticate()
        {
            string path = CreateStorePath();
            try
            {
                using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                OperationsDeviceRegistry registry = new(path);
                registry.Approve("device-3", "Phone", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), ["ops.status.read"]);
                Assert.True(registry.Revoke("device-3"));

                OperationsRequestAuthenticator authenticator = new(registry);
                Dictionary<string, string> headers = Sign(key, "device-3", "GET", "/ops/v1/snapshot", []);
                Assert.Equal("unknown_or_revoked_device", authenticator.Authenticate(
                    "GET", "/ops/v1/snapshot", headers, []).ErrorCode);
            }
            finally
            {
                DeleteStore(path);
            }
        }

        [Fact]
        public void SecureRouterRejectsBearerOnlyAndQueryCredentials()
        {
            string devicePath = CreateStorePath();
            string workPath = Path.Combine(Path.GetDirectoryName(devicePath)!, "work.json");
            try
            {
                using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                OperationsDeviceRegistry registry = new(devicePath);
                registry.Approve("device-4", "Phone", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                    OperationsPairingService.InitialScopes);
                OperationsPairingService pairing = new(registry);
                OperationsSecureApiRouter router = new(pairing, new OperationsRequestAuthenticator(registry),
                    new OperationsWorkStore(workPath), () => new { healthy = true });

                OperationsApiResponse bearerOnly = router.Handle(new OperationsSecureRequest
                {
                    Method = "GET",
                    Path = "/ops/v1/capabilities",
                    Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer legacy" },
                });
                Assert.Equal(401, bearerOnly.StatusCode);

                Dictionary<string, string> signedHeaders = Sign(key, "device-4", "GET", "/ops/v1/capabilities", []);
                OperationsApiResponse queryCredential = router.Handle(new OperationsSecureRequest
                {
                    Method = "GET",
                    Path = "/ops/v1/capabilities",
                    Headers = signedHeaders,
                    Query = new Dictionary<string, string> { ["token"] = "legacy" },
                });
                Assert.Equal(400, queryCredential.StatusCode);

                Dictionary<string, string> freshHeaders = Sign(key, "device-4", "GET", "/ops/v1/capabilities", []);
                OperationsApiResponse accepted = router.Handle(new OperationsSecureRequest
                {
                    Method = "GET",
                    Path = "/ops/v1/capabilities",
                    Headers = freshHeaders,
                });
                Assert.Equal(200, accepted.StatusCode);
                Assert.Equal("no-store", accepted.Headers["Cache-Control"]);
            }
            finally
            {
                DeleteStore(devicePath);
            }
        }

        [Fact]
        public void SecureRouterExecutesAndAuditsAllowedWindowAction()
        {
            string devicePath = CreateStorePath();
            string workPath = Path.Combine(Path.GetDirectoryName(devicePath)!, "work.json");
            try
            {
                using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                OperationsDeviceRegistry registry = new(devicePath);
                registry.Approve("device-window", "Phone", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                    OperationsPairingService.InitialScopes);
                OperationsWorkStore workStore = new(workPath);
                string executed = string.Empty;
                OperationsSecureApiRouter router = new(new OperationsPairingService(registry),
                    new OperationsRequestAuthenticator(registry), workStore, () => new { healthy = true },
                    actionExecutor: actionId =>
                    {
                        executed = actionId;
                        return new OperationsActionResult(true, actionId, "done");
                    });
                const string path = "/ops/v1/actions/window/show";

                OperationsApiResponse response = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = path,
                    Headers = Sign(key, "device-window", "POST", path, []),
                });

                Assert.Equal(200, response.StatusCode);
                Assert.Equal(OperationsDesktopActionService.ShowWindowAction, executed);
                OperationsAuditEntry audit = Assert.Single(workStore.GetAudit());
                Assert.Equal("desktop.action.execute", audit.Action);
                Assert.Equal("completed", audit.Outcome);
            }
            finally
            {
                DeleteStore(devicePath);
            }
        }

        [Fact]
        public void SecureSnapshotAndAuditEndpointsReturnOnlyAllowlistedSummaries()
        {
            string devicePath = CreateStorePath();
            string workPath = Path.Combine(Path.GetDirectoryName(devicePath)!, "work.json");
            try
            {
                using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                OperationsDeviceRegistry registry = new(devicePath);
                registry.Approve("device-safe-snapshot", "Phone", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                    OperationsPairingService.InitialScopes);
                OperationsWorkStore store = new(workPath);
                for (int index = 0; index < 35; index++)
                {
                    store.RecordAudit($"private-device-id-{index}", "device", "test.action",
                        $"private-target-id-{index}", "completed", $"private-correlation-id-{index}");
                }
                OperationsSecureApiRouter router = new(new OperationsPairingService(registry),
                    new OperationsRequestAuthenticator(registry), store, () => new
                    {
                        app = "ColorVision",
                        version = "1.2.3",
                        machine = "private-machine",
                        user = "private-user",
                        endpoint = "https://10.0.0.8:8788",
                        addresses = new[] { "10.0.0.8" },
                        process = new { id = 9123, name = "private-process", memoryMb = 10.5 },
                        mainWindow = new { exists = true, title = "private-title", state = "Normal", isVisible = true },
                    });

                const string snapshotPath = "/ops/v1/snapshot";
                OperationsApiResponse snapshot = router.Handle(new OperationsSecureRequest
                {
                    Method = "GET",
                    Path = snapshotPath,
                    Headers = Sign(key, "device-safe-snapshot", "GET", snapshotPath, []),
                });
                Assert.Equal(200, snapshot.StatusCode);
                Assert.DoesNotContain("private-machine", snapshot.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("private-user", snapshot.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("10.0.0.8", snapshot.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("private-process", snapshot.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("private-title", snapshot.Body, StringComparison.Ordinal);

                const string auditPath = "/ops/v1/audit";
                OperationsApiResponse audit = router.Handle(new OperationsSecureRequest
                {
                    Method = "GET",
                    Path = auditPath,
                    Headers = Sign(key, "device-safe-snapshot", "GET", auditPath, []),
                });
                Assert.Equal(200, audit.StatusCode);
                Assert.Contains("test.action", audit.Body, StringComparison.Ordinal);
                using JsonDocument auditDocument = JsonDocument.Parse(audit.Body);
                JsonElement auditData = auditDocument.RootElement.GetProperty("data");
                Assert.Equal(30, auditData.GetProperty("count").GetInt32());
                Assert.Equal(30, auditData.GetProperty("entries").GetArrayLength());
                Assert.True(auditData.TryGetProperty("generatedAt", out _));
                Assert.DoesNotContain("private-device-id", audit.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("private-target-id", audit.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("private-correlation-id", audit.Body, StringComparison.Ordinal);
            }
            finally
            {
                DeleteStore(devicePath);
            }
        }

        [Fact]
        public void SupportApiIsDeviceIsolatedAndRequiresLocalConsentBeforeMessages()
        {
            string devicePath = CreateStorePath();
            string workPath = Path.Combine(Path.GetDirectoryName(devicePath)!, "work.json");
            try
            {
                using ECDsa keyA = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                using ECDsa keyB = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                OperationsDeviceRegistry registry = new(devicePath);
                registry.Approve("device-support-a", "Phone A", Convert.ToBase64String(keyA.ExportSubjectPublicKeyInfo()),
                    OperationsPairingService.InitialScopes);
                registry.Approve("device-support-b", "Phone B", Convert.ToBase64String(keyB.ExportSubjectPublicKeyInfo()),
                    OperationsPairingService.InitialScopes);
                OperationsWorkStore workStore = new(workPath);
                OperationsSupportSession session = workStore.RequestSupport(
                    "device-support-a", "guided", "private support reason", 15, "private-request-correlation");
                OperationsSecureApiRouter router = new(new OperationsPairingService(registry),
                    new OperationsRequestAuthenticator(registry), workStore, () => new { healthy = true });

                const string sessionsPath = "/ops/v1/support-sessions";
                OperationsApiResponse ownSessions = router.Handle(new OperationsSecureRequest
                {
                    Method = "GET",
                    Path = sessionsPath,
                    Headers = Sign(keyA, "device-support-a", "GET", sessionsPath, []),
                });
                Assert.Equal(200, ownSessions.StatusCode);
                Assert.DoesNotContain("device-support-a", ownSessions.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("private support reason", ownSessions.Body, StringComparison.Ordinal);
                using JsonDocument ownDocument = JsonDocument.Parse(ownSessions.Body);
                Assert.Equal(1, ownDocument.RootElement.GetProperty("data").GetProperty("count").GetInt32());

                OperationsApiResponse foreignSessions = router.Handle(new OperationsSecureRequest
                {
                    Method = "GET",
                    Path = sessionsPath,
                    Headers = Sign(keyB, "device-support-b", "GET", sessionsPath, []),
                });
                using JsonDocument foreignDocument = JsonDocument.Parse(foreignSessions.Body);
                Assert.Equal(0, foreignDocument.RootElement.GetProperty("data").GetProperty("count").GetInt32());

                string messagesPath = $"/ops/v1/support-sessions/{session.SessionId}/messages";
                byte[] messageBody = JsonSerializer.SerializeToUtf8Bytes(new { text = "bounded field note" });
                OperationsApiResponse beforeConsent = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = messagesPath,
                    Body = messageBody,
                    Headers = Sign(keyA, "device-support-a", "POST", messagesPath, messageBody),
                });
                Assert.Equal(409, beforeConsent.StatusCode);

                Assert.NotNull(workStore.LocalConsentSupport(session.SessionId, true));
                OperationsApiResponse accepted = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = messagesPath,
                    Body = messageBody,
                    Headers = Sign(keyA, "device-support-a", "POST", messagesPath, messageBody),
                });
                Assert.Equal(201, accepted.StatusCode);
                Assert.DoesNotContain("device-support-a", accepted.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("sourceTaskId", accepted.Body, StringComparison.OrdinalIgnoreCase);

                OperationsApiResponse foreignRead = router.Handle(new OperationsSecureRequest
                {
                    Method = "GET",
                    Path = messagesPath,
                    Headers = Sign(keyB, "device-support-b", "GET", messagesPath, []),
                });
                Assert.Equal(404, foreignRead.StatusCode);
            }
            finally
            {
                DeleteStore(devicePath);
            }
        }

        [Fact]
        public void FlowCancellationRejectsRemoteParametersAndExecutesOnceAfterMobileApproval()
        {
            string devicePath = CreateStorePath();
            string workPath = Path.Combine(Path.GetDirectoryName(devicePath)!, "work.json");
            try
            {
                using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                OperationsDeviceRegistry registry = new(devicePath);
                registry.Approve("device-flow-cancel", "Phone", Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                    OperationsPairingService.InitialScopes);
                OperationsWorkStore workStore = new(workPath);
                RecordingFlowRuntimeController controller = new();
                OperationsSecureApiRouter router = new(new OperationsPairingService(registry),
                    new OperationsRequestAuthenticator(registry), workStore, () => new { healthy = true },
                    flowRuntimeController: controller);
                const string jobsPath = "/ops/v1/jobs";

                byte[] rejectedBody = Encoding.UTF8.GetBytes(
                    "{\"capabilityId\":\"ops.flow.cancel\",\"input\":{\"flowId\":\"remote-value\"}}");
                OperationsApiResponse rejected = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = jobsPath,
                    Body = rejectedBody,
                    Headers = Sign(key, "device-flow-cancel", "POST", jobsPath, rejectedBody),
                });
                Assert.Equal(400, rejected.StatusCode);
                Assert.Empty(workStore.GetJobs());

                byte[] createBody = Encoding.UTF8.GetBytes(
                    "{\"capabilityId\":\"ops.flow.cancel\",\"reason\":\"confirmed\",\"input\":{}}");
                OperationsApiResponse created = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = jobsPath,
                    Body = createBody,
                    Headers = Sign(key, "device-flow-cancel", "POST", jobsPath, createBody),
                });
                Assert.Equal(202, created.StatusCode);
                using JsonDocument createdDocument = JsonDocument.Parse(created.Body);
                JsonElement createdJob = createdDocument.RootElement.GetProperty("data").GetProperty("job");
                string jobId = Assert.IsType<string>(createdJob.GetProperty("jobId").GetString());
                Assert.False(createdJob.GetProperty("requiresLocalCoSign").GetBoolean());

                string decisionPath = $"/ops/v1/jobs/{jobId}/decision";
                byte[] decisionBody = Encoding.UTF8.GetBytes("{\"approved\":true,\"reason\":\"confirmed\"}");
                OperationsApiResponse completed = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = decisionPath,
                    Body = decisionBody,
                    Headers = Sign(key, "device-flow-cancel", "POST", decisionPath, decisionBody),
                });
                Assert.Equal(200, completed.StatusCode);
                using JsonDocument completedDocument = JsonDocument.Parse(completed.Body);
                Assert.Equal("completed", completedDocument.RootElement.GetProperty("data")
                    .GetProperty("job").GetProperty("status").GetString());
                Assert.Equal(1, controller.RequestCount);

                OperationsApiResponse repeated = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = decisionPath,
                    Body = decisionBody,
                    Headers = Sign(key, "device-flow-cancel", "POST", decisionPath, decisionBody),
                });
                Assert.Equal(409, repeated.StatusCode);
                Assert.Equal(1, controller.RequestCount);
            }
            finally
            {
                DeleteStore(devicePath);
            }
        }

        [Fact]
        public void ApplicationRestartRejectsRemoteParametersAndSchedulesOnceAfterMobileApproval()
        {
            string devicePath = CreateStorePath();
            string workPath = Path.Combine(Path.GetDirectoryName(devicePath)!, "work.json");
            try
            {
                using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                OperationsDeviceRegistry registry = new(devicePath);
                registry.Approve("device-application-restart", "Phone",
                    Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                    OperationsPairingService.InitialScopes);
                OperationsWorkStore workStore = new(workPath);
                RecordingApplicationRestartController controller = new();
                OperationsSecureApiRouter router = new(new OperationsPairingService(registry),
                    new OperationsRequestAuthenticator(registry), workStore, () => new { healthy = true },
                    applicationRestartController: controller);
                const string jobsPath = "/ops/v1/jobs";

                byte[] rejectedBody = Encoding.UTF8.GetBytes(
                    "{\"capabilityId\":\"ops.application.restart\",\"input\":{\"path\":\"remote.exe\"}}");
                OperationsApiResponse rejected = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = jobsPath,
                    Body = rejectedBody,
                    Headers = Sign(key, "device-application-restart", "POST", jobsPath, rejectedBody),
                });
                Assert.Equal(400, rejected.StatusCode);
                Assert.Empty(workStore.GetJobs());

                byte[] createBody = Encoding.UTF8.GetBytes(
                    "{\"capabilityId\":\"ops.application.restart\",\"reason\":\"confirmed\",\"input\":{}}");
                OperationsApiResponse created = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = jobsPath,
                    Body = createBody,
                    Headers = Sign(key, "device-application-restart", "POST", jobsPath, createBody),
                });
                Assert.Equal(202, created.StatusCode);
                using JsonDocument createdDocument = JsonDocument.Parse(created.Body);
                JsonElement createdJob = createdDocument.RootElement.GetProperty("data").GetProperty("job");
                string jobId = Assert.IsType<string>(createdJob.GetProperty("jobId").GetString());
                Assert.False(createdJob.GetProperty("requiresLocalCoSign").GetBoolean());

                string decisionPath = $"/ops/v1/jobs/{jobId}/decision";
                byte[] decisionBody = Encoding.UTF8.GetBytes("{\"approved\":true,\"reason\":\"confirmed\"}");
                OperationsApiResponse scheduled = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = decisionPath,
                    Body = decisionBody,
                    Headers = Sign(key, "device-application-restart", "POST", decisionPath, decisionBody),
                });
                Assert.Equal(200, scheduled.StatusCode);
                using JsonDocument scheduledDocument = JsonDocument.Parse(scheduled.Body);
                Assert.Equal("executing", scheduledDocument.RootElement.GetProperty("data")
                    .GetProperty("job").GetProperty("status").GetString());
                Assert.Equal(jobId, controller.JobId);
                Assert.Equal(1, controller.RequestCount);

                OperationsApiResponse repeated = router.Handle(new OperationsSecureRequest
                {
                    Method = "POST",
                    Path = decisionPath,
                    Body = decisionBody,
                    Headers = Sign(key, "device-application-restart", "POST", decisionPath, decisionBody),
                });
                Assert.Equal(409, repeated.StatusCode);
                Assert.Equal(1, controller.RequestCount);
            }
            finally
            {
                DeleteStore(devicePath);
            }
        }

        private static Dictionary<string, string> Sign(ECDsa key, string deviceId, string method, string path, byte[] body)
        {
            string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            string digest = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
            string canonical = OperationsRequestAuthenticator.BuildCanonical(method, path, timestamp, nonce, digest);
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-CV-Device-Id"] = deviceId,
                ["X-CV-Timestamp"] = timestamp,
                ["X-CV-Nonce"] = nonce,
                ["X-CV-Signature"] = Convert.ToBase64String(key.SignData(
                    Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)),
            };
        }

        private static string CreateStorePath() => Path.Combine(Path.GetTempPath(), "ColorVision.Tests", Guid.NewGuid().ToString("N"), "devices.json");

        private static void DeleteStore(string path)
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                Directory.Delete(directory, true);
        }

        private sealed class RecordingFlowRuntimeController : IOperationsFlowRuntimeController
        {
            public int RequestCount { get; private set; }

            public OperationsFlowCancelResult RequestCancelCurrentFlow()
            {
                RequestCount++;
                return new OperationsFlowCancelResult(true, "flow_cancel_requested", "accepted");
            }
        }

        private sealed class RecordingApplicationRestartController : IOperationsApplicationRestartController
        {
            public int RequestCount { get; private set; }

            public string JobId { get; private set; } = string.Empty;

            public OperationsApplicationRestartResult RequestRestart(string jobId)
            {
                RequestCount++;
                JobId = jobId;
                return new OperationsApplicationRestartResult(true, "application_restart:scheduled");
            }
        }
    }
}
