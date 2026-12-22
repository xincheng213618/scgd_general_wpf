using Newtonsoft.Json;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.KeyedResults;

namespace ProjectARVRPro.Tests;

public class ChessboardKeyedResultTests
{
    [Fact]
    public void Write_DefaultKey_UpdatesKeyedAndCompatibilityResults()
    {
        var destination = new ObjectiveTestResult();
        var first = CreateResult(10);
        var replacement = CreateResult(20);

        KeyedTestResultWriter.Write(destination, "Chessboard", first);
        KeyedTestResultWriter.Write(destination, "chessboard", replacement);

        Assert.Single(destination.ChessboardTestResults);
        Assert.Same(replacement, destination.ChessboardTestResults["Chessboard"]);
        Assert.Same(replacement, destination.ChessboardTestResult);
    }

    [Fact]
    public void JsonKeepsBothDefaultFieldsButCsvExportsEachScreenOnce()
    {
        var objective = new ObjectiveTestResult();
        KeyedTestResultWriter.Write(objective, "Chessboard", CreateResult(50));
        KeyedTestResultWriter.Write(objective, "Chessboard_G", CreateResult(70));

        string json = JsonConvert.SerializeObject(objective);
        var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(json)!;
        Assert.Equal(50, saved.ChessboardTestResult.ChessboardContrast!.Value);
        Assert.Equal(50, saved.ChessboardTestResults["Chessboard"].ChessboardContrast!.Value);
        Assert.Equal(70, saved.ChessboardTestResults["Chessboard_G"].ChessboardContrast!.Value);
        var rows = ObjectiveTestResultCsvExporter.CollectRows(saved, true)
            .Where(row => row.TestItem == "Chessboard_Contrast").ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Contains(rows, row => row.TestScreen == "Chessboard" && row.TestValue == "50");
        Assert.Contains(rows, row => row.TestScreen == "Chessboard_G" && row.TestValue == "70");
    }

    [Fact]
    public void Write_CustomKey_DoesNotReplaceCompatibilityResult()
    {
        var compatibility = CreateResult(10);
        var destination = new ObjectiveTestResult { ChessboardTestResult = compatibility };
        var keyed = CreateResult(20);

        KeyedTestResultWriter.Write(destination, "ChessboardFar", keyed);

        Assert.Same(keyed, destination.ChessboardTestResults["ChessboardFar"]);
        Assert.Same(compatibility, destination.ChessboardTestResult);
    }

    [Fact]
    public void DynamicConfig_NormalizesKeyAndReadsLegacyName()
    {
        var defaultConfig = new ChessboardDynamicProcessConfig { Key = "  " };
        var legacyConfig = JsonConvert.DeserializeObject<ChessboardDynamicProcessConfig>("{\"Name\":\" ChessboardNear \"}");

        Assert.Equal("Chessboard", defaultConfig.GetOutputKey());
        Assert.Equal("ChessboardNear", legacyConfig!.GetOutputKey());
        Assert.Contains("\"Key\":\" ChessboardNear \"", JsonConvert.SerializeObject(legacyConfig));
        Assert.DoesNotContain("\"Name\":", JsonConvert.SerializeObject(legacyConfig));
    }

    [Theory]
    [InlineData("""{}""", "Chessboard")]
    [InlineData("""{"Key":" chessBOARD "}""", "Chessboard")]
    [InlineData("""{"Key":" ","Name":" Near "}""", "Near")]
    [InlineData("""{"Name":" Near ","Key":""}""", "Near")]
    [InlineData("""{"Key":" Far ","Name":" Near "}""", "Far")]
    [InlineData("""{"Name":" Near ","Key":" Far "}""", "Far")]
    public void OrdinaryAndArchivedStepsPreferAnExplicitKeyAndRoundTripOnlyKey(string json, string expected)
    {
        ChessboardProcessConfig[] configs =
        [
            JsonConvert.DeserializeObject<ChessboardProcessConfig>(json)!,
            JsonConvert.DeserializeObject<ChessboardDynamicProcessConfig>(json)!
        ];
        foreach (var config in configs)
        {
            Assert.Equal(expected, config.GetOutputKey());
            string saved = JsonConvert.SerializeObject(config);
            Assert.DoesNotContain("\"Name\":", saved);
            Assert.Equal(expected, JsonConvert.DeserializeObject<ChessboardProcessConfig>(saved)!.GetOutputKey());
        }
    }

    [Theory]
    [InlineData("""{"RowCount":4}""", "Chessborad")]
    [InlineData("""{"Key":"Chessboard","RowCount":4}""", "Chessboard")]
    [InlineData("""{"Key":" Near "}""", "Near")]
    public void FlatSnapshotPreservesOriginalCsvScreenAndValue(string json, string screen)
    {
        var process = new ChessboardProcess();
        process.SetProcessConfig(json);
        var result = new ProjectARVRReuslt
        {
            ProcessConfigJson = json,
            ViewResultJson = """{"ChessboardContrast":{"Name":"Chessboard_Contrast","Value":65,"TestValue":"65.000"}}"""
        };
        var row = Assert.Single(process.GetObjectiveCsvRows(result));
        Assert.Equal((screen, "Chessboard_Contrast", "65.000"), (row.TestScreen, row.TestItem, row.MetricValue));
    }

    private static ChessboardTestResult CreateResult(double value) => new()
    {
        ChessboardContrast = new ObjectiveTestItem
        {
            Name = "Chessboard_Contrast",
            Value = value
        }
    };
}
