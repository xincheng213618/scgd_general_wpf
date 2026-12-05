using ColorVision.Database;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.IO;

namespace ColorVision.Engine.Templates.Jsons.BlackMura
{
    public class BlackMuraView: IViewResult
    {
        public BlackMuraView(BlackMuraModel blackMuraModel)
        {
            Id = blackMuraModel.Id;
            PId = blackMuraModel.PId;
            Name = blackMuraModel.Name;
            ResultJson = ReadMeasurement(blackMuraModel.ResultJson);
            Outputfile = ReadOptional<Outputfile>(blackMuraModel.OutputFile) ?? new Outputfile();
            LvData = ReadOptional<LvData>(blackMuraModel.UniformityJson) ?? new LvData();
            AreaJsonVal = blackMuraModel.AreaJsonVal;
            AreaPoints = ReadOptional<List<FloatPoint>>(AreaJsonVal);
            if (AreaPoints?.Exists(point => point == null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)) == true)
                throw new InvalidDataException("BlackMura 明细包含无效的分区坐标。");
        }

        private static T? ReadOptional<T>(string? json) where T : class =>
            string.IsNullOrWhiteSpace(json) ? null : JsonConvert.DeserializeObject<T>(json);

        private static ResultJson ReadMeasurement(string? json)
        {
            JObject? payload = ReadOptional<JObject>(json);
            if (payload == null || !IsNumericField(payload, "lv_max", optional: false) || !IsNumericField(payload, "lv_min", optional: false))
                throw new InvalidDataException("BlackMura 明细缺少显式的 lv_max 或 lv_min 测量值。");
            if (!IsNumericField(payload, "lv_avg", optional: true) || !IsNumericField(payload, "za_rel_max", optional: true))
                throw new InvalidDataException("BlackMura 明细包含无效的 lv_avg 或 za_rel_max 测量值。");

            return payload.ToObject<ResultJson>()!;
        }

        private static bool IsNumericField(JObject payload, string name, bool optional)
        {
            JTokenType? type = payload.GetValue(name, StringComparison.OrdinalIgnoreCase)?.Type;
            return type is JTokenType.Integer or JTokenType.Float or JTokenType.String || (optional && type is null or JTokenType.Null);
        }

        internal List<FloatPoint>? AreaPoints { get; }

        [JsonIgnore]
        public double? DisplayLvAvg => ResultJson.ReportedLvAvg;
        [JsonIgnore]
        public double? DisplayUniformity => ResultJson.ReportedUniformity;
        [JsonIgnore]
        public double? DisplayZaRelMax => ResultJson.ReportedZaRelMax;

        public int Id { get; set; }
        public int PId { get; set; }

        public string Name { get; set; }

        public ResultJson ResultJson { get; set; }

        public LvData LvData { get; set; }

        public Outputfile Outputfile { get; set; }
        public string AreaJsonVal { get; set; }

    }



    [SugarTable("t_scgd_algorithm_result_detail_blackmura")]
    public class BlackMuraModel : EntityBase
    {
        [SugarColumn(ColumnName ="pid")]
        public int PId { get; set; }

        [SugarColumn(ColumnName ="name")]
        public string Name { get; set; }

        [SugarColumn(ColumnName ="result_json_val")]
        public string ResultJson { get; set; }

        [SugarColumn(ColumnName ="uniformity_json_val")]
        public string UniformityJson { get; set; }

        [SugarColumn(ColumnName ="output_file_json_val")]
        public string OutputFile { get; set; }

        [SugarColumn(ColumnName ="area_json_val")]
        public string AreaJsonVal { get; set; }

    }


    public class BlackMuraDao : BaseTableDao<BlackMuraModel>
    {
        public static BlackMuraDao Instance { get; set; } = new BlackMuraDao();
    }



}
