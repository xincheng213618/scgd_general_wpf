using ColorVision.Database;
using SqlSugar;

namespace ColorVision.UI.Tests;

public sealed class ExportMySqlInitTablesTests
{
    [Fact]
    public void SqlSugarTimestampDefaultIsRewrittenAsMySql57ColumnDefinition()
    {
        using var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = "Server=127.0.0.1;Database=unused;User ID=unused",
            DbType = DbType.MySql
        });
        string capturedSql = string.Empty;
        db.Aop.CheckConnectionExecuting = _ => throw new Xunit.Sdk.XunitException("No database may be opened.");
        db.Aop.OnLogExecuting = (sql, _) => { capturedSql = sql; throw new InvalidOperationException("SQL captured before execution."); };

        Assert.ThrowsAny<Exception>(() => db.DbMaintenance.AddDefaultValue("t_scgd_measure_result_sensor", "create_date", "CURRENT_TIMESTAMP"));

        string rewritten = MySqlTableInitializer.RewriteTimestampDefault(capturedSql, (table, column) =>
        {
            Assert.Equal("t_scgd_measure_result_sensor", table);
            Assert.Equal("create_date", column);
            return new MySqlTableInitializer.TimestampColumn("datetime", false, "", "", false);
        });
        Assert.Equal("ALTER TABLE `t_scgd_measure_result_sensor` MODIFY COLUMN `create_date` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP COMMENT ''", rewritten);
    }

    [Theory]
    [InlineData("datetime(3)", false, "on update CURRENT_TIMESTAMP(3)", false, "datetime(3) NOT NULL DEFAULT CURRENT_TIMESTAMP(3) on update CURRENT_TIMESTAMP(3) COMMENT '旧列''s \\\\ 注释\n第二行'")]
    [InlineData("timestamp(6)", true, "", true, "timestamp(6) NULL DEFAULT CURRENT_TIMESTAMP(6) COMMENT '旧列''s \\ 注释\n第二行'")]
    public void TimestampDefaultRewritePreservesExistingColumnAttributes(string type, bool nullable, string extra, bool noBackslashEscapes, string expected)
    {
        const string sql = "ALTER TABLE `t` ALTER COLUMN `created` SET DEFAULT (CURRENT_TIMESTAMP);";
        const string comment = "旧列's \\ 注释\n第二行";
        string rewritten = MySqlTableInitializer.RewriteTimestampDefault(sql, (_, _) =>
            new MySqlTableInitializer.TimestampColumn(type, nullable, extra, comment, noBackslashEscapes));

        Assert.Equal($"ALTER TABLE `t` MODIFY COLUMN `created` {expected}", rewritten);
    }

    [Fact]
    public void TimestampDefaultUsesOriginalSqlWithoutLegacyColumnMetadata()
    {
        const string sql = "ALTER TABLE `t` ALTER COLUMN `created` SET DEFAULT (CURRENT_TIMESTAMP);";

        Assert.Equal(sql, MySqlTableInitializer.RewriteTimestampDefault(sql, (_, _) => null));
    }

    [Theory]
    [InlineData("ALTER TABLE `t` ALTER COLUMN `created` SET DEFAULT CURRENT_TIMESTAMP")]
    [InlineData("ALTER TABLE `t` ALTER COLUMN `text` SET DEFAULT '(CURRENT_TIMESTAMP)'")]
    [InlineData("SELECT 'SET DEFAULT (CURRENT_TIMESTAMP)'")]
    public void UnrelatedSqlDoesNotReadTableDefinition(string sql)
    {
        Assert.Equal(sql, MySqlTableInitializer.RewriteTimestampDefault(sql, (_, _) => throw new InvalidOperationException("Unexpected metadata query.")));
    }

    [Fact]
    public void PerTableFailureContinuesRemainingTablesAndFailsOperation()
    {
        List<Type> attemptedTypes = new();

        AggregateException exception = Assert.Throws<AggregateException>(() =>
            MySqlTableInitializer.InitTableTypes(
                [typeof(FailingTable), typeof(SucceedingTable)],
                type =>
                {
                    attemptedTypes.Add(type);
                    if (type == typeof(FailingTable))
                    {
                        throw new InvalidOperationException("simulated database failure");
                    }
                }));

        Assert.Equal([typeof(FailingTable), typeof(SucceedingTable)], attemptedTypes);
        InvalidOperationException tableFailure = Assert.IsType<InvalidOperationException>(Assert.Single(exception.InnerExceptions));
        Assert.Contains(typeof(FailingTable).FullName!, tableFailure.Message, StringComparison.Ordinal);
        Assert.Equal("simulated database failure", tableFailure.InnerException?.Message);
    }

    [Fact]
    public void SuccessfulTablesCompleteWithoutAggregateFailure()
    {
        List<Type> attemptedTypes = new();

        MySqlTableInitializer.InitTableTypes(
            [typeof(FailingTable), typeof(SucceedingTable)],
            attemptedTypes.Add);

        Assert.Equal([typeof(FailingTable), typeof(SucceedingTable)], attemptedTypes);
    }

    private sealed class FailingTable : IInitTables
    {
    }

    private sealed class SucceedingTable : IInitTables
    {
    }
}
