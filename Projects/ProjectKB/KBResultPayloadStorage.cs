using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using SqlSugar;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Data;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace ProjectKB
{
    /// <summary>
    /// Stores large result details outside the normal SqlSugar entity mapping.
    /// Items and Recipe snapshots deliberately use independent columns so either
    /// payload can evolve or be inspected without loading the other one.
    /// </summary>
    internal static class KBResultPayloadStorage
    {
        private static readonly object DatabaseMaintenanceGate = new();
        private static readonly JsonSerializerSettings StoredItemsJsonSettings = new() { ContractResolver = new StoredItemsContractResolver() };
        private static readonly Encoding PayloadUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        internal const string TableName = "KBItemMaster";
        internal const string LegacyItemsColumnName = "ItemsJson";
        internal const string ResultPayloadColumnName = "ResultPayloadGzip";
        internal const string RecipeSnapshotColumnName = "RecipeSnapshotGzip";

        internal static T RunDatabaseMaintenance<T>(Func<T> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (DatabaseMaintenanceGate)
                return action();
        }

        internal static void RunDatabaseMaintenance(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (DatabaseMaintenanceGate)
                action();
        }

        public static void EnsureSchema(SqlSugarClient db)
        {
            ArgumentNullException.ThrowIfNull(db);
            EnsureColumn(db, ResultPayloadColumnName, "BLOB");
            EnsureColumn(db, RecipeSnapshotColumnName, "BLOB");
        }

        public static void SaveResult(SqlSugarClient db, KBItemMaster item)
        {
            ArgumentNullException.ThrowIfNull(db);
            ArgumentNullException.ThrowIfNull(item);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(item.Id);

            byte[]? resultPayload = CompressJson(CreateResultPayload(item.Items), StoredItemsJsonSettings);
            byte[]? recipeSnapshotPayload = item.RecipeSnapshot is { } recipe ? CompressJson(recipe) : null;

            int updatedRows = db.Ado.ExecuteCommand(
                $"UPDATE \"{TableName}\" SET \"{ResultPayloadColumnName}\" = @result, \"{RecipeSnapshotColumnName}\" = @recipe WHERE \"Id\" = @id;",
                new SugarParameter("@result", resultPayload ?? (object)DBNull.Value, System.Data.DbType.Binary),
                new SugarParameter("@recipe", recipeSnapshotPayload ?? (object)DBNull.Value, System.Data.DbType.Binary),
                new SugarParameter("@id", item.Id));
            if (updatedRows != 1)
                throw new InvalidOperationException(DisplayText.Format($"未能保存检测记录 {item.Id} 的按键明细及 Recipe 快照，数据库报告更新 {updatedRows} 行。"));

            item.IsResultPayloadLoaded = true;
        }

        public static void LoadResult(SqlSugarClient db, KBItemMaster item)
        {
            ArgumentNullException.ThrowIfNull(db);
            ArgumentNullException.ThrowIfNull(item);
            if (item.IsResultPayloadLoaded)
                return;

            if (item.Id <= 0)
            {
                item.IsResultPayloadLoaded = true;
                return;
            }

            DataTable table = db.Ado.GetDataTable(
                $"SELECT \"{ResultPayloadColumnName}\", \"{RecipeSnapshotColumnName}\", \"{LegacyItemsColumnName}\" " +
                $"FROM \"{TableName}\" WHERE \"Id\" = @id LIMIT 1;",
                new SugarParameter("@id", item.Id));
            if (table.Rows.Count == 0)
            {
                item.IsResultPayloadLoaded = true;
                return;
            }

            DataRow row = table.Rows[0];
            string? resultPayloadJson = Decompress(ReadBytes(row[ResultPayloadColumnName]));
            ObservableCollection<KBItem> items;
            try
            {
                if (!string.IsNullOrEmpty(resultPayloadJson))
                {
                    items = DeserializeResultPayload(resultPayloadJson);
                }
                else
                {
                    string? legacyItemsJson = ReadText(row[LegacyItemsColumnName]);
                    items = string.IsNullOrEmpty(legacyItemsJson)
                        ? new ObservableCollection<KBItem>()
                        : RequireValidItems(DeserializeLegacyItems(legacyItemsJson) ?? new());
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(DisplayText.Format($"检测记录 {item.Id} 的按键明细无法读取：{ex.Message}"), ex);
            }

            string? recipeSnapshotJson = Decompress(ReadBytes(row[RecipeSnapshotColumnName]));
            KBRecipeSnapshot? recipeSnapshot = string.IsNullOrWhiteSpace(recipeSnapshotJson)
                ? null
                : JsonConvert.DeserializeObject<KBRecipeSnapshot>(recipeSnapshotJson);
            item.Items = items;
            item.RecipeSnapshot = recipeSnapshot;
            item.IsResultPayloadLoaded = true;
        }

        public static KBRecipeSnapshot? LoadRecipeSnapshot(SqlSugarClient db, int id)
        {
            ArgumentNullException.ThrowIfNull(db);
            if (id <= 0)
                return null;

            DataTable table = db.Ado.GetDataTable(
                $"SELECT \"{RecipeSnapshotColumnName}\" FROM \"{TableName}\" WHERE \"Id\" = @id LIMIT 1;",
                new SugarParameter("@id", id));
            if (table.Rows.Count == 0)
                return null;

            string? json = Decompress(ReadBytes(table.Rows[0][RecipeSnapshotColumnName]));
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonConvert.DeserializeObject<KBRecipeSnapshot>(json);
        }

        internal static byte[]? Compress(string? json)
        {
            if (string.IsNullOrEmpty(json))
                return null;

            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(json);
                gzip.Write(utf8, 0, utf8.Length);
            }
            return output.ToArray();
        }

        private static byte[]? CompressJson(object value, JsonSerializerSettings? settings = null)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            using (var writer = new StreamWriter(gzip, PayloadUtf8, leaveOpen: true))
            using (var json = new JsonTextWriter(writer) { CloseOutput = false })
            {
                JsonSerializer.CreateDefault(settings).Serialize(json, value);
            }
            return output.Length == 0 ? null : output.ToArray();
        }

        internal static string? Decompress(byte[]? payload)
        {
            if (payload == null || payload.Length == 0)
                return null;

            using var input = new MemoryStream(payload, writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);

            // The gzip trailer gives the last member's UTF-8 byte count, which is only a buffer-size hint.
            const int maxPooledCharacters = 256 * 1024;
            uint utf8Length = payload.Length >= sizeof(uint)
                ? BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(payload.Length - sizeof(uint)))
                : 0;
            if (utf8Length == 0 || utf8Length > maxPooledCharacters)
                return reader.ReadToEnd();

            char[] buffer = ArrayPool<char>.Shared.Rent((int)utf8Length);
            try
            {
                int count = reader.ReadBlock(buffer, 0, buffer.Length);
                if (count < buffer.Length || reader.Peek() < 0)
                    return new string(buffer, 0, count);

                return string.Concat(buffer.AsSpan(0, count), reader.ReadToEnd().AsSpan());
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer, clearArray: true);
            }
        }

        internal static string SerializeResultPayload(IEnumerable<KBItem> items)
            => JsonConvert.SerializeObject(CreateResultPayload(items), StoredItemsJsonSettings);

        private static KBResultPayload CreateResultPayload(IEnumerable<KBItem> items)
        {
            ArgumentNullException.ThrowIfNull(items);
            return new KBResultPayload
            {
                Items = RequireValidItems(new ObservableCollection<KBItem>(items)),
            };
        }

        internal static ObservableCollection<KBItem> DeserializeResultPayload(string json)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(json);
            KBResultPayload payload = JsonConvert.DeserializeObject<KBResultPayload>(json, StoredItemsJsonSettings)
                ?? throw new InvalidDataException("KB 结果载荷为空。");
            if (payload.SchemaVersion <= 0 || payload.SchemaVersion > KBResultPayload.CurrentSchemaVersion)
                throw new InvalidDataException($"不支持的 KB 结果载荷版本：{payload.SchemaVersion}。");
            return RequireValidItems(payload.Items ?? new());
        }

        internal static ObservableCollection<KBItem>? DeserializeLegacyItems(string json) =>
            JsonConvert.DeserializeObject<ObservableCollection<KBItem>>(json, StoredItemsJsonSettings);

        internal static string? GetInvalidItemsReason(IEnumerable<KBItem>? items) =>
            items == null || items.Any(item => item is null)
                ? DisplayText.Get("该检测记录包含空的按键明细，请修复记录后重试。")
                : null;

        private static ObservableCollection<KBItem> RequireValidItems(ObservableCollection<KBItem> items)
        {
            if (GetInvalidItemsReason(items) is string reason)
                throw new InvalidDataException(reason);
            return items;
        }

        private static void EnsureColumn(SqlSugarClient db, string columnName, string sqliteType)
        {
            DataTable columns = db.Ado.GetDataTable($"PRAGMA table_info(\"{TableName}\");");
            bool exists = columns.Rows.Cast<DataRow>()
                .Any(row => string.Equals(Convert.ToString(row["name"]), columnName, StringComparison.OrdinalIgnoreCase));
            if (!exists)
                db.Ado.ExecuteCommand($"ALTER TABLE \"{TableName}\" ADD COLUMN \"{columnName}\" {sqliteType} NULL;");
        }

        private static byte[]? ReadBytes(object value)
        {
            return value == DBNull.Value ? null : value as byte[];
        }

        private static string? ReadText(object value)
        {
            return value == DBNull.Value ? null : Convert.ToString(value);
        }

        private sealed class StoredItemsContractResolver : DefaultContractResolver
        {
            protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
            {
                JsonProperty property = base.CreateProperty(member, memberSerialization);
                if (member.DeclaringType == typeof(KBItem) && (member.Name is nameof(KBItem.Lv) or nameof(KBItem.Lc)))
                {
                    property.Required = Required.Always;
                    property.DefaultValueHandling = DefaultValueHandling.Include;
                }
                return property;
            }
        }
    }

    internal sealed class KBResultPayload
    {
        internal const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        public ObservableCollection<KBItem> Items { get; set; } = new();
    }
}
