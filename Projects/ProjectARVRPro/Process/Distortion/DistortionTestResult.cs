using ColorVision.Common.MVVM;
using Newtonsoft.Json;
using System.Windows;

namespace ProjectARVRPro.Process.Distortion
{
    public class DistortionViewTestResult : DistortionTestResult
    {
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int GridRows { get; set; }

        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int GridColumns { get; set; }

        // Only the overlay needs the original grid dimensions.
        internal DistortionTestResult ToObjectiveResult() => new()
        {
            HorizontalTVDistortion = HorizontalTVDistortion,
            VerticalTVDistortion = VerticalTVDistortion,
            OpticDistortion = OpticDistortion,
            DistortionTop = DistortionTop,
            DistortionBottom = DistortionBottom,
            DistortionLeft = DistortionLeft,
            DistortionRight = DistortionRight,
            KeystoneHoriz = KeystoneHoriz,
            KeystoneVert = KeystoneVert,
            MaximumTiltDegrees = MaximumTiltDegrees,
            MaximumEdgeLengthDifferencePercent = MaximumEdgeLengthDifferencePercent,
            Points = Points,
            Top = Top,
            Bottom = Bottom,
            Left = Left,
            Right = Right
        };
    }

    public class DistortionTestResult : ViewModelBase
    {
        /// <summary>
        /// 水平TV畸变(%) 测试项
        /// </summary>
        public ObjectiveTestItem HorizontalTVDistortion { get; set; }

        /// <summary>
        /// 垂直TV畸变(%) 测试项
        /// </summary>
        public ObjectiveTestItem VerticalTVDistortion { get; set; }

        /// <summary>
        /// 光学畸变(%) 测试项
        /// </summary>
        public ObjectiveTestItem OpticDistortion { get; set; }

        // 兼容历史结果读取；只有 setter，新的输出仍使用 OpticDistortion。
        [JsonProperty("Optic_Distortion")]
        private ObjectiveTestItem? LegacyOpticDistortion
        {
            set
            {
                if (value != null && OpticDistortion == null)
                    OpticDistortion = value;
            }
        }

        /// <summary>
        /// 9点上畸变(%) 测试项
        /// </summary>
        public ObjectiveTestItem DistortionTop { get; set; }

        /// <summary>
        /// 9点下畸变(%) 测试项
        /// </summary>
        public ObjectiveTestItem DistortionBottom { get; set; }

        /// <summary>
        /// 9点左畸变(%) 测试项
        /// </summary>
        public ObjectiveTestItem DistortionLeft { get; set; }

        /// <summary>
        /// 9点右畸变(%) 测试项
        /// </summary>
        public ObjectiveTestItem DistortionRight { get; set; }

        /// <summary>
        /// 9点水平梯形畸变(%) 测试项
        /// </summary>
        public ObjectiveTestItem KeystoneHoriz { get; set; }

        /// <summary>
        /// 9点垂直梯形畸变(%) 测试项
        /// </summary>
        public ObjectiveTestItem KeystoneVert { get; set; }

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ObjectiveTestItem? MaximumTiltDegrees { get; set; }

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ObjectiveTestItem? MaximumEdgeLengthDifferencePercent { get; set; }

        // Measurement details only. Keep them outside the list of judged ObjectiveTestItems.
        [JsonProperty(Order = 1, ItemConverterType = typeof(DistortionPointReader))]
        public List<DistortionPointResult> Points { get; set; } = [];

        [JsonProperty(Order = 2, NullValueHandling = NullValueHandling.Ignore)]
        public DistortionEdgeResult? Top { get; set; }
        [JsonProperty(Order = 3, NullValueHandling = NullValueHandling.Ignore)]
        public DistortionEdgeResult? Bottom { get; set; }
        [JsonProperty(Order = 4, NullValueHandling = NullValueHandling.Ignore)]
        public DistortionEdgeResult? Left { get; set; }
        [JsonProperty(Order = 5, NullValueHandling = NullValueHandling.Ignore)]
        public DistortionEdgeResult? Right { get; set; }

        internal IEnumerable<string> FormatEdges(string format)
        {
            string Show(double? value, string unit) => value.HasValue ? value.Value.ToString(format) + unit : "—";
            foreach (var (name, edge) in new[] { (nameof(Top), Top), (nameof(Bottom), Bottom), (nameof(Left), Left), (nameof(Right), Right) })
            {
                if (edge != null)
                    yield return $"{name}  Length {Show(edge.Length, " px")}  Angle {Show(edge.Angle, "°")}  Distortion {Show(edge.Distortion, "%")}";
            }
        }
    }

    public sealed class DistortionPointResult
    {
        public int Point { get; init; }
        public int? Row { get; init; }
        public int? Column { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
        /// <summary>Signed V2 radial deviation (%). The grid center is zero by convention. Missing samples elsewhere are null.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Include)]
        public double? D { get; init; }
    }

    public sealed class DistortionEdgeResult
    {
        public double? Length { get; init; } // px
        public double? Angle { get; init; } // degrees
        public double? Distortion { get; init; } // signed Point9 percentage
    }

    // Older step snapshots serialized each WPF Point as an invariant "x,y" string.
    internal sealed class DistortionPointReader : JsonConverter<DistortionPointResult>
    {
        public override bool CanWrite => false;
        public override void WriteJson(JsonWriter writer, DistortionPointResult? value, JsonSerializer serializer) =>
            throw new NotSupportedException();

        public override DistortionPointResult? ReadJson(JsonReader reader, Type objectType, DistortionPointResult? existingValue,
            bool hasExistingValue, JsonSerializer serializer)
        {
            if (reader.TokenType != JsonToken.String)
                return serializer.Deserialize<DistortionPointResult>(reader);
            Point point = serializer.Deserialize<Point>(reader);
            return new DistortionPointResult { X = point.X, Y = point.Y };
        }
    }
}
