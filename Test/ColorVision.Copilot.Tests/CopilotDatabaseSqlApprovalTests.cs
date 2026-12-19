using ColorVision.Copilot.Mcp;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotDatabaseSqlApprovalTests
{
    private const string Sql = "UPDATE measurements SET reviewed=1 WHERE id=42";
    private const string TargetA = "server=synthetic-a;port=3306;database=inspection;user id=reviewer;password=synthetic-password-a";
    private const string TargetB = "server=synthetic-b;port=3306;database=inspection;user id=reviewer;password=synthetic-password-b";

    [Fact]
    public async Task IdenticalSqlApprovalsKeepTheirOwnDatabaseTargetDuringExecution()
    {
        var executor = new BoundExecutor(TargetA);
        var service = new CopilotDatabaseSqlService(executor);
        var tool = new CopilotExecuteDatabaseSqlTool(service);
        var coordinator = new CopilotFrameworkApprovalCoordinator();
        var request = Request();
        var input = Input(Sql);
        var first = coordinator.RequestApproval(tool, request, input, "sql-target-a", CancellationToken.None);
        executor.ConnectionString = TargetB;
        var second = coordinator.RequestApproval(tool, request, input, "sql-target-b", CancellationToken.None);
        try
        {
            var reviewContext = new CopilotConfirmationReviewContext(request.ConversationId, request.TaskId, request.WorkspacePath);
            Assert.True(CopilotMcpConfirmationStore.Instance.Approve(first.Action.ActionId, reviewContext, out _));
            Assert.True(CopilotMcpConfirmationStore.Instance.Approve(second.Action.ActionId, reviewContext, out _));

            var rejected = await ExecuteWithActionAsync(tool, request, input, first.Action);
            Assert.False(rejected.Success);
            Assert.Equal(CopilotToolFailureKind.Authorization, rejected.FailureKind);
            Assert.Equal("database_target_changed", rejected.FailureCode);
            Assert.Equal(0, executor.Executions);

            var accepted = await ExecuteWithActionAsync(tool, request, input, second.Action);
            Assert.True(accepted.Success, accepted.ErrorMessage);
            Assert.Equal(1, executor.Executions);
            Assert.Equal(CopilotDatabaseSqlTarget.FromConnectionString(TargetB).Fingerprint, executor.ExecutedTarget);
        }
        finally
        {
            CopilotMcpConfirmationStore.Instance.Cancel(first.Action.ActionId, out _, "SQL test cleanup");
            CopilotMcpConfirmationStore.Instance.Cancel(second.Action.ActionId, out _, "SQL test cleanup");
            await first.Decision;
            await second.Decision;
        }
    }

    [Fact]
    public async Task DriverRejectsTargetDriftBeforeOpeningAConnection()
    {
        var calls = 0;
        var executor = new CopilotMySqlDatabaseSqlExecutor(() => { calls++; return TargetB; });
        Assert.True(CopilotDatabaseSqlPolicy.TryAnalyze(Sql, out var analysis, out var error), error);

        await Assert.ThrowsAsync<CopilotDatabaseTargetChangedException>(() => executor.ExecuteBoundAsync(
            Sql, analysis!, 30, CopilotDatabaseSqlTarget.FromConnectionString(TargetA).Fingerprint, CancellationToken.None));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SensitiveSqlLiteralsAreHiddenAcrossApprovalSurfacesWithoutChangingTheExactBinding()
    {
        const string sql = "UPDATE measurements SET `token`='synthetic-head''synthetic-tail' WHERE id=918273645";
        string[] secrets = ["synthetic-head", "synthetic-tail", "918273645"];
        var tool = new CopilotExecuteDatabaseSqlTool(new CopilotDatabaseSqlService(new BoundExecutor(TargetA)));
        var input = Input(sql);
        var exactBinding = CopilotAgentToolInputExactBinding.Create(input);
        var coordinator = new CopilotFrameworkApprovalCoordinator();
        var handle = coordinator.RequestApproval(tool, Request(), input, "sensitive-sql-" + Guid.NewGuid().ToString("N"), CancellationToken.None);
        try
        {
            var action = handle.Action;
            var surfaces = new[] { action.Description, action.ReviewDetails, action.ArgumentsSummary,
                action.ReviewDisplayText, action.ConfirmActionPayloadJson, JsonSerializer.Serialize(action),
                CopilotMcpConfirmationDecision.BuildApprovalPrompt(action) };
            foreach (var surface in surfaces)
                foreach (var secret in secrets)
                    Assert.DoesNotContain(secret, surface, StringComparison.Ordinal);
            Assert.Contains("measurements", action.ReviewDetails, StringComparison.Ordinal);
            Assert.Contains("<redacted>", action.ReviewDetails, StringComparison.Ordinal);
            Assert.Contains(CopilotDatabaseSqlPolicy.CreateFingerprint(sql), action.ReviewDetails, StringComparison.Ordinal);
            Assert.Equal(exactBinding, CopilotAgentToolInputExactBinding.Create(input));
            foreach (var secret in secrets)
                Assert.Contains(secret, exactBinding, StringComparison.Ordinal);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(exactBinding))).ToLowerInvariant(), action.ArgumentsDigest);
            var altered = Input(sql.Replace(secrets[0], "different-sensitive-value", StringComparison.Ordinal));
            Assert.NotEqual(action.ArgumentsDigest, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CopilotAgentToolInputExactBinding.Create(altered)))).ToLowerInvariant());
        }
        finally
        {
            coordinator.Cancel(handle);
            await handle.Decision;
        }
    }

    private static async Task<CopilotToolResult> ExecuteWithActionAsync(CopilotExecuteDatabaseSqlTool tool, CopilotAgentRequest request, CopilotAgentToolInput input, ConfirmableAction action)
    {
        var coordinator = new CopilotFrameworkApprovalCoordinator();
        Assert.True(coordinator.BeginIfRequired(action.ActionId, request, request.WorkspacePath, action.ArgumentsDigest, action.AgentCallId));
        using var context = CopilotToolInvocationContext.Enter(new CopilotToolInvocation
        {
            Tool = tool, AgentRequest = request, ToolInput = input, CallId = action.AgentCallId,
            ApprovalActionId = action.ActionId, FrameworkApprovalGranted = true,
        });
        var result = await ((ICopilotFrameworkApprovedTool)tool).ExecuteApprovedAsync(request, input, CancellationToken.None);
        coordinator.Complete(action.ActionId, result);
        return result;
    }

    private static CopilotAgentRequest Request() => new()
    {
        ConversationId = "sql-approval-tests", TaskId = "sql-approval-task", Mode = CopilotAgentMode.Auto,
        WorkspacePath = Path.GetFullPath(Path.GetTempPath()), UserText = "修改指定测量数据",
    };

    private static CopilotAgentToolInput Input(string sql, int timeout = 30) => new()
    {
        Arguments = new Dictionary<string, object?> { ["sql"] = sql, ["timeoutSeconds"] = timeout },
    };

    private sealed class BoundExecutor(string connectionString) : ICopilotBoundDatabaseSqlExecutor
    {
        public string ConnectionString { get; set; } = connectionString;
        public int Executions { get; private set; }
        public string ExecutedTarget { get; private set; } = string.Empty;
        public bool IsAvailable => true;
        public CopilotDatabaseSqlTarget CaptureTarget() => CopilotDatabaseSqlTarget.FromConnectionString(ConnectionString);
        public Task<CopilotDatabaseQueryResult> QueryAsync(string sql, int maxRows, int timeoutSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CopilotDatabaseMutationResult> ExecuteAsync(string sql, CopilotDatabaseSqlAnalysis analysis, int timeoutSeconds, CancellationToken cancellationToken) =>
            ExecuteBoundAsync(sql, analysis, timeoutSeconds, string.Empty, cancellationToken);
        public Task<CopilotDatabaseMutationResult> ExecuteBoundAsync(string sql, CopilotDatabaseSqlAnalysis analysis, int timeoutSeconds, string expectedTargetFingerprint, CancellationToken cancellationToken)
        {
            CopilotDatabaseSqlTarget.EnsureMatches(ConnectionString, expectedTargetFingerprint);
            Executions++;
            ExecutedTarget = CaptureTarget().Fingerprint;
            return Task.FromResult(new CopilotDatabaseMutationResult(1, true));
        }
    }
}
