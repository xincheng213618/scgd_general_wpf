using ColorVision.Common.MVVM;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;

namespace ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity
{
    public class LuminanceChromaticityViewTestResult : LuminanceChromaticityTestResult
    {
        public List<PoiResultCIExyuvData> ViewPoixyuvDatas { get; set; } = new();
    }

    public class LuminanceChromaticityTestResult : ViewModelBase
    {
        public List<PoixyuvData> PoixyuvDatas { get; set; } = new();
        public ObjectiveTestItem LuminanceUniformity { get; set; } = new();
        public ObjectiveTestItem ColorUniformity { get; set; } = new();
        public ObjectiveTestItem ColorCenterRmsToD65 { get; set; } = new() { Name = "Color_Center_RMS_To_D65(Δu'v')" };
        public ObjectiveTestItem CenterCorrelatedColorTemperature { get; set; } = new();
        public ObjectiveTestItem CenterLuminance { get; set; } = new();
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
        public ObjectiveTestItem CenterCIE1931ChromaticCoordinatesx { get; set; } = new();
        public ObjectiveTestItem CenterCIE1931ChromaticCoordinatesy { get; set; } = new();
        public ObjectiveTestItem CenterCIE1976ChromaticCoordinatesu { get; set; } = new();
        public ObjectiveTestItem CenterCIE1976ChromaticCoordinatesv { get; set; } = new();
    }
}
