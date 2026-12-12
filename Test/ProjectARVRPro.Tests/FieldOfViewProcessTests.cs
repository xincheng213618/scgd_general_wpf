using ColorVision.Engine;
using ColorVision.Engine.Services.Results.LightArea;
using ColorVision.Engine.Templates.Jsons;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.W51;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class FieldOfViewProcessTests
{
    private const string CompleteResult = """
        {"Result":{"D_Fov":30,"clolorVisionH_Fov":0,"ClolorVisionV_Fov":"22","H_Fov":99,"V_FOV":88}}
        """;
    private const string PassingWhite51Result = """{"result":{"clolorVisionH_Fov":24,"clolorVisionV_Fov":18,"D_Fov":30}}""";
    private const string PassingKeyedResult = """{"result":{"clolorVisionH_Fov":24,"clolorVisionV_Fov":22,"D_Fov":12}}""";

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public async Task SavedDirectionalAnglesPreserveMeasuredZeroAndExistingOutput(bool keyed, int? resultCode)
    {
        using var files = new FovFiles();
        files.Add(resultCode, CompleteResult);
        var ctx = CreateContext(files.OpenDatabase());
        IProcess process;
        if (keyed)
        {
            var fieldOfView = new FieldOfViewProcess();
            fieldOfView.Config.RecipeConfig.HorizontalFieldOfViewAngle.Min = 0;
            fieldOfView.Config.RecipeConfig.DiagonalFieldOfViewAngle.Min = 29;
            fieldOfView.Config.RecipeConfig.DiagonalFieldOfViewAngle.Max = 31;
            fieldOfView.Config.RecipeConfig.VerticalFieldOfViewAngle.B = 0.25;
            process = fieldOfView;
        }
        else
        {
            var white51 = new White51Process();
            white51.Config.RecipeConfig.HorizontalFieldOfViewAngle.Min = 0;
            white51.Config.RecipeConfig.VerticalFieldOfViewAngle.Min = 21;
            white51.Config.RecipeConfig.VerticalFieldOfViewAngle.Max = 23;
            white51.Config.RecipeConfig.VerticalFieldOfViewAngle.B = 0.25;
            process = white51;
        }

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        string screen = keyed ? "White" : "W51";
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal(screen, row.TestScreen));
        var snapshot = JObject.Parse(Assert.IsType<string>(ctx.Result.ViewResultJson));
        Assert.Single(Assert.IsType<JArray>(snapshot["AlgResultLightAreaModels"]));

        W51TestResult result = ctx.ObjectiveTestResult.W51TestResult;
        Assert.Equal(0, result.HorizontalFieldOfViewAngle.Value);
        Assert.NotNull(result.HorizontalFieldOfViewAngle.TestValue);
        Assert.Equal(22.25, result.VerticalFieldOfViewAngle.Value);
        Assert.Equal(30, result.DiagonalFieldOfViewAngle.Value);
        var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(ctx.ObjectiveTestResult))!;
        var angles = saved.FieldOfViewTestResults[screen];
        Assert.Equal(0, angles.HorizontalFieldOfViewAngle.Value);
        Assert.Equal(22.25, angles.VerticalFieldOfViewAngle.Value);
        Assert.Equal(30, angles.DiagonalFieldOfViewAngle.Value);
        Assert.Equal(3, ObjectiveTestResultCsvExporter.CollectRows(saved, true).Count);
        Assert.Equal(3, ObjectiveTestResultMetricCollector.Collect(saved).Count);
    }

    [Fact]
    public async Task White51KeysKeepIndependentScreensAndClearOnlyFailedRetests()
    {
        using var files = new FovFiles();
        files.Add(0, PassingWhite51Result);
        var ctx = CreateContext(files.OpenDatabase());
        var process = new White51Process();
        process.SetProcessConfig("""{"DrawFovOverlay":false}""");
        Assert.True(await process.Execute(ctx));
        var objective = ctx.ObjectiveTestResult;
        Assert.Equal(30, objective.FieldOfViewTestResults["W51"].DiagonalFieldOfViewAngle.Value);

        process.Config.Key = "  Panel_2  ";
        process.Config.RecipeConfig.DiagonalFieldOfViewAngle.B = 0.1;
        Assert.True(await process.Execute(ctx));
        Assert.Equal(30.1, objective.FieldOfViewTestResults["Panel_2"].DiagonalFieldOfViewAngle.Value);
        Assert.Equal(30, objective.W51TestResult.DiagonalFieldOfViewAngle.Value);
        ResultProcessResolver.Capture(ctx.Result, process);
        var rows = new ProjectARVRResultCsvExporter.FlowCsvReader([process]).CollectRows([ctx.Result]);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal("Panel_2", row.TestScreen));

        process.Config.Key = "panel_2";
        process.Config.RecipeConfig.DiagonalFieldOfViewAngle.B = 0.2;
        Assert.True(await process.Execute(ctx));
        Assert.Equal(2, objective.FieldOfViewTestResults.Count);
        Assert.Equal(30.2, objective.FieldOfViewTestResults["Panel_2"].DiagonalFieldOfViewAngle.Value);
        Assert.False(await process.ExecuteFailure(ctx));
        Assert.Equal("W51", Assert.Single(objective.FieldOfViewTestResults).Key);
        Assert.Equal(30, objective.W51TestResult.DiagonalFieldOfViewAngle.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothDefaultScreensSurviveUntilTheirOwnRetestFails(bool white51Last)
    {
        using var files = new FovFiles();
        files.Add(0, PassingWhite51Result);
        var ctx = CreateContext(files.OpenDatabase());
        var w51 = new White51Process();
        w51.Config.Key = " ";
        var fov = new FieldOfViewProcess();
        fov.Config.RecipeConfig.DiagonalFieldOfViewAngle.B = -18;
        fov.Config.RecipeConfig.VerticalFieldOfViewAngle.B = 4;
        IProcess first = white51Last ? fov : w51;
        IProcess last = white51Last ? w51 : fov;
        Assert.True(await first.Execute(ctx));
        Assert.True(await last.Execute(ctx));
        var objective = ctx.ObjectiveTestResult;
        Assert.Equal(30, objective.FieldOfViewTestResults["W51"].DiagonalFieldOfViewAngle.Value);
        Assert.Equal(12, objective.FieldOfViewTestResults["White"].DiagonalFieldOfViewAngle.Value);
        Assert.Equal(white51Last ? 30 : 12, objective.W51TestResult.DiagonalFieldOfViewAngle.Value);
        Assert.Equal(6, ObjectiveTestResultCsvExporter.CollectRows(objective, true).Count);
        Assert.False(await last.ExecuteFailure(ctx));
        Assert.Equal(white51Last ? "White" : "W51", Assert.Single(objective.FieldOfViewTestResults).Key);
        Assert.Equal(white51Last ? 12 : 30, objective.W51TestResult.DiagonalFieldOfViewAngle.Value);
        Assert.False(await first.ExecuteFailure(ctx));
        Assert.Null(objective.W51TestResult);
        Assert.Empty(objective.FieldOfViewTestResults);
    }

    [Theory]
    [InlineData(false, "no-master", "水平、垂直和对角")]
    [InlineData(true, "no-master", "水平、垂直和对角")]
    [InlineData(false, "master-only", "执行码 -1")]
    [InlineData(true, "master-only", "执行码 -1")]
    [InlineData(false, "failed-after-success", "执行码 -1")]
    [InlineData(true, "failed-after-success", "执行码 -1")]
    [InlineData(false, "failure-with-payload", "执行码 -1")]
    [InlineData(true, "failure-with-payload", "执行码 -1")]
    [InlineData(false, "missing-details", "实际 0 条")]
    [InlineData(true, "duplicate-details", "实际 2 条")]
    [InlineData(false, "missing-directional", "ClolorVisionH_Fov")]
    [InlineData(true, "missing-directional", "ClolorVisionH_Fov")]
    [InlineData(false, "nonfinite", "ClolorVisionV_Fov")]
    [InlineData(true, "boolean", "D_Fov")]
    public async Task IncompleteAnglesFailAndClearOnlyTheFailedOutput(bool keyed, string failure, string expectedError)
    {
        using var files = new FovFiles();
        string passingResult = keyed ? PassingKeyedResult : PassingWhite51Result;
        if (failure is not ("no-master" or "master-only"))
            files.Add(0, passingResult);
        if (failure != "no-master")
        {
            (int ResultCode, string[] Payloads) record = failure switch
            {
                "master-only" or "failed-after-success" => (-1, []),
                "failure-with-payload" => (-1, [passingResult]),
                "missing-details" => (0, []),
                "duplicate-details" => (0, [passingResult, passingResult]),
                "missing-directional" => (0, ["""{"result":{"D_Fov":30,"H_Fov":24,"V_FOV":22,"clolorVisionV_Fov":22}}"""]),
                "nonfinite" => (0, ["""{"result":{"D_Fov":30,"clolorVisionH_Fov":24,"clolorVisionV_Fov":"NaN"}}"""]),
                "boolean" => (0, ["""{"result":{"D_Fov":true,"clolorVisionH_Fov":24,"clolorVisionV_Fov":22}}"""]),
                _ => throw new ArgumentOutOfRangeException(nameof(failure)),
            };
            files.Add(record.ResultCode, record.Payloads);
        }

        IProcess process = keyed ? new FieldOfViewProcess() : new White51Process();
        var ctx = CreateContext(files.OpenDatabase());
        ctx.Result.ViewResultJson = "previous snapshot";
        ctx.ObjectiveTestResult.FieldOfViewTestResults["Other"] = new();
        if (keyed)
            KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, "white", new FieldOfViewTestResult());
        else
            ctx.ObjectiveTestResult.W51TestResult = new();

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Contains(expectedError, ctx.Result.Msg);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Null(ctx.ObjectiveTestResult.W51TestResult);
        Assert.Equal("Other", Assert.Single(ctx.ObjectiveTestResult.FieldOfViewTestResults).Key);
    }

    [Fact]
    public async Task FailurePreservesOtherAuthorsOfTheCompatibilityResult()
    {
        var ctx = CreateContext();
        var keyedWhite = new FieldOfViewTestResult();
        KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, "White", keyedWhite);
        var standalone = new W51TestResult();
        ctx.ObjectiveTestResult.W51TestResult = standalone;

        var keyed = new FieldOfViewProcess();
        keyed.Config.Key = "Panel";
        KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, "panel", new FieldOfViewTestResult());
        Assert.False(await keyed.ExecuteFailure(ctx));
        Assert.Same(standalone, ctx.ObjectiveTestResult.W51TestResult);
        Assert.Same(keyedWhite, Assert.Single(ctx.ObjectiveTestResult.FieldOfViewTestResults).Value);

        var white51 = new White51Process();
        Assert.False(await white51.ExecuteFailure(ctx));
        Assert.Same(keyedWhite.HorizontalFieldOfViewAngle, ctx.ObjectiveTestResult.W51TestResult.HorizontalFieldOfViewAngle);

        ctx.ObjectiveTestResult.W51TestResult = standalone;
        keyed.Config.Key = "White";
        Assert.False(await keyed.ExecuteFailure(ctx));
        Assert.Same(standalone, ctx.ObjectiveTestResult.W51TestResult);
        Assert.Empty(ctx.ObjectiveTestResult.FieldOfViewTestResults);
    }

    private static IProcessExecutionContext CreateContext(Func<SqlSugarClient>? openDatabase = null) => new(openDatabase)
    {
        Batch = new MeasureBatchModel { Id = 31 },
        Result = new ProjectARVRReuslt { Result = true },
        ObjectiveTestResult = new ObjectiveTestResult(),
    };

    private sealed class FovFiles : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-fov-data-");
        private readonly List<AlgResultMasterModel> masters = [new() { Id = 1, ImgFileType = ViewResultAlgType.FindLightArea }];
        private readonly Dictionary<int, List<DetailCommonModel>> details = [];

        internal Func<SqlSugarClient> OpenDatabase() =>
            ScopedProcessBatch.Create(directory, 31, masters, details.Values.SelectMany(rows => rows),
                lightAreas: [new AlgResultLightAreaModel { Pid = 1 }]);

        internal void Add(int? resultCode, params string[] payloads)
        {
            int id = masters.Count + 1;
            masters.Add(new AlgResultMasterModel { Id = id, ImgFileType = ViewResultAlgType.FOV, ResultCode = resultCode });
            List<DetailCommonModel> resultDetails = [];
            for (int index = 0; index < payloads.Length; index++)
            {
                string path = Path.Combine(directory.FullName, $"fov-{id}-{index}.json");
                File.WriteAllText(path, payloads[index]);
                resultDetails.Add(new DetailCommonModel { PId = id, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }) });
            }
            details[id] = resultDetails;
        }

        public void Dispose()
        {
            ScopedProcessBatch.Delete(directory);
        }
    }
}
