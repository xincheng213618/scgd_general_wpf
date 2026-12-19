namespace ColorVision.Copilot.Tests;

public sealed class CopilotDatabaseSqlPolicyTests
{
    [Fact]
    public void ReadOnlyQueriesRejectRowLockingStatements()
    {
        var accepted = CopilotDatabaseSqlPolicy.TryAnalyze("SELECT id FROM users FOR UPDATE", out var analysis, out _);

        Assert.False(accepted);
        Assert.Null(analysis);
    }

    [Fact]
    public void ReadOnlyQueriesRejectSessionStateSideEffects()
    {
        var accepted = CopilotDatabaseSqlPolicy.TryAnalyze("SELECT @user_id := id FROM users", out var analysis, out _);

        Assert.False(accepted);
        Assert.Null(analysis);
    }

    [Fact]
    public async Task CompleteQueryOutputReportsDisplayedRowsAndPreservesRedaction()
    {
        IReadOnlyList<string>[] rows = [["1", "first\nsecond\tlast", "must-not-be-disclosed"]];

        var result = await QueryAsync(new CopilotDatabaseQueryResult(["id", "note", "password"], rows, false));

        Assert.True(result.Success);
        Assert.Contains("rows_displayed: 1", result.Content, StringComparison.Ordinal);
        Assert.Empty(result.PartialResultMessage);
        Assert.DoesNotContain("must-not-be-disclosed", result.Content, StringComparison.Ordinal);
        Assert.Contains("first second last\t<redacted>", result.Content, StringComparison.Ordinal);
    }

    private static Task<CopilotToolResult> QueryAsync(CopilotDatabaseQueryResult queryResult)
    {
        var service = new CopilotDatabaseSqlService(new QueryResultExecutor(queryResult));
        return service.QueryAsync(new CopilotAgentToolInput
        {
            Arguments = new Dictionary<string, object?> { ["sql"] = "SELECT id FROM measurements" },
        }, CancellationToken.None);
    }

    private sealed class QueryResultExecutor(CopilotDatabaseQueryResult result) : ICopilotDatabaseSqlExecutor
    {
        public bool IsAvailable => true;

        public Task<CopilotDatabaseQueryResult> QueryAsync(string sql, int maxRows, int timeoutSeconds, CancellationToken cancellationToken) => Task.FromResult(result);

        public Task<CopilotDatabaseMutationResult> ExecuteAsync(string sql, CopilotDatabaseSqlAnalysis analysis, int timeoutSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
