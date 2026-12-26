using ColorVision.Database;

namespace ColorVision.UI.Tests;

public class BatchExecuteNonQueryTests
{
    [Fact]
    public void SecondStatementFailureRollsBackStopsTheBatchAndDoesNotExposePartialCountOrSql()
    {
        const string secret = "UserPwd=do-not-log";
        var executor = new FakeBatchSqlExecutor([4, new InvalidOperationException($"failed SQL: {secret}"), 9]);

        BatchExecuteNonQueryException exception = ExecuteFailure($"first; INSERT {secret}; third;", executor);

        Assert.Equal(BatchExecutionStage.ExecuteStatement, exception.Stage);
        Assert.Equal(2, exception.StatementIndex);
        Assert.Equal(nameof(InvalidOperationException), exception.FailureType);
        Assert.Equal(["first", $"INSERT {secret}"], executor.ExecutedStatements);
        Assert.Equal(1, executor.RollbackCount);
        Assert.Equal(0, executor.CommitCount);
        Assert.Equal(1, executor.DisposeCount);
        Assert.DoesNotContain(secret, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, exception.GetDiagnosticSummary(), StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        Assert.Null(typeof(BatchExecuteNonQueryException).GetProperty("SqlStatement"));
        Assert.Null(typeof(BatchExecuteNonQueryException).GetProperty("AffectedRowsBeforeRollback"));
    }

    [Fact]
    public void RollbackFailurePreservesTheStatementFailureAsPrimary()
    {
        var executor = new FakeBatchSqlExecutor([new InvalidOperationException("primary SQL secret")])
        {
            RollbackFailure = new ApplicationException("rollback secret")
        };

        BatchExecuteNonQueryException exception = ExecuteFailure("secret statement;", executor);

        Assert.Equal(BatchExecutionStage.ExecuteStatement, exception.Stage);
        Assert.Equal(1, exception.StatementIndex);
        Assert.Equal(nameof(InvalidOperationException), exception.FailureType);
        Assert.Equal(nameof(ApplicationException), exception.RollbackFailureType);
        Assert.NotNull(exception.RollbackErrorCode);
        Assert.Equal(1, executor.RollbackCount);
        Assert.DoesNotContain("primary SQL secret", exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("rollback secret", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SuccessfulBatchCommitsDisposesAndReturnsTheTotalAffectedRows()
    {
        var executor = new FakeBatchSqlExecutor([2, 3, 5]);

        int count = MySqlControl.BatchExecuteNonQuery(" first ; second; ; third ", () => executor);

        Assert.Equal(10, count);
        Assert.Equal(["first", "second", "third"], executor.ExecutedStatements);
        Assert.Equal(1, executor.BeginCount);
        Assert.Equal(1, executor.CommitCount);
        Assert.Equal(0, executor.RollbackCount);
        Assert.Equal(1, executor.DisposeCount);
    }

    private static BatchExecuteNonQueryException ExecuteFailure(string sqlBatch, FakeBatchSqlExecutor executor)
    {
        return Assert.Throws<BatchExecuteNonQueryException>(() => MySqlControl.BatchExecuteNonQuery(sqlBatch, () => executor));
    }
}

internal sealed class FakeBatchSqlExecutor : IBatchSqlExecutor
{
    private readonly Queue<object> _outcomes;

    public FakeBatchSqlExecutor(IEnumerable<object>? outcomes = null)
    {
        _outcomes = new Queue<object>(outcomes ?? []);
    }

    public Exception? BeginFailure { get; init; }

    public Exception? CommitFailure { get; init; }

    public Exception? RollbackFailure { get; init; }

    public Exception? DisposeFailure { get; init; }

    public List<string> ExecutedStatements { get; } = [];

    public int BeginCount { get; private set; }

    public int CommitCount { get; private set; }

    public int RollbackCount { get; private set; }

    public int DisposeCount { get; private set; }

    public void BeginTransaction()
    {
        BeginCount++;
        if (BeginFailure != null)
            throw BeginFailure;
    }

    public int ExecuteNonQuery(string sql)
    {
        ExecutedStatements.Add(sql);
        object outcome = _outcomes.Dequeue();
        if (outcome is Exception exception)
            throw exception;

        return (int)outcome;
    }

    public void CommitTransaction()
    {
        CommitCount++;
        if (CommitFailure != null)
            throw CommitFailure;
    }

    public void RollbackTransaction()
    {
        RollbackCount++;
        if (RollbackFailure != null)
            throw RollbackFailure;
    }

    public void Dispose()
    {
        DisposeCount++;
        if (DisposeFailure != null)
            throw DisposeFailure;
    }
}
