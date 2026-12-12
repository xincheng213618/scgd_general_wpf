using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Distortion;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class DistortionProcessTests
{
    private const string ValidTv = """{"TV_distortion":{"horizontalRatio":0,"verticalRatio":0}}""";

    [Theory]
    [InlineData(false, null, "实际 0 条")]
    [InlineData(true, null, "实际 0 条")]
    [InlineData(false, """{"TV_distortion":{}}""", "没有可判定")]
    [InlineData(true, """{"TV_distortion":{}}""", "没有可判定")]
    [InlineData(false, """{"TV_distortion":{"horizontalRatio":0}}""", "缺少水平或垂直")]
    [InlineData(true, """{"TV_distortion":{"verticalRatio":0},"Point9_distortion":{"keyStoneHoriRatio":0}}""", "缺少水平或垂直")]
    [InlineData(false, """{"Optic_Distortion":{"opticRatio":"NaN"}}""", "opticRatio")]
    [InlineData(true, """{"Point9_distortion":{"leftRatio":"Infinity"}}""", "leftRatio")]
    public async Task NoOrInvalidMeasurementsFailAndClearOnlyTheAffectedOutput(bool dynamic, string? source, string reason)
    {
        using var files = new DistortionFiles(source);
        await AssertRejected(files, dynamic, reason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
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
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ComplementaryGeometryAndTvRecordsKeepTheFailedItemInEitherOrder(bool dynamic, bool geometryFirst)
    {
        const string tilt = """{"Analysis":{"Geometry":{"MaximumTiltDegrees":1.25}}}""";
        const string difference = """{"Analysis":{"Geometry":{"MaximumEdgeLengthDifferencePercent":0}}}""";
        using var files = new DistortionFiles(geometryFirst ? tilt : ValidTv);
        files.AddRecord(difference);
        files.AddRecord(geometryFirst ? ValidTv : tilt);
        IProcess process = files.CreateProcess(dynamic);
        var recipe = process is DistortionProcess standard
            ? standard.Config.RecipeConfig
            : ((DistortionDynamicProcess)process).Config.RecipeConfig;
        recipe.MaximumTiltDegrees.Max = 1;
        var ctx = CreateContext(files.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(["HorizontalTVDistortion", "VerticalTVDistortion", "MaximumTiltDegrees", "MaximumEdgeLengthDifferencePercent"],
            rows.Select(row => row.TestItem));
        Assert.Equal(("1.25", "°", "fail"), (rows[2].TestValue, rows[2].Unit, rows[2].TestResult));
        Assert.Equal(("0", "%", "pass"), (rows[3].TestValue, rows[3].Unit, rows[3].TestResult));
        var items = dynamic
            ? ctx.ObjectiveTestResult.DynamicTestResults["Panel"]
            : DistortionBatchResults.GetItems(ctx.ObjectiveTestResult.DistortionTestResult);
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
        var other = ctx.ObjectiveTestResult.DynamicTestResults["panel"];
        ctx.Result.ViewResultJson = "previous snapshot";

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains(reason, ctx.Result.Msg);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Same(other, ctx.ObjectiveTestResult.DynamicTestResults["panel"]);
        if (dynamic)
        {
            Assert.Same(fixedOutput, ctx.ObjectiveTestResult.DistortionTestResult);
            Assert.False(ctx.ObjectiveTestResult.DynamicTestResults.ContainsKey("Panel"));
        }
        else
        {
            Assert.Same(dynamicOutput, ctx.ObjectiveTestResult.DynamicTestResults["Panel"]);
            Assert.Null(ctx.ObjectiveTestResult.DistortionTestResult);
        }
        return ctx.Result.Msg;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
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
        var view = dynamic
            ? JsonConvert.DeserializeObject<DistortionDynamicViewTestResult>(snapshot)!.DistortionViewTestResult
            : JsonConvert.DeserializeObject<DistortionViewTestResult>(snapshot)!;
        Assert.Equal(new System.Windows.Point(2, 3), Assert.Single(view.Points));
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

        internal IProcess CreateProcess(bool dynamic)
        {
            if (!dynamic) return new DistortionProcess();
            var process = new DistortionDynamicProcess();
            process.Config.Name = " Panel ";
            process.Config.ShowConfig = "F2";
            return process;
        }

        public void Dispose()
        {
            ScopedProcessBatch.Delete(directory);
        }
    }
}
