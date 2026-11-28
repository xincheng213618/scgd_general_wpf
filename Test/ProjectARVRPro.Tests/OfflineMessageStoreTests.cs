using Microsoft.Data.Sqlite;
using ProjectARVRPro.Offline;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class OfflineMessageStoreTests
{
    private static readonly DateTime From = new(2026, 9, 16, 12, 0, 0);
    private static readonly DateTime To = From.AddSeconds(10);

    [Fact]
    public void MqttListUsesTheTimestampOfTheSideThatMatchesTheSelectedRun()
    {
        using var fixture = new MessageDatabase("""
            CREATE TABLE MsgRecord(id INTEGER PRIMARY KEY, SendTime TEXT, ReciveTime TEXT, SendTopic TEXT, MsgID TEXT, SubscribeTopic TEXT);
            INSERT INTO MsgRecord VALUES
                (1,'2026-09-16 11:59:55','2026-09-16 12:00:02','request-a','a','reply-a'),
                (2,'2026-09-16 12:00:03','2026-09-16 12:00:20','request-b','b','reply-b'),
                (3,'2026-09-16 12:00:04','2026-09-16 12:00:05','request-c','c','reply-c'),
                (4,'2026-09-16 12:00:06',NULL,'request-d','d','reply-d'),
                (5,'2026-09-16 11:59:50','2026-09-16 11:59:55','request-e','e','reply-e');
            """);

        var result = new OfflineMessageStore(fixture.Path, socket: false).Query(From, To, 1);

        Assert.Equal(4, result.Count);
        Assert.Equal([1, 2, 3, 4], result.Rows.Select(row => row.Id));
        var response = result.Rows[0];
        Assert.Equal("接收", response.Direction);
        Assert.Equal(From.AddSeconds(2), response.Time);
        Assert.Equal(From.AddSeconds(-5), response.RequestTime);
        Assert.Equal(response.Time, response.ResponseTime);
        Assert.Equal("a", response.Correlation);
        Assert.Equal("reply-a", response.Endpoint);

        var request = result.Rows[1];
        Assert.Equal("发送", request.Direction);
        Assert.Equal(From.AddSeconds(3), request.Time);
        Assert.Equal(request.Time, request.RequestTime);
        Assert.Equal(From.AddSeconds(20), request.ResponseTime);

        Assert.Equal("请求/响应", result.Rows[2].Direction);
        Assert.Equal(From.AddSeconds(4), result.Rows[2].Time);
        Assert.Null(result.Rows[3].ResponseTime);
        Assert.All(result.Rows, row => Assert.InRange(row.Time, From, To));
    }

    [Fact]
    public void MqttSnapshotWithoutResponseTimeStillShowsMatchingRequests()
    {
        using var fixture = new MessageDatabase("""
            CREATE TABLE MsgRecord(id INTEGER PRIMARY KEY, SendTime TEXT, SendTopic TEXT, MsgID TEXT, SubscribeTopic TEXT);
            INSERT INTO MsgRecord VALUES(1,'2026-09-16 12:00:02','request','id','reply');
            """);

        var result = new OfflineMessageStore(fixture.Path, socket: false).Query(From, To, 1);

        Assert.Equal(1, result.Count);
        OfflineMessageRow request = Assert.Single(result.Rows);
        Assert.Equal(From.AddSeconds(2), request.Time);
        Assert.Equal("发送", request.Direction);
        Assert.Null(request.ResponseTime);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(415)]
    public void MqttPagesKeepTheExactCountAtAndBeyondTheEnd(int matches)
    {
        using var fixture = new MessageDatabase($$"""
            CREATE TABLE MsgRecord(id INTEGER PRIMARY KEY, SendTime TEXT, ReciveTime TEXT, SendTopic TEXT, MsgID TEXT, SubscribeTopic TEXT);
            WITH RECURSIVE Numbers(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM Numbers WHERE i<{{matches}})
            INSERT INTO MsgRecord
                SELECT i,
                       CASE i%3 WHEN 0 THEN '2026-09-16 11:59:59' WHEN 1 THEN '2026-09-16 12:00:10' ELSE '2026-09-16 12:00:04' END,
                       CASE i%3 WHEN 0 THEN '2026-09-16 12:00:00' WHEN 1 THEN '2026-09-16 12:00:11' ELSE '2026-09-16 12:00:06' END,
                       'request', 'msg-' || i, 'response'
                FROM Numbers;
            INSERT INTO MsgRecord VALUES(1000,'2026-09-16 12:00:11','2026-09-16 12:00:12','outside','outside','outside');
            """);

        var store = new OfflineMessageStore(fixture.Path, socket: false);
        var first = store.Query(From, To, page: 1);
        var second = store.Query(From, To, page: 2);
        var third = store.Query(From, To, page: 3);
        var pastEnd = store.Query(From, To, page: 4);

        Assert.All(new[] { first, second, third, pastEnd }, result => Assert.Equal(matches, result.Count));
        Assert.Equal(Enumerable.Range(1, 200), first.Rows.Select(row => row.Id));
        Assert.Equal(Enumerable.Range(201, 200), second.Rows.Select(row => row.Id));
        Assert.Equal(Enumerable.Range(401, matches - 400), third.Rows.Select(row => row.Id));
        Assert.Empty(pastEnd.Rows);
        Assert.Equal(["接收", "发送", "请求/响应"], second.Rows.Take(3).Select(row => row.Direction));
        Assert.Equal([From, To, From.AddSeconds(4)], second.Rows.Take(3).Select(row => row.Time));

        var empty = store.Query(From.AddHours(1), To.AddHours(1), page: 1);
        Assert.Equal(0, empty.Count);
        Assert.Empty(empty.Rows);
    }

    private sealed class MessageDatabase : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-arvr-messages-");
        internal string Path { get; }

        internal MessageDatabase(string sql)
        {
            Path = System.IO.Path.Combine(directory.FullName, "MsgRecords.db");
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public void Dispose() => directory.Delete(recursive: true);
    }
}
