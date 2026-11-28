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
            ResultJsonPayloadStorage.SaveObjectiveTestResultJson(db, recordId, json);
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
