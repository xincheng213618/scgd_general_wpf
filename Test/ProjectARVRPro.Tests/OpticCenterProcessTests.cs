using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.BinocularFusion;
using ColorVision.SocketProtocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.LegacyARVR;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.OpticCenter;
using SqlSugar;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class OpticCenterProcessTests
{
    private const string OutputKey = "Center_A";
    private const string WithCenter = """
        {"result":[{"center":{"x":0,"y":61.5},"tilt":{"tilt_x":0,"tilt_y":-0.0625},"rotationAngle":0.125}]}
        """;
    private const string ValidAngles = """
        {"Result":[{"name":"different item name","Tilt":{"tilt_x":"0","tilt_y":-0.0625},"RotationAngle":0.125}]}
        """;

    [Theory]
    [InlineData("""{"SaveCsv":true}""")]
    [InlineData("""{"Key":" "}""")]
    [InlineData("""{"Key":"Optical_Center"}""")]
    [InlineData("""{"Key":" optical_CENTER "}""")]
    public async Task DefaultKeyPublishesBothCustomerJsonPathsAndKeepsLegacyAxes(string config)
    {
        using var data = new BatchData();
        data.AddCross("optCenter", ValidAngles);
        data.AddCross("ImageCenter", ValidAngles);
        var ctx = data.CreateContext();
        var process = new OpticCenterProcess();
        process.SetProcessConfig(config);
        if (!config.Contains("Key", StringComparison.Ordinal))
            Assert.Equal("Optical_Center", process.Config.Key);
        Assert.True(await process.Execute(ctx));
        var objective = ctx.ObjectiveTestResult;
        Assert.Same(objective.OpticCenterTestResult, objective.OpticCenterTestResults["Optical_Center"]);
        Assert.All(process.GetObjectiveCsvRows(ctx.Result), row => Assert.Equal("Optical_Center", row.TestScreen));

        var payload = SerializeData(objective);
        var single = Assert.IsType<JObject>(payload["OpticCenterTestResult"]);
        Assert.True(JToken.DeepEquals(single, payload.SelectToken("OpticCenterTestResults.Optical_Center")));
        Assert.Equal("Optical_Center", (string?)single["Key"]);
        Assert.Null(payload.SelectToken("DynamicTestResults.Optical_Center"));
        foreach (string prefix in new[] { "OptCenter", "ImageCenter" })
        {
            Assert.Equal(0, (double?)single.SelectToken(prefix + "XTilt.Value"));
            Assert.Equal(-0.0625, (double?)single.SelectToken(prefix + "YTilt.Value"));
            Assert.Equal(0.125, (double?)single.SelectToken(prefix + "Rotation.Value"));
        }

        var saved = payload.ToObject<ObjectiveTestResult>()!;
        var flat = SerializeData(LegacyARVRConverter.ToLegacy(saved));
        Assert.True((bool?)flat["FlowOpticCenterTestReslut"]);
        Assert.Equal(0, (double?)flat.SelectToken("XTilt.Value"));
        Assert.Equal(-0.0625, (double?)flat.SelectToken("YTilt.Value"));
        Assert.Equal(0.125, (double?)flat.SelectToken("Rotation.Value"));
        Assert.Null(flat.Property("OpticCenterTestResults"));
        Assert.Equal(6, ObjectiveTestResultCsvExporter.CollectRows(saved, true).Count(row => row.TestScreen == "Optical_Center"));
        saved.OpticCenterTestResult = null!;
        Assert.True(JToken.DeepEquals(flat, SerializeData(LegacyARVRConverter.ToLegacy(saved))));
        Assert.Equal(6, ObjectiveTestResultCsvExporter.CollectRows(saved, true).Count(row => row.TestScreen == "Optical_Center"));
        Assert.Single(ObjectiveTestResultMetricCollector.Collect(saved), metric => metric.Header == "Optical_Center_OptCenterXTilt");

        Assert.False(await process.ExecuteFailure(ctx));
        Assert.Null(objective.OpticCenterTestResult);
        Assert.Empty(Assert.IsType<JObject>(SerializeData(objective)["OpticCenterTestResults"]));
        Assert.False(LegacyARVRConverter.ToLegacy(objective).FlowOpticCenterTestReslut);
    }

    private static JObject SerializeData(object result)
    {
        var response = new SocketResponse { EventName = "ProjectARVRResult", Data = result };
        return Assert.IsType<JObject>(JObject.Parse(JsonConvert.SerializeObject(response))["Data"]);
    }

    [Fact]
    public async Task OpticalCoordinatesUseOnlyTheOpticalCrossAndKeepTheLuxWireFormat()
    {
        using var data = new BatchData();
        data.AddCross("optCenter", WithCenter);
        data.AddCross("ImageCenter", WithCenter.Replace("61.5", "999"));
        data.AddFusion(0, new BinocularFusionModel { XDegree = 0, YDegree = -0.0625f, ZDegree = 0.125f });
        var ctx = data.CreateContext();
        var process = new OpticCenterLuxProcess();
        Assert.True(await process.Execute(ctx));
        var payload = SerializeData(ctx.ObjectiveTestResult);
        Assert.Equal(0, (double?)payload.SelectToken("OpticCenterTestResult.OptCenterX.Value"));
        Assert.Equal(61.5, (double?)payload.SelectToken("OpticCenterTestResults.Optical_Center.OptCenterY.Value"));
        Assert.Equal("px", (string?)payload.SelectToken("OpticCenterTestResult.OptCenterY.Unit"));
        Assert.True(JToken.DeepEquals(payload["OpticCenterTestResult"], payload.SelectToken("OpticCenterTestResults.Optical_Center")));
        Assert.True(ctx.Result.Result);

        process.Config.Key = OutputKey;
        process.Config.RecipeConfig.OptCenterY = new(0, 121, 2, -1);
        Assert.True(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        var custom = ctx.ObjectiveTestResult.OpticCenterTestResults[OutputKey];
        Assert.Equal(122, custom.OptCenterY!.Value);
        Assert.False(custom.OptCenterY.TestResult);
        Assert.True(custom.OptCenterX!.TestResult);
        Assert.Equal(61.5, ctx.ObjectiveTestResult.OpticCenterTestResult.OptCenterY!.Value);
        Assert.Empty(ctx.ObjectiveTestResult.DynamicTestResults);
        Assert.Equal(8, process.GetObjectiveCsvRows(ctx.Result).Count);
        Assert.Equal($"H0321,SN,{0.125},{0},{-0.0625},00;", process.BuildCompletedResponse(new("H03", "21", "SN", ctx.Result))!.Text);
    }

    [Fact]
    public async Task ImageCenterCannotSupplyMissingOpticalPixelsAndOldDynamicStepsUseTheTypedKey()
    {
        using var data = new BatchData();
        data.AddCross("optCenter", ValidAngles);
        data.AddCross("ImageCenter", WithCenter);
        var ctx = data.CreateContext();
        var old = new OpticCenterDynamicProcess { Config = new() { Name = " Center_A " } };
        Assert.True(await old.Execute(ctx));
        Assert.Null(ctx.ObjectiveTestResult.OpticCenterTestResult);
        Assert.Null(SerializeData(ctx.ObjectiveTestResult).SelectToken("OpticCenterTestResults.Center_A.OptCenterY"));
        Assert.Equal(6, old.GetObjectiveCsvRows(ctx.Result).Count);
        Assert.Empty(ctx.ObjectiveTestResult.DynamicTestResults);
        var process = new OpticCenterProcess { Config = new() { Key = OutputKey } };
        process.Config.RecipeConfig.OptCenterX.Max = 1;
        Assert.False(await process.Execute(ctx));
        Assert.Contains("center.x / center.y", ctx.Result.Msg);
        Assert.Empty(ctx.ObjectiveTestResult.OpticCenterTestResults);
    }

    [Fact]
    public async Task KeyedCentersCanBeReplacedOrRejectedSeparatelyAndKeepTheOriginalCsvOrder()
    {
        using var data = new BatchData();
        data.AddCross("optCenter", ValidAngles);
        data.AddCross("ImageCenter", ValidAngles);
        var ctx = data.CreateContext();
        var process = new OpticCenterProcess();
        Assert.True(await process.Execute(ctx));
        var single = ctx.ObjectiveTestResult.OpticCenterTestResult;
        process.Config.Key = " Optical_Center_G ";
        process.Config.Unit = "degree";
        Assert.True(await process.Execute(ctx));
        var green = ctx.ObjectiveTestResult.OpticCenterTestResults["Optical_Center_G"];
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(6, rows.Count);
        Assert.Equal(new[] { "OptCenterXTilt", "OptCenterYTilt", "OptCenterRotation", "ImageCenterXTilt", "ImageCenterYTilt", "ImageCenterRotation" },
            rows.Select(row => row.TestItem));
        Assert.All(rows, row => Assert.Equal("Optical_Center_G", row.TestScreen));
        Assert.All(rows, row => Assert.Equal("degree", row.Unit));
        process.Config.Key = "Optical_Center_R";
        Assert.True(await process.Execute(ctx));
        process.Config.RecipeConfig.OptCenterXTilt.B = 0.03125;
        Assert.True(await process.Execute(ctx));
        Assert.Empty(ctx.ObjectiveTestResult.DynamicTestResults);
        Assert.Equal(0, green.OptCenterXTilt.Value);
        var payload = SerializeData(ctx.ObjectiveTestResult);
        Assert.Equal(0, (double?)payload.SelectToken("OpticCenterTestResult.OptCenterXTilt.Value"));
        Assert.Equal(0, (double?)payload.SelectToken("OpticCenterTestResults.Optical_Center_G.OptCenterXTilt.Value"));
        Assert.Equal(0.03125, (double?)payload.SelectToken("OpticCenterTestResults.Optical_Center_R.OptCenterXTilt.Value"));
        var saved = payload.ToObject<ObjectiveTestResult>()!;
        Assert.Single(ObjectiveTestResultCsvExporter.CollectRows(saved, true),
            row => row.TestScreen == "Optical_Center_R" && row.TestItem == "OptCenterXTilt");
        Assert.False(await process.ExecuteFailure(ctx));
        Assert.Same(single, ctx.ObjectiveTestResult.OpticCenterTestResult);
        Assert.Same(single, ctx.ObjectiveTestResult.OpticCenterTestResults["Optical_Center"]);
        Assert.False(ctx.ObjectiveTestResult.OpticCenterTestResults.ContainsKey("Optical_Center_R"));
        Assert.Equal(0, ctx.ObjectiveTestResult.OpticCenterTestResults["Optical_Center_G"].OptCenterXTilt.Value);
        Assert.Same(green, ctx.ObjectiveTestResult.OpticCenterTestResults["Optical_Center_G"]);
        Assert.Empty(ctx.ObjectiveTestResult.DynamicTestResults);
    }

    [Fact]
    public async Task CustomLuxAndOrdinaryCentersOnlyOwnTheTypedKey()
    {
        const string key = "Center_A";
        using var data = new BatchData();
        data.AddCross("optCenter", ValidAngles);
        var ctx = data.CreateContext();
        var single = new OpticCenterLuxProcess { Config = new() { Key = key } };
        Assert.True(await single.Execute(ctx));
        Assert.Null(ctx.ObjectiveTestResult.OpticCenterTestResult);
        var typed = Assert.Single(ctx.ObjectiveTestResult.OpticCenterTestResults).Value;
        Assert.Equal(key, typed.GetOutputKey());
        Assert.Empty(ctx.ObjectiveTestResult.DynamicTestResults);

        var keyed = new OpticCenterProcess { Config = new() { Key = key } };
        ctx.ObjectiveTestResult.DynamicTestResults[key] = [new() { Name = "Other", Value = 42 }];
        keyed.Config.RecipeConfig.OptCenterXTilt.B = 0.03125;
        Assert.True(await keyed.Execute(ctx));
        Assert.Equal(0.03125, ctx.ObjectiveTestResult.OpticCenterTestResults[key].OptCenterXTilt.Value);
        Assert.Equal(42, Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults[key]).Value);
        Assert.False(await keyed.ExecuteFailure(ctx));
        Assert.Empty(ctx.ObjectiveTestResult.OpticCenterTestResults);
        Assert.Equal(42, Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults[key]).Value);
        Assert.False(await single.ExecuteFailure(ctx));
        Assert.Null(ctx.ObjectiveTestResult.OpticCenterTestResult);
        Assert.Empty(ctx.ObjectiveTestResult.OpticCenterTestResults);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultCenterOwnsTheFixedFieldWhileCustomLuxRepliesFromItsOwnSnapshot(bool luxFirst)
    {
        using var data = new BatchData();
        data.AddCross("optCenter", ValidAngles);
        var ctx = data.CreateContext();
        var luxCtx = data.CreateContext();
        var objective = luxCtx.ObjectiveTestResult = ctx.ObjectiveTestResult;
        var normal = new OpticCenterProcess();
        var lux = new OpticCenterLuxProcess { Config = new() { Key = OutputKey } };
        lux.Config.RecipeConfig.OptCenterXTilt.B = 0.03125;
        if (luxFirst)
            Assert.True(await lux.Execute(luxCtx));
        Assert.True(await normal.Execute(ctx));
        if (!luxFirst)
            Assert.True(await lux.Execute(luxCtx));

        Assert.Same(objective.OpticCenterTestResults["Optical_Center"], objective.OpticCenterTestResult);
        Assert.Equal(0, LegacyARVRConverter.ToLegacy(objective).XTilt.Value);
        Assert.Equal(0.03125, objective.OpticCenterTestResults[OutputKey].OptCenterXTilt.Value);
        var response = lux.BuildCompletedResponse(new("H03", "21", "SN", luxCtx.Result));
        Assert.Equal($"H0321,SN,{0.125},{0.03125},{-0.0625},00;", response!.Text);
        Assert.False(await lux.ExecuteFailure(luxCtx));
        Assert.Same(objective.OpticCenterTestResult, Assert.Single(objective.OpticCenterTestResults).Value);
    }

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
    [InlineData(false, "ImageCenter", 0)]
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
        Assert.Equal(dynamic ? OutputKey : OpticCenterProcessConfig.DefaultKey, row.TestScreen);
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
        var items = OpticCenterBatchResults.GetItems(ctx.ObjectiveTestResult.OpticCenterTestResults[OutputKey]);
        Assert.Equal(6, items.Count());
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
        ? new OpticCenterProcess { Config = new() { Key = $" {OutputKey} ", ShowConfig = "F2", Unit = "deg" } }
        : new OpticCenterProcess();

    private static void SeedPreviousOutput(IProcessExecutionContext ctx, bool dynamic)
    {
        ctx.Result.ViewResultJson = "previous snapshot";
        ctx.ObjectiveTestResult.OpticCenterTestResult = new() { Key = dynamic ? "OtherCenter" : "optical_center" };
        ctx.ObjectiveTestResult.DynamicTestResults["Other"] = [];
        string key = dynamic ? OutputKey : OpticCenterProcessConfig.DefaultKey;
        ctx.ObjectiveTestResult.OpticCenterTestResults[key] = new() { Key = key };
        ctx.ObjectiveTestResult.DynamicTestResults[key] = [new() { Name = "OtherMetric" }];
    }

    private static void AssertRejected(IProcess process, IProcessExecutionContext ctx, bool dynamic, string error)
    {
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains(error, ctx.Result.Msg);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Empty(ctx.ObjectiveTestResult.OpticCenterTestResults);
        Assert.True(ctx.ObjectiveTestResult.DynamicTestResults.ContainsKey("Other"));
        Assert.Equal("OtherMetric", Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults[dynamic ? OutputKey : OpticCenterProcessConfig.DefaultKey]).Name);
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
