using ColorVision.Database;
using MySqlConnector;
using SqlSugar;
using log4net;
using System;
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
        private static readonly ConditionalWeakTable<MySqlConnectedEndpoint, NdPortRepairState> NdPortRepairs = new();

        private sealed class NdPortRepairState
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
            ExecuteWithLegacyNdPortRepair(endpoint, db => db.Queryable<MeasureResultImgModel>().First(result => result.Id == id));

        internal static int InsertResult(MySqlConnectedEndpoint endpoint, MeasureResultImgModel result) =>
            ExecuteWithLegacyNdPortRepair(endpoint, db => db.Insertable(result).ExecuteReturnIdentity());

        private static MeasureResultImgModel? ReadLatestResult(MySqlConnectedEndpoint endpoint, string? deviceCode, int? lowerBound) =>
            ExecuteWithLegacyNdPortRepair(endpoint, db =>
            {
                var query = db.Queryable<MeasureResultImgModel>();
                if (!string.IsNullOrWhiteSpace(deviceCode)) query = query.Where(result => result.DeviceCode == deviceCode);
                if (lowerBound is int id) query = query.Where(result => result.Id > id);
                return query.OrderBy(result => result.Id, OrderByType.Desc).First();
            });

        // Revisit in the second half of 2027, after the remaining early databases have been migrated.
        // Callers using a transaction must roll it back before the exception reaches this retry.
        internal static T ExecuteWithLegacyNdPortRepair<T>(MySqlConnectedEndpoint endpoint, Func<SqlSugarClient, T> operation)
        {
            NdPortRepairState repair = NdPortRepairs.GetOrCreateValue(endpoint);
            int attempt = Volatile.Read(ref repair.Attempt);
            using var db = endpoint.CreateDbClient();
            try
            {
                return operation(db);
            }
            catch (MySqlException error) when (error.Number == 1054 &&
                (error.Message.Contains("'nd_port'", StringComparison.OrdinalIgnoreCase) ||
                 error.Message.Contains(".nd_port'", StringComparison.OrdinalIgnoreCase)))
            {
                if (!TryRepairNdPort(endpoint, repair, attempt) || !endpoint.IsCurrent) throw;
                return operation(db);
            }
        }

        private static bool TryRepairNdPort(MySqlConnectedEndpoint endpoint, NdPortRepairState repair, int attempt)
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
                    if (!app.Dispatcher.Invoke(() => endpoint.IsCurrent && ConfirmNdPortRepair(app, endpoint)) || !endpoint.IsCurrent)
                        return false;

                    using var db = endpoint.CreateDbClient();
                    db.Ado.ExecuteCommand("ALTER TABLE `t_scgd_measure_result_img` ADD COLUMN `nd_port` TINYINT(2) NULL COMMENT 'ND滤轮'");
                    log.Info("Added missing nd_port to t_scgd_measure_result_img for a legacy database.");
                    repair.Succeeded = true;
                }
                catch (MySqlException error) when (error.Number == 1060)
                {
                    // Another client has already added the column.
                    repair.Succeeded = true;
                }
                catch (Exception error)
                {
                    log.Warn("Unable to add nd_port to the legacy camera result table.", error);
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

        private static bool ConfirmNdPortRepair(Application app, MySqlConnectedEndpoint endpoint)
        {
            string database = endpoint.DatabaseTarget?.Database ?? string.Empty;
            string message = EngineLocalization.Format($"读取或保存图像结果时出现 nd_port 错误。是否修复数据库 {database} 中的图像结果表并重试？");
            string title = EngineLocalization.Get("修复图像结果表");
            Window? owner = app.GetActiveWindow();
            MessageBoxResult result = owner == null
                ? MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            return result == MessageBoxResult.Yes;
        }
    }
}
