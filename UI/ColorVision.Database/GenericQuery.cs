using ColorVision.Common.MVVM;
using ColorVision.Database.Properties;
using log4net;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Database;

public enum QueryOperator
{
    [Description("=")] Equal,
    [Description("<>")] NotEqual,
    [Description(">")] Greater,
    [Description("<")] Less,
    [Description(">=")] GreaterOrEqual,
    [Description("<=")] LessOrEqual,
    [Description("LIKE")] Like,
    OnDay
}

public sealed class QueryCondition
{
    public PropertyInfo? Property { get; set; }
    public QueryOperator Operator { get; set; }
    public object? Value { get; set; }
    public string? InputText { get; set; }
    internal string FieldInputText { get; set; } = string.Empty;
}

public class GenericQueryBaseConfig : ViewModelBase
{
    [Display(Name = "DB_QueryCount", ResourceType = typeof(Resources)), Category("View")]
    public int Count { get => _count; set { _count = value; OnPropertyChanged(); } }
    private int _count = 100;

    [Display(Name = "DB_SortByType", ResourceType = typeof(Resources)), Category("View")]
    public OrderByType OrderByType { get => _orderByType; set { _orderByType = value; OnPropertyChanged(); } }
    private OrderByType _orderByType = OrderByType.Desc;
}

public class QueryCompletedEventArgs : EventArgs
{
    public int ResultCount { get; init; }
    public TimeSpan Elapsed { get; init; }
    public string Sql { get; init; } = string.Empty;
}

public abstract class GenericQueryBase : ViewModelBase
{
    protected static readonly ILog Log = LogManager.GetLogger(typeof(GenericQueryBase));
    public SqlSugarClient Db { get; }
    internal Type EntityType { get; }
    internal IReadOnlyList<KeyValuePair<string, PropertyInfo>> PropertyInfos { get; }
    public GenericQueryBaseConfig QueryConfig { get; } = new();
    public IList<QueryCondition> QueryConditions { get; } = new List<QueryCondition>();
    public string Sql { get => _sql; protected set { _sql = value; OnPropertyChanged(); } }
    private string _sql = string.Empty;

    public RelayCommand DeleteAllCommand { get; }
    public RelayCommand TruncateTableCommand { get; }
    public bool IsReadOnly { get; init; }
    public virtual bool SupportsTruncateTable => true;
    public event EventHandler? PreQuery;
    public event EventHandler<QueryCompletedEventArgs>? QueryCompleted;

    protected GenericQueryBase(SqlSugarClient db, Type entityType)
    {
        Db = db;
        EntityType = entityType;
        PropertyInfos = GenericQueryConditionSupport.GetQueryableProperties(entityType);
        DeleteAllCommand = new RelayCommand(_ => { if (!IsReadOnly) DeleteAll(); }, _ => !IsReadOnly);
        TruncateTableCommand = new RelayCommand(_ => { if (!IsReadOnly) TruncateTable(); }, _ => !IsReadOnly);
    }

    public void AddPropertyInfo(PropertyInfo property)
    {
        // Programmatic date predicates keep exact equality. Only the calendar editor defaults to a whole day.
        QueryConditions.Add(new QueryCondition
        {
            Property = property,
            Operator = property.PropertyType == typeof(string) ? QueryOperator.Like : QueryOperator.Equal
        });
    }

    protected virtual void OnPreQuery() => PreQuery?.Invoke(this, EventArgs.Empty);
    protected virtual void OnQueryCompleted(QueryCompletedEventArgs e) => QueryCompleted?.Invoke(this, e);

    internal static void AddResults<T>(IList<T> target, IEnumerable<T> rows)
    {
        if (target is IQueryResultList<T> batch)
            batch.AddRange(rows);
        else
            foreach (T row in rows) target.Add(row);
    }

    public abstract void QueryDB();
    internal virtual bool RunsQueryInBackground => false;

    internal virtual Task QueryDBAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        QueryDB();
        return Task.CompletedTask;
    }

    public abstract void DeleteAll();
    public abstract void TruncateTable();
}

public class GenericQuery<T>(SqlSugarClient db, IList<T> results)
    : GenericQuery<T, T>(db, results, static row => row) where T : class, IEntity, new();

public class GenericQuery<T, TResult> : GenericQueryBase where T : class, IEntity, new()
{
    public IList<TResult> Results { get; set; }
    /// <summary>Creates a scoped query before editable conditions, sorting, and row limits are applied.</summary>
    public Func<SqlSugarClient, ISugarQueryable<T>>? CreateBaseQuery { get; init; }
    /// <summary>Converts a complete, ordered, limited batch instead of invoking the row converter.</summary>
    public Func<IReadOnlyList<T>, IEnumerable<TResult>>? BatchConverter { get; set; }
    /// <summary>Opts the dialog into background reads and conversion with a fresh, owned client for each query.</summary>
    public Func<SqlSugarClient>? BackgroundQueryClientFactory { get; set; }
    /// <summary>Checks whether a completed background query may replace the current results.</summary>
    public Func<bool>? CanApplyBackgroundResults { get; set; }
    internal override bool RunsQueryInBackground => BackgroundQueryClientFactory != null;
    private readonly Func<T, TResult> _converter;
    private long _backgroundQueryVersion;

    public GenericQuery(SqlSugarClient db, IList<TResult> results, Func<T, TResult> converter) : base(db, typeof(T))
    {
        Results = results;
        _converter = converter;
    }

    private (ISugarQueryable<T> Query, string Sql) BuildQuery(SqlSugarClient db, IReadOnlyList<GenericQueryConditionSupport.CapturedCondition> conditions,
        OrderByType order, int count, bool publishSql)
    {
        var source = CreateBaseQuery is { } createQuery ? createQuery(db) : db.Queryable<T>();
        var query = GenericQueryConditionSupport.ApplyCapturedConditions(source, conditions).OrderBy(row => row.Id, order);
        if (count > 0) query = query.Take(count);
        string sql = query.ToSqlString();
        if (publishSql) Sql = sql;
        Log.InfoFormat("GenericQuery SQL: {0}", sql);
        return (query, sql);
    }

    public override void QueryDB()
    {
        OnPreQuery();
        var stopwatch = Stopwatch.StartNew();
        var conditions = GenericQueryConditionSupport.CaptureConditions(QueryConditions);
        var (query, sql) = BuildQuery(Db, conditions, QueryConfig.OrderByType, QueryConfig.Count, publishSql: true);
        var rows = query.ToList();
        Results.Clear();
        AddResults(Results, BatchConverter is { } batch ? batch(rows) : rows.Select(_converter));
        OnQueryCompleted(new QueryCompletedEventArgs
        {
            Sql = sql, ResultCount = rows.Count, Elapsed = stopwatch.Elapsed
        });
    }

    internal override async Task QueryDBAsync(CancellationToken cancellationToken)
    {
        if (BackgroundQueryClientFactory is not { } createDb)
        {
            await base.QueryDBAsync(cancellationToken);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        long version = Interlocked.Increment(ref _backgroundQueryVersion);
        OnPreQuery();
        var stopwatch = Stopwatch.StartNew();
        var conditions = GenericQueryConditionSupport.CaptureConditions(QueryConditions);
        var order = QueryConfig.OrderByType;
        int count = QueryConfig.Count;
        var batchConverter = BatchConverter;
        var canApplyResults = CanApplyBackgroundResults;
        IList<TResult> output = Results;

        var result = await Task.Run(async () =>
        {
            string stage = "read";
            var materialized = new List<TResult>();
            try
            {
                using var db = createDb();
                cancellationToken.ThrowIfCancellationRequested();
                var (query, sql) = BuildQuery(db, conditions, order, count, publishSql: false);
                var rows = await query.ToListAsync(cancellationToken);
                long readMs = stopwatch.ElapsedMilliseconds;
                Log.InfoFormat("GenericQuery {0} read {1} rows in {2} ms.", typeof(T).Name, rows.Count, readMs);
                cancellationToken.ThrowIfCancellationRequested();

                stage = "convert";
                materialized.EnsureCapacity(rows.Count);
                var converted = batchConverter is { } batch ? batch(rows) : rows.Select(_converter);
                using var items = converted.GetEnumerator();
                while (version == Volatile.Read(ref _backgroundQueryVersion))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!items.MoveNext()) break;
                    materialized.Add(items.Current);
                }
                Log.InfoFormat("GenericQuery {0} converted {1} rows in {2} ms.", typeof(T).Name, materialized.Count, stopwatch.ElapsedMilliseconds - readMs);
                return (Sql: sql, RowCount: rows.Count, Converted: materialized);
            }
            catch (OperationCanceledException)
            {
                Log.InfoFormat("GenericQuery {0} canceled during {1} after {2} ms.", typeof(T).Name, stage, stopwatch.ElapsedMilliseconds);
                throw;
            }
            catch (Exception error)
            {
                Log.Error($"GenericQuery {typeof(T).Name} failed during {stage} after {stopwatch.ElapsedMilliseconds} ms, converted {materialized.Count} rows.", error);
                throw;
            }
        }, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (version != _backgroundQueryVersion || !ReferenceEquals(output, Results)) return;
        if (canApplyResults?.Invoke() == false) throw new OperationCanceledException();
        Sql = result.Sql;
        output.Clear();
        AddResults(output, result.Converted);
        OnQueryCompleted(new QueryCompletedEventArgs
        {
            Sql = Sql, ResultCount = result.RowCount, Elapsed = stopwatch.Elapsed
        });
    }

    public override void DeleteAll()
    {
        if (IsReadOnly) return;
        var tableName = Db.EntityMaintenance.GetTableName<T>();
        Db.Deleteable<T>().ExecuteCommand();
        Log.InfoFormat("Delete all rows from {0}", tableName);
    }

    public override void TruncateTable()
    {
        if (IsReadOnly) return;
        var tableName = Db.EntityMaintenance.GetTableName<T>();
        Db.Ado.ExecuteCommand($"TRUNCATE TABLE {tableName}");
        Log.InfoFormat("Truncate table {0}", tableName);
    }
}
