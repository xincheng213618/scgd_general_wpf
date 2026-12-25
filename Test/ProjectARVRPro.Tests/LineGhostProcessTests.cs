using ColorVision.Algorithms;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.LineGhost;
using ColorVision.ImageEditor.Algorithms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Exports.Lux;
using ProjectARVRPro.Exports.Sz;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Ghost;
using ProjectARVRPro.Process.Uniformity;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class LineGhostProcessTests
{
    [Fact]
    public async Task SingleImageStepsKeepSeparateKeysAndRejectWrongOrientationWithoutStaleNumbers()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var db = Open();
            db.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(DetailCommonModel));
            int Insert(int batch, LineGhostDirection direction, double center)
            {
                int id = db.Insertable(new AlgResultMasterModel
                {
                    BatchId = batch, ImgFileType = ViewResultAlgType.Ghost, ResultCode = 0,
                    version = LineGhostHistory.Version, CreateDate = DateTime.Now
                }).ExecuteReturnIdentity();
                var sites = new (int X, int Y)[] { (40, 40), (200, 40), (120, 120), (40, 200), (200, 200) };
                var points = sites.Select((s, i) =>
                {
                    int primary = direction == LineGhostDirection.Vertical ? s.X : s.Y;
                    int along = direction == LineGhostDirection.Vertical ? s.Y : s.X;
                    double distance = i == 2 ? center : 0;
                    return new LineGhostPoint(i + 1, s.X - 20, s.Y - 20, 41, 41, along - 12, 25, primary, primary + distance, 0, distance > 0 ? 5 : 0);
                }).ToArray();
                var data = new LineGhostMeasurement(240, 240, direction, points);
                db.Insertable(new DetailCommonModel { PId = id, ResultJson = AlgorithmJson.ToElement(data).GetRawText() }).ExecuteCommand();
                return id;
            }
            Insert(11, LineGhostDirection.Vertical, 6);
            Insert(12, LineGhostDirection.Horizontal, 8);
            var total = new ObjectiveTestResult { TotalResult = true };
            Assert.False(Assert.IsType<JObject>(JObject.FromObject(total)["LineGhostTestResults"]).HasValues);
            IProcessExecutionContext Step(int id) => new(Open)
            {
                Batch = new MeasureBatchModel { Id = id }, Result = new() { Result = true, BatchId = id }, ObjectiveTestResult = total
            };
            var process = new LineGhostProcess();
            process.Config.RecipeConfig.CenterLimitPx = 8;
            var v = Step(11);
            Assert.True(await process.Execute(v), v.Result.Msg);
            Assert.True(v.Result.Result);
            process.Config.Direction = LineGhostDirection.Horizontal;
            var h = Step(12);
            Assert.True(await process.Execute(h), h.Result.Msg);
            Assert.False(h.Result.Result);
            Assert.False(total.TotalResult);
            Assert.Empty(total.DynamicTestResults);
            var json = JObject.FromObject(total);
            Assert.Equal(6, (double?)json.SelectToken("LineGhostTestResults.LineGhostV.P3.Value"));
            Assert.Equal(8, (double?)json.SelectToken("LineGhostTestResults.LineGhostH.P3.Value"));
            var saved = json.ToObject<ObjectiveTestResult>()!;
            Assert.Equal(2, saved.LineGhostTestResults.Count);
            Assert.Equal(10, ObjectiveTestResultMetricCollector.Collect(saved).Count);
            var resolver = new ObjectiveTestResultValueResolver(saved);
            Assert.Same(saved.LineGhostTestResults["LineGhostV"].P3, resolver.Find("lineghostv", "p3"));
            foreach (var rows in new[]
            {
                ObjectiveTestResultCsvExporter.CollectRows(saved, true),
                LuxCsvProjector.CollectRows(saved, LuxCsvFormat.Current),
                LuxCsvProjector.CollectRows(saved, LuxCsvFormat.Legacy),
                SzCsvProjector.CollectRows(saved, null, UniformityDisplayFormat.Percentage)
            })
            {
                Assert.Equal(10, rows.Count);
                Assert.Equal(new[] { "P1", "P2", "P3", "P4", "P5" }, rows.Where(r => r.TestScreen == "LineGhostV").Select(r => r.TestItem));
                Assert.Equal(new[] { "0", "0", "8", "0", "0" }, rows.Where(r => r.TestScreen == "LineGhostH").Select(r => r.TestValue));
                Assert.Contains(rows, r => r.ToCsvLine() == "LineGhostV,P3,6,px,0,8,pass");
                Assert.Contains(rows, r => r.ToCsvLine() == "LineGhostH,P3,8,px,0,8,fail");
            }
            Assert.Equal("LineGhostV,P3,6,px,0,8,pass", process.GetObjectiveCsvRows(v.Result)[2].ToCsvLine());
            Assert.Equal("LineGhostH,P3,8,px,0,8,fail", process.GetObjectiveCsvRows(h.Result)[2].ToCsvLine());
            Assert.False(await process.Execute(Step(11)));
            Assert.True(total.LineGhostTestResults["LineGhostH"].P3.MeasurementUnavailable);
            Assert.Equal(6, total.LineGhostTestResults["LineGhostV"].P3.Value);
            Assert.All(ObjectiveTestResultCsvExporter.CollectRows(total, true).Where(row => row.TestScreen == "LineGhostH"),
                row => Assert.Equal("", row.TestValue));
            process.Config.Key = " Panel ";
            total.DynamicTestResults["Panel"] = [new() { Name = "Other", Value = 42 }];
            var custom = Step(12);
            Assert.True(await process.Execute(custom), custom.Result.Msg);
            Assert.Equal(8, total.LineGhostTestResults["Panel"].P3.Value);
            process.Config.Key = "panel";
            Assert.False(await process.ExecuteFailure(custom));
            Assert.Equal(3, total.LineGhostTestResults.Count);
            Assert.True(total.LineGhostTestResults["Panel"].P3.MeasurementUnavailable);
            Assert.Equal(42, Assert.Single(total.DynamicTestResults["Panel"]).Value);
            process.Config.Key = string.Empty;
            Insert(12, LineGhostDirection.Horizontal, 0);
            Assert.False(await process.Execute(Step(12)));
        }
        finally { File.Delete(path); }

        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite,
            InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true
        });
    }

    [Fact]
    public void EarlierDynamicMeasurementsStillExportFromHistory()
    {
        var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(
            """{"DynamicTestResults":{"LineGhostV":[{"Name":"P3","Value":4,"Unit":"px"}]}}""")!;
        Assert.Equal("LineGhostV,P3,4,px,0,0,pass", Assert.Single(ObjectiveTestResultCsvExporter.CollectRows(saved, true)).ToCsvLine());
        Assert.Equal(4, new ObjectiveTestResultValueResolver(saved).Find("LineGhostV", "P3")!.Value);
    }
}
