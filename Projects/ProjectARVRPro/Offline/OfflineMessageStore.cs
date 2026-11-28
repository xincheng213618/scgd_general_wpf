using ColorVision.Database;
using Microsoft.Data.Sqlite;
using SqlSugar;

namespace ProjectARVRPro.Offline;

public sealed class OfflineMessageRow
{
    public int Id { get; set; }
    public DateTime Time { get; set; }
    public DateTime? RequestTime { get; set; }
    public DateTime? ResponseTime { get; set; }
    public string Direction { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Correlation { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
}

public sealed class OfflineMessageStore
{
    private const int PageSize = 200;
    private readonly ReadOnlySqliteDatabase _database;
    private readonly bool _socket;
    public OfflineMessageStore(string path, bool socket)
    {
        _database = new ReadOnlySqliteDatabase(path);
        _socket = socket;
        _database.RequireColumns(socket ? "SocketMessage" : "MsgRecord", "id", socket ? "MessageTime" : "SendTime");
    }

    public (IReadOnlyList<OfflineMessageRow> Rows, int Count) Query(DateTime from, DateTime to, int page)
    {
        if (page < 1 || to < from) throw new ArgumentOutOfRangeException(nameof(page));
        using var db = _database.OpenClient();
        string table = _socket ? "SocketMessage" : "MsgRecord";
        string filter;
        string projection;
        if (_socket)
        {
            filter = "MessageTime BETWEEN @From AND @To";
            projection = "id AS Id, MessageTime AS Time, CASE Direction WHEN 0 THEN '接收' ELSE '发送' END AS Direction, EventName AS Name, MsgID AS Correlation, ClientEndPoint AS Endpoint";
        }
        else
        {
            string responseTime = _database.HasColumn(table, "ReciveTime") ? "ReciveTime" : "NULL";
            const string requestInRange = "(SendTime BETWEEN @From AND @To)";
            string responseInRange = $"({responseTime} BETWEEN @From AND @To)";
            filter = $"{requestInRange} OR {responseInRange}";
            projection = $"""
                id AS Id, CASE WHEN {requestInRange} THEN SendTime ELSE {responseTime} END AS Time,
                SendTime AS RequestTime, {responseTime} AS ResponseTime,
                CASE WHEN {requestInRange} AND {responseInRange} THEN '请求/响应'
                     WHEN {requestInRange} THEN '发送' ELSE '接收' END AS Direction,
                SendTopic AS Name, MsgID AS Correlation, SubscribeTopic AS Endpoint
                """;
        }
        int skip = checked((page - 1) * PageSize);
        SugarParameter[] parameters = [new("@From", from), new("@To", to), new("@Skip", skip)];
        string countSql = $"SELECT COUNT(*) FROM {table} WHERE {filter}";
        string orderedSql = $"SELECT {projection} FROM {table} WHERE {filter} ORDER BY Id";
        if (_socket)
        {
            int count = db.Ado.GetInt(countSql, parameters);
            return (db.Ado.SqlQuery<OfflineMessageRow>($"{orderedSql} LIMIT {PageSize} OFFSET @Skip", parameters), count);
        }

        db.Ado.Transaction = ((SqliteConnection)db.Ado.Connection).BeginTransaction(deferred: true);
        try
        {
            var rows = db.Ado.SqlQuery<OfflineMessageRow>($"{orderedSql} LIMIT {PageSize + 1} OFFSET @Skip", parameters);
            // A short page gives the exact total unless an empty page skipped beyond the end.
            bool reachedEnd = rows.Count <= PageSize && (skip == 0 || rows.Count > 0);
            int count = reachedEnd ? checked(skip + rows.Count) : db.Ado.GetInt(countSql, parameters);
            if (rows.Count > PageSize)
                rows.RemoveAt(PageSize);
            db.Ado.CommitTran();
            return (rows, count);
        }
        catch
        {
            db.Ado.RollbackTran();
            throw;
        }
    }

    public string LoadPayload(int id) => _socket
        ? _database.ReadPayload("SocketMessage", "id", id, "Content", "ContentGzip") ?? "该消息没有正文。"
        : "请求：\n" + _database.ReadPayload("MsgRecord", "id", id, "MsgSendJson", "MsgSendJsonGzip")
            + "\n\n响应：\n" + _database.ReadPayload("MsgRecord", "id", id, "MsgReturnJson", "MsgReturnJsonGzip");
}
