using SqlSugar;
using Microsoft.Data.Sqlite;
using System.IO;

namespace ColorVision.UI.Desktop.Download
{
    internal sealed class DownloadTaskStore
    {
        private readonly string _dbPath;

        public DownloadTaskStore(string dbPath)
        {
            _dbPath = dbPath;
        }

        public static SqlSugarClient CreateDbClient(string dbPath)
        {
            return new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={dbPath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                InitKeyType = InitKeyType.Attribute
            });
        }

        public void Initialize()
        {
            using var db = CreateDbClient(_dbPath);
            db.CodeFirst.InitTables<DownloadEntry>();
            foreach (var entry in db.Queryable<DownloadEntry>().Where(x => x.Authorization != null).ToList())
            {
                if (entry.Authorization!.StartsWith("dpapi:", StringComparison.Ordinal)) continue;
                string? protectedValue = DownloadAuthorization.Encode(DownloadAuthorization.Decode(entry.Authorization));
                db.Updateable<DownloadEntry>().SetColumns(x => x.Authorization == protectedValue).Where(x => x.Id == entry.Id).ExecuteCommand();
            }
        }

        internal static bool IsPathProtectedFromCleanup(string dbPath, string filePath)
        {
            try
            {
                if ((File.GetAttributes(dbPath) & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            // Do not create a database, migrate its schema, or instantiate the download daemon during a scan.
            using var connection = CreateReadOnlyConnection(dbPath);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT SavePath FROM DownloadEntry WHERE Status IN (0, 1, 3, 4)";
            using var reader = command.ExecuteReader();
            string normalizedPath = Path.GetFullPath(filePath);
            while (reader.Read())
            {
                if (!reader.IsDBNull(0) && string.Equals(Path.GetFullPath(reader.GetString(0)), normalizedPath, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static SqliteConnection CreateReadOnlyConnection(string dbPath) => new(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1,
            }.ToString());

        internal static IReadOnlyList<DownloadEntry> ReadCompletedApplicationPackages(string dbPath)
        {
            if (!File.Exists(dbPath) || File.GetAttributes(dbPath).HasFlag(FileAttributes.ReparsePoint))
                return [];

            using var connection = CreateReadOnlyConnection(dbPath);
            connection.Open();
            using var command = connection.CreateCommand();
            // An older installation may not have migrated the two hash columns yet.
            command.CommandText = "PRAGMA table_info(DownloadEntry)";
            HashSet<string> columns = new(StringComparer.OrdinalIgnoreCase);
            using (var schema = command.ExecuteReader())
                while (schema.Read()) columns.Add(schema.GetString(1));
            if (columns.Count == 0) return [];

            command.CommandText = $"""
                SELECT Id, SavePath, TotalBytes, DownloadedBytes, CreateTime,
                       {(columns.Contains("ContentSha256") ? "ContentSha256" : "NULL")},
                       {(columns.Contains("ExpectedSha256") ? "ExpectedSha256" : "NULL")}
                FROM DownloadEntry
                WHERE Status = $completed AND (SavePath LIKE '%.cvx' OR SavePath LIKE '%.exe')
                ORDER BY CreateTime DESC, Id DESC
                """;
            command.Parameters.AddWithValue("$completed", (int)DownloadStatus.Completed);
            using var reader = command.ExecuteReader();
            List<DownloadEntry> entries = [];
            while (reader.Read())
            {
                entries.Add(new DownloadEntry
                {
                    Id = reader.GetInt32(0),
                    Status = (int)DownloadStatus.Completed,
                    SavePath = reader.GetString(1),
                    TotalBytes = reader.GetInt64(2),
                    DownloadedBytes = reader.GetInt64(3),
                    CreateTime = reader.GetDateTime(4),
                    ContentSha256 = reader.IsDBNull(5) ? null : reader.GetString(5),
                    ExpectedSha256 = reader.IsDBNull(6) ? null : reader.GetString(6)
                });
            }
            return entries;
        }

        public List<DownloadEntry> GetIncompleteEntries()
        {
            using var db = CreateDbClient(_dbPath);
            return db.Queryable<DownloadEntry>()
                .Where(x => x.Status == (int)DownloadStatus.Waiting || x.Status == (int)DownloadStatus.Downloading)
                .ToList();
        }

        public int Insert(DownloadEntry entry)
        {
            using var db = CreateDbClient(_dbPath);
            return db.Insertable(entry).ExecuteReturnIdentity();
        }

        public List<string> GetPendingPaths()
        {
            using var db = CreateDbClient(_dbPath);
            return db.Queryable<DownloadEntry>().Where(x => x.Status == 0 || x.Status == 1 || x.Status == 3 || x.Status == 4).Select(x => x.SavePath).ToList();
        }

        public List<DownloadEntry> GetEntries(int[] ids)
        {
            using var db = CreateDbClient(_dbPath);
            return db.Queryable<DownloadEntry>().Where(x => ids.Contains(x.Id)).ToList();
        }

        public int[] GetRecordIds(bool completedOnly)
        {
            using var db = CreateDbClient(_dbPath);
            var query = db.Queryable<DownloadEntry>();
            if (completedOnly)
                query = query.Where(entry => entry.Status == (int)DownloadStatus.Completed || entry.Status == (int)DownloadStatus.FileDeleted);
            return query.OrderBy(entry => entry.Id).Select(entry => entry.Id).ToList().ToArray();
        }

        public void UpdateContentHash(int id, string hash)
        {
            using var db = CreateDbClient(_dbPath);
            db.Updateable<DownloadEntry>().SetColumns(x => x.ContentSha256 == hash).Where(x => x.Id == id).ExecuteCommand();
        }

        public List<DownloadEntry> LoadRecent(int limit)
        {
            using var db = CreateDbClient(_dbPath);
            return db.Queryable<DownloadEntry>().OrderByDescending(x => x.CreateTime).OrderByDescending(x => x.Id).Take(limit).ToList();
        }

        public void UpdatePath(int id, string path, string fileName)
        {
            using var db = CreateDbClient(_dbPath);
            db.Updateable<DownloadEntry>().SetColumns(x => x.SavePath == path).SetColumns(x => x.FileName == fileName).Where(x => x.Id == id).ExecuteCommand();
        }

        public List<DownloadEntry> GetCompletedEntriesByUrl(string url)
        {
            using var db = CreateDbClient(_dbPath);
            return db.Queryable<DownloadEntry>()
                .Where(x => x.Status == (int)DownloadStatus.Completed && x.Url == url)
                .OrderByDescending(x => x.CompleteTime)
                .ToList();
        }

        public void DeleteMany(int[] ids)
        {
            using var db = CreateDbClient(_dbPath);
            db.Deleteable<DownloadEntry>().In(ids).ExecuteCommand();
        }

        public void UpdateStatus(int id, DownloadStatus status, string? errorMessage = null)
        {
            using var db = CreateDbClient(_dbPath);
            db.Updateable<DownloadEntry>()
                .SetColumns(x => x.Status == (int)status)
                .SetColumns(x => x.ErrorMessage == errorMessage)
                .Where(x => x.Id == id)
                .ExecuteCommand();
        }

        public void UpdateBytes(int id, long totalBytes, long downloadedBytes)
        {
            using var db = CreateDbClient(_dbPath);
            db.Updateable<DownloadEntry>()
                .SetColumns(x => x.TotalBytes == totalBytes)
                .SetColumns(x => x.DownloadedBytes == downloadedBytes)
                .Where(x => x.Id == id)
                .ExecuteCommand();
        }

        public void UpdateFileName(int id, string fileName)
        {
            using var db = CreateDbClient(_dbPath);
            db.Updateable<DownloadEntry>()
                .SetColumns(x => x.FileName == fileName)
                .Where(x => x.Id == id)
                .ExecuteCommand();
        }

        public void MarkCompleted(int id, long totalBytes, long downloadedBytes, DateTime completeTime)
        {
            using var db = CreateDbClient(_dbPath);
            db.Updateable<DownloadEntry>()
                .SetColumns(x => x.Status == (int)DownloadStatus.Completed)
                .SetColumns(x => x.TotalBytes == totalBytes)
                .SetColumns(x => x.DownloadedBytes == downloadedBytes)
                .SetColumns(x => x.CompleteTime == completeTime)
                .Where(x => x.Id == id)
                .ExecuteCommand();
        }
    }
}
