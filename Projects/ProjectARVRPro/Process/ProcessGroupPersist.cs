#pragma warning disable CA1852
namespace ProjectARVRPro.Process
{
    internal class ProcessGroupPersist
    {
        public string Name { get; set; }
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public string? OpticalCalibrationId { get; set; }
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
