using Newtonsoft.Json;
using ProjectARVRPro.Process.ScreenDefects;

namespace ProjectARVRPro.Tests;

public sealed class ObjectiveTestItemCollectorTests
{
    [Fact]
    public void DefectHistoryProducesNoMeasurementItems()
    {
        using var database = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
        var store = new ResultStatisticsDataStore(database.Path);
        store.InitializeSchema();
        var defects = new ScreenDefectsData { AvgBrightness = 45.1, DefectCount = 300, GradeLevel = "P1" };
        for (int id = 0; id < defects.DefectCount; id++)
        {
            defects.Defects.Add(new ScreenDefectData
            {
                Id = id, Type = "point", X = id, Y = 30.1, Width = 4, Height = 3, Area = 12.01,
            });
        }
        string json = JsonConvert.SerializeObject(defects);
        int recordId;
        using (var db = database.CreateClient())
        {
            recordId = db.Insertable(new ObjectiveTestResultRecord { SN = "offline fixture" }).ExecuteReturnIdentity();
            ResultJsonPayloadStorage.SaveObjectiveTestResultPayload(db, recordId, ResultJsonPayloadStorage.Compress(json));
        }

        var readOnly = new ResultStatisticsDataStore(database.Path, readOnly: true);
        Assert.Empty(ObjectiveTestItemCollector.CollectFromJson(readOnly.GetRecord(recordId)!.ObjectiveTestResultJson));
    }

    [Fact]
    public void EscapedPropertyNamesStillProduceMeasurementItems()
    {
        const string json = """{"Nested":[{"Na\u006de":"Point A","Value":2,"UpLimit":3}]}""";

        var item = Assert.Single(ObjectiveTestItemCollector.CollectFromJson(json));
        Assert.Equal("Point A", item.Name);
        Assert.Equal(2, item.Value);
        Assert.True(item.TestResult);
    }

    [Fact]
    public void ReadsGeneratedRowsAlongsideCoercedAndNestedLegacyRows()
    {
        const string json = """
            {
                "Measurements": [
                    {"Name":"Measured","TestValue":"0.25","Value":0.25,"LowLimit":0.1,"UpLimit":0.5,"Unit":"%","TestResult":false},
                    {"Name":"No unit","TestValue":null,"Value":2.0,"LowLimit":0.0,"UpLimit":1.0,"Unit":null,"TestResult":true},
                    {"Name":"Historical","Value":"-1.5","lowLimit":-2,"unit":"cd/m²"},
                    {"Name":["invalid"],"Value":4.0,"Nested":{"Name":"Recovered","Value":3.0}}
                ]
            }
            """;

        var items = ObjectiveTestItemCollector.CollectFromJson(json);
        Assert.Collection(items,
            item =>
            {
                Assert.Equal("Measured", item.Name);
                Assert.Equal(0.25, item.Value);
                Assert.Equal(0.1, item.LowLimit);
                Assert.Equal(0.5, item.UpLimit);
                Assert.Equal("0.25", item.TestValue);
                Assert.Equal("%", item.Unit);
                Assert.True(item.TestResult);
            },
            item =>
            {
                Assert.Equal("No unit", item.Name);
                Assert.Equal(2, item.Value);
                Assert.Null(item.TestValue);
                Assert.Null(item.Unit);
                Assert.False(item.TestResult);
            },
            item =>
            {
                Assert.Equal("Historical", item.Name);
                Assert.Equal(-1.5, item.Value);
                Assert.Equal(-2, item.LowLimit);
                Assert.Equal("cd/m²", item.Unit);
                Assert.True(item.TestResult);
            },
            item =>
            {
                Assert.Equal("Recovered", item.Name);
                Assert.Equal(3, item.Value);
            });
    }

    [Theory]
    [InlineData("[{},[]")]
    [InlineData("{\"Defects\": []")]
    [InlineData("{\"Defects\":[{\"Area\":oops}]}")]
    [InlineData("{\"Defects\":[]} {}")]
    public void InvalidContainersStillReportJsonErrors(string json)
    {
        Assert.Throws<JsonReaderException>(() => ObjectiveTestItemCollector.CollectFromJson(json));
    }
}
