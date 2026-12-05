using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.MTF.MTFH;
using ProjectARVRPro.Process.MTF.MTFHV;
using ProjectARVRPro.Process.MTF.MTFHV048;
using ProjectARVRPro.Process.MTF.MTFHV058;
using ProjectARVRPro.Process.MTF.MTFV;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class FixedMtfProcessTests
{
    private const string Output = "Panel";
    private const string OtherOutput = "OtherPanel";
    private static readonly string[] Corners =
    [
        "LeftUp_0.5F", "RightUp_0.5F", "LeftDown_0.5F", "RightDown_0.5F",
        "LeftUp_0.8F", "RightUp_0.8F", "LeftDown_0.8F", "RightDown_0.8F",
    ];

    [Theory]
    [InlineData("H")]
    [InlineData("V")]
    public async Task StripeRejectsPartialResultsAndPreservesActualZeroAndOtherOutputs(string axis)
    {
        using var files = new MtfResults();
        string path = files.Add(JObject.Parse("""
            {"resultType":0,"result":[{"name":"Center","x":0,"y":0,"w":32,"h":32,"mtfValue":0.75}]}
            """), resultCode: 0);
        IProcess process = CreateStripeProcess(axis);
        var ctx = files.CreateContext();
        var objective = ctx.ObjectiveTestResult;
        objective.DynamicTestResults[Output] = [new ObjectiveTestItem { Name = "old" }];
        objective.DynamicTestResults[OtherOutput] = [new ObjectiveTestItem { Name = "unrelated" }];
        var unrelated = objective.DynamicTestResults[OtherOutput];

        Assert.False(await process.Execute(ctx));
        AssertRejected(ctx, process, "缺少测量点");
        Assert.Same(unrelated, Assert.Single(objective.DynamicTestResults).Value);

        var complete = CompleteStripe(axis);
        File.WriteAllText(path, new JObject { ["result"] = complete }.ToString(Formatting.None));
        ctx.Result.Result = true;
        objective.TotalResult = true;

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var measured = objective.DynamicTestResults[Output];
        Assert.Equal(9, measured.Count);
        Assert.Equal($"MTF_{axis}_Center_0F", measured[0].Name);
        Assert.Equal(0d, measured[0].Value);
        var csv = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(9, csv.Count);
        Assert.All(csv, row => Assert.Equal(Output, row.TestScreen));
        Assert.Contains(csv, row => row.TestItem == measured[0].Name && row.TestValue == "0" && row.TestResult == "pass");

        ((JObject)complete[0]!).Remove("mtfValue");
        File.WriteAllText(path, new JObject { ["result"] = complete }.ToString(Formatting.None));
        Assert.False(await process.Execute(ctx));
        AssertRejected(ctx, process, "mtfValue");
        Assert.Same(unrelated, Assert.Single(objective.DynamicTestResults).Value);
    }

    [Theory]
    [InlineData("point", "缺少测量点")]
    [InlineData("horizontalAverage", "horizontalAverage")]
    [InlineData("Average", "Average")]
    [InlineData("verticalAverage", "verticalAverage")]
    public async Task HvRequiresEveryGroupAndExplicitMeasurements(string missing, string reason)
    {
        using var files = new MtfResults();
        var groups = CompleteGroups();
        if (missing == "point")
            groups.RemoveAt(groups.Count - 1);
        else
            ((JObject)groups[0]!).Remove(missing);
        files.Add(new JObject { ["resultChild"] = groups }, resultCode: 0);

        var process = CreateHvProcess();
        var ctx = files.CreateContext();
        var objective = ctx.ObjectiveTestResult;
        objective.DynamicMTFHV058TestResults[Output] = new();
        var unrelated = new MTFHV058TestResult();
        objective.DynamicMTFHV058TestResults[OtherOutput] = unrelated;

        Assert.False(await process.Execute(ctx));
        AssertRejected(ctx, process, reason);
        Assert.Same(unrelated, Assert.Single(objective.DynamicMTFHV058TestResults).Value);
    }

    [Fact]
    public async Task CompleteHvPublishesTwentySevenValuesAndKeepsLegacyListOwnership()
    {
        using var files = new MtfResults();
        files.Add(new JObject { ["ResultChild"] = CompleteGroups() });
        var ctx = files.CreateContext();
        var process = CreateHvProcess();
        var objective = ctx.ObjectiveTestResult;

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var measured = objective.DynamicMTFHV058TestResults[Output];
        Assert.Equal(0d, measured.MTF_HV_H_Center_0F.Value);
        Assert.Equal(0d, measured.MTF_HV_Center_0F.Value);
        Assert.Equal(0d, measured.MTF_HV_V_Center_0F.Value);
        var csv = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(27, csv.Count);
        Assert.All(csv, row => Assert.Equal(Output, row.TestScreen));
        process.Render(ctx);

        var otherLegacy = CreateHvProcess(output: "");
        var currentLegacy = CreateHvProcess(output: "");
        Assert.True(await otherLegacy.Execute(ctx));
        Assert.True(await currentLegacy.Execute(ctx));
        Assert.Equal(2, objective.MTFHV058TestResults.Count);
        MTFHV058TestResult other = objective.MTFHV058TestResults[0];

        ctx.Result.Msg = "capture failed";
        Assert.False(await currentLegacy.ExecuteFailure(ctx));
        AssertRejected(ctx, currentLegacy, "capture failed");
        Assert.Same(other, Assert.Single(objective.MTFHV058TestResults));
        Assert.Same(measured, objective.DynamicMTFHV058TestResults[Output]);
    }

    [Theory]
    [InlineData("H")]
    [InlineData("V")]
    [InlineData("HV")]
    public async Task FailedMasterWithMatchingRowCannotPassUsingEarlierCompleteData(string mode)
    {
        using var files = new MtfResults();
        bool grouped = mode == "HV";
        string collection = grouped ? "resultChild" : "result";
        var complete = grouped ? CompleteGroups() : CompleteStripe(mode);
        files.Add(new JObject { [collection] = complete });

        var unrelated = (JObject)complete[0]!.DeepClone();
        unrelated["name"] = "DifferentScreen";
        files.Add(new JObject { [collection] = new JArray(unrelated) }, resultCode: 17);
        IProcess process = grouped ? CreateHvProcess() : CreateStripeProcess(mode);
        var ctx = files.CreateContext();
        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);

        files.Add(new JObject { [collection] = new JArray(complete[0]!.DeepClone()) }, resultCode: -1);

        Assert.False(await process.Execute(ctx));
        AssertRejected(ctx, process, "ResultCode=-1");
        Assert.Empty(ctx.ObjectiveTestResult.DynamicTestResults);
        Assert.Empty(ctx.ObjectiveTestResult.DynamicMTFHV058TestResults);
    }

    [Theory]
    [InlineData("0368", "MTF", 26)]
    [InlineData("048", "MTF048", 18)]
    public async Task LegacyGroupedLayoutsPublishAllPairsAndRemoveOnlyTheirOwnStaleOutput(string layout, string csvScreen, int rowCount)
    {
        using var files = new MtfResults();
        var groups = CompleteLegacyGroups(layout);
        string path = files.Add(new JObject { ["resultChild"] = groups }, resultCode: 0);
        IProcess process = CreateLegacyGroupedProcess(layout);
        var ctx = files.CreateContext();
        var objective = ctx.ObjectiveTestResult;
        var other048 = new MTFHV048TestResult();
        var other058 = new MTFHV058TestResult();
        objective.MTFHV048TestResults.Add(other048);
        objective.MTFHV058TestResults.Add(other058);

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        if (layout == "0368")
        {
            Assert.NotNull(objective.MTFHVTestResult);
            Assert.Same(other048, Assert.Single(objective.MTFHV048TestResults));
        }
        else
        {
            Assert.Equal(2, objective.MTFHV048TestResults.Count);
            Assert.Equal(0.75, objective.MTFHV048TestResults[1].MTF_HV_V_LeftUp_0_4F.Value);
        }

        var csv = process.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(rowCount, csv.Count);
        Assert.All(csv, row => Assert.Equal(csvScreen, row.TestScreen));
        Assert.Contains(csv, row => row.TestItem == "MTF_HV_H_Center_0F" && row.TestValue == "0" && row.TestResult == "pass");
        Assert.Contains(csv, row => row.TestItem == "MTF_HV_V_Center_0F" && row.TestValue == "0" && row.TestResult == "pass");
        process.Render(ctx);

        groups.RemoveAt(groups.Count - 1);
        File.WriteAllText(path, new JObject { ["resultChild"] = groups }.ToString(Formatting.None));

        Assert.False(await process.Execute(ctx));
        AssertRejected(ctx, process, "缺少测量点");
        Assert.Null(objective.MTFHVTestResult);
        Assert.Same(other048, Assert.Single(objective.MTFHV048TestResults));
        Assert.Same(other058, Assert.Single(objective.MTFHV058TestResults));
    }

    [Theory]
    [InlineData("0368", "horizontalAverage")]
    [InlineData("0368", "verticalAverage")]
    [InlineData("048", "horizontalAverage")]
    [InlineData("048", "verticalAverage")]
    public async Task LegacyGroupedLayoutsRequireExplicitFiniteAverages(string layout, string field)
    {
        using var files = new MtfResults();
        var groups = CompleteLegacyGroups(layout);
        if (field == "horizontalAverage")
            ((JObject)groups[0]!).Remove(field);
        else
            ((JObject)groups[0]!)[field] = "NaN";
        files.Add(new JObject { ["resultChild"] = groups });
        IProcess process = CreateLegacyGroupedProcess(layout);
        var ctx = files.CreateContext();

        Assert.False(await process.Execute(ctx));
        AssertRejected(ctx, process, field);
        Assert.Null(ctx.ObjectiveTestResult.MTFHVTestResult);
        Assert.Empty(ctx.ObjectiveTestResult.MTFHV048TestResults);
    }

    [Theory]
    [InlineData("0368")]
    [InlineData("048")]
    public async Task LegacyGroupedLayoutsRejectMatchingFailureEvenWithOtherCompleteData(string layout)
    {
        using var files = new MtfResults();
        var groups = CompleteLegacyGroups(layout);
        files.Add(new JObject { ["resultChild"] = groups });
        var unrelated = (JObject)groups[0]!.DeepClone();
        unrelated["name"] = "OtherScreen";
        files.Add(new JObject { ["resultChild"] = new JArray(unrelated) }, resultCode: 17);
        IProcess process = CreateLegacyGroupedProcess(layout);
        var ctx = files.CreateContext();
        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);

        files.Add(new JObject { ["resultChild"] = new JArray(groups[0]!.DeepClone()) }, resultCode: -1);

        Assert.False(await process.Execute(ctx));
        AssertRejected(ctx, process, "ResultCode=-1");
        Assert.Null(ctx.ObjectiveTestResult.MTFHVTestResult);
        Assert.Empty(ctx.ObjectiveTestResult.MTFHV048TestResults);
    }

    private static IProcess CreateLegacyGroupedProcess(string layout)
    {
        if (layout == "0368")
        {
            var process = new MTFHVProcess();
            process.Config.RecipeConfig.MTF_HV_H_Center_0F.Min = 0;
            process.Config.RecipeConfig.MTF_HV_V_Center_0F.Min = 0;
            return process;
        }

        var process048 = new MTFHV048Process();
        process048.Config.RecipeConfig.MTF048_H_Center_0F.Min = 0;
        process048.Config.RecipeConfig.MTF048_V_Center_0F.Min = 0;
        return process048;
    }

    private static JArray CompleteLegacyGroups(string layout)
    {
        string[] cornerNames = ["LeftUp", "LeftDown", "RightDown", "RightUp"];
        bool is0368 = layout == "0368";
        var groups = new JArray(new JObject
        {
            ["name"] = is0368 ? "0F_MTF_HV_Center" : "Center_0F",
            ["horizontalAverage"] = "0", ["verticalAverage"] = 0,
        });
        string[] rings = is0368 ? ["0.3F", "0.6F", "0.8F"] : ["0.4F", "0.8F"];
        foreach (string ring in rings)
        {
            foreach (string corner in cornerNames)
            {
                groups.Add(new JObject
                {
                    ["name"] = is0368 ? $"{ring}_MTF_HV_{corner}" : $"{corner}_{ring}",
                    ["horizontalAverage"] = 0.625, ["verticalAverage"] = 0.75,
                });
            }
        }
        return groups;
    }

    private static IProcess CreateStripeProcess(string axis)
    {
        if (axis == "H")
        {
            var process = new MTFHProcess { Config = new() { Name = " Panel ", Key_Center_0F = "Center" } };
            process.Config.RecipeConfig.MTF_H_Center_0F.Min = 0;
            return process;
        }

        var vertical = new MTFVProcess { Config = new() { Name = " Panel ", Key_Center_0F = "Center" } };
        vertical.Config.RecipeConfig.MTF_V_Center_0F.Min = 0;
        return vertical;
    }

    private static MTFHV058Process CreateHvProcess(string output = " Panel ")
    {
        var process = new MTFHV058Process { Config = new() { Name = output, Key_Center_0F = "Center" } };
        process.Config.RecipeConfig.MTF058_H_Center_0F.Min = 0;
        process.Config.RecipeConfig.MTF_HV_Center_0F.Min = 0;
        process.Config.RecipeConfig.MTF058_V_Center_0F.Min = 0;
        return process;
    }

    private static JArray CompleteStripe(string axis)
    {
        var points = new JArray(new JObject { ["name"] = "Center", ["mtfValue"] = "0" });
        foreach (string corner in Corners)
            points.Add(new JObject { ["name"] = $"{corner}_{axis}", ["mtfValue"] = 0.75 });
        return points;
    }

    private static JArray CompleteGroups()
    {
        var groups = new JArray(new JObject { ["name"] = "Center", ["horizontalAverage"] = "0", ["Average"] = 0, ["verticalAverage"] = 0 });
        foreach (string corner in Corners)
            groups.Add(new JObject { ["name"] = corner, ["horizontalAverage"] = 0.75, ["Average"] = 0.75, ["verticalAverage"] = 0.75 });
        return groups;
    }

    private static void AssertRejected(IProcessExecutionContext ctx, IProcess process, string reason)
    {
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains(reason, ctx.Result.Msg);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
    }

    private sealed class MtfResults : IDisposable
    {
        private const int BatchId = 31;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-mtf-058-");

        public MtfResults()
        {
            using var database = Open();
            database.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(DetailCommonModel), typeof(MeasureResultImgModel));
        }

        public string Add(JObject payload, int? resultCode = null)
        {
            using var database = Open();
            int masterId = database.Insertable(new AlgResultMasterModel
            {
                BatchId = BatchId, ImgFileType = ViewResultAlgType.MTF, version = "2.0",
                ResultCode = resultCode, CreateDate = new DateTime(2026, 1, 1),
            }).ExecuteReturnIdentity();
            string path = Path.Combine(directory.FullName, $"{masterId}.json");
            File.WriteAllText(path, payload.ToString(Formatting.None));
            database.Insertable(new DetailCommonModel
            {
                PId = masterId, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }),
            }).ExecuteCommand();
            return path;
        }

        public IProcessExecutionContext CreateContext() => new(Open)
        {
            Batch = new MeasureBatchModel { Id = BatchId },
            Result = new ProjectARVRReuslt { ViewResultJson = "old snapshot" },
            ObjectiveTestResult = new ObjectiveTestResult(),
        };

        private SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(directory.FullName, "batch.db")};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });

        public void Dispose()
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }
}
