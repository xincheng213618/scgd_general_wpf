using ColorVision.Database;
using Microsoft.Data.Sqlite;
using SqlSugar;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class ReadOnlySqliteDatabaseTests
{
    [Fact]
    public void SelectProjectionsKeepCompatibleAndModernSchemasSeparate()
    {
        string legacyPath = Path.GetTempFileName();
        string currentPath = Path.GetTempFileName();
        try
        {
            var legacy = CreateDatabase(legacyPath, "CREATE TABLE Results (Id INTEGER, source_name TEXT); INSERT INTO Results VALUES (1, '旧记录');");
            var current = CreateDatabase(currentPath, "CREATE TABLE Results (Id INTEGER, source_name TEXT, Count INTEGER); INSERT INTO Results VALUES (2, '新记录', 7);");
            Parallel.For(0, 16, _ =>
            {
                Assert.Contains("NULL AS \"Count\"", legacy.SelectSql<ResultRow>(), StringComparison.Ordinal);
                Assert.DoesNotContain("NULL AS", current.SelectSql<ResultRow>(), StringComparison.Ordinal);
            });

            using SqlSugarClient legacyClient = legacy.OpenClient();
            using SqlSugarClient currentClient = current.OpenClient();
            ResultRow legacyRow = Assert.Single(legacy.Query<ResultRow>(legacyClient).ToList());
            ResultRow currentRow = Assert.Single(current.Query<ResultRow>(currentClient).ToList());
            Assert.Equal("旧记录", legacyRow.Name);
            Assert.Null(legacyRow.Count);
            Assert.Equal("新记录", currentRow.Name);
            Assert.Equal(7, currentRow.Count);
            Assert.DoesNotContain(nameof(ResultRow.DisplayOnly), current.SelectSql<ResultRow>(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(legacyPath);
            File.Delete(currentPath);
        }
    }

    private static ReadOnlySqliteDatabase CreateDatabase(string filePath, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = filePath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
        return new ReadOnlySqliteDatabase(filePath);
    }

    [SugarTable("Results")]
    public sealed class ResultRow
    {
        public int Id { get; set; }
        [SugarColumn(ColumnName = "source_name")]
        public string? Name { get; set; }
        public int? Count { get; set; }
        [SugarColumn(IsIgnore = true)]
        public string? DisplayOnly { get; set; }
    }
}
