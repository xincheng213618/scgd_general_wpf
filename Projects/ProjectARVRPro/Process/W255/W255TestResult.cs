using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Results.LightArea;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;

namespace ProjectARVRPro.Process.W255
{
    public class W255ViewTestResult : W255TestResult
    {
        public List<AlgResultLightAreaModel> AlgResultLightAreaModels { get; set; } = new List<AlgResultLightAreaModel>();

        public List<PoiResultCIExyuvData> ViewPoixyuvDatas { get; set; } = new List<PoiResultCIExyuvData>();

        internal W255TestResult CreateObjectiveResult() => new W255TestResult
        {
            PoixyuvDatas = PoixyuvDatas,
            HorizontalFieldOfViewAngle = HorizontalFieldOfViewAngle,
            VerticalFieldOfViewAngle = VerticalFieldOfViewAngle,
            DiagonalFieldOfViewAngle = DiagonalFieldOfViewAngle,
            LuminanceUniformity = LuminanceUniformity,
            ColorUniformity = ColorUniformity,
            ColorCenterRmsToD65 = ColorCenterRmsToD65,
            CenterCorrelatedColorTemperature = CenterCorrelatedColorTemperature,
            CenterLunimance = CenterLunimance,
            AverageLuminance = AverageLuminance,
            MaximumLuminance = MaximumLuminance,
            MinimumLuminance = MinimumLuminance,
            WaveguideEfficiency = WaveguideEfficiency,
            WaveguideUniformity = WaveguideUniformity,
            CenterCIE1931ChromaticCoordinatesx = CenterCIE1931ChromaticCoordinatesx,
            CenterCIE1931ChromaticCoordinatesy = CenterCIE1931ChromaticCoordinatesy,
            CenterCIE1976ChromaticCoordinatesu = CenterCIE1976ChromaticCoordinatesu,
            CenterCIE1976ChromaticCoordinatesv = CenterCIE1976ChromaticCoordinatesv
        };
    }

    public class W255TestResult : ViewModelBase
    {
        public List<PoixyuvData> PoixyuvDatas { get; set; } = new List<PoixyuvData>();

        /// <summary>
        /// 水平视场角(°) 测试项
        /// </summary>
        public ObjectiveTestItem HorizontalFieldOfViewAngle { get; set; } = new ObjectiveTestItem() { Name = "Horizontal_Field_Of_View_Angle" ,Unit = "degree" };

        /// <summary>
        /// 垂直视场角(°) 测试项
        /// </summary>
        public ObjectiveTestItem VerticalFieldOfViewAngle { get; set; } = new ObjectiveTestItem() { Name = "Vertical_Field of_View_Angle", Unit = "degree" };
        /// <summary>
        /// 对角线视场角(°) 测试项
        /// </summary>
        public ObjectiveTestItem DiagonalFieldOfViewAngle { get; set; } = new ObjectiveTestItem() { Name = "Diagonal_Field_of_View_Angle", Unit = "degree" };

        /// <summary>
        /// 亮度均匀性(%) 测试项
        /// </summary>
        public ObjectiveTestItem LuminanceUniformity { get; set; } = new ObjectiveTestItem() { Name = "Luminance_Uniformity(min/max*100%)" ,Unit ="%"};

        /// <summary>
        /// 色彩均匀性 测试项
        /// </summary>
        public ObjectiveTestItem ColorUniformity { get; set; } = new ObjectiveTestItem() { Name = "Conlor_Uniformity(Δu'v'max)" };

        /// <summary>
        /// 有效POI相对D65的均方根色度距离
        /// </summary>
        public ObjectiveTestItem ColorCenterRmsToD65 { get; set; } = new ObjectiveTestItem() { Name = "Color_Center_RMS_To_D65(Δu'v')" };

        public ObjectiveTestItem CenterCorrelatedColorTemperature { get; set; } = new ObjectiveTestItem() { Name = "Center_Correlated_Color_Temperature", Unit = "K" };

        /// <summary>
        /// 中心点亮度
        /// </summary>
        public ObjectiveTestItem CenterLunimance { get; set; } = new ObjectiveTestItem() { Name = "Center_Lunimance ", Unit = "cd/m^2" };

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ObjectiveTestItem? AverageLuminance { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ObjectiveTestItem? MaximumLuminance { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ObjectiveTestItem? MinimumLuminance { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ObjectiveTestItem? WaveguideEfficiency { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ObjectiveTestItem? WaveguideUniformity { get; set; }

        /// <summary>
        /// CenterCIE1931ChromaticCoordinatesx
        /// </summary>
        public ObjectiveTestItem CenterCIE1931ChromaticCoordinatesx { get; set; } = new ObjectiveTestItem() { Name = "Center_CIE_1931Chromatic_Coordinates_x" };
        /// <summary>
        /// CenterCIE1931ChromaticCoordinatesy
        /// </summary>
        public ObjectiveTestItem CenterCIE1931ChromaticCoordinatesy { get; set; } = new ObjectiveTestItem() { Name = "Center_CIE_1931Chromatic_Coordinates_y" };
        /// <summary>
        /// CenterCIE1976ChromaticCoordinatesu
        /// </summary>
        public ObjectiveTestItem CenterCIE1976ChromaticCoordinatesu { get; set; } = new ObjectiveTestItem() { Name = "Center_CIE_1976Chromatic_Coordinates_u'" };
        /// <summary>
        /// CenterCIE1976ChromaticCoordinatesv
        /// </summary>
        public ObjectiveTestItem CenterCIE1976ChromaticCoordinatesv { get; set; } = new ObjectiveTestItem() { Name = "Center_CIE_1976Chromatic_Coordinates_v'" };
    }
}
