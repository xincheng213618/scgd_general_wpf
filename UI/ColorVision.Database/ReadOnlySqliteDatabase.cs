using Microsoft.Data.Sqlite;
using SqlSugar;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;

namespace ColorVision.Database
{
    /// <summary>A file-scoped reader. Opening it never runs application schema migration or starts writers.</summary>
    public sealed class ReadOnlySqliteDatabase
    {
        private readonly Dictionary<string, HashSet<string>> _schema = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<Type, string> _selectSqlByEntity = new();
        public string FilePath { get; }
        public string ConnectionString { get; }

        public ReadOnlySqliteDatabase(string filePath)
        {
            FilePath = Path.GetFullPath(filePath);
            if (!File.Exists(FilePath)) throw new FileNotFoundException("找不到现场数据库。", FilePath);
            ConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = FilePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString();
            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            // The fresh temp schema keeps a main table from shadowing the pragma function.
            command.CommandText = """
                SELECT tables.rowid, tables.name, columns.name
                FROM sqlite_master AS tables
                LEFT JOIN temp.pragma_table_info(tables.name, 'main') AS columns
                WHERE tables.type='table'
                ORDER BY tables.rowid
                """;
            using var reader = command.ExecuteReader();
            long previousTableId = 0;
            HashSet<string>? found = null;
            while (reader.Read())
            {
                long tableId = reader.GetInt64(0);
                if (found == null || tableId != previousTableId)
                {
                    found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _schema.Add(reader.GetString(1), found);
                    previousTableId = tableId;
                }
                if (!reader.IsDBNull(2))
                    found.Add(reader.GetString(2));
            }
        }

        public bool HasTable(string table) => _schema.ContainsKey(table);
        public bool HasColumn(string table, string column) => _schema.TryGetValue(table, out var columns) && columns.Contains(column);
        public void RequireColumns(string table, params string[] columns)
        {
            if (!HasTable(table)) throw new InvalidDataException($"现场数据库缺少 {table} 表：{FilePath}");
            string[] missing = columns.Where(column => !HasColumn(table, column)).ToArray();
            if (missing.Length > 0) throw new InvalidDataException($"{table} 缺少必要字段：{string.Join("、", missing)}。未修改数据库。");
        }

        public SqlSugarClient OpenClient()
        {
            var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = ConnectionString, DbType = DbType.Sqlite, IsAutoCloseConnection = false,
            });
            try
            {
                db.Ado.ExecuteCommand("PRAGMA query_only=ON; PRAGMA busy_timeout=5000;");
                return db;
            }
            catch { db.Dispose(); throw; }
        }

        // NULL projections make optional fields from newer application versions unavailable without altering the source.
        public string SelectSql<T>() where T : class, new()
            => _selectSqlByEntity.GetOrAdd(typeof(T), static (type, database) => database.BuildSelectSql(type), this);

        private string BuildSelectSql(Type entityType)
        {
            string table = entityType.GetCustomAttribute<SugarTable>()?.TableName ?? entityType.Name;
            if (!_schema.TryGetValue(table, out var availableColumns)) throw new InvalidDataException($"现场数据库未包含 {table} 表。");
            var columns = entityType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.CanWrite && property.GetIndexParameters().Length == 0)
                .Select(property => (Property: property, Column: property.GetCustomAttribute<SugarColumn>()))
                .Where(item => item.Column?.IsIgnore != true)
                .Select(item => string.IsNullOrEmpty(item.Column?.ColumnName) ? item.Property.Name : item.Column.ColumnName)
                .Select(column => availableColumns.Contains(column) ? Quote(column) : $"NULL AS {Quote(column)}");
            return $"SELECT {string.Join(",", columns)} FROM {Quote(table)}";
        }

        public ISugarQueryable<T> Query<T>(SqlSugarClient db) where T : class, new() => db.SqlQueryable<T>(SelectSql<T>());

        public string? ReadPayload(string table, string idColumn, int id, string legacyColumn, string gzipColumn) =>
            ReadPayloads(table, idColumn, id, (legacyColumn, gzipColumn), null).First;

        /// <summary>Reads two payloads from the same row and read-only snapshot.</summary>
        public (string? First, string? Second) ReadPayloadPair(string table, string idColumn, int id,
            (string Legacy, string Gzip) first, (string Legacy, string Gzip) second) =>
            ReadPayloads(table, idColumn, id, first, second);

        private (string? First, string? Second) ReadPayloads(string table, string idColumn, int id,
            (string Legacy, string Gzip) first, (string Legacy, string Gzip)? second)
        {
            RequireColumns(table, idColumn);
            string columns = PayloadProjection(table, first);
            if (second is { } next)
                columns += ", " + PayloadProjection(table, next);

            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {columns} FROM {Quote(table)} WHERE {Quote(idColumn)}=@id LIMIT 1";
            command.Parameters.AddWithValue("@id", id);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return default;
            return (DecodePayload(reader, 0), second.HasValue ? DecodePayload(reader, 2) : null);
        }

        private string PayloadProjection(string table, (string Legacy, string Gzip) columns)
        {
            string legacy = HasColumn(table, columns.Legacy) ? Quote(columns.Legacy) : "NULL";
            string gzip = HasColumn(table, columns.Gzip) ? Quote(columns.Gzip) : "NULL";
            return $"{gzip}, {legacy}";
        }

        private static string? DecodePayload(SqliteDataReader reader, int column)
        {
            if (!reader.IsDBNull(column) && reader.GetValue(column) is byte[] bytes && bytes.Length > 0)
            {
                using var input = new MemoryStream(bytes, writable: false);
                using var stream = new GZipStream(input, CompressionMode.Decompress);
                using var text = new StreamReader(stream, Encoding.UTF8);
                return text.ReadToEnd();
            }
            return reader.IsDBNull(column + 1) ? null : reader.GetString(column + 1);
        }

        private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
