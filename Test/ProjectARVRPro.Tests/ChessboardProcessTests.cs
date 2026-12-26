using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Calibration;
using ProjectARVRPro.Process.Chessboard;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class ChessboardProcessTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EngineContrastReplacesStrayLightBeforeRecipeForServiceAndLocal(bool service)
    {
        // 本地亮格 100，暗格 (0.5 + 3.5) / 2 = 2，和服务原值 50 一致。
        using var inputs = new ChessboardInputs("""{"Y":0.5}""", service ? """{"result":{"Value":50}}""" : null);
        var context = CreateContext(inputs.OpenDatabase());
        context.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.UtcNow, new OpticalCalibration { Name = "A", ChessboardContrast = 1000 });
        var process = (ChessboardProcess)inputs.CreateProcess(false, correction: true);
        process.Config.StrayLightCoefficient = .015;
        Assert.True(await process.Execute(context), context.Result.Msg);
        var result = GetMeasurement(context, false);
        Assert.Equal(100 / 1.9 * 2 + 60, result.ChessboardContrast!.Value, 10);
        if (!service) Assert.Equal(1.9, result.AverageBlackLuminance!.Value, 10);
    }

    [Theory]
    [InlineData(true, 50, true, false)]
    [InlineData(false, 50, true, false)]
    [InlineData(true, 25, false, false)]
    [InlineData(false, 25, false, false)]
    [InlineData(true, 25, true, true)]
    [InlineData(false, 25, true, true)]
    public async Task EngineCompensationRespectsZeroAndNegativeDarkRules(bool service, double reference, bool allowNegative, bool success)
    {
        using var inputs = new ChessboardInputs("""{"Y":0.5}""", service ? """{"result":{"Value":50}}""" : null);
        var context = CreateContext(inputs.OpenDatabase());
        context.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.UtcNow, new OpticalCalibration { Name = "A", ChessboardContrast = reference });
        var process = (ChessboardProcess)inputs.CreateProcess(false);
        process.Config.AllowNegativeCorrectedDarkLuminance = allowNegative;
        Assert.Equal(success, await process.Execute(context));
        if (success) Assert.Equal(-50d, GetMeasurement(context, false).ChessboardContrast!.Value);
        else Assert.False(context.Result.Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EqualNonIntegralContrastsCannotProduceAHugeFiniteResult(bool service)
    {
        // 100 * (1 / (100 / 3.5)) 与 3.5 相差一个浮点舍入单位，直接相减会误判为有效暗格。
        using var inputs = new ChessboardInputs("""{"Y":3.5}""", service ? """{"result":{"Value":28.571428571428573}}""" : null);
        var context = CreateContext(inputs.OpenDatabase());
        context.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.UtcNow,
            new OpticalCalibration { Name = "A", ChessboardContrast = 100 / 3.5 });
        var process = (ChessboardProcess)inputs.CreateProcess(false);
        process.Config.AllowNegativeCorrectedDarkLuminance = true;
        Assert.False(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.Contains("为零", context.Result.Msg);
    }

    [Theory]
    [InlineData(true, 50)]
    [InlineData(false, 100)]
    public async Task WithoutEngineContrastOnlyLocalUsesLegacyCoefficient(bool service, double expected)
    {
        using var inputs = new ChessboardInputs("""{"Y":0.5}""", service ? """{"result":{"Value":50}}""" : null);
        var context = CreateContext(inputs.OpenDatabase());
        context.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.UtcNow, new OpticalCalibration { Name = "A", FluxLumens = 2 });
        var process = (ChessboardProcess)inputs.CreateProcess(false);
        process.Config.StrayLightCoefficient = .01;
        Assert.True(await process.Execute(context), context.Result.Msg);
        Assert.Equal(expected, GetMeasurement(context, false).ChessboardContrast!.Value);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, """{"y":0.1}""")]
    [InlineData(true, """{"Y":null}""")]
    [InlineData(false, """{"Y":false}""")]
    [InlineData(true, """{"Y":"NaN"}""")]
    public async Task MissingDarkMeasurementCannotRaiseLocalContrast(bool keyed, string? darkMeasurement)
    {
        using var inputs = new ChessboardInputs(darkMeasurement);
        var context = CreateContext(inputs.OpenDatabase());

        Assert.False(await inputs.CreateProcess(keyed).Execute(context));

        AssertRejected(context, keyed, "亮度 Y");
        Assert.Contains("first-dark", context.Result.Msg);
    }

    [Theory]
    [InlineData(false, """{"Y":3.5}""", false)]
    [InlineData(false, """{"Y":0}""", true)]
    [InlineData(true, """{"Y":"0"}""", true)]
    public async Task CompleteLocalMeasurementsUseRecipeIncludingMeasuredZero(bool keyed, string darkMeasurement, bool expectedPass)
    {
        using var inputs = new ChessboardInputs(darkMeasurement);
        var context = CreateContext(inputs.OpenDatabase());
        IProcess process = inputs.CreateProcess(keyed);

        Assert.True(await process.Execute(context));

        var result = GetMeasurement(context, keyed);
        Assert.Equal(expectedPass, context.Result.Result);
        Assert.Equal(expectedPass, result.ChessboardContrast!.TestResult);
        Assert.Equal(50, result.ChessboardContrast.LowLimit);
        Assert.NotNull(result.AverageBlackLuminance);
        if (!expectedPass)
            Assert.Equal(100 / 3.5, result.ChessboardContrast.Value, 10);
        Assert.Contains(process.GetObjectiveCsvRows(context.Result), row => row.TestItem == "Chessboard_Contrast");
    }

    [Theory]
    [InlineData(false, """{"result":{"Content":"Chessboard_Contrast"}}""")]
    [InlineData(false, """{"result":{"Value":null}}""")]
    [InlineData(true, """{"result":{"Value":false}}""")]
    [InlineData(false, """{"result":{"Value":"Infinity"}}""")]
    public async Task MatchingTemplateWithMissingValueCannotPassThroughCorrectionOrLocalFallback(bool keyed, string template)
    {
        using var inputs = new ChessboardInputs("""{"Y":0}""", template);
        var context = CreateContext(inputs.OpenDatabase());

        Assert.False(await inputs.CreateProcess(keyed, correction: true).Execute(context));

        AssertRejected(context, keyed, "Value");
    }

    [Theory]
    [InlineData(false, """{"result":{"Value":0}}""", 60)]
    [InlineData(true, """{"RESULT":{"value":"12.5"}}""", 85)]
    public async Task MeasuredTemplateWinsEvenWhenOptionalPoiIsIncomplete(bool keyed, string template, double expected)
    {
        using var inputs = new ChessboardInputs(null, template);
        var context = CreateContext(inputs.OpenDatabase());

        Assert.True(await inputs.CreateProcess(keyed, correction: true).Execute(context));

        Assert.True(context.Result.Result);
        var result = GetMeasurement(context, keyed);
        Assert.Equal(expected, result.ChessboardContrast!.Value);
        Assert.Null(result.AverageBlackLuminance);
        string snapshot = Assert.IsType<string>(context.Result.ViewResultJson);
        var view = keyed
            ? JsonConvert.DeserializeObject<ChessboardDynamicViewTestResult>(snapshot)!.ChessboardViewTestResult
            : JsonConvert.DeserializeObject<ChessboardViewTestResult>(snapshot)!;
        Assert.Equal(3, view.PoixyuvDatas.Count);
        Assert.DoesNotContain(view.PoixyuvDatas, poi => poi.Name == "first-dark");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedMatchingTemplateCannotUseValidDetailOrFallBackToLocalContrast(bool keyed)
    {
        using var inputs = new ChessboardInputs("""{"Y":0}""", """{"result":{"Value":100}}""", templateCode: 7);
        var context = CreateContext(inputs.OpenDatabase());
        IProcess process = inputs.CreateProcess(keyed);

        Assert.False(await process.Execute(context));
        AssertRejected(context, keyed, "执行码 7");
        Assert.Equal(1, inputs.PoiReads);
        Assert.Equal(0, inputs.TemplateReads);
        Assert.Empty(process.GetObjectiveCsvRows(context.Result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPoiCannotSupplyLocalContrastEvenWhenItsPointsLookComplete(bool keyed)
    {
        using var inputs = new ChessboardInputs("""{"Y":0}""", poiCode: -1);
        var context = CreateContext(inputs.OpenDatabase());

        Assert.False(await inputs.CreateProcess(keyed).Execute(context));
        AssertRejected(context, keyed, "执行码 -1");
        Assert.Equal(0, inputs.PoiReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidTemplateCanPassWithFailedOptionalPoiAndExcludesItsPoints(bool keyed)
    {
        using var inputs = new ChessboardInputs("""{"Y":0}""", """{"result":{"Value":100}}""", poiCode: -1, templateCode: 0);
        string capture = inputs.AddCaptureWithDifferentPoiImage();
        var context = CreateContext(inputs.OpenDatabase(capture));

        Assert.True(await inputs.CreateProcess(keyed).Execute(context));
        Assert.True(context.Result.Result);
        Assert.Equal(100, GetMeasurement(context, keyed).ChessboardContrast!.Value);
        Assert.Equal(0, inputs.PoiReads);
        Assert.Equal(1, inputs.TemplateReads);
        Assert.Equal(capture, context.Result.FileName);
        string snapshot = Assert.IsType<string>(context.Result.ViewResultJson);
        var view = keyed
            ? JsonConvert.DeserializeObject<ChessboardDynamicViewTestResult>(snapshot)!.ChessboardViewTestResult
            : JsonConvert.DeserializeObject<ChessboardViewTestResult>(snapshot)!;
        Assert.Empty(view.PoixyuvDatas);
    }

    [Fact]
    public async Task OrdinaryStepPublishesDefaultAndIndependentScreensWithTheirConfiguredFormats()
    {
        using var inputs = new ChessboardInputs("""{"Y":3.5}""", """{"result":{"Value":72.5}}""");
        var context = CreateContext(inputs.OpenDatabase());
        var process = new ChessboardProcess();
        Assert.True(await process.Execute(context), context.Result.Msg);
        var objective = context.ObjectiveTestResult;
        var first = objective.ChessboardTestResult;
        Assert.Same(first, objective.ChessboardTestResults["Chessboard"]);
        Assert.Null(first.ChessboardContrast!.Unit);
        Assert.Equal(72.5.ToString("F3"), first.ChessboardContrast.TestValue);
        Assert.Equal("Chessboard", Assert.Single(process.GetObjectiveCsvRows(context.Result)).TestScreen);

        process.SetProcessConfig("""
            {"Key":" Near ","ShowConfig":"F1","Unit":"ratio","RecipeConfig":{"ChessboardContrast":{"Fix":2,"B":1}}}
            """);
        Assert.True(await process.Execute(context), context.Result.Msg);
        Assert.Same(first, objective.ChessboardTestResult);
        Assert.Same(first, objective.ChessboardTestResults["Chessboard"]);
        Assert.Equal(72.5, first.ChessboardContrast.Value);
        var near = objective.ChessboardTestResults["near"].ChessboardContrast!;
        Assert.Equal(146, near.Value);
        Assert.Equal(146d.ToString("F1"), near.TestValue);
        Assert.Equal("ratio", near.Unit);
        Assert.Equal(3, objective.ChessboardTestResults.Count);
        var row = Assert.Single(process.GetObjectiveCsvRows(context.Result));
        Assert.Equal(("Near", "146", "ratio"), (row.TestScreen, row.TestValue, row.Unit));
        Assert.Empty(objective.DynamicTestResults);

        Assert.False(await process.ExecuteFailure(context));
        Assert.Empty(process.GetObjectiveCsvRows(context.Result));
        Assert.False(objective.ChessboardTestResults.ContainsKey("near"));
        Assert.Same(first, objective.ChessboardTestResult);
        Assert.Same(first, objective.ChessboardTestResults["Chessboard"]);
        Assert.True(objective.ChessboardTestResults.ContainsKey("Far"));
    }

    [Fact]
    public async Task FailedOrdinaryStepClearsBothDefaultProjectionsAndKeepsOtherScreens()
    {
        using var inputs = new ChessboardInputs(null);
        var context = CreateContext(inputs.OpenDatabase());
        context.ObjectiveTestResult.ChessboardTestResults["CHESSBOARD"] = new ChessboardTestResult();
        var process = new ChessboardProcess { Config = new() { Key = " chessboard " } };
        Assert.False(await process.Execute(context));
        AssertRejected(context, keyed: false, "亮度 Y");
        Assert.False(context.ObjectiveTestResult.ChessboardTestResults.ContainsKey("CHESSBOARD"));
        Assert.Empty(process.GetObjectiveCsvRows(context.Result));
    }

    [Fact]
    public async Task RejectedDefaultKeyRemovesOnlyItsOwnLegacyProjection()
    {
        using var inputs = new ChessboardInputs(null);
        IProcess process = inputs.CreateProcess(keyed: true, outputKey: " chessboard ");
        var context = CreateContext(inputs.OpenDatabase());
        var previous = new ChessboardTestResult();
        context.ObjectiveTestResult.ChessboardTestResults["Chessboard"] = previous;
        context.ObjectiveTestResult.ChessboardTestResult = previous;

        Assert.False(await process.Execute(context));

        Assert.False(context.ObjectiveTestResult.ChessboardTestResults.ContainsKey("Chessboard"));
        Assert.Null(context.ObjectiveTestResult.ChessboardTestResult);

        var independent = new ChessboardTestResult();
        context.ObjectiveTestResult.ChessboardTestResults["Chessboard"] = previous;
        context.ObjectiveTestResult.ChessboardTestResult = independent;

        Assert.False(await process.Execute(context));

        Assert.False(context.ObjectiveTestResult.ChessboardTestResults.ContainsKey("Chessboard"));
        Assert.Same(independent, context.ObjectiveTestResult.ChessboardTestResult);
    }

    private static IProcessExecutionContext CreateContext(Func<SqlSugarClient> openDatabase) => new(openDatabase)
    {
        Batch = new MeasureBatchModel { Id = 1 },
        Result = new ProjectARVRReuslt { ViewResultJson = "stale result" },
        ObjectiveTestResult = new ObjectiveTestResult
        {
            ChessboardTestResult = new(),
            ChessboardTestResults = new()
            {
                ["near"] = new(),
                ["Far"] = new(),
            },
        },
    };

    private static ChessboardTestResult GetMeasurement(IProcessExecutionContext context, bool keyed) => keyed
        ? context.ObjectiveTestResult.ChessboardTestResults["near"]
        : context.ObjectiveTestResult.ChessboardTestResult;

    private static void AssertRejected(IProcessExecutionContext context, bool keyed, string reason)
    {
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        Assert.Empty(context.Result.ViewResultJson!);
        Assert.Contains(reason, context.Result.Msg);
        Assert.Contains("Far", context.ObjectiveTestResult.ChessboardTestResults.Keys);
        Assert.Equal(!keyed, context.ObjectiveTestResult.ChessboardTestResults.ContainsKey("near"));
        if (keyed)
            Assert.NotNull(context.ObjectiveTestResult.ChessboardTestResult);
        else
            Assert.Null(context.ObjectiveTestResult.ChessboardTestResult);
    }

    private sealed class ChessboardInputs : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-chessboard-process-");
        private readonly List<AlgResultMasterModel> masters = [new() { Id = 1, ImgFileType = ViewResultAlgType.POI_XYZ }];
        private readonly List<PoiPointResultModel> points;
        private readonly List<DetailCommonModel> details = [];

        internal int PoiReads { get; private set; }
        internal int TemplateReads { get; private set; }

        internal ChessboardInputs(string? darkMeasurement, string? template = null, int? poiCode = null, int? templateCode = null)
        {
            masters[0].ResultCode = poiCode;
            points =
            [
                Point("first-dark", 10, 10, darkMeasurement),
                Point("first-bright", 20, 10, """{"Y":100}"""),
                Point("second-bright", 10, 20, """{"Y":100}"""),
                Point("second-dark", 20, 20, """{"Y":3.5}"""),
            ];
            if (template == null) return;
            masters.Add(new AlgResultMasterModel { Id = 2, ImgFileType = ViewResultAlgType.PoiAnalysis, TName = "Chessboard_Contrast", ResultCode = templateCode });
            string path = Path.Combine(directory.FullName, "contrast.json");
            File.WriteAllText(path, template);
            details.Add(new DetailCommonModel { PId = 2, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }) });
        }

        internal string AddCaptureWithDifferentPoiImage()
        {
            string capture = Path.Combine(directory.FullName, "capture.cvcie");
            string poiImage = Path.Combine(directory.FullName, "poi.cvcie");
            File.WriteAllBytes(capture, [1]);
            File.WriteAllBytes(poiImage, [2]);
            masters[0].ImgFile = poiImage;
            return capture;
        }

        internal Func<SqlSugarClient> OpenDatabase(string? capture = null)
        {
            foreach (PoiPointResultModel point in points)
                point.Pid = masters[0].Id;

            return ScopedProcessBatch.Create(directory, 1, masters, details, points,
                images: capture == null ? [] : [new MeasureResultImgModel { FileUrl = capture }],
                observeDetailQuery: (sql, _) =>
                {
                    if (sql.Contains(ScopedProcessBatch.PoiTable, StringComparison.OrdinalIgnoreCase))
                        PoiReads++;
                    if (sql.Contains(ScopedProcessBatch.CommonDetailTable, StringComparison.OrdinalIgnoreCase))
                        TemplateReads++;
                });
        }

        internal IProcess CreateProcess(bool keyed, bool correction = false, string outputKey = "Near")
        {
            if (!keyed)
            {
                var fixedProcess = new ChessboardProcess();
                fixedProcess.Config.SaveCsv = false;
                ConfigureRecipe(fixedProcess.Config.RecipeConfig, correction);
                return fixedProcess;
            }

            var keyedProcess = new ChessboardDynamicProcess();
            keyedProcess.Config.Key = outputKey;
            keyedProcess.Config.SaveCsv = false;
            ConfigureRecipe(keyedProcess.Config.RecipeConfig, correction);
            return keyedProcess;
        }

        private static PoiPointResultModel Point(string name, int x, int y, string? measurement) => new()
        {
            PoiName = name,
            PoiX = x,
            PoiY = y,
            PoiWidth = 3,
            PoiHeight = 3,
            Value = measurement,
        };

        private static void ConfigureRecipe(ChessboardRecipeConfig recipe, bool correction)
        {
            if (!correction) return;
            recipe.ChessboardContrast.Fix = 2;
            recipe.ChessboardContrast.B = 60;
        }

        public void Dispose()
        {
            ScopedProcessBatch.Delete(directory);
        }
    }
}
