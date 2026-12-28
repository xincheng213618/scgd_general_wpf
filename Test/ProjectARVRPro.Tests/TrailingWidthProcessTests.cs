using ColorVision.Algorithms;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.TrailingWidth;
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
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Tests;

public sealed class TrailingWidthProcessTests
{
    [Fact]
    public void ReplaysAndExportsLegacySnapshotsWithoutAddingVerticalValues()
    {
        var step = new ProjectARVRReuslt
        {
            ViewResultJson = """
                {"OutputKey":"Old","SourceMasterId":5,
                 "Measurement":{"ImageWidth":90,"ImageHeight":60,"Rows":1,"Columns":1,"Blocks":[
                   {"Point":1,"X":20,"Y":15,"Width":40,"Height":30,"SampleTop":22,"SampleHeight":15,
                    "Peak":0.9,"Left30X":21,"Left80X":27,"Right80X":55,"Right30X":57,"Reason":""}]},
                 "Items":[{"Name":"MaxTrailingWidth","Value":6,"TestValue":"6","Unit":"px"},
                          {"Name":"P1_L","Value":6,"TestValue":"6","Unit":"px"},
                          {"Name":"P1_R","Value":2,"TestValue":"2","Unit":"px"}]}
                """
        };
        var process = new TrailingWidthProcess();
        var rows = process.GetObjectiveCsvRows(step);
        Assert.Equal(3, rows.Count);
        Assert.Equal("Old,P1_R,2,px,0,0,pass", rows[^1].ToCsvLine());
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            var paragraph = new Paragraph();
            process.GenText(new IProcessExecutionContext { Result = step }, paragraph, Brushes.Black, 13);
            Assert.Single(paragraph.Inlines.OfType<Hyperlink>()).RaiseEvent(new System.Windows.RoutedEventArgs(Hyperlink.ClickEvent));
            string text = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
            Assert.Contains("Max 6 px", text);
            Assert.Matches(@"P1\s+左\s+6 px\s+右\s+2 px", text);
            Assert.DoesNotContain("四方向", text);
        });
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(10, false, false)]
    [InlineData(12, false, false)]
    [InlineData(14, true, false)]
    [InlineData(0, true, true)]
    public async Task ParsesTheCurrentBatchAndExportsTheOriginalLimits(double limit, bool pass, bool usePoi)
    {
        const int width = 300, height = 240;
        var pixels = new byte[width * height];
        for (int i = 0; i < 9; i++)
        {
            int x = 25 + 100 * (i % 3), top = 20 + 80 * (i / 3);
            for (int y = top; y < top + 20; y++)
            {
                Array.Fill(pixels, (byte)(i == 7 ? 240 : 200), y * width + x, 20);
                if (i == 8)
                    for (int k = 1; k < 20; k++) pixels[y * width + x + 19 + k] = (byte)(200 - 10 * k);
            }
            if (i == 7)
            {
                for (int k = 1; k < 10; k++) Array.Fill(pixels, (byte)(240 - 24 * k), (top - k) * width + x, 20);
                for (int k = 1; k < 24; k++) Array.Fill(pixels, (byte)(240 - 10 * k), (top + 19 + k) * width + x, 20);
            }
        }
        using var image = new AlgorithmImageBuffer(width, height, width, AlgorithmImageFormat.Gray8, pixels);
        var parameters = new TrailingWidthParameters();
        if (usePoi)
        {
            // Same threshold span on these linear ramps, with a different pair of crossing coordinates.
            parameters.LowRatio = 0.2;
            parameters.HighRatio = 0.7;
            parameters.PoiPoints = Enumerable.Range(0, 9)
                .Select(i => new TrailingWidthPoi(35 + 100 * (i % 3), 30 + 80 * (i / 3), $"P{i + 1}")).ToArray();
        }
        using var measurement = await ImageAlgorithmPlatform.Runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(DisplayMetrologyIds.TrailingWidth, parameters),
            Inputs = [new AlgorithmInput { Name = "source", Image = image }],
            RequiredCapabilities = AlgorithmHostCapabilities.Flow | AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
        });
        var data = Assert.Single(measurement.Artifacts.OfType<AlgorithmStructuredDataArtifact>(), a => a.Schema == TrailingWidthMeasurement.Schema);
        string path = Path.GetTempFileName();
        try
        {
            using var db = Open();
            db.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(DetailCommonModel));
            var batch = new MeasureBatchModel { Id = 31 };
            int InsertMaster(int batchId) => db.Insertable(new AlgResultMasterModel
            {
                BatchId = batchId, ImgFileType = ViewResultAlgType.TrailingWidth, ResultCode = 0,
                version = TrailingWidthHistory.Version, CreateDate = DateTime.Now
            }).ExecuteReturnIdentity();
            int id = InsertMaster(batch.Id);
            InsertMaster(batch.Id + 1);
            db.Insertable(new DetailCommonModel { PId = id, ResultJson = data.Data.GetRawText() }).ExecuteCommand();
            var ctx = new IProcessExecutionContext(Open) { Batch = batch, Result = new() { Result = true }, ObjectiveTestResult = new() { TotalResult = true } };
            var process = new TrailingWidthProcess();
            var config = process.Config;
            config.RecipeConfig.UpperLimitPx = limit;
            ctx.Result.BatchId = batch.Id;
            ctx.Result.ProcessTypeFullName = process.GetType().FullName;
            ctx.Result.ProcessConfigJson = JsonConvert.SerializeObject(config);
            Assert.True(await process.Execute(ctx), ctx.Result.Msg);
            Assert.Equal(pass, ctx.Result.Result);
            Assert.Equal(pass, ctx.ObjectiveTestResult.TotalResult);
            Assert.Empty(ctx.ObjectiveTestResult.DynamicTestResults);
            var widthResult = ctx.ObjectiveTestResult.TrailingWidthTestResults["TrailingWidth"];
            Assert.Equal(12, widthResult.MaxTrailingWidth.Value);
            Assert.Equal(limit, widthResult.MaxTrailingWidth.UpLimit);
            Assert.Equal(pass, widthResult.MaxTrailingWidth.TestResult);
            Assert.Equal(Enumerable.Range(1, 9), widthResult.Points.Select(p => p.Point));
            Assert.Equal(1, widthResult.Points[8].Left.Value);
            Assert.Equal(10, widthResult.Points[8].Right.Value);
            Assert.Equal(5, widthResult.Points[7].Top.Value);
            Assert.Equal(12, widthResult.Points[7].Bottom.Value);
            Assert.All(widthResult.Points.SelectMany(p => new[] { p.Top, p.Bottom, p.Left, p.Right }), detail =>
            {
                Assert.Equal(limit, detail.UpLimit);
                Assert.Equal(limit > 0, detail.ExclusiveUpperLimit);
                Assert.Equal(limit == 0 || detail.Value < limit, detail.TestResult);
            });
            var json = JObject.FromObject(ctx.ObjectiveTestResult);
            Assert.Null(json.SelectToken("TrailingWidthTestResults.TrailingWidth.Items"));
            Assert.Equal(1, (int?)json.SelectToken("TrailingWidthTestResults.TrailingWidth.Points[0].Point"));
            Assert.Equal(limit, (double?)json.SelectToken("TrailingWidthTestResults.TrailingWidth.Points[0].Top.UpLimit"));
            Assert.Equal(pass, (bool?)json.SelectToken("TrailingWidthTestResults.TrailingWidth.Points[7].Bottom.TestResult"));
            config.OutputKey = "Changed";
            config.RecipeConfig.UpperLimitPx = 99;
            using var history = new ResultJsonPayloadStorageTests.TemporaryPayloadDatabase();
            using var manager = new ViewResultManager(history.Path, new ViewResultManagerConfig());
            using var local = history.CreateClient();
            manager.Save(ctx.Result);
            int summaryId = manager.SaveObjectiveTestResult(0, ctx.Result, ctx.ObjectiveTestResult, timing: null);
            var step = local.Queryable<ProjectARVRReuslt>().InSingle(ctx.Result.Id);
            step.ViewResultJson = ResultJsonPayloadStorage.LoadViewResultJson(local, step.Id);
            var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(ResultJsonPayloadStorage.LoadObjectiveTestResultJson(local, summaryId)!)!;
            Assert.Equal(pass, saved.TotalResult);
            Assert.Equal(pass, saved.TrailingWidthTestResults["TrailingWidth"].MaxTrailingWidth.TestResult);
            Assert.Equal(12, new ObjectiveTestResultValueResolver(saved).Find("trailingwidth", "P8_B")!.Value);
            Assert.Equal(37, ObjectiveTestResultMetricCollector.Collect(saved).Count);
            var rows = new ProjectARVRResultCsvExporter.FlowCsvReader([process]).CollectRows([step]);
            Assert.Equal(37, rows.Count);
            Assert.Equal($"TrailingWidth,MaxTrailingWidth,12,px,0,{limit},{(pass ? "pass" : "fail")}", rows[0].ToCsvLine());
            Assert.Equal($"TrailingWidth,P9_R,10,px,0,{limit},{(limit == 10 ? "fail" : "pass")}", rows[18].ToCsvLine());
            Assert.Equal($"TrailingWidth,P8_T,5,px,0,{limit},pass", rows[33].ToCsvLine());
            Assert.Equal($"TrailingWidth,P8_B,12,px,0,{limit},{(pass ? "pass" : "fail")}", rows[34].ToCsvLine());
            foreach (var exported in new[]
            {
                ObjectiveTestResultCsvExporter.CollectRows(saved, true),
                LuxCsvProjector.CollectRows(saved, LuxCsvFormat.Current),
                LuxCsvProjector.CollectRows(saved, LuxCsvFormat.Legacy),
                SzCsvProjector.CollectRows(saved, null, UniformityDisplayFormat.Percentage)
            })
                Assert.Equal(rows.Select(row => row.ToCsvLine()), exported.Select(row => row.ToCsvLine()));
            ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
            {
                var paragraph = new Paragraph();
                process.GenText(new IProcessExecutionContext { Result = step }, paragraph, Brushes.Black, 13);
                string Text() => new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
                string summary = Text();
                Assert.Contains("Max 12 px", summary);
                Assert.Contains("展开四方向明细", summary);
                Assert.Contains(limit == 0 ? "仅测量" : $"要求 < {limit} px  {(pass ? "PASS" : "FAIL")}", summary);
                for (int point = 1; point <= 9; point++)
                    Assert.Matches($@"P{point}\s+{(point == 8 ? 12 : point == 9 ? 10 : 1)} px", summary);
                Assert.DoesNotMatch(@"P9\s+左", summary);
                var toggle = Assert.Single(paragraph.Inlines.OfType<Hyperlink>());
                toggle.RaiseEvent(new System.Windows.RoutedEventArgs(Hyperlink.ClickEvent));
                Assert.Matches(@"P9\s+左\s+1 px\s+右\s+10 px", Text());
                Assert.Matches(@"P8\s+左\s+1 px\s+右\s+1 px\s+上\s+5 px\s+下\s+12 px", Text());
                toggle.RaiseEvent(new System.Windows.RoutedEventArgs(Hyperlink.ClickEvent));
                Assert.Equal(summary, Text());
            });

            config.OutputKey = "TrailingWidth";
            Assert.False(await process.ExecuteFailure(ctx));
            var missing = ctx.ObjectiveTestResult.TrailingWidthTestResults["TrailingWidth"];
            Assert.True(missing.MaxTrailingWidth.MeasurementUnavailable);
            Assert.False(missing.MaxTrailingWidth.TestResult);
            Assert.Empty(missing.Points);
            Assert.Empty(ctx.ObjectiveTestResult.DynamicTestResults);
            InsertMaster(batch.Id);
            Assert.False(await process.Execute(ctx));
            Assert.False(ctx.ObjectiveTestResult.TotalResult);
            Assert.True(ctx.ObjectiveTestResult.TrailingWidthTestResults["TrailingWidth"].MaxTrailingWidth.MeasurementUnavailable);
            Assert.Empty(ctx.ObjectiveTestResult.TrailingWidthTestResults["TrailingWidth"].Points);
            Assert.Equal("TrailingWidth,MaxTrailingWidth,,px,0,99,fail", Assert.Single(process.GetObjectiveCsvRows(ctx.Result)).ToCsvLine());
            Assert.Equal("TrailingWidth,MaxTrailingWidth,,px,0,99,fail",
                Assert.Single(ObjectiveTestResultCsvExporter.CollectRows(ctx.ObjectiveTestResult, true)).ToCsvLine());
        }
        finally { File.Delete(path); }

        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False", DbType = DbType.Sqlite,
            InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true
        });
    }
}
