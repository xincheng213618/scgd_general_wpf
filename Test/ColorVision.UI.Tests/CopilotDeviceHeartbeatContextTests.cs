using System.Text.Json;
using JsonConvert = Newtonsoft.Json.JsonConvert;

namespace ColorVision.UI.Tests;

public sealed class CopilotDeviceHeartbeatContextTests
{
    [Fact]
    public void ExplicitUnknownOverridesInitializerAndJsonPropertyOrderWithoutBreakingLegacyBooleanJson()
    {
        foreach (var value in new[] { true, false })
        {
            var first = new CopilotDeviceHealthContextSnapshot { IsAlive = value, HeartbeatObservationKnown = false };
            var second = new CopilotDeviceHealthContextSnapshot { HeartbeatObservationKnown = false, IsAlive = value };
            Assert.Equal(value, first.IsAlive);
            Assert.Equal(value, second.IsAlive);
            Assert.False(first.HeartbeatObservationKnown);
            Assert.False(second.HeartbeatObservationKnown);
            var literal = value ? "true" : "false";
            foreach (var json in new[]
            {
                "{\"IsAlive\":" + literal + ",\"HeartbeatObservationKnown\":false}",
                "{\"HeartbeatObservationKnown\":false,\"IsAlive\":" + literal + "}",
            })
            {
                foreach (var row in DeserializeBoth(json))
                {
                    Assert.Equal(value, row.IsAlive);
                    Assert.False(row.HeartbeatObservationKnown);
                }
            }
            foreach (var row in DeserializeBoth("{\"IsAlive\":" + literal + "}"))
            {
                Assert.Equal(value, row.IsAlive);
                Assert.True(row.HeartbeatObservationKnown);
            }
        }
        var unknown = new CopilotDeviceHealthContextSnapshot();
        foreach (var json in new[] { JsonSerializer.Serialize(unknown), JsonConvert.SerializeObject(unknown) })
            Assert.All(DeserializeBoth(json), row => Assert.False(row.HeartbeatObservationKnown));
    }

    private static CopilotDeviceHealthContextSnapshot[] DeserializeBoth(string json) =>
    [
        JsonSerializer.Deserialize<CopilotDeviceHealthContextSnapshot>(json)!,
        JsonConvert.DeserializeObject<CopilotDeviceHealthContextSnapshot>(json)!,
    ];
}
