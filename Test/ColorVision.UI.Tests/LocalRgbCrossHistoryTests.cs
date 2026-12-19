using ColorVision.Algorithms;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Templates.Jsons.FindCross;
using System.Text.Json.Nodes;

namespace ColorVision.UI.Tests;

public sealed class LocalRgbCrossHistoryTests
{
    // Registry discovery order cannot decide which persisted contract owns a result.
    [Theory]
    [InlineData("1.0", false, true)]
    [InlineData("2.0", true, false)]
    [InlineData("3.0", false, false)]
    [InlineData(null, false, false)]
    public void RgbHistoryAndLegacySingleCrossHaveExclusiveOwnership(string? version, bool rgb, bool legacy)
    {
        ViewResultAlg result = new() { ResultType = ViewResultAlgType.FindCross, Version = version };
        Assert.Equal(rgb, new ViewHandleLocalRgbCross().CanHandle1(result));
        Assert.Equal(legacy, new ViewHandleFindCross().CanHandle1(result));
        result.ResultType = ViewResultAlgType.Distortion;
        Assert.False(new ViewHandleLocalRgbCross().CanHandle1(result));
    }

    [Theory]
    [InlineData(320, 320)]
    [InlineData(10000, 7000)]
    public void ParserPreservesSavedValuesAndSourceGeometryWithoutRecipeOrRemeasurement(int width, int height)
    {
        JsonObject json = Measurement();
        json["source"]!["width"] = width;
        json["source"]!["height"] = height;
        LocalRgbCrossHistory history = LocalRgbCrossHistory.Parse(json.ToJsonString());
        Assert.Equal(width, history.Width);
        Assert.Equal(height, history.Height);
        LocalRgbCrossHistoryRow row = Assert.Single(history.Rows);
        Assert.Equal(1.25, row.RG);
        Assert.Equal(2.5, row.BG);
        Assert.Contains("saturated_samples", row.Diagnostic);
        AlgorithmGeometry horizontal = Assert.Single(history.Geometries, item => item.Id == "P1-R-horizontal");
        Assert.Equal(new AlgorithmPoint(20, 46), horizontal.Points[0]);
        Assert.Equal(new AlgorithmPoint(100, 51), horizontal.Points[1]);
        Assert.Contains(history.Overlays, item => item.GeometryId == "P1-region" && item.Style.Label!.Contains("R-G 1.250"));
        // The values above intentionally differ from differences between the saved edges.
        // Display must use the persisted comparison, rather than applying another measurement.
    }

    [Theory]
    [InlineData("negative")]
    [InlineData("small-source")]
    [InlineData("outside")]
    [InlineData("channel-outside-region")]
    [InlineData("invalid-channel-with-geometry")]
    [InlineData("invalid-pair-with-value")]
    [InlineData("non-finite")]
    [InlineData("coordinate-space")]
    [InlineData("unknown-schema")]
    [InlineData("duplicate")]
    public void MalformedGeometryAndContractsAreRejectedBeforeDrawing(string defect)
    {
        JsonObject json = Measurement();
        JsonNode point = json["points"]![0]!;
        switch (defect)
        {
            case "negative": point["region"]!["x"] = -1; break;
            case "small-source": json["source"]!["width"] = 31; break;
            case "outside": point["region"]!["width"] = 1000; break;
            case "channel-outside-region": point["channels"]!["R"]!["horizontalArm"]!["x"] = 0; break;
            case "invalid-channel-with-geometry": point["channels"]!["R"]!["status"] = "INVALID"; break;
            case "invalid-pair-with-value": point["comparisons"]!["R-G"]!["status"] = "INVALID"; break;
            case "non-finite": point["comparisons"]!["R-G"]!["maximumAbsoluteEdgeOffsetPx"] = "NaN"; break;
            case "coordinate-space": json["coordinates"]!["space"] = "roi"; break;
            case "unknown-schema": json["schemaVersion"] = "99.0.0"; break;
            case "duplicate": json["grid"]!["columns"] = 2; ((JsonArray)json["points"]!).Add(point.DeepClone()); break;
        }
        Assert.ThrowsAny<Exception>(() => LocalRgbCrossHistory.Parse(json.ToJsonString()));
    }

    [Fact]
    public void InvalidPointsRetainReasonsAndDoNotInventEdgesOrPairValues()
    {
        JsonObject json = Measurement();
        JsonNode point = json["points"]![0]!;
        point["status"] = "INVALID";
        point["reasonCodes"] = new JsonArray("G:arm_edges_not_found");
        point["channels"]!["G"] = new JsonObject
        {
            ["status"] = "INVALID", ["reasonCodes"] = new JsonArray("arm_edges_not_found"),
            ["horizontalArm"] = null, ["verticalArm"] = null
        };
        point["comparisons"] = new JsonObject { ["R-G"] = Pair(null), ["B-G"] = Pair(null) };
        LocalRgbCrossHistory history = LocalRgbCrossHistory.Parse(json.ToJsonString());
        LocalRgbCrossHistoryRow row = Assert.Single(history.Rows);
        Assert.Equal("INVALID", row.Status);
        Assert.Null(row.RG); Assert.Null(row.BG);
        Assert.Contains("arm_edges_not_found", row.Diagnostic);
        Assert.DoesNotContain(history.Geometries, item => item.Id.StartsWith("P1-G-"));
    }

    private static JsonObject Measurement() => new()
    {
        ["schemaId"] = "colorvision.rgb-cross-measurement", ["schemaVersion"] = "1.2.0", ["referenceChannel"] = "G",
        ["algorithm"] = new JsonObject { ["id"] = "colorvision.display.rgb-cross-registration", ["version"] = "1.6.1" },
        ["source"] = new JsonObject { ["width"] = 320, ["height"] = 320 },
        ["coordinates"] = new JsonObject { ["space"] = "source-image", ["unit"] = "px", ["origin"] = "top-left", ["pixelCenters"] = "integer", ["axes"] = "x-right-y-down" },
        ["grid"] = new JsonObject { ["rows"] = 1, ["columns"] = 1 }, ["searchRegion"] = Box(0, 0, 320, 320),
        ["execution"] = new JsonObject { ["status"] = "SUCCEEDED", ["reasonCodes"] = new JsonArray() },
        ["points"] = new JsonArray(new JsonObject
        {
            ["id"] = "P1", ["row"] = 1, ["column"] = 1, ["status"] = "VALID", ["region"] = Box(10, 10, 100, 100),
            ["reasonCodes"] = new JsonArray(), ["warnings"] = new JsonArray("saturated_samples_threshold_edges_may_be_biased"),
            ["channels"] = new JsonObject { ["R"] = Channel(1), ["G"] = Channel(0), ["B"] = Channel(-2) },
            ["comparisons"] = new JsonObject { ["R-G"] = Pair(1.25), ["B-G"] = Pair(2.5) }
        })
    };
    private static JsonObject Channel(int shift) => new()
    {
        ["status"] = "VALID", ["reasonCodes"] = new JsonArray(),
        ["horizontalArm"] = Box(20, 45 + shift, 80, 5), ["verticalArm"] = Box(50 + shift, 20, 5, 80)
    };
    private static JsonObject Pair(double? value) => new() { ["status"] = value.HasValue ? "VALID" : "INVALID", ["maximumAbsoluteEdgeOffsetPx"] = value };
    private static JsonObject Box(double x, double y, double width, double height) => new() { ["x"] = x, ["y"] = y, ["width"] = width, ["height"] = height };
}
