using ColorVision.Database;
using SqlSugar;
using System;

namespace ColorVision.Engine
{
    [SugarTable("t_scgd_measure_result_img", IsDisabledDelete = true)]
    public class MeasureResultImgModel : EntityBase, IInitTables
    {
        [SugarColumn(ColumnName = "batch_id", IsNullable = true)]
        public int BatchId { get; set; }

        [SugarColumn(ColumnName = "z_index", IsNullable = true)]
        public int? ZIndex { get; set; }

        [SugarColumn(ColumnName = "params", ColumnDataType = "json", IsNullable = true, ColumnDescription = "参数")]
        public string? Params { get; set; }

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

        [SugarColumn(ColumnName = "device_code", IsNullable = true)]
        public string? DeviceCode { get; set; }

        [SugarColumn(ColumnName = "create_date", IsNullable = false, DefaultValue = "CURRENT_TIMESTAMP", ColumnDescription = "创建日期")]
        public DateTime? CreateDate { get; set; } = DateTime.Now;
    }

    public class MeasureImgResultDao : BaseTableDao<MeasureResultImgModel>
    {
        public static MeasureImgResultDao Instance { get; } = new();

        internal static MeasureResultImgModel? ReadResult(MySqlConnectedEndpoint endpoint, int id)
        {
            using var db = endpoint.CreateDbClient();
            return db.Queryable<MeasureResultImgModel>().First(result => result.Id == id);
        }

        internal static int InsertResult(MySqlConnectedEndpoint endpoint, MeasureResultImgModel result)
        {
            using var db = endpoint.CreateDbClient();
            return db.Insertable(result).ExecuteReturnIdentity();
        }
    }
}
