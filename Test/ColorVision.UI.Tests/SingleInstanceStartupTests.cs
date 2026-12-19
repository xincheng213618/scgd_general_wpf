using Newtonsoft.Json;

namespace ColorVision.UI.Tests
{
    public sealed class SingleInstanceStartupTests
    {
        [Fact]
        public void AppConfigDefaultsToSingleInstanceAndIgnoresTheLegacyIsMuteKey()
        {
            Assert.False(new APPConfig().AllowMultipleInstances);

            APPConfig upgraded = JsonConvert.DeserializeObject<APPConfig>("""{"IsMute":true}""")!;
            Assert.False(upgraded.AllowMultipleInstances);

            upgraded.AllowMultipleInstances = true;
            string persisted = JsonConvert.SerializeObject(upgraded);
            Assert.Contains("\"AllowMultipleInstances\":true", persisted);
            Assert.DoesNotContain("\"IsMute\"", persisted);
        }
    }
}
