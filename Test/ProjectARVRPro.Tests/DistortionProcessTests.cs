using ColorVision.Core;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.SocketProtocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.LegacyARVR;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Distortion;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class DistortionProcessTests
{
    private const string ValidTv = """{"TV_distortion":{"horizontalRatio":0,"verticalRatio":0}}""";

    [Theory]
    [InlineData("""{"PointSource":1,"SaveCsv":true}""")]
    [InlineData("""{"Key":"  "}""")]
    [InlineData("""{"Key":"Distortion"}""")]
    [InlineData("""{"Key":" distortion "}""")]
    public async Task DefaultKeyPublishesBothCustomerJsonPathsAndKeepsLegacyTvFields(string config)
    {
        const string source = """
            {"TV_distortion":{"horizontalRatio":0.125,"verticalRatio":0,"finalPoints":[{"x":20,"y":30}]},
             "Optic_Distortion":{"opticRatio":-0.25},"Analysis":{"Geometry":{"MaximumTiltDegrees":1.5}}}
            """;
        using var files = new DistortionFiles(source);
        var ctx = CreateContext(files.OpenDatabase());
        var process = new DistortionProcess();
        process.SetProcessConfig(config);
        if (!config.Contains("Key", StringComparison.Ordinal))
            Assert.Equal("Distortion", process.Config.Key);
        Assert.True(await process.Execute(ctx));
        var objective = ctx.ObjectiveTestResult;
        Assert.Same(objective.DistortionTestResult, objective.DistortionTestResults["Distortion"]);
        Assert.All(process.GetObjectiveCsvRows(ctx.Result), row => Assert.Equal("Distortion", row.TestScreen));

        var data = SerializeData(objective);
        var fixedResult = Assert.IsType<JObject>(data["DistortionTestResult"]);
        Assert.True(JToken.DeepEquals(fixedResult, data.SelectToken("DistortionTestResults.Distortion")));
        Assert.Equal(0.125, (double?)fixedResult.SelectToken("HorizontalTVDistortion.Value"));
        Assert.Equal(0, (double?)fixedResult.SelectToken("VerticalTVDistortion.Value"));
        Assert.Equal(-0.25, (double?)fixedResult.SelectToken("OpticDistortion.Value"));
        Assert.Equal(1.5, (double?)fixedResult.SelectToken("MaximumTiltDegrees.Value"));
        Assert.Equal(20, (double?)fixedResult.SelectToken("Points[0].X"));
        Assert.Equal(30, (double?)fixedResult.SelectToken("Points[0].Y"));
        Assert.Equal(JTokenType.Null, fixedResult.SelectToken("Points[0].D")!.Type);
        Assert.Null(fixedResult.Property("Top"));
        Assert.Null(fixedResult.Property("GridRows"));
        Assert.Null(fixedResult.Property("GridColumns"));
        Assert.Null(data.SelectToken("DynamicTestResults.Distortion"));

        var saved = data.ToObject<ObjectiveTestResult>()!;
        Assert.Single(ObjectiveTestResultCsvExporter.CollectRows(saved, true),
            row => row.TestScreen == "Distortion" && row.TestItem == "HorizontalTVDistortion");
        var flat = SerializeData(LegacyARVRConverter.ToLegacy(saved));
        Assert.True((bool?)flat["FlowDistortionTestReslut"]);
        Assert.Equal(0.125, (double?)flat.SelectToken("HorizontalTVDistortion.Value"));
        Assert.Equal(0, (double?)flat.SelectToken("VerticalTVDistortion.Value"));
        Assert.Equal(0.125.ToString("F5") + "%", (string?)flat.SelectToken("HorizontalTVDistortion.TestValue"));
        Assert.Null(flat.Property("DistortionTestResults"));
        saved.DistortionTestResult = null!;
        Assert.True(JToken.DeepEquals(flat, SerializeData(LegacyARVRConverter.ToLegacy(saved))));

        Assert.False(await process.ExecuteFailure(ctx));
        Assert.Null(objective.DistortionTestResult);
        Assert.Empty(Assert.IsType<JObject>(SerializeData(objective)["DistortionTestResults"]));
        Assert.False(LegacyARVRConverter.ToLegacy(objective).FlowDistortionTestReslut);
    }

    private static JObject SerializeData(object result)
    {
        var response = new SocketResponse { EventName = "ProjectARVRResult", Data = result };
        return Assert.IsType<JObject>(JObject.Parse(JsonConvert.SerializeObject(response))["Data"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GridDetailsFollowCameraOrderAndOpticalPointIdsWithoutAddingJudgments(bool archived)
    {
        var points = Enumerable.Range(0, 35).Select(i =>
        {
            double x = (i % 5 - 2) * 60, y = (i / 5 - 3) * 90;
            double scale = 1 - 1e-7 * (x * x + y * y);
            return new GridDistortionPoint
            {
                Id = i, Row = i / 5, Col = i % 5,
                X = 500 + (x - y * 0.01) * scale, Y = 700 + (y + x * 0.01) * scale
            };
        }).ToArray();
        double Span(int a, int b) => double.Hypot(points[a].X - points[b].X, points[a].Y - points[b].Y);
        var grid = new GridDistortionResult
        {
            Success = true, ExpectedRows = 7, ExpectedCols = 5, Points = points,
            ReferencePointIds = [0, 2, 4, 15, 17, 19, 30, 32, 34],
            Metrics = new() { TopWidth = Span(0, 4), BottomWidth = Span(30, 34), LeftHeight = Span(0, 30), RightHeight = Span(4, 34) }
        };
        var analysis = GridDistortionAnalysis.Calculate(grid);
        Assert.True(analysis.Optical.IsAvailable);
        var reversed = analysis with { Optical = analysis.Optical with { Samples = analysis.Optical.Samples.Reverse().ToArray() } };
        using var files = new DistortionFiles(LocalGridDistortionResultPersistence.BuildLegacyResultJson(grid, reversed));
        var ctx = CreateContext(files.OpenDatabase());
        IProcess process = archived ? new DistortionDynamicProcess { Config = new() { Name = "Panel" } } : new DistortionProcess();
        var recipe = Assert.IsType<DistortionRecipeConfig>(process.GetRecipeConfig());
        recipe.DistortionTop.B = 0.25;
        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var data = SerializeData(ctx.ObjectiveTestResult);
        var result = Assert.IsType<JObject>(data.SelectToken(archived ? "DistortionTestResults.Panel" : "DistortionTestResults.Distortion"));
        if (!archived) Assert.True(JToken.DeepEquals(data["DistortionTestResult"], result));
        Assert.Equal(["Points", "Top", "Bottom", "Left", "Right"], result.Properties().TakeLast(5).Select(p => p.Name));
        var measured = Assert.IsType<JArray>(result["Points"]);
        Assert.Equal(35, measured.Count);
        var expected = analysis.Optical.Samples.ToDictionary(p => p.PointId, p => p.RadialPercent);
        foreach (var p in points)
        {
            var point = measured[p.Id];
            Assert.Equal((p.Id + 1, p.Row + 1, p.Col + 1), ((int)point["Point"]!, (int)point["Row"]!, (int)point["Column"]!));
            Assert.Equal((p.X, p.Y), ((double)point["X"]!, (double)point["Y"]!));
            Assert.Equal(p.Id == 17 ? 0d : expected[p.Id], (double)point["D"]!);
        }
        void Edge(string key, double length, double angle, double distortion)
        {
            var edge = Assert.IsType<JObject>(result[key]);
            Assert.Equal(["Length", "Angle", "Distortion"], edge.Properties().Select(p => p.Name));
            Assert.Equal((length, angle, distortion), ((double)edge["Length"]!, (double)edge["Angle"]!, (double)edge["Distortion"]!));
        }
        Edge("Top", Span(0, 4), analysis.Geometry.TopTiltDegrees, analysis.ReferencePoint9.TopPercent);
        Edge("Bottom", Span(30, 34), analysis.Geometry.BottomTiltDegrees, analysis.ReferencePoint9.BottomPercent);
        Edge("Left", Span(0, 30), analysis.Geometry.LeftTiltDegrees, analysis.ReferencePoint9.LeftPercent);
        Edge("Right", Span(4, 34), analysis.Geometry.RightTiltDegrees, analysis.ReferencePoint9.RightPercent);
        Assert.Equal(analysis.ReferencePoint9.TopPercent + 0.25, (double)result.SelectToken("DistortionTop.Value")!, 10);
        Assert.Equal(11, process.GetObjectiveCsvRows(ctx.Result).Count);
        // Archived snapshots also have a separate Items collection. Count the published screen once.
        Assert.Equal(11, ObjectiveTestItemCollector.CollectFromJson(result.ToString(Formatting.None)).Count);
    }

    [Fact]
    public async Task UnavailableFitKeepsPointsAndMeasuredZeroEdgesWithoutFailingTheScreen()
    {
        var points = Enumerable.Range(0, 35).Select(id => new { id, x = id % 5 * 10, y = id / 5 * 20 });
        using var files = new DistortionFiles(JsonConvert.SerializeObject(new
        {
            GridDistortion = new { ExpectedRows = 7, ExpectedCols = 5, Metrics = new { TopWidth = 40 } },
            TV_distortion = new { horizontalRatio = 0, verticalRatio = 0, finalPoints = points },
            Point9_distortion = new { topRatio = 0 },
            Analysis = new
            {
                Geometry = new { TopTiltDegrees = 0 },
                Optical = new
                {
                    IsAvailable = false,
                    Samples = new object[]
                    {
                        new { PointId = 0, RadialPercent = 99 },
                        new { PointId = 1, RadialPercent = "NaN" },
                        new { PointId = 2, RadialPercent = 1 },
                        new { PointId = 2, RadialPercent = 2 },
                        new { PointId = 17, RadialPercent = 5 }
                    }
                }
            }
        }));
        var ctx = CreateContext(files.OpenDatabase());
        var process = new DistortionProcess();
        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var result = ctx.ObjectiveTestResult.DistortionTestResult;
        Assert.Equal(35, result.Points.Count);
        Assert.Null(result.OpticDistortion);
        Assert.Equal(99d, result.Points[0].D);
        Assert.Equal(0d, result.Points[17].D);
        Assert.All(result.Points.Where(p => p.Point is not (1 or 18)), point => Assert.Null(point.D));
        Assert.Equal(3, process.GetObjectiveCsvRows(ctx.Result).Count);
        Assert.True(result.Top is { Length: 40, Angle: 0, Distortion: 0 });
        Assert.Null(result.Bottom);
        Assert.Null(result.Left);
        Assert.Null(result.Right);
    }

    [Fact]
    public async Task ArchivedParserWritesOnlyTheTypedScreenWithoutTouchingSameNamedDynamicData()
    {
        using var files = new DistortionFiles(ValidTv);
        var ctx = CreateContext(files.OpenDatabase());
        var process = new DistortionDynamicProcess { Config = new() { Name = " Panel " } };
        var fixedOutput = ctx.ObjectiveTestResult.DistortionTestResult;
        Assert.True(await process.Execute(ctx));
        Assert.Equal("Panel", Assert.Single(ctx.ObjectiveTestResult.DistortionTestResults).Key);
        Assert.Same(fixedOutput, ctx.ObjectiveTestResult.DistortionTestResult);
        Assert.Equal("previous", Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults["Panel"]).Name);
        Assert.False(await process.ExecuteFailure(ctx));
        Assert.Empty(ctx.ObjectiveTestResult.DistortionTestResults);
        Assert.Equal("previous", Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults["Panel"]).Name);
    }

    [Fact]
    public async Task KeyedDistortionKeepsOtherScreensAndPreservesTheFullLocalTvGrid()
    {
        var points = Enumerable.Range(0, 35).Select(i => new { x = i % 7 * 50.5, y = i / 7 * 40.25 }).ToArray();
        using var files = new DistortionFiles(JsonConvert.SerializeObject(new
        {
            Algorithm = "GridDistortionV2",
            GridDistortion = new { ExpectedRows = 5, ExpectedCols = 7 },
            TV_distortion = new { horizontalRatio = 0.125, verticalRatio = 0, finalPoints = points }
        }));
        files.AddRecord(JsonConvert.SerializeObject(new { Point9_distortion = new { topRatio = 0, finalPoints = points.Take(9) } }));
        var ctx = CreateContext(files.OpenDatabase());
        var process = new DistortionProcess();
        Assert.True(await process.Execute(ctx));
        var single = ctx.ObjectiveTestResult.DistortionTestResult;
        process.Config.Key = " Distortion_R ";
        process.Config.ShowConfig = "F3";
        process.Config.RecipeConfig.HorizontalTVDistortion.B = 0.25;
        Assert.True(await process.Execute(ctx));
        var snapshot = JsonConvert.DeserializeObject<DistortionViewTestResult>(ctx.Result.ViewResultJson!)!;
        Assert.Equal((5, 7), (snapshot.GridRows, snapshot.GridColumns));
        Assert.Equal(points.Select(p => (p.x, p.y)), snapshot.Points.Select(p => (p.X, p.Y)));
        var red = ctx.ObjectiveTestResult.DistortionTestResults["Distortion_R"];
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal("Distortion_R", row.TestScreen));
        Assert.Equal("%", rows[0].Unit);
        Assert.Equal(0.375.ToString("F3"), rows[0].MetricValue);
        var payload = SerializeData(ctx.ObjectiveTestResult);
        Assert.Equal(0.125, (double?)payload.SelectToken("DistortionTestResult.HorizontalTVDistortion.Value"));
        Assert.Equal(0.125, (double?)payload.SelectToken("DistortionTestResults.Distortion.HorizontalTVDistortion.Value"));
        Assert.Equal(0.375, (double?)payload.SelectToken("DistortionTestResults.Distortion_R.HorizontalTVDistortion.Value"));
        Assert.Null(payload.SelectToken("DynamicTestResults.Distortion_R"));
        var saved = payload.ToObject<ObjectiveTestResult>()!;
        Assert.Single(ObjectiveTestResultCsvExporter.CollectRows(saved, true),
            row => row.TestScreen == "Distortion_R" && row.TestItem == "HorizontalTVDistortion");
        process.Config.Key = "Distortion_B";
        Assert.True(await process.Execute(ctx));
        var metrics = ObjectiveTestResultMetricCollector.Collect(ctx.ObjectiveTestResult);
        Assert.Single(metrics, metric => metric.Header == "Distortion_R_HorizontalTVDistortion");
        Assert.Single(metrics, metric => metric.Header == "Distortion_B_HorizontalTVDistortion");
        Assert.False(await process.ExecuteFailure(ctx));
        Assert.False(ctx.ObjectiveTestResult.DynamicTestResults.ContainsKey("Distortion_B"));
        Assert.False(ctx.ObjectiveTestResult.DistortionTestResults.ContainsKey("Distortion_B"));
        Assert.Equal(0.375, ctx.ObjectiveTestResult.DistortionTestResults["Distortion_R"].HorizontalTVDistortion.Value);
        Assert.Same(red, ctx.ObjectiveTestResult.DistortionTestResults["Distortion_R"]);
        Assert.Same(single, ctx.ObjectiveTestResult.DistortionTestResult);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""" "TV_distortion":{"finalPoints":[{"x":1}]}, """)]
    public async Task ServiceMetricsWithoutUsableTvPointsNeverDrawAnotherPointSet(string tv)
    {
        string json = "{" + tv + """
            "Point9_distortion":{"topRatio":0,"finalPoints":[{"x":1,"y":2}]},
            "Optic_Distortion":{"opticRatio":0,"finalPoints":[{"x":3,"y":4}]}}
            """;
        using var files = new DistortionFiles(json);
        var process = new DistortionProcess();
        process.SetProcessConfig("""{"PointSource":1}""");
        var ctx = CreateContext(files.OpenDatabase());
        Assert.True(await process.Execute(ctx));
        Assert.Empty(JsonConvert.DeserializeObject<DistortionViewTestResult>(ctx.Result.ViewResultJson!)!.Points);
        Assert.Equal(2, process.GetObjectiveCsvRows(ctx.Result).Count);
    }

    [Theory]
    [InlineData(false, null, "实际 0 条")]
    [InlineData(true, """{"TV_distortion":{}}""", "没有可判定")]
    [InlineData(false, """{"TV_distortion":{"horizontalRatio":0}}""", "缺少水平或垂直")]
    [InlineData(true, """{"TV_distortion":{"verticalRatio":0},"Point9_distortion":{"keyStoneHoriRatio":0}}""", "缺少水平或垂直")]
    [InlineData(false, """{"TV_distortion":{"horizontalRatio":null,"verticalRatio":null},"Point9_distortion":{"topRatio":0}}""", "horizontalRatio")]
    [InlineData(false, """{"Optic_Distortion":{"opticRatio":"NaN"}}""", "opticRatio")]
    [InlineData(true, """{"Point9_distortion":{"leftRatio":"Infinity"}}""", "leftRatio")]
    public async Task NoOrInvalidMeasurementsFailAndClearOnlyTheAffectedOutput(bool dynamic, string? source, string reason)
    {
        using var files = new DistortionFiles(source);
        await AssertRejected(files, dynamic, reason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task FailedMasterRejectsBeforeReadingAnyDetails(bool dynamic, bool hasStaleDetail)
    {
        using var files = new DistortionFiles(ValidTv);
        files.AddRecord(ValidTv, detailCount: hasStaleDetail ? 1 : 0, resultCode: -1, result: "IncompleteGrid");

        string message = await AssertRejected(files, dynamic, "畸变结果 ID 2 执行失败，ResultCode=-1");

        Assert.Contains("IncompleteGrid", message);
        Assert.Empty(files.DetailReads);
    }

    [Theory]
    [InlineData(false, null, 0, "实际 0 条")]
    [InlineData(true, ValidTv, 2, "实际 2 条")]
    [InlineData(false, null, 1, "结果文件缺失")]
    [InlineData(true, "null", 1, "内容为空")]
    [InlineData(false, "{bad", 1, "明细")]
    [InlineData(true, """{"TV_distortion":{"finalPoints":[{"id":1,"x":2,"y":3}]}}""", 1, "没有可判定")]
    [InlineData(false, """{"Analysis":{"Geometry":{}},"Optic_Distortion":null}""", 1, "没有可判定")]
    [InlineData(true, """{"TV_distortion":{"horizontalRatio":0},"Point9_distortion":{"topRatio":0}}""", 1, "缺少水平或垂直")]
    public async Task GoodMeasurementCannotMaskAnInvalidSecondRecord(bool dynamic, string? json, int rows, string reason)
    {
        using var files = new DistortionFiles(ValidTv);
        files.AddRecord(json, detailCount: rows, resultCode: 0);

        string message = await AssertRejected(files, dynamic, reason);

        Assert.Contains("畸变结果 ID 2", message);
        Assert.Equal([1, 2], files.DetailReads);
    }

    [Fact]
    public async Task UnreadableSecondRecordDoesNotFallBackToAnOlderMeasurement()
    {
        using var files = new DistortionFiles(ValidTv);
        int second = files.AddRecord(ValidTv, resultCode: 0);
        files.FailDetailRead(second);

        await AssertRejected(files, dynamic: false, "无法读取畸变结果 ID 2 的数据库明细");
        Assert.Equal([1, 2], files.DetailReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipleValidRecordsRetainTheirMeasuredItems(bool dynamic)
    {
        using var files = new DistortionFiles(ValidTv);
        files.AddRecord("""{"Optic_Distortion":null,"Point9_distortion":{"topRatio":0}}""", resultCode: 0);
        files.AddRecord("""{"Analysis":{"Geometry":{"MaximumTiltDegrees":0}}}""", resultCode: null);
        files.AddRecord(null, detailCount: 0, resultCode: -1, version: "1.0");
        IProcess process = files.CreateProcess(dynamic);
        var ctx = CreateContext(files.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        Assert.Equal([1, 2, 3], files.DetailReads);
        Assert.Equal(new[] { "HorizontalTVDistortion", "VerticalTVDistortion", "DistortionTop", "MaximumTiltDegrees" },
            process.GetObjectiveCsvRows(ctx.Result).Select(row => row.TestItem));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ComplementaryGeometryAndTvRecordsKeepTheFailedItemInEitherOrder(bool dynamic, bool geometryFirst)
    {
        const string tilt = """{"Analysis":{"Geometry":{"MaximumTiltDegrees":1.25}}}""";
        const string difference = """{"Analysis":{"Geometry":{"MaximumEdgeLengthDifferencePercent":0}}}""";
        using var files = new DistortionFiles(geometryFirst ? tilt : ValidTv);
        files.AddRecord(difference);
        files.AddRecord(geometryFirst ? ValidTv : tilt);
        IProcess process = files.CreateProcess(dynamic);
        var recipe = Assert.IsType<DistortionRecipeConfig>(process.GetRecipeConfig());
        recipe.MaximumTiltDegrees.Max = 1;
        var ctx = CreateContext(files.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(["HorizontalTVDistortion", "VerticalTVDistortion", "MaximumTiltDegrees", "MaximumEdgeLengthDifferencePercent"],
            rows.Select(row => row.TestItem));
        Assert.Equal(("1.25", "°", "fail"), (rows[2].TestValue, rows[2].Unit, rows[2].TestResult));
        Assert.Equal(("0", "%", "pass"), (rows[3].TestValue, rows[3].Unit, rows[3].TestResult));
        var items = DistortionBatchResults.GetItems(ctx.ObjectiveTestResult.DistortionTestResults[dynamic ? "Panel" : "Distortion"]);
        Assert.Equal("previous", Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults["Panel"]).Name);
        Assert.Equal(rows.Select(row => row.TestItem), items.Select(item => item.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APreviousGeometryMeasurementCannotValidateAnEmptyRecord(bool dynamic)
    {
        using var files = new DistortionFiles("""{"Analysis":{"Geometry":{"MaximumTiltDegrees":0}}}""");
        files.AddRecord("""{"Analysis":{"Geometry":{}}}""");

        string message = await AssertRejected(files, dynamic, "没有可判定");
        Assert.Contains("畸变结果 ID 2", message);
    }

    [Fact]
    public async Task ARepeatedGeometryValueUpdatesTheSnapshotWithoutClearingAnEarlierFailure()
    {
        using var files = new DistortionFiles("""{"Analysis":{"Geometry":{"MaximumTiltDegrees":2,"MaximumEdgeLengthDifferencePercent":3}}}""");
        files.AddRecord("""{"Analysis":{"Geometry":{"MaximumTiltDegrees":0}}}""");
        var process = new DistortionProcess();
        process.Config.RecipeConfig.MaximumTiltDegrees.Max = 1;
        var ctx = CreateContext(files.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        var result = ctx.ObjectiveTestResult.DistortionTestResult;
        Assert.Equal(0, result.MaximumTiltDegrees!.Value);
        Assert.Equal(3, result.MaximumEdgeLengthDifferencePercent!.Value);
    }

    private static async Task<string> AssertRejected(DistortionFiles files, bool dynamic, string reason)
    {
        IProcess process = files.CreateProcess(dynamic);
        var ctx = CreateContext(files.OpenDatabase());
        var fixedOutput = ctx.ObjectiveTestResult.DistortionTestResult;
        var dynamicOutput = ctx.ObjectiveTestResult.DynamicTestResults["Panel"];
        ctx.ObjectiveTestResult.DistortionTestResults["Panel"] = new();
        ctx.ObjectiveTestResult.DistortionTestResults["Distortion"] = fixedOutput;
        var other = ctx.ObjectiveTestResult.DynamicTestResults["panel"];
        ctx.Result.ViewResultJson = "previous snapshot";

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains(reason, ctx.Result.Msg);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Same(other, ctx.ObjectiveTestResult.DynamicTestResults["panel"]);
        Assert.Same(dynamicOutput, ctx.ObjectiveTestResult.DynamicTestResults["Panel"]);
        Assert.Equal(dynamic ? "Distortion" : "Panel", Assert.Single(ctx.ObjectiveTestResult.DistortionTestResults).Key);
        if (dynamic)
            Assert.Same(fixedOutput, ctx.ObjectiveTestResult.DistortionTestResult);
        else
            Assert.Null(ctx.ObjectiveTestResult.DistortionTestResult);
        return ctx.Result.Msg;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RealTvZerosAndCorrectionsKeepExistingReportFormats(bool dynamic, bool outsideLimit)
    {
        const string source = """{"tv_DISTORTION":{"horizontalRatio":"0","verticalRatio":0}}""";
        using var files = new DistortionFiles(source);
        IProcess process = files.CreateProcess(dynamic);
        var recipe = Assert.IsType<DistortionRecipeConfig>(process.GetRecipeConfig());
        recipe.VerticalTVDistortion.B = outsideLimit ? 3 : 0;
        var ctx = CreateContext(files.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.Equal(!outsideLimit, ctx.Result.Result);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(new[] { "HorizontalTVDistortion", "VerticalTVDistortion" }, rows.Select(row => row.TestItem));
        Assert.Equal(new[] { "0", outsideLimit ? "3" : "0" }, rows.Select(row => row.TestValue));
        Assert.Equal(new[] { "pass", outsideLimit ? "fail" : "pass" }, rows.Select(row => row.TestResult));
        Assert.All(rows, row => Assert.Equal(dynamic ? "%" : string.Empty, row.Unit));
        string formattedZero = 0d.ToString(dynamic ? "F2" : "F5");
        Assert.Equal(dynamic ? formattedZero : formattedZero + "%", rows[0].MetricValue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialLegacyRatiosAndGeometryKeepOnlyReportedItemsAndOverlayPoints(bool dynamic)
    {
        const string source = """
            {"TV_distortion":{"finalPoints":[{"id":1,"x":2,"y":3}]},"Optic_Distortion":{},
             "Point9_distortion":{"keyStoneHoriRatio":-0.5,"keyStoneVercRatio":0},
             "Analysis":{"Geometry":{"MaximumTiltDegrees":0}}}
            """;
        using var files = new DistortionFiles(source);
        IProcess process = files.CreateProcess(dynamic);
        var ctx = CreateContext(files.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(new[] { "KeystoneHoriz", "KeystoneVert", "MaximumTiltDegrees" }, rows.Select(row => row.TestItem));
        Assert.Equal(new[] { "-0.5", "0", "0" }, rows.Select(row => row.TestValue));
        Assert.Equal("°", rows[2].Unit);

        string snapshot = Assert.IsType<string>(ctx.Result.ViewResultJson);
        var view = JsonConvert.DeserializeObject<DistortionViewTestResult>(snapshot)!;
        Assert.True(Assert.Single(view.Points) is { X: 2, Y: 3, D: null });
    }

    private static IProcessExecutionContext CreateContext(Func<SqlSugarClient> openDatabase) => new(openDatabase)
    {
        Batch = new MeasureBatchModel { Id = 7 },
        Result = new ProjectARVRReuslt { Result = true },
        ObjectiveTestResult = new ObjectiveTestResult
        {
            DistortionTestResult = new(),
            DynamicTestResults = new()
            {
                ["Panel"] = [new ObjectiveTestItem { Name = "previous" }],
                ["panel"] = [new ObjectiveTestItem { Name = "unrelated" }],
            },
        },
    };

    private sealed class DistortionFiles : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-distortion-process-");
        private readonly List<AlgResultMasterModel> masters = [];
        private readonly Dictionary<int, List<DetailCommonModel>?> details = [];
        internal List<int> DetailReads { get; } = [];

        internal DistortionFiles(string? json) => AddRecord(json, detailCount: json == null ? 0 : 1);

        internal int AddRecord(string? json, int detailCount = 1, int? resultCode = null, string? result = null, string version = "2.0")
        {
            int id = masters.Count + 1;
            masters.Add(new AlgResultMasterModel { Id = id, ImgFileType = ViewResultAlgType.Distortion, version = version, ResultCode = resultCode, Result = result });
            string path = Path.Combine(directory.FullName, $"distortion-{id}.json");
            if (json != null) File.WriteAllText(path, json);
            string pointer = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path });
            details[id] = Enumerable.Range(1, detailCount).Select(index => new DetailCommonModel { PId = id, ResultJson = pointer }).ToList();
            return id;
        }

        internal void FailDetailRead(int id) => details[id] = null;

        internal Func<SqlSugarClient> OpenDatabase() =>
            ScopedProcessBatch.Create(directory, 7, masters, details.Values.OfType<List<DetailCommonModel>>().SelectMany(rows => rows),
                observeDetailQuery: (sql, id) =>
                {
                    if (!sql.Contains(ScopedProcessBatch.CommonDetailTable, StringComparison.OrdinalIgnoreCase))
                        return;
                    DetailReads.Add(id);
                    if (details[id] == null)
                        throw new InvalidOperationException($"Fixture could not read details for result {id}.");
                });

        internal IProcess CreateProcess(bool dynamic) => dynamic
            ? new DistortionProcess { Config = new() { Key = " Panel ", ShowConfig = "F2" } }
            : new DistortionProcess();

        public void Dispose()
        {
            ScopedProcessBatch.Delete(directory);
        }
    }
}
