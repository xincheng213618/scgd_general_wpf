using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.MTF;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class MTFProcessTests
{
    private const string GroupOnly = """
        {"resultChild":[{"name":"HV","horizontalAverage":0.5,"verticalAverage":0.75}]}
        """;
    private const string FlatOnly = """
        {"result":[{"name":"flat","mtfValue":0.75}]}
        """;
    private const string BothRoles = """
        {"Result":[{"Name":"flat","MtfValue":0.75}],"ResultChild":[{"Name":"HV","HorizontalAverage":0.5,"VerticalAverage":0.75}]}
        """;

    [Theory]
    [InlineData("no-match", "没有可判定")]
    [InlineData("no-detail", "没有可判定")]
    [InlineData("no-file", "没有可判定")]
    [InlineData("empty", "没有可判定")]
    [InlineData("group-only", "没有可判定")]
    [InlineData("null", "缺少有限的测量值")]
    [InlineData("nonfinite", "缺少有限的测量值")]
    public async Task NoOrInvalidFlatMeasurementsFailWithoutPublishingPartialData(string source, string reason)
    {
        using var files = new MtfFiles();
        switch (source)
        {
            case "no-match":
                files.Add("""{"result":[{"name":"legacy","mtfValue":1}]}""", version: "1.0");
                break;
            case "no-detail":
                files.Add(null, withDetail: false);
                break;
            case "no-file":
                files.Add(null);
                break;
            case "empty":
                files.Add("""{"result":[]}""");
                break;
            case "group-only":
                files.Add(GroupOnly);
                break;
            default:
                files.Add("""{"result":[{"name":"real","mtfValue":0.5}]}""");
                string value = source == "null" ? "null" : "\"NaN\"";
                files.Add($$"""{"result":[{"name":"bad","mtfValue":{{value}}}]}""");
                break;
        }

        MTFProcess process = files.CreateProcess();
        // A missing sample must fail even when the recipe accepts an actual zero.
        process.Config.RecipeConfig.UnifiedRecipe.Min = 0;
        var ctx = CreateContext(files.OpenDatabase());
        ctx.Result.ViewResultJson = "old snapshot";
        var other = ctx.ObjectiveTestResult.DynamicTestResults["panel"];

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains(reason, ctx.Result.Msg);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Same(other, Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults).Value);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0.1, false)]
    public async Task ActualZeroAndMeasuredResultsAcrossMastersUseExistingRecipeAndCsv(double lowerLimit, bool passed)
    {
        using var files = new MtfFiles();
        files.Add("""{"result":[{"name":"zero","mtfValue":"0"}]}""");
        files.Add("""{"result":[{"name":"rectangle","mtfValue":0.25}],"resultChild":[{"name":"HV","horizontalAverage":0.75}]}""");
        files.Add(GroupOnly);

        var process = files.CreateProcess();
        var recipe = process.Config.RecipeConfig.UnifiedRecipe;
        recipe.Min = lowerLimit;
        recipe.Max = 0.5;
        recipe.Fix = 2;
        var ctx = CreateContext(files.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.Equal(passed, ctx.Result.Result);
        var items = ctx.ObjectiveTestResult.DynamicTestResults["Panel"];
        Assert.Equal(new[] { "zero", "rectangle" }, items.Select(item => item.Name));
        Assert.Equal(new[] { 0d, 0.5d }, items.Select(item => item.Value));
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(new[] { "0", "50" }, rows.Select(row => row.TestValue));
        Assert.All(rows, row => Assert.Equal("50", row.UpperLimit));
        Assert.Equal(new[] { passed ? "pass" : "fail", "pass" }, rows.Select(row => row.TestResult));
        Assert.All(rows, row => Assert.Equal("Panel", row.TestScreen));
        var snapshot = Assert.IsType<MTFViewTestResult>(JsonConvert.DeserializeObject<MTFViewTestResult>(ctx.Result.ViewResultJson!));
        Assert.Equal("rectangle", Assert.Single(snapshot.MTFDetailViewReslut.MTFResult!.result).name);

        ctx.Result.Msg = "capture failed";
        Assert.False(await process.ExecuteFailure(ctx));
        Assert.Equal("capture failed", ctx.Result.Msg);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Equal("panel", Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults).Key);
    }

    [Theory]
    [InlineData(FlatOnly)]
    [InlineData(BothRoles)]
    [InlineData("""{"result":[{"name":"failed","mtfValue":"unreadable"}]}""")]
    public async Task FailedRecordMatchingTheParserRoleCannotUseItsValuesOrAnEarlierSuccess(string payload)
    {
        using var files = new MtfFiles();
        files.Add(FlatOnly);
        files.Add(payload, resultCode: -7);
        var process = files.CreateProcess();
        var ctx = CreateContext(files.OpenDatabase());
        ctx.Result.ViewResultJson = "old snapshot";

        Assert.False(await process.Execute(ctx));
        AssertRoleFailure(process, ctx, -7);
    }

    [Fact]
    public async Task GroupOnlyFailureDoesNotInvalidateFlatMeasurements()
    {
        using var files = new MtfFiles();
        files.Add(FlatOnly, resultCode: 0);
        files.Add(GroupOnly, resultCode: -1, parameters: StripePattern(5));
        var process = files.CreateProcess();
        var ctx = CreateContext(files.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        Assert.Single(process.GetObjectiveCsvRows(ctx.Result));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task LocalStripePatternIdentifiesAFailedMasterWithoutDetail(int pattern)
    {
        using var files = new MtfFiles();
        files.Add(FlatOnly, resultCode: 0);
        files.Add(null, withDetail: false, resultCode: -2, parameters: StripePattern(pattern));
        var process = files.CreateProcess();
        var ctx = CreateContext(files.OpenDatabase());
        ctx.Result.ViewResultJson = "old snapshot";

        Assert.False(await process.Execute(ctx));
        AssertRoleFailure(process, ctx, -2);
    }

    [Theory]
    [InlineData("""{"pattern":5}""")]
    [InlineData("""{"Algorithm":"StripeMtf","Parameters":{"pattern":"5"}}""")]
    [InlineData("""{"Algorithm":"StripeMtf","Parameters":{"pattern":6}}""")]
    public async Task UntypedFailedMasterDoesNotGuessARoleFromTheOutputKeyOrTemplate(string parameters)
    {
        using var files = new MtfFiles();
        files.Add(FlatOnly);
        files.Add(null, withDetail: false, resultCode: -1, parameters: parameters, template: "MTF_HV");
        var process = files.CreateProcess();
        var ctx = CreateContext(files.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        Assert.Single(process.GetObjectiveCsvRows(ctx.Result));
    }

    [Fact]
    public async Task LegacyServicePercentagesUseRatioLimitsAndPercentDisplayAcrossSnapshots()
    {
        using var files = new MtfFiles();
        files.Add("""{"result":[{"name":"low","mtfValue":19.125},{"name":"high","mtfValue":84.25},{"name":"small","mtfValue":0.75}]}""",
            parameters: """{"pattern":2,"CalcMethod":0}""");
        var process = files.CreateProcess();
        var ctx = CreateContext(files.OpenDatabase());
        Assert.True(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        var points = ctx.ObjectiveTestResult.DynamicTestResults["Panel"];
        Assert.Equal(new[] { 0.19125, 0.8425, 0.0075 }, points.Select(p => p.Value));
        Assert.Equal(new[] { false, true, false }, points.Select(p => p.TestResult));
        Assert.All(points, p => Assert.Equal(0.5, p.LowLimit));
        Assert.Equal(19.125.ToString("F3"), points[0].TestValue);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal("Panel,low,19.125,%,50,0,fail", rows[0].ToCsvLine());
        Assert.Equal("Panel,high,84.25,%,50,0,pass", rows[1].ToCsvLine());
        var restored = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(ctx.ObjectiveTestResult))!;
        var summary = ObjectiveTestResultCsvExporter.CollectRows(restored, true).Where(r => r.TestScreen == "Panel");
        Assert.Equal(rows.Select(r => r.ToCsvLine()), summary.Select(r => r.ToCsvLine()));
    }

    [Theory]
    [InlineData(true, 25, 0.5, 0.125, 0.375)]
    [InlineData(true, 25, 50, 12.5, 0.375)]
    [InlineData(false, 0.25, 50, 12.5, 0.375)]
    [InlineData(false, 0.25, 0.5, 0.125, 0.375)]
    public async Task RawUnitAndRecipeUnitAreIndependent(bool percent, double raw, double min, double offset, double expected)
    {
        using var files = new MtfFiles();
        files.Add(JsonConvert.SerializeObject(new { result = new[] { new { name = "A", mtfValue = raw } } }),
            parameters: JsonConvert.SerializeObject(new { CalcMethod = 0, PercentageDisplay = percent }));
        var process = files.CreateProcess();
        process.Config.Unit = "";
        process.Config.RecipeConfig.UnifiedRecipe.Min = min;
        process.Config.RecipeConfig.UnifiedRecipe.B = offset;
        var ctx = CreateContext(files.OpenDatabase());
        Assert.True(await process.Execute(ctx));
        var point = Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults["Panel"]);
        Assert.Equal(expected, point.Value);
        Assert.Equal(0.5, point.LowLimit);
        Assert.False(point.TestResult);
        Assert.DoesNotContain("DisplayAsPercentage", JsonConvert.SerializeObject(point));
        Assert.Equal("Panel,A,0.375,,0.5,0,fail", Assert.Single(process.GetObjectiveCsvRows(ctx.Result)).ToCsvLine());
    }

    [Theory]
    [InlineData("{}", 19)]
    [InlineData("invalid", 19)]
    [InlineData("""{"CalcMethod":1}""", 19)]
    [InlineData("""{"CalcMethod":0,"PercentageDisplay":false}""", 1.2)]
    [InlineData("""{"CalcMethod":0}""", 101)]
    [InlineData("""{"Algorithm":"StripeMtf","Parameters":{"PercentageDisplay":false}}""", -0.1)]
    public async Task InvalidSourceDoesNotClampToPassOrKeepAStalePoint(string parameters, double raw)
    {
        using var files = new MtfFiles();
        files.Add(JsonConvert.SerializeObject(new { result = new[] { new { name = "A", mtfValue = raw } } }), parameters: parameters);
        var ctx = CreateContext(files.OpenDatabase());
        Assert.False(await files.CreateProcess().Execute(ctx));
        Assert.Contains("原值=", ctx.Result.Msg);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.DynamicTestResults.ContainsKey("Panel"));
    }

    [Fact]
    public async Task ExplicitUnitsAndPercentFormatScaleExactlyOnce()
    {
        using var files = new MtfFiles();
        files.Add("""{"result":[{"name":"A","mtfValue":0.75}]}""", parameters: "{}");
        var process = files.CreateProcess();
        process.Config.InputScale = MtfScale.Percent;
        process.Config.RecipeScale = MtfScale.Percent;
        process.Config.ShowConfig = "P2";
        var ctx = CreateContext(files.OpenDatabase());
        Assert.True(await process.Execute(ctx));
        var point = Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults["Panel"]);
        Assert.Equal(0.0075, point.Value);
        Assert.Equal(0.005, point.LowLimit);
        Assert.Equal(0.0075.ToString("P2"), point.TestValue);
        Assert.Equal("Panel,A,0.75,%,0.5,0,pass", Assert.Single(process.GetObjectiveCsvRows(ctx.Result)).ToCsvLine());
    }

    [Fact]
    public void HistoricalPercentLabelAloneDoesNotRescaleArchivedRows()
    {
        var process = new MTFProcess();
        var result = new ProjectARVRReuslt
        {
            ViewResultJson = """{"Items":[{"Name":"A","Value":1,"Unit":"%","LowLimit":0.5}]}"""
        };
        Assert.Equal("MTF,A,1,%,0.5,0,pass", Assert.Single(process.GetObjectiveCsvRows(result)).ToCsvLine());
    }

    [Fact]
    public void GeneratedStepKeyAvoidsExistingNames()
    {
        ProcessMeta[] group = [new() { Process = new MTFProcess() }, new() { Process = new MTFProcess() },
            new() { Process = new MTFProcess { Config = new() { Name = "MTF_Step1" } } }];
        Assert.Equal("MTF_Step1_", Assert.IsType<MTFProcess>(group[0].GetProcessForExecution(group)).Config.Name);
        Assert.Same(group[1].Process, group[1].GetProcessForExecution(group));
        Assert.Same(group[2].Process, group[2].GetProcessForExecution(group));
    }

    [Fact]
    public async Task RepeatedStepsKeepAllScreensAndLastProtocolKeyWithoutEditingTemplates()
    {
        using var files = new MtfFiles();
        files.Add(FlatOnly);
        var ctx = CreateContext(files.OpenDatabase());
        ctx.ObjectiveTestResult.DynamicTestResults.Clear();
        var group = Enumerable.Range(0, 6).Select(_ => new ProcessMeta { Process = files.CreateProcess() }).ToList();
        group.Add(new ProcessMeta { Process = files.CreateProcess(), IsEnabled = false });
        var results = new List<ProjectARVRReuslt>();
        foreach (var step in group.Take(6))
        {
            var process = Assert.IsType<MTFProcess>(step.GetProcessForExecution(group));
            ctx.Result = new ProjectARVRReuslt { Result = true, Id = results.Count + 1 };
            ResultProcessResolver.Capture(ctx.Result, process);
            Assert.True(await process.Execute(ctx));
            results.Add(ctx.Result);
            Assert.Equal("Panel", Assert.IsType<MTFProcess>(step.Process).Config.Name);
        }
        string[] keys = ["Panel_Step1", "Panel_Step2", "Panel_Step3", "Panel_Step4", "Panel_Step5", "Panel"];
        Assert.Equal(keys, ctx.ObjectiveTestResult.DynamicTestResults.Keys);
        var rows = new ProjectARVRResultCsvExporter.FlowCsvReader([files.CreateProcess()]).CollectRows(results);
        Assert.Equal(keys, rows.Select(row => row.TestScreen));
        await group[2].GetProcessForExecution(group)!.ExecuteFailure(ctx);
        Assert.DoesNotContain("Panel_Step3", ctx.ObjectiveTestResult.DynamicTestResults.Keys);
        Assert.Contains("Panel", ctx.ObjectiveTestResult.DynamicTestResults.Keys);
    }

    private static string StripePattern(int pattern) =>
        JsonConvert.SerializeObject(new { Algorithm = "StripeMtf", Parameters = new { pattern, PercentageDisplay = false } });

    private static void AssertRoleFailure(IProcess process, IProcessExecutionContext ctx, int code)
    {
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains("结果 ID 2", ctx.Result.Msg);
        Assert.Contains($"ResultCode={code}", ctx.Result.Msg);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Equal("panel", Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults).Key);
    }

    private static IProcessExecutionContext CreateContext(Func<SqlSugarClient> openDatabase) => new(openDatabase)
    {
        Batch = new MeasureBatchModel { Id = 1 },
        Result = new ProjectARVRReuslt { Result = true },
        ObjectiveTestResult = new ObjectiveTestResult
        {
            DynamicTestResults = new()
            {
                ["Panel"] = [new ObjectiveTestItem { Name = "previous" }],
                ["panel"] = [new ObjectiveTestItem { Name = "unrelated" }],
            },
        },
    };

    private sealed class MtfFiles : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-generic-mtf-");
        private readonly List<AlgResultMasterModel> masters = [];
        private readonly Dictionary<int, List<DetailCommonModel>> details = [];

        internal Func<SqlSugarClient> OpenDatabase() =>
            ScopedProcessBatch.Create(directory, 1, masters, details.Values.SelectMany(rows => rows));

        internal MTFProcess CreateProcess()
        {
            var process = new MTFProcess();
            process.Config.Name = "Panel";
            return process;
        }

        internal void Add(string? contents, bool withDetail = true, string version = "2.0", int? resultCode = null,
            string? parameters = null, string? template = null)
        {
            int id = masters.Count + 1;
            masters.Add(new AlgResultMasterModel
            {
                Id = id, ImgFileType = ViewResultAlgType.MTF, version = version, ResultCode = resultCode, TName = template,
                Params = parameters ?? """{"Algorithm":"StripeMtf","Parameters":{"PercentageDisplay":false}}""",
            });
            if (!withDetail)
            {
                details[id] = [];
                return;
            }
            string path = Path.Combine(directory.FullName, $"mtf-{id}.json");
            if (contents != null)
                File.WriteAllText(path, contents);
            details[id] = [new DetailCommonModel { PId = id, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }) }];
        }

        public void Dispose()
        {
            ScopedProcessBatch.Delete(directory);
        }
    }
}
