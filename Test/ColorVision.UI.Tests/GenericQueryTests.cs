using ColorVision.Database;
using SqlSugar;

namespace ColorVision.UI.Tests;

public sealed class GenericQueryTests
{
    [Fact]
    public void DayFilterIncludesFractionalSecondsAndRespectsScopeAndOtherFilters()
    {
        using var db = Open();
        var day = new DateTime(2026, 12, 18);
        db.Insertable(new[]
        {
            new Row { Id = 1, BatchId = 4, SN = "A", CreateDate = day.AddSeconds(-1) },
            new Row { Id = 2, BatchId = 4, SN = "A", CreateDate = day },
            new Row { Id = 3, BatchId = 4, SN = "ABC", CreateDate = day.AddDays(1).AddMilliseconds(-1) },
            new Row { Id = 4, BatchId = 4, SN = "A", CreateDate = day.AddDays(1) },
            new Row { Id = 5, BatchId = 4, SN = "B", CreateDate = day.AddHours(7) },
            new Row { Id = 6, BatchId = 9, SN = "A", CreateDate = day.AddHours(7) }
        }).ExecuteCommand();
        // SqlSugar's single-row and batched writers use different SQLite timestamp precision.
        db.Insertable(new Row { Id = 7, BatchId = 4, SN = "A", CreateDate = day }).ExecuteCommand();
        db.Insertable(new Row { Id = 8, BatchId = 4, SN = "A", CreateDate = day.AddMilliseconds(1) }).ExecuteCommand();
        var rows = new List<Row>();
        var query = new GenericQuery<Row>(db, rows) { CreateBaseQuery = client => client.Queryable<Row>().Where(r => r.BatchId == 4) };
        query.AddPropertyInfo(typeof(Row).GetProperty(nameof(Row.CreateDate))!);
        query.AddPropertyInfo(typeof(Row).GetProperty(nameof(Row.SN))!);
        var date = query.QueryConditions[0];
        date.Operator = QueryOperator.OnDay;
        date.Value = day;
        query.QueryConditions[1].InputText = " A ";
        query.QueryDB();
        Assert.Equal(new[] { 8, 7, 3, 2 }, rows.Select(row => row.Id));

        date.Operator = QueryOperator.Equal;
        query.QueryDB();
        Assert.Equal(new[] { 7, 2 }, rows.Select(row => row.Id));

        date.Value = new QueryDateRange(QueryDatePreset.Custom, day.AddDays(-1), day);
        query.QueryDB();
        Assert.Equal(new[] { 8, 7, 3, 2, 1 }, rows.Select(row => row.Id));
        date.Value = new QueryDateRange(QueryDatePreset.Custom, day.AddDays(1), day);
        Assert.Throws<QueryInputException>(query.QueryDB);
        Assert.Equal(new[] { 8, 7, 3, 2, 1 }, rows.Select(row => row.Id));
    }

    [Fact]
    public void ReusedRelativeDatesFollowTheQueryDayAndDoNotRetainLiveEditors()
    {
        using var db = Open();
        var query = new GenericQuery<Row>(db, []);
        var view = new GenericQueryView(query, new());
        query.AddPropertyInfo(typeof(Row).GetProperty(nameof(Row.CreateDate))!);
        query.AddPropertyInfo(typeof(Row).GetProperty(nameof(Row.BatchId))!);
        query.QueryConditions[0].Value = new QueryDateRange(QueryDatePreset.LastSevenDays);
        query.QueryConditions[1].InputText = "42";
        var state = GenericQuerySessionState.Capture(query);
        query.QueryConditions[1].InputText = "99";
        var key = new QuerySessionKey(typeof(Row), false);
        try
        {
            GenericQuerySessionStore.Remember(key, state);
            GenericQuerySessionStore.Remember(key, state with { Conditions = state.Conditions.ToArray() });
            Assert.Single(GenericQuerySessionStore.Recent(key));
            Assert.Null(GenericQuerySessionStore.Load(key with { IsReadOnly = true }));
            var restored = view.Restore(GenericQuerySessionStore.Load(key)!).ToArray();
            var range = Assert.IsType<QueryDateRange>(restored[0].Value);
            var today = new DateTime(2027, 1, 2);
            Assert.Equal(today.AddDays(-6), range.Resolve(today).Start);
            Assert.Equal(today.AddDays(1), range.Resolve(today.AddDays(1)).End);
            Assert.Equal("42", restored[1].InputText);
            GenericQuerySessionStore.ClearCurrent(key);
            Assert.Null(GenericQuerySessionStore.Load(key));
            Assert.Single(GenericQuerySessionStore.Recent(key));
            for (int i = 1; i <= 9; i++) GenericQuerySessionStore.Remember(key, state with { Count = i });
            GenericQuerySessionStore.Remember(key, state with { Count = 3 });
            Assert.Equal(new[] { 3, 9, 8, 7, 6, 5, 4, 2 }, GenericQuerySessionStore.Recent(key).Select(item => item.Count));
        }
        finally { GenericQuerySessionStore.Clear(key); }
    }

    [Fact]
    public void PreviewUsesTheSameLimitedOrderedReadWithoutRepeatingConversion()
    {
        using var db = Open();
        db.Insertable(Enumerable.Range(1, 35).Select(id => new Row { Id = id, BatchId = 7, CreateDate = DateTime.Today }).ToList()).ExecuteCommand();
        int reads = 0;
        int conversions = 0;
        db.Aop.OnLogExecuting = (sql, _) => { if (sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) reads++; };
        var rows = new List<int>();
        var query = new GenericQuery<Row, int>(db, rows, row => { conversions++; return row.Id; });
        query.QueryConfig.Count = 25;
        QueryCompletedEventArgs? completed = null;
        query.QueryCompleted += (_, args) => completed = args;
        query.QueryDB();

        Assert.Equal(1, reads);
        Assert.Equal(25, conversions);
        Assert.NotNull(completed);
        Assert.Equal(25, completed.ResultCount);
        Assert.Contains("LIMIT", completed.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(rows, db.Ado.SqlQuery<Row>(completed.Sql).Select(r => r.Id));
        Assert.Equal(Enumerable.Range(11, 25).Reverse(), rows);
        Assert.Equal(rows.Take(20), completed.PreviewRows.Cast<Row>().Select(r => r.Id));
    }

    private static SqlSugarClient Open()
    {
        var db = new SqlSugarClient(new ConnectionConfig
        {
            DbType = DbType.Sqlite, ConnectionString = "Data Source=:memory:", IsAutoCloseConnection = false,
            InitKeyType = InitKeyType.Attribute
        });
        db.CodeFirst.InitTables<Row>();
        return db;
    }

    [SugarTable("generic_query_sample")]
    public sealed class Row : IEntity
    {
        [SugarColumn(IsPrimaryKey = true)] public int Id { get; set; }
        [SugarColumn(ColumnName = "batch_id")] public int BatchId { get; set; }
        public string SN { get; set; } = string.Empty;
        [SugarColumn(ColumnName = "create_date")] public DateTime? CreateDate { get; set; }
    }
}
