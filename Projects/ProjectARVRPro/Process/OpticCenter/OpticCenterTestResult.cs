using ColorVision.Common.MVVM;
using ProjectARVRPro.Process.KeyedResults;

namespace ProjectARVRPro.Process.OpticCenter
{
    public class OpticCenterTestResult : ViewModelBase
    {
        public string Key { get; set; } = OpticCenterProcessConfig.DefaultKey;

        public string GetOutputKey() => KeyedTestResultDictionary.NormalizeKey(Key, OpticCenterProcessConfig.DefaultKey);

        /// <summary>
        /// X÷·«„–±Ω«(°„) ≤‚ ‘œÓ
        /// </summary>
        public ObjectiveTestItem ImageCenterXTilt { get; set; }

        /// <summary>
        /// Y÷·«„–±Ω«(°„) ≤‚ ‘œÓ
        /// </summary>
        public ObjectiveTestItem ImageCenterYTilt { get; set; }

        /// <summary>
        /// –˝◊™Ω«(°„) ≤‚ ‘œÓ
        /// </summary>
        public ObjectiveTestItem ImageCenterRotation { get; set; }

        /// <summary>
        /// –˝◊™Ω«(°„) ≤‚ ‘œÓ
        /// </summary>
        public ObjectiveTestItem OptCenterRotation { get; set; }

        /// <summary>
        /// X÷·«„–±Ω«(°„) ≤‚ ‘œÓ
        /// </summary>
        public ObjectiveTestItem OptCenterXTilt { get; set; }

        /// <summary>
        /// Y÷·«„–±Ω«(°„) ≤‚ ‘œÓ
        /// </summary>
        public ObjectiveTestItem OptCenterYTilt { get; set; }

        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public ObjectiveTestItem? OptCenterX { get; set; }

        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public ObjectiveTestItem? OptCenterY { get; set; }
    }
}
