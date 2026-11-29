using Newtonsoft.Json;
using System.Collections.Generic;

namespace ColorVision.Engine.Templates.Jsons.BlackMura
{
    public class LvData
    {
        public double AvgLv { get; set; }
        public double MaxLv { get; set; }
        public double MinLv { get; set; }
        public int BlockNumX { get; set; }
        public int BlockNumY { get; set; }
        public double LvUniformity { get; set; }
        public List<double> LocalLvUniformity { get; set; }
    }

    public class ResultJson
    {
        [JsonProperty(nameof(Nle))]
        public int Nle { get; set; }
        [JsonIgnore]
        public double LvAvg { get => ReportedLvAvg.GetValueOrDefault(); set => ReportedLvAvg = value; }
        [JsonProperty("lv_avg")]
        internal double? ReportedLvAvg { get; set; }
        [JsonProperty("lv_max")]
        public double LvMax { get; set; }
        [JsonProperty("lv_min")]
        public double LvMin { get; set; }
        [JsonProperty("max_pt_x")]
        public int MaxPtX { get; set; }
        [JsonProperty("max_pt_y")]
        public int MaxPtY { get; set; }
        [JsonProperty("min_pt_x")]
        public int MinPtX { get; set; }
        [JsonProperty("min_pt_y")]
        public int MinPtY { get; set; }

        [JsonIgnore]
        public double Uniformity { get => ReportedUniformity.GetValueOrDefault(); set => ReportedUniformity = value; }
        [JsonProperty("uniformity")]
        internal double? ReportedUniformity { get; set; }
        [JsonIgnore]
        public double ZaRelMax { get => ReportedZaRelMax.GetValueOrDefault(); set => ReportedZaRelMax = value; }
        [JsonProperty("za_rel_max")]
        internal double? ReportedZaRelMax { get; set; }
    }

    public class Outputfile
    {

        [JsonProperty("aa_path")]
        public string AAPath { get; set; }

        [JsonProperty("rst_path")]
        public string RstPath { get; set; }

        [JsonProperty("mask_path")]
        public string MaskPath { get; set; }
    }
}
