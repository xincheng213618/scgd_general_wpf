using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Black;
using ProjectARVRPro.Process.W255;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class BlackProcessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FofoUsesConfiguredCenterRegardlessOfPointOrder(bool centerFirst)
    {
        var corner = CreatePoint("corner", 1d / 2048);
        var center = CreatePoint("black-center", 1d / 512);
        using var batch = new BlackBatch();
        batch.AddMaster(null, centerFirst ? [center, corner] : [corner, center]);
        var process = new BlackProcess();
        process.Config.Key_Center = "Black-Center";
        var ctx = CreateContext(batch.Open);

        Assert.True(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        var contrast = Assert.IsType<ObjectiveTestItem>(ctx.ObjectiveTestResult.BlackTestResult.FOFOContrast);
        Assert.Equal(51200, contrast.Value);
        Assert.Equal(100000, contrast.LowLimit);
        Assert.False(contrast.TestResult);
        var row = Assert.Single(process.GetObjectiveCsvRows(ctx.Result), item => item.TestItem == "FOFOContrast");
        Assert.Equal("Black", row.TestScreen);
        Assert.Equal("51200", row.TestValue);
        Assert.Equal("fail", row.TestResult);
        Assert.Equal(51200, ctx.ObjectiveTestResult.BlackTestResults["Black"].FOFOContrast!.Value);
    }

    [Fact]
    public async Task BlackScreensKeepIndependentResultsAndClearOnlyTheFailedRetest()
    {
        using var batch = new BlackBatch();
        batch.AddMaster(0, CreatePoint("center", 1d / 2048));
        var ctx = CreateContext(batch.Open);
        var objective = ctx.ObjectiveTestResult;
        var process = new BlackProcess();
        process.SetProcessConfig("""{"Key_Center":"center"}""");
        Assert.True(await process.Execute(ctx));

        process.Config.Key = "  Panel_2  ";
        process.Config.RecipeConfig.FOFOContrast.B = 1;
        Assert.True(await process.Execute(ctx));
        var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(objective))!;
        Assert.Equal(204800, saved.BlackTestResult.FOFOContrast!.Value);
        Assert.Equal(204800, saved.BlackTestResults["Black"].FOFOContrast!.Value);
        Assert.Equal(204801, saved.BlackTestResults["Panel_2"].FOFOContrast!.Value);
        Assert.Equal("center", Assert.Single(saved.BlackTestResults["Panel_2"].PoixyuvDatas).Name);
        var row = Assert.Single(process.GetObjectiveCsvRows(ctx.Result), item => item.TestItem == "FOFOContrast");
        Assert.Equal("Panel_2", row.TestScreen);
        var contrasts = ObjectiveTestResultCsvExporter.CollectRows(saved, true).Where(item => item.TestItem == "FOFOContrast");
        Assert.Equal(["Black", "Panel_2"], contrasts.Select(item => item.TestScreen).Order(StringComparer.Ordinal));

        process.Config.Key = "panel_2";
        process.Config.RecipeConfig.FOFOContrast.B = 2;
        Assert.True(await process.Execute(ctx));
        Assert.Equal(2, objective.BlackTestResults.Count);
        Assert.Equal(204802, objective.BlackTestResults["Panel_2"].FOFOContrast!.Value);
        Assert.False(await process.ExecuteFailure(ctx));
        Assert.Equal("Black", Assert.Single(objective.BlackTestResults).Key);
        Assert.Equal(204800, objective.BlackTestResult.FOFOContrast!.Value);
    }

    [Theory]
    [InlineData(false, null, "缺少已配置黑场中心点")]
    [InlineData(true, null, "缺少有限的实测亮度")]
    [InlineData(true, """{"X":1,"y":0.3,"Z":1}""", "缺少有限的实测亮度")]
    public async Task MissingConfiguredCenterLuminanceFailsAndClearsOnlyBlackResult(bool hasCenter, string? payload, string reason)
    {
        var corner = CreatePoint("corner", 1d / 2048);
        using var batch = new BlackBatch();
        batch.AddMaster(null, hasCenter ? [corner, new PoiPointResultModel { PoiName = "P_5", Value = payload }] : [corner]);
        var process = new BlackProcess();
        var ctx = CreateContext(batch.Open);
        var white = ctx.ObjectiveTestResult.W255TestResult;
        process.Config.Key = " ";
        ctx.ObjectiveTestResult.BlackTestResult = new();
        ctx.ObjectiveTestResult.BlackTestResults["black"] = ctx.ObjectiveTestResult.BlackTestResult;
        ctx.ObjectiveTestResult.BlackTestResults["Other"] = new();
        ctx.Result.ViewResultJson = "old contrast";

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains(reason, ctx.Result.Msg);
        Assert.Contains("P_5", ctx.Result.Msg);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Null(ctx.ObjectiveTestResult.BlackTestResult);
        Assert.Equal("Other", Assert.Single(ctx.ObjectiveTestResult.BlackTestResults).Key);
        Assert.Same(white, ctx.ObjectiveTestResult.W255TestResult);
    }

    [Fact]
    public async Task ExplicitZeroPreservesExistingCieTreatmentAndRecipe()
    {
        var center = CreatePoint("P_5", 0);
        using var batch = new BlackBatch();
        batch.AddMaster(null, CreatePoint("corner", 1d / 512), center);
        var process = new BlackProcess();
        double displayedLuminance = new PoiResultCIExyuvData(center).Y;
        process.Config.RecipeConfig.FOFOContrast.Fix = 2;
        var ctx = CreateContext(batch.Open);

        Assert.True(await process.Execute(ctx));
        Assert.Equal(2 * (100 / displayedLuminance), ctx.ObjectiveTestResult.BlackTestResult.FOFOContrast!.Value);
    }

    [Fact]
    public async Task SummedModeUsesAllPointsAndStandaloneBlackStillPreservesTheMeasurement()
    {
        using var batch = new BlackBatch();
        batch.AddMaster(null, CreatePoint("corner-a", 1d / 2048), CreatePoint("corner-b", 1d / 512));
        var summed = new BlackProcess();
        summed.Config.IsUsingNing = true;
        summed.Config.RecipeConfig.FOFOContrast.Min = 75000;
        var ctx = CreateContext(batch.Open);

        Assert.True(await summed.Execute(ctx));
        Assert.True(ctx.Result.Result);
        Assert.Equal(81920, ctx.ObjectiveTestResult.BlackTestResult.FOFOContrast!.Value);

        var standalone = new BlackProcess();
        ctx = CreateContext(batch.Open);
        ctx.ObjectiveTestResult.W255TestResult = null!;
        Assert.True(await standalone.Execute(ctx));
        Assert.Equal(2, ctx.ObjectiveTestResult.BlackTestResult.PoixyuvDatas.Count);
        Assert.Null(ctx.ObjectiveTestResult.BlackTestResult.FOFOContrast);
        Assert.Null(ctx.ObjectiveTestResult.BlackTestResults["Black"].FOFOContrast);
        Assert.DoesNotContain(standalone.GetObjectiveCsvRows(ctx.Result), row => row.TestItem == "FOFOContrast");
    }

    [Fact]
    public async Task CustomBlackDoesNotCreateADefaultScreen()
    {
        using var batch = new BlackBatch();
        batch.AddMaster(0, CreatePoint("P_5", 1d / 2048));
        var ctx = CreateContext(batch.Open);
        var process = new BlackProcess();
        process.Config.Key = "Black_2";

        Assert.True(await process.Execute(ctx));
        Assert.Null(ctx.ObjectiveTestResult.BlackTestResult);
        Assert.Equal("Black_2", Assert.Single(ctx.ObjectiveTestResult.BlackTestResults).Key);
        Assert.False(await process.ExecuteFailure(ctx));
        Assert.False(Assert.IsType<JObject>(JObject.FromObject(ctx.ObjectiveTestResult)["BlackTestResults"]).HasValues);
    }

    [Theory]
    [InlineData(null, false, "缺少实测点位")]
    [InlineData(-1, true, "ResultCode=-1")]
    public async Task EarlierValidMasterCannotMaskMissingOrFailedBlackPoi(int? status, bool stalePoints, string reason)
    {
        using var batch = new BlackBatch();
        batch.AddMaster(null, CreatePoint("first", 1d / 512));
        int rejectedId = stalePoints
            ? batch.AddMaster(status, CreatePoint("stale", 1d / 2048))
            : batch.AddMaster(status);
        var ctx = CreateContext(batch.Open);
        var process = new BlackProcess();
        process.Config.IsUsingNing = true;

        await AssertRejected(process, ctx, reason);
        Assert.Contains($"记录 {rejectedId}", ctx.Result.Msg);
    }

    [Fact]
    public async Task BatchWithoutPoiFailsEvenWithoutWhiteResult()
    {
        using var batch = new BlackBatch();
        var ctx = CreateContext(batch.Open);
        ctx.ObjectiveTestResult.W255TestResult = null!;

        await AssertRejected(new BlackProcess(), ctx, "缺少 POI 实测结果");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"X":1,"Z":1,"y":0.32}""")]
    [InlineData("""{"Y":"NaN"}""")]
    public async Task SummedModeRejectsAnyPointMissingFiniteMeasuredY(string? unmeasured)
    {
        using var batch = new BlackBatch();
        batch.AddMaster(null, CreatePoint("first", 1d / 512), new PoiPointResultModel { PoiName = "second", Value = unmeasured });
        var process = new BlackProcess();
        process.Config.IsUsingNing = true;

        await AssertRejected(process, CreateContext(batch.Open), "黑场点位 [second] 缺少有限的实测亮度 Y");
    }

    [Fact]
    public async Task SummedModeJudgesTheCompleteSetOnceAndHonorsExplicitZero()
    {
        using var batch = new BlackBatch();
        var first = CreatePoint("zero", 0);
        var second = CreatePoint("measured", 1d / 512);
        batch.AddMaster(null, first);
        batch.AddMaster(0, second);
        var ctx = CreateContext(batch.Open);
        var process = new BlackProcess();
        process.Config.IsUsingNing = true;
        double adjustedZero = new PoiResultCIExyuvData(first).Y;
        double combined = 200 / (adjustedZero + new PoiResultCIExyuvData(second).Y);
        process.Config.RecipeConfig.FOFOContrast.Min = 0;
        process.Config.RecipeConfig.FOFOContrast.Max = combined + 1;

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var contrast = Assert.IsType<ObjectiveTestItem>(ctx.ObjectiveTestResult.BlackTestResult.FOFOContrast);
        Assert.Equal(combined, contrast.Value);
        Assert.Equal(2, ctx.ObjectiveTestResult.BlackTestResult.PoixyuvDatas.Count);
    }

    [Fact]
    public async Task SummedModeDoesNotUseAnEmptyWhitePointList()
    {
        using var batch = new BlackBatch();
        batch.AddMaster(null, CreatePoint("black", 1d / 512));
        var process = new BlackProcess();
        process.Config.IsUsingNing = true;
        var ctx = CreateContext(batch.Open);
        ctx.ObjectiveTestResult.W255TestResult.PoixyuvDatas.Clear();

        await AssertRejected(process, ctx, "缺少白场实测点位");
    }

    private static async Task AssertRejected(BlackProcess process, IProcessExecutionContext ctx, string reason)
    {
        var objective = ctx.ObjectiveTestResult;
        var white = objective.W255TestResult;
        objective.BlackTestResult = new();
        objective.DynamicTestResults["Unrelated"] = [new ObjectiveTestItem { Name = "Existing" }];
        var unrelated = objective.DynamicTestResults["Unrelated"];
        ctx.Result.ViewResultJson = "previous black snapshot";

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(objective.TotalResult);
        Assert.Contains(reason, ctx.Result.Msg);
        Assert.Empty(ctx.Result.ViewResultJson!);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Null(objective.BlackTestResult);
        Assert.Same(white, objective.W255TestResult);
        Assert.Same(unrelated, objective.DynamicTestResults["Unrelated"]);
    }

    private static IProcessExecutionContext CreateContext(Func<SqlSugarClient> database)
    {
        var context = new IProcessExecutionContext(database);
        context.Batch = new MeasureBatchModel { Id = 1 };
        context.Result = new ProjectARVRReuslt { Result = true };
        context.ObjectiveTestResult = new ObjectiveTestResult
        {
            W255TestResult = new W255TestResult
            {
                CenterLunimance = new ObjectiveTestItem { Value = 100 },
                PoixyuvDatas = [new PoixyuvData { Y = 75 }, new PoixyuvData { Y = 125 }],
            },
        };
        return context;
    }

    private static PoiPointResultModel CreatePoint(string name, double luminance) => new()
    {
        PoiName = name,
        Value = FormattableString.Invariant($$"""{"X":1,"Y":"{{luminance}}","Z":1,"x":0.32,"y":0.34,"u":0.21,"v":0.47,"CCT":6500}"""),
    };

    private sealed class BlackBatch : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-black-process-");

        internal BlackBatch()
        {
            using var database = Open();
            database.CodeFirst.InitTables(typeof(MeasureResultImgModel), typeof(AlgResultMasterModel), typeof(PoiPointResultModel));
        }

        internal SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(directory.FullName, "batch.db")};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
            ConfigureExternalServices = new ConfigureExternalServices
            {
                EntityService = (property, column) =>
                {
                    // Exercise SQL NULL in the missing-payload cases.
                    if (property.DeclaringType == typeof(PoiPointResultModel) && property.Name == nameof(PoiPointResultModel.Value))
                        column.IsNullable = true;
                },
            },
        });

        internal int AddMaster(int? status, params PoiPointResultModel[] points)
        {
            using var database = Open();
            int masterId = database.Insertable(new AlgResultMasterModel
            {
                BatchId = 1, ImgFileType = ViewResultAlgType.POI_XYZ, ResultCode = status, CreateDate = new DateTime(2026, 1, 1),
            }).ExecuteReturnIdentity();
            foreach (var point in points)
            {
                point.Pid = masterId;
                point.PoiId = 1;
                point.PoiX = 1;
                point.PoiY = 1;
                point.PoiWidth = 3;
                point.PoiHeight = 3;
                database.Insertable(point).ExecuteCommand();
            }
            return masterId;
        }

        public void Dispose()
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }
}
