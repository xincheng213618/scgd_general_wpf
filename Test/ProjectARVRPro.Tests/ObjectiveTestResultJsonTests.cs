using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ProjectARVRPro.Tests;

public sealed class ObjectiveTestResultJsonTests
{
    [Fact]
    public void UnusedScreenDictionariesAreEmptyObjectsInTheStandardResponse()
    {
        var data = JObject.Parse(JsonConvert.SerializeObject(new ObjectiveTestResult()));
        foreach (string field in new[]
        {
            "TrailingWidthTestResults", "DragGhostTestResults", "DistortionTestResults", "OpticCenterTestResults",
            "StrayLightTestResults", "MTFHV0478_5TestResults", "CustomMTFTestResults"
        })
            Assert.True(data[field] is JObject { HasValues: false }, $"{field} must be an empty JSON object.");
    }
}
