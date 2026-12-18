using ColorVision.Database;
using MySqlConnector;
using SqlSugar;
using log4net;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;

#pragma warning disable CA1822

namespace ColorVision.Engine
{
    [@SugarTable("t_scgd_measure_result_img")]
    public class MeasureResultImgModel : EntityBase, IInitTables
    {
        [SugarColumn(ColumnName = "batch_id", IsNullable = true)]
        public int BatchId { get; set; }

        [SugarColumn(ColumnName = "z_index", IsNullable = true)]
        public int? ZIndex { get; set; }

        [SugarColumn(ColumnName = "nd_port", ColumnDataType = "tinyint", Length = 2, IsNullable = true, ColumnDescription = "ND滤轮")]
        public int? NDPort { get; set; }

        [SugarColumn(ColumnName = "params", ColumnDataType = "json", IsNullable = true, ColumnDescription = "参数")]
        public string? Params { get; set; }

        [SugarColumn(ColumnName = "smu_data_id", IsNullable = true, ColumnDescription = "SMU result ID")]
        public int? SmuDataId { get; set; }

        [SugarColumn(ColumnName = "i_result", IsNullable = true, ColumnDescription = "源表电流")]
        public float? IResult { get; set; }

        [SugarColumn(ColumnName = "v_result", IsNullable = true, ColumnDescription = "源表电压")]
        public float? VResult { get; set; }

        [SugarColumn(ColumnName = "raw_file", IsNullable = true)]
        public string? RawFile { get; set; }

        [SugarColumn(ColumnName = "file_url", Length = 2048, IsNullable = true, ColumnDescription = "文件URL地址")]
        public string? FileUrl { get; set; }

        [SugarColumn(ColumnName = "file_type", ColumnDataType = "tinyint", Length = 4, IsNullable = true, DefaultValue = "0", ColumnDescription = "文件类型，0:原始文件;1:CIE文件")]
        public sbyte? FileType { get; set; }

        [SugarColumn(ColumnName = "file_data", ColumnDataType = "json", IsNullable = true)]
        public string? ImgFrameInfo { get; set; }

        [SugarColumn(ColumnName = "result_code", IsNullable = true)]
        public int ResultCode { get; set; }

        [SugarColumn(ColumnName = "result", IsNullable = true)]
        public string? Result { get; set; }


        [SugarColumn(ColumnName = "total_time", IsNullable = true, ColumnDescription = "总用时")]
        public int TotalTime { get; set; }


        [SugarColumn(ColumnName ="device_code",IsNullable =true)]
        public string? DeviceCode { get; set; }

        [SugarColumn(ColumnName = "create_date", IsNullable = false, DefaultValue = "CURRENT_TIMESTAMP", ColumnDescription = "创建日期")]
        public DateTime? CreateDate { get; set; } = DateTime.Now;
    }



    public class MeasureImgResultDao : BaseTableDao<MeasureResultImgModel>
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MeasureImgResultDao));
        private static readonly ConditionalWeakTable<MySqlConnectedEndpoint, ColumnRepairState> ColumnRepairs = new();
        private static readonly (string Name, string Definition)[] LegacyColumns =
        [
            ("nd_port", "TINYINT(2) NULL COMMENT 'ND滤轮'"),
            ("smu_data_id", "INT NULL COMMENT 'SMU result ID'"),
            ("i_result", "FLOAT NULL COMMENT '源表电流'"),
            ("v_result", "FLOAT NULL COMMENT '源表电压'")
        ];

        private sealed class ColumnRepairState
        {
            public readonly SemaphoreSlim Gate = new(1);
            public int Attempt;
            public bool Succeeded;
        }

        public static MeasureImgResultDao Instance { get;} = new MeasureImgResultDao();

        public int GetLatestId(string? deviceCode) => GetLatestId(MySqlControl.GetInstance().ConnectedEndpoint, deviceCode);

        internal int GetLatestId(MySqlConnectedEndpoint? endpoint, string? deviceCode)
        {
            if (endpoint?.IsCurrent != true) return -1;
            try
            {
                int id = ReadLatestResult(endpoint, deviceCode, null)?.Id ?? 0;
                return endpoint.IsCurrent ? id : -1;
            }
            catch (Exception ex)
            {
                log.Warn($"Unable to read the latest camera result ID. Error={ex.GetType().Name}");
                return -1;
            }
        }

        public MeasureResultImgModel? GetLatestAfterId(string? deviceCode, int id) =>
            GetLatestAfterId(MySqlControl.GetInstance().ConnectedEndpoint, deviceCode, id);

        internal MeasureResultImgModel? GetLatestAfterId(MySqlConnectedEndpoint? endpoint, string? deviceCode, int id)
        {
            if (id < 0 || endpoint?.IsCurrent != true) return null;
            try
            {
                MeasureResultImgModel? result = ReadLatestResult(endpoint, deviceCode, id);
                return endpoint.IsCurrent ? result : null;
            }
            catch (Exception ex)
            {
                log.Warn($"Unable to look up a camera result after timeout. Error={ex.GetType().Name}");
                return null;
            }
        }

        internal static MeasureResultImgModel? ReadResult(MySqlConnectedEndpoint endpoint, int id) =>
            ExecuteWithLegacyColumnRepair(endpoint, db => db.Queryable<MeasureResultImgModel>().First(result => result.Id == id));

        internal static int InsertResult(MySqlConnectedEndpoint endpoint, MeasureResultImgModel result) =>
            ExecuteWithLegacyColumnRepair(endpoint, db => db.Insertable(result).ExecuteReturnIdentity());

        private static MeasureResultImgModel? ReadLatestResult(MySqlConnectedEndpoint endpoint, string? deviceCode, int? lowerBound) =>
            ExecuteWithLegacyColumnRepair(endpoint, db =>
            {
                var query = db.Queryable<MeasureResultImgModel>();
                if (!string.IsNullOrWhiteSpace(deviceCode)) query = query.Where(result => result.DeviceCode == deviceCode);
                if (lowerBound is int id) query = query.Where(result => result.Id > id);
                return query.OrderBy(result => result.Id, OrderByType.Desc).First();
            });

        // Revisit in the second half of 2027, after the remaining early databases have been migrated.
        // Callers using a transaction must roll it back before the exception reaches this retry.
        internal static T ExecuteWithLegacyColumnRepair<T>(MySqlConnectedEndpoint endpoint, Func<SqlSugarClient, T> operation)
        {
            ColumnRepairState repair = ColumnRepairs.GetOrCreateValue(endpoint);
            int attempt = Volatile.Read(ref repair.Attempt);
            using var db = endpoint.CreateDbClient();
            try
            {
                return operation(db);
            }
            catch (MySqlException error) when (IsLegacyColumnError(error.Number, error.Message))
            {
                if (!TryRepairColumns(endpoint, repair, attempt) || !endpoint.IsCurrent) throw;
                return operation(db);
            }
        }

        internal static bool IsLegacyColumnError(int number, string message) =>
            number == 1054 && LegacyColumns.Any(column =>
                message.Contains($"'{column.Name}'", StringComparison.OrdinalIgnoreCase) ||
                message.Contains($".{column.Name}'", StringComparison.OrdinalIgnoreCase));

        private static bool TryRepairColumns(MySqlConnectedEndpoint endpoint, ColumnRepairState repair, int attempt)
        {
            Application? app = Application.Current;
            if (app == null || !endpoint.IsCurrent) return false;

            // A background caller holding the gate may be waiting for the dispatcher to show the prompt.
            if (app.Dispatcher.CheckAccess())
            {
                if (!repair.Gate.Wait(0)) return false;
            }
            else
            {
                repair.Gate.Wait();
            }

            try
            {
                if (!endpoint.IsCurrent) return false;
                if (repair.Attempt != attempt) return repair.Succeeded;

                repair.Succeeded = false;
                try
                {
                    repair.Succeeded = RepairLegacyColumns(endpoint, columns =>
                        app.Dispatcher.Invoke(() => endpoint.IsCurrent && ConfirmColumnRepair(app, endpoint, columns)));
                }
                catch (Exception error)
                {
                    log.Warn("Unable to repair missing ND/SMU columns in the legacy camera result table.", error);
                }
                finally
                {
                    Interlocked.Increment(ref repair.Attempt);
                }
                return repair.Succeeded;
            }
            finally
            {
                repair.Gate.Release();
            }
        }

        internal static bool RepairLegacyColumns(MySqlConnectedEndpoint endpoint, Func<string, bool> confirm)
        {
            if (!endpoint.IsCurrent) return false;
            using var db = endpoint.CreateDbClient();
            HashSet<string> ReadColumns()
            {
                using var table = db.Ado.GetDataTable("SHOW COLUMNS FROM `t_scgd_measure_result_img`");
                return table.AsEnumerable().Select(row => (string)row["Field"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            var existing = ReadColumns();
            var missing = LegacyColumns.Where(column => !existing.Contains(column.Name)).ToArray();
            if (missing.Length == 0) return true;
            if (!confirm(string.Join("、", missing.Select(column => column.Name)))) return false;

            while (missing.Length > 0)
            {
                if (!endpoint.IsCurrent) return false;
                string additions = string.Join(", ", missing.Select(column => $"ADD COLUMN `{column.Name}` {column.Definition}"));
                try
                {
                    db.Ado.ExecuteCommand($"ALTER TABLE `t_scgd_measure_result_img` {additions}");
                    log.Info($"Repaired t_scgd_measure_result_img: {additions}");
                    return true;
                }
                catch (MySqlException error) when (error.Number == 1060)
                {
                    // Another client may have added only some of the approved columns.
                    existing = ReadColumns();
                    var remaining = missing.Where(column => !existing.Contains(column.Name)).ToArray();
                    if (remaining.Length == missing.Length) throw;
                    missing = remaining;
                }
            }
            return true;
        }

        private static bool ConfirmColumnRepair(Application app, MySqlConnectedEndpoint endpoint, string columns)
        {
            string database = endpoint.DatabaseTarget?.Database ?? string.Empty;
            string message = EngineLocalization.Format($"数据库 {database} 的图像结果表缺少以下 ND 或 SMU 字段：{columns}。是否一次补齐并重试？");
            string title = EngineLocalization.Get("修复图像结果表");
            Window? owner = app.GetActiveWindow();
            MessageBoxResult result = owner == null
                ? MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            return result == MessageBoxResult.Yes;
        }
    }
}
