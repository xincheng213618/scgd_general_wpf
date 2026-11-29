using ColorVision.Database;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.IO;

namespace ColorVision.Engine.Services.Devices.SMU.Dao
{
    [SugarTable("t_scgd_measure_result_smu_scan")]
    public class SmuScanModel : EntityBase,IInitTables
    {
        [SugarColumn(IsIgnore = true)]
        public string? LocalDetails { get; set; }
        [SugarColumn(ColumnName = "device_code", IsNullable = true, ColumnDescription = "")]
        public string? DeviceCode { get; set; }

        [SugarColumn(ColumnName = "batch_id", IsNullable = true, ColumnDescription = "SN")]
        public int? BatchId { get; set; }

        [SugarColumn(ColumnName = "z_index", IsNullable = true)]
        public int? ZIndex { get; set; }

        [SugarColumn(ColumnName = "channel", ColumnDataType = "tinyint", Length = 1, IsNullable = true, ColumnDescription = "通道,0:A,1:B")]
        public SMUChannelType ChannelType { get; set; } = SMUChannelType.A;

        [SugarColumn(ColumnName = "is_source_v", IsNullable = true, ColumnDescription = "是否电压")]
        public bool? IsSourceV { get; set; }

        [SugarColumn(ColumnName = "src_begin", IsNullable = true, ColumnDescription = "开始源值")]
        public float? SrcBegin { get; set; }

        [SugarColumn(ColumnName = "src_end", IsNullable = true, ColumnDescription = "结束源值")]
        public float? SrcEnd { get; set; }

        [SugarColumn(ColumnName = "points", IsNullable = true, ColumnDescription = "点数")]
        public int? Points { get; set; }

        [SugarColumn(ColumnName = "limit_value", IsNullable = true, ColumnDescription = "限值")]
        public float? LimitValue { get; set; }

        [SugarColumn(ColumnName = "v_result", IsNullable = true, IsJson = true, ColumnDataType = "json", ColumnDescription = "电压")]
        public string? VResult { get; set; }

        [SugarColumn(ColumnName = "i_result", IsNullable = true, IsJson = true, ColumnDataType = "json", ColumnDescription = "电流")]
        public string? IResult { get; set; }

        [SugarColumn(ColumnName = "result_code", IsNullable = true, ColumnDescription = "结果CODE")]
        public int? ResultCode { get; set; }

        [SugarColumn(ColumnName = "total_time", IsNullable = true, ColumnDescription = "总用时(ms)")]
        public int? TotalTime { get; set; }

        [SugarColumn(ColumnName = "create_date", IsNullable = false, ColumnDescription = "创建日期", DefaultValue = "CURRENT_TIMESTAMP")]
        public DateTime CreateDate { get; set; }

        internal static double[] ReadValues(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return [];
            if (JsonConvert.DefaultSettings == null && json.AsSpan().TrimStart().StartsWith("[", StringComparison.Ordinal)
                && TryReadNumericArray(json, out double[] values))
                return values;

            var payload = JToken.Parse(json);
            return payload.Type == JTokenType.String
                ? JsonConvert.DeserializeObject<double[]>(payload.Value<string>() ?? string.Empty) ?? []
                : payload.ToObject<double[]>() ?? [];
        }

        private static bool TryReadNumericArray(string json, out double[] values)
        {
            values = [];
            try
            {
                using var reader = new JsonTextReader(new StringReader(json));
                if (!reader.Read() || reader.TokenType != JsonToken.StartArray) return false;

                var numbers = new List<double>();
                while (reader.Read())
                {
                    if (reader.TokenType == JsonToken.EndArray)
                    {
                        if (reader.Read()) return false;
                        values = numbers.ToArray();
                        return true;
                    }

                    // Use the same tokens as JToken.Parse; legacy coercions still use the existing path.
                    if (reader.Value is double floating) numbers.Add(floating);
                    else if (reader.Value is long integer) numbers.Add(integer);
                    else return false;
                }
            }
            catch (JsonReaderException)
            {
                // Keep the legacy parsing errors and their paths for invalid results.
            }

            return false;
        }
    }
}
