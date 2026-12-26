#pragma warning disable CA1852
namespace ProjectARVRPro.Process
{
    internal class ProcessGroupPersist
    {
        public string Name { get; set; }
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public string? OpticalCalibrationId { get; set; }
        // 旧版仅在显式应用标定后记录 ID。保留已应用的选择，新流程组默认关闭。
        public bool OpticalCalibrationEnabled { get => _enabled ?? OpticalCalibrationId != null; set => _enabled = value; }
        private bool? _enabled;
        public bool ShouldSerializeOpticalCalibrationEnabled() => OpticalCalibrationId != null || OpticalCalibrationEnabled;
        public List<ProcessMetaPersist> Metas { get; set; } = new();
    }

    internal class ProcessGroupsRoot
    {
        public int Version { get; set; } = 3;
        public int ActiveGroupIndex { get; set; }
        public List<ProcessGroupPersist> Groups { get; set; } = new();
        public List<Calibration.OpticalCalibration> OpticalCalibrations { get; set; } = [];
        public bool ShouldSerializeOpticalCalibrations() => OpticalCalibrations.Count > 0;
        public List<ProcessMetaPersist> ResultParsers { get; set; } = new();
        public RecipeConfig RecipeConfig { get; set; } = new();
    }

    internal class ProcessManagerConfigPersist
    {
        public int Version { get; set; } = 3;
        public DateTime ExportedAt { get; set; } = DateTime.Now;
        public ProcessGroupsRoot ProcessGroups { get; set; } = new();
    }
}
