using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.BinocularFusion;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.OpticCenter;
using SqlSugar;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class OpticCenterProcessTests
{
    private const string OutputKey = "Center_A";
    private const string ValidAngles = """
        {"Result":[{"name":"different item name","Tilt":{"tilt_x":"0","tilt_y":-0.0625},"RotationAngle":0.125}]}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedFindCrossRowsDoNotSatisfyTheMeasurementRequirement(bool dynamic)
    {
        using var data = new BatchData(includeDetails: false);
        data.AddCross("other", resultCode: -1);
        data.AddCross("optCenter", resultCode: -1, version: "2.0");
        data.AddCross("LocalFindCross", resultCode: -1, version: "2.0");
        var process = CreateProcess(dynamic);
        var ctx = data.CreateContext();
        SeedPreviousOutput(ctx, dynamic);

        Assert.False(await process.Execute(ctx));
        AssertRejected(process, ctx, dynamic, "缺少光学中心或图像中心的三轴实测结果");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitFailureIsRejectedBeforeReadingDetailTables(bool dynamic)
    {
        using var data = new BatchData(includeDetails: false);
        data.AddMaster(dynamic ? ViewResultAlgType.ARVR_BinocularFusion : ViewResultAlgType.FindCross,
            "optCenter", -2, "1.0");
        var process = CreateProcess(dynamic);
        var ctx = data.CreateContext();
        SeedPreviousOutput(ctx, dynamic);

        Assert.False(await process.Execute(ctx));
        AssertRejected(process, ctx, dynamic, "执行码 -2");
    }

    [Theory]
    [InlineData(false, "LocalFindCross")]
    [InlineData(true, "LocalFindCross")]
    [InlineData(false, "ImageCenter")]
    [InlineData(true, "fusion")]
    public async Task FailedCenterDoesNotUseAnEarlierSuccessOrItsOwnReadablePayload(bool dynamic, string source)
    {
        using var data = new BatchData();
        data.AddCross("optCenter", ValidAngles);
        if (source == "fusion")
            data.AddFusion(-1, new BinocularFusionModel { XDegree = 0, YDegree = -0.0625f, ZDegree = 0.125f });
        else
            data.AddCross(source, source == "LocalFindCross" ? null : ValidAngles, resultCode: -1);
        var process = CreateProcess(dynamic);
        var ctx = data.CreateContext();
        SeedPreviousOutput(ctx, dynamic);

        Assert.False(await process.Execute(ctx));
        AssertRejected(process, ctx, dynamic, "执行码 -1");
    }

    [Theory]
    [InlineData(false, null, "实际 0 条")]
    [InlineData(false, """{"result":[{"tilt":{}}]}""", "实测字段 tilt_x")]
    [InlineData(true, """{"result":[{"tilt":{"tilt_x":0}},{"tilt":{"tilt_x":0,"tilt_y":0},"rotationAngle":0}]}""", "实测字段 tilt_y")]
    [InlineData(true, """{"result":[{"tilt":{"tilt_x":0,"tilt_y":0}}]}""", "实测字段 rotationAngle")]
    [InlineData(false, """{"result":[{"tilt":{"tilt_x":0,"tilt_y":0},"rotationAngle":"NaN"}]}""", "实测字段 rotationAngle")]
    public async Task RecognizedFindCrossRequiresExplicitFiniteFirstItemAngles(bool dynamic, string? json, string error)
    {
        using var data = new BatchData();
        data.AddCross("optCenter", json, resultCode: null);
        var process = CreateProcess(dynamic);
        var ctx = data.CreateContext();
        SeedPreviousOutput(ctx, dynamic);

        Assert.False(await process.Execute(ctx));
        AssertRejected(process, ctx, dynamic, error);
    }

    [Theory]
    [InlineData(false, "optCenter", null)]
    [InlineData(true, "optCenter", 0)]
    [InlineData(false, "ImageCenter", 0)]
    [InlineData(true, "ImageCenter", null)]
    [InlineData(false, "fusion", null)]
    [InlineData(true, "fusion", 0)]
    public async Task ValidLegacySourcesRetainRolesRecipeAndCsv(bool dynamic, string source, int? resultCode)
    {
        using var data = new BatchData();
        if (source == "fusion")
            data.AddFusion(resultCode, new BinocularFusionModel { XDegree = 0, YDegree = -0.0625f, ZDegree = 0.125f },
                new BinocularFusionModel { XDegree = 3, YDegree = 3, ZDegree = 3 });
        else
            data.AddCross(source, ValidAngles, resultCode);
        var process = CreateProcess(dynamic);
        var recipe = Assert.IsType<OpticCenterRecipeConfig>(process.GetRecipeConfig());
        bool imageCenter = source == "ImageCenter";
        var xTilt = imageCenter ? recipe.ImageCenterXTilt : recipe.OptCenterXTilt;
        xTilt.B = 0.03125;
        var ctx = data.CreateContext();

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(3, rows.Count);
        string prefix = imageCenter ? "ImageCenter" : "OptCenter";
        var row = Assert.Single(rows, item => item.TestItem == $"{prefix}XTilt");
        Assert.Equal("0.03125", row.TestValue);
        Assert.Equal(0.03125.ToString(dynamic ? "F2" : "F4", CultureInfo.CurrentCulture), row.MetricValue);
        Assert.Equal(dynamic ? "deg" : string.Empty, row.Unit);
        Assert.Equal(OutputKey, row.TestScreen);
        Assert.Equal("pass", row.TestResult);
        Assert.Contains(rows, item => item.TestItem == $"{prefix}YTilt" && item.TestValue == "-0.0625");
        Assert.Contains(rows, item => item.TestItem == $"{prefix}Rotation" && item.TestValue == "0.125");
    }

    [Fact]
    public async Task EarlierOutOfLimitOpticalCenterStillAffectsTheCombinedJudgment()
    {
        using var data = new BatchData();
        data.AddCross("optCenter", """{"result":[{"tilt":{"tilt_x":1,"tilt_y":0},"rotationAngle":0}]}""");
        data.AddCross("optCenter", ValidAngles);
        data.AddCross("ImageCenter", ValidAngles);
        var process = CreateProcess(dynamic: true);
        var ctx = data.CreateContext();

        Assert.True(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        var items = ctx.ObjectiveTestResult.DynamicTestResults[OutputKey];
        Assert.Equal(6, items.Count);
        Assert.Equal(0, Assert.Single(items, item => item.Name == "OptCenterXTilt").Value);
    }

    [Fact]
    public async Task ImageOnlyResultStillSendsTheLuxPrefix()
    {
        using var data = new BatchData();
        data.AddCross("ImageCenter", ValidAngles);
        var process = new OpticCenterLuxProcess();
        var ctx = data.CreateContext();

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        Assert.Null(ctx.ObjectiveTestResult.OpticCenterTestResult.OptCenterRotation);
        var response = process.BuildCompletedResponse(new("H03", "21", "SN", ctx.Result));
        Assert.Equal("H0321,SN", response!.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpstreamFailureClearsOnlyTheOutputOwnedByThatProcess(bool dynamic)
    {
        var process = CreateProcess(dynamic);
        var ctx = new IProcessExecutionContext(_ => [])
        {
            Result = new ProjectARVRReuslt { Msg = "upstream failure" },
            ObjectiveTestResult = new ObjectiveTestResult(),
        };
        SeedPreviousOutput(ctx, dynamic);

        Assert.False(await process.ExecuteFailure(ctx));
        AssertRejected(process, ctx, dynamic, "upstream failure");

        var independent = new OpticCenterTestResult { Key = "AnotherCenter" };
        ctx.ObjectiveTestResult.OpticCenterTestResult = independent;
        Assert.False(await process.ExecuteFailure(ctx));
        Assert.Same(independent, ctx.ObjectiveTestResult.OpticCenterTestResult);
    }

    private static IProcess CreateProcess(bool dynamic) => dynamic
        ? new OpticCenterDynamicProcess { Config = new() { Name = $" {OutputKey} ", ShowConfig = "F2", Unit = "deg" } }
        : new OpticCenterProcess { Config = new() { Key = $" {OutputKey} " } };

    private static void SeedPreviousOutput(IProcessExecutionContext ctx, bool dynamic)
    {
        ctx.Result.ViewResultJson = "previous snapshot";
        ctx.ObjectiveTestResult.OpticCenterTestResult = new() { Key = dynamic ? "OtherCenter" : "center_a" };
        ctx.ObjectiveTestResult.DynamicTestResults["Other"] = [];
        if (dynamic)
            ctx.ObjectiveTestResult.DynamicTestResults[OutputKey] = [];
    }

    private static void AssertRejected(IProcess process, IProcessExecutionContext ctx, bool dynamic, string error)
    {
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains(error, ctx.Result.Msg);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Equal("Other", Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults).Key);
        if (dynamic)
            Assert.Equal("OtherCenter", ctx.ObjectiveTestResult.OpticCenterTestResult.Key);
        else
            Assert.Null(ctx.ObjectiveTestResult.OpticCenterTestResult);
    }

    private sealed class BatchData : IDisposable
    {
        private const int BatchId = 31;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-optic-center-");

        internal BatchData(bool includeDetails = true)
        {
            using var db = Open();
            db.CodeFirst.InitTables(typeof(MeasureResultImgModel), typeof(AlgResultMasterModel));
            if (includeDetails)
                db.CodeFirst.InitTables(typeof(DetailCommonModel), typeof(BinocularFusionModel));
        }

        private SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(directory.FullName, "batch.db")};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });

        internal IProcessExecutionContext CreateContext() => new(Open)
        {
            Batch = new MeasureBatchModel { Id = BatchId },
            Result = new ProjectARVRReuslt(),
            ObjectiveTestResult = new ObjectiveTestResult(),
        };

        internal int AddMaster(ViewResultAlgType type, string? name, int? resultCode, string? version)
        {
            using var db = Open();
            return db.Insertable(new AlgResultMasterModel
            {
                BatchId = BatchId, ImgFileType = type, TName = name, ResultCode = resultCode, version = version,
                CreateDate = new DateTime(2026, 1, 1),
            }).ExecuteReturnIdentity();
        }

        internal void AddCross(string name, string? payload = null, int? resultCode = 0, string version = "1.0")
        {
            int id = AddMaster(ViewResultAlgType.FindCross, name, resultCode, version);
            if (payload == null)
                return;
            string path = Path.Combine(directory.FullName, $"cross-{id}.json");
            File.WriteAllText(path, payload);
            using var db = Open();
            db.Insertable(new DetailCommonModel { PId = id, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }) }).ExecuteCommand();
        }

        internal void AddFusion(int? resultCode, params BinocularFusionModel[] rows)
        {
            int id = AddMaster(ViewResultAlgType.ARVR_BinocularFusion, null, resultCode, null);
            using var db = Open();
            foreach (BinocularFusionModel row in rows)
            {
                row.PId = id;
                db.Insertable(row).ExecuteCommand();
            }
        }

        public void Dispose()
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }
}
