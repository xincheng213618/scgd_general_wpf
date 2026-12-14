using ColorVision.Common.MVVM;
using System.Collections.Generic;

namespace ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity
{
    /// <summary>
    /// 按配置名称输出的亮度、色度及均匀性测试结果。
    /// </summary>
    public class LuminanceChromaticityTestResult : ViewModelBase
    {
        public List<PoixyuvData> PoixyuvDatas { get; set; } = new List<PoixyuvData>();
        public ObjectiveTestItem LuminanceUniformity { get; set; } = new ObjectiveTestItem();
        public ObjectiveTestItem ColorUniformity { get; set; } = new ObjectiveTestItem();
        public ObjectiveTestItem ColorCenterRmsToD65 { get; set; } = new ObjectiveTestItem { Name = "Color_Center_RMS_To_D65(Δu'v')" };
        public ObjectiveTestItem CenterCorrelatedColorTemperature { get; set; } = new ObjectiveTestItem();
        public ObjectiveTestItem CenterLuminance { get; set; } = new ObjectiveTestItem();
        /// <summary>测点平均亮度（nit）。旧报文缺项时为 null。</summary>
        public ObjectiveTestItem AverageLuminance { get; set; }
        /// <summary>测点最大亮度（nit）。旧报文缺项时为 null。</summary>
        public ObjectiveTestItem MaximumLuminance { get; set; }
        /// <summary>测点最小亮度（nit）。旧报文缺项时为 null。</summary>
        public ObjectiveTestItem MinimumLuminance { get; set; }
        public ObjectiveTestItem CenterCIE1931ChromaticCoordinatesx { get; set; } = new ObjectiveTestItem();
        public ObjectiveTestItem CenterCIE1931ChromaticCoordinatesy { get; set; } = new ObjectiveTestItem();
        public ObjectiveTestItem CenterCIE1976ChromaticCoordinatesu { get; set; } = new ObjectiveTestItem();
        public ObjectiveTestItem CenterCIE1976ChromaticCoordinatesv { get; set; } = new ObjectiveTestItem();
    }
}
