using ColorVision.Common.MVVM;
using ColorVision.Database;
using cvColorVision;
using Newtonsoft.Json;
using SqlSugar;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Spectrum.Data
{
    [SugarTable("Sprectrum")]
    public class SprectrumModel : ViewModelBase,IEntity
    {
        [SugarColumn(ColumnName = "id", IsPrimaryKey = true, IsIdentity = true)]
        public int Id { get; set; }

        [DisplayName("创建时间")]
        public DateTime CreateTime { get; set; } = DateTime.Now;

        [DisplayName("结果就绪耗时(ms)")]
        [SugarColumn(IsNullable = true)]
        public long? TotalDurationMs { get; set; }

        private static readonly System.Text.Json.JsonSerializerOptions HistoryOptions = new()
        {
            IncludeFields = true,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        private COLOR_PARA color;
        private string? storedJson;

        // SqlSugar reads the text while the database is locked. The history worker decodes it afterwards.
        [SugarColumn(IsIgnore = true)]
        public COLOR_PARA ColorParam
        {
            get
            {
                if (storedJson is not { } json) return color;
                try { color = System.Text.Json.JsonSerializer.Deserialize<COLOR_PARA>(json, HistoryOptions); }
                catch (System.Text.Json.JsonException)
                {
                    // Older Newtonsoft files may use extensions such as bare NaN and single-quoted properties.
                    color = JsonConvert.DeserializeObject<COLOR_PARA>(json);
                }
                storedJson = null;
                return color;
            }
            set { storedJson = null; color = value; }
        }

        public string ColorParamJson
        {
            get => storedJson ?? JsonConvert.SerializeObject(color);
            set { if (!string.IsNullOrEmpty(value)) storedJson = value; }
        }

        // NULL is reserved for records acquired before the fixed-band definition.
        [Browsable(false), SugarColumn(IsNullable = true)]
        public int? BlueRatioVersion { get; set; }

        // EQE / 光通量模式 persisted fields
        [SugarColumn(IsNullable = true)]
        public float? EqeVoltage { get; set; }

        [SugarColumn(IsNullable = true)]
        public float? EqeCurrentMA { get; set; }

        [SugarColumn(IsNullable = true)]
        public double? Eqe { get; set; }

        [SugarColumn(IsNullable = true)]
        public float? LuminousFlux { get; set; }

        [SugarColumn(IsNullable = true)]
        public double? RadiantFlux { get; set; }

        [SugarColumn(IsNullable = true)]
        public double? LuminousEfficacy { get; set; }

        [SugarColumn(IsNullable = true)]
        public double? ExcitationPurity { get; set; }

        /// <summary>
        /// 是否为重新计算的数据 (true = 用户手动重新计算, false/null = 原始测量数据)
        /// </summary>
        [SugarColumn(IsNullable = true)]
        public bool? IsRecalculated { get; set; }
    }

    [SugarTable("SpectrumMeasurementProfile")]
    public class SpectrumMeasurementProfile
    {
        // Local only. An acquisition in flight must not write a result or failure into a replacement database.
        internal long? CaptureGeneration { get; init; }

        [SugarColumn(ColumnName = "id", IsPrimaryKey = true, IsIdentity = true)]
        public int Id { get; set; }

        [SugarColumn(IsNullable = true)]
        public int? SpectrumId { get; set; }

        public DateTime CreateTime { get; set; } = DateTime.Now;

        public bool IsSuccess { get; set; }

        public long TotalDurationMs { get; set; }

        [SugarColumn(IsNullable = true)]
        public long? AutoDarkDurationMs { get; set; }

        [SugarColumn(IsNullable = true)]
        public long? AutoIntegrationDurationMs { get; set; }

        [SugarColumn(IsNullable = true)]
        public long? AdaptiveAutoDarkDurationMs { get; set; }

        [SugarColumn(IsNullable = true)]
        public long? AcquireDurationMs { get; set; }

        [SugarColumn(IsNullable = true)]
        public long? RenderDurationMs { get; set; }

        [SugarColumn(IsNullable = true)]
        public long? PersistDurationMs { get; set; }

        [SugarColumn(IsNullable = true)]
        public int? ErrorCode { get; set; }

        [SugarColumn(IsNullable = true, Length = 1024)]
        public string? ErrorMessage { get; set; }

        [SugarColumn(IsNullable = true)]
        public string? MeasurementMode { get; set; }

        [SugarColumn(IsNullable = true)]
        public string? InputParametersJson { get; set; }

        [SugarColumn(IsNullable = true)]
        public string? StepDetailsJson { get; set; }
    }

    internal readonly record struct SpectrumRecordKey(long Generation, int Id)
    {
        public bool IsCurrent => Id > 0 && Generation == ViewResultManager.DatabaseGeneration;
    }
}
