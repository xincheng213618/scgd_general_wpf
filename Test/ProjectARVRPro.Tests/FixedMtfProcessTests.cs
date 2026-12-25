using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Calibration;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.MTF.MTF048;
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

    [Fact]
    public void Legacy048LimitsExpandToIndependentPointRecipesAndRoundTrip()
    {
        var process = new MTFH048Process();
        process.SetProcessConfig("""
            {"Reference2":0.8,"ResultName":"old","RecipeConfig":{"CenterMin":0.52,"Field04Min":0.42,"Field08Min":0.32}}
            """);
        var recipe = process.Config.RecipeConfig;
        Assert.Equal(0.52, recipe.Point1.Min);
        Assert.All(new[] { recipe.Point2, recipe.Point3, recipe.Point4, recipe.Point5 }, p => Assert.Equal(0.42, p.Min));
        Assert.All(new[] { recipe.Point6, recipe.Point7, recipe.Point8, recipe.Point9 }, p => Assert.Equal(0.32, p.Min));
        recipe.Point2.Min = 0.45;
        recipe.Point2.Max = 0.9;
        recipe.Point2.Fix = 0.8;
        recipe.Point2.B = 0.1;
        var json = JsonConvert.SerializeObject(process.Config);
        Assert.DoesNotContain("CenterMin", json);
        Assert.DoesNotContain("Field04Min", json);
        Assert.DoesNotContain("Field08Min", json);
        Assert.DoesNotContain("ResultName", json);
        Assert.DoesNotContain("Reference", json);
        var restored = new MTFH048Process();
        restored.SetProcessConfig(json);
        var saved = restored.Config.RecipeConfig;
        Assert.Equal((0.45, 0.9, 0.8, 0.1), (saved.Point2.Min, saved.Point2.Max, saved.Point2.Fix, saved.Point2.B));
        Assert.Equal((0.42, 0d, 1d, 0d), (saved.Point3.Min, saved.Point3.Max, saved.Point3.Fix, saved.Point3.B));
        Assert.Equal(0.4, new MTFV048Process().Config.RecipeConfig.Point2.Min);
    }

    [Fact]
    public async Task Stripe048CorrectsEachModuleBeforeDivisionAndJudgesTheFinalValue()
    {
        using var files = new MtfResults();
        var rows = Stripe048();
        foreach (var row in rows) row["mtfValue"] = 60;
        files.Add(new JObject { ["result"] = rows });
        var ctx = files.CreateContext();
        var process = new MTFH048Process();
        process.Config.InputScale = MtfScale.Percent;
        ctx.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.UtcNow, new OpticalCalibration
        {
            Name = "Engine",
            Points = Enumerable.Range(1, 9).Select(i => new OpticalMtfPoint(i == 2 ? 0.5 : 1, 1)).ToList()
        });
        process.Config.RecipeConfig.Point2 = new(0.7, 0.8, 0.5, 0.1);
        process.Config.RecipeConfig.Point3.Max = 0.59;
        process.Config.RecipeConfig.Point4.Fix = 2;
        Assert.True(await process.Execute(ctx), ctx.Result.Msg);
        var items = ctx.ObjectiveTestResult.DynamicTestResults["MTFH"];
        Assert.Equal(0.8, items[1].Value);
        Assert.True(items[1].TestResult);
        Assert.Equal(0.6, items[2].Value);
        Assert.Equal(1, items[3].Value);
        Assert.Equal(0.6, items[4].Value);
        Assert.Equal("MTFH3", Assert.Single(items, item => !item.TestResult).Name);
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        var csv = new MTFH048Process().GetObjectiveCsvRows(ctx.Result);
        Assert.Equal("MTFH,MTFH2,0.8,,0.7,0.8,pass", csv[1].ToCsvLine());
        Assert.Equal("MTFH,MTFH3,0.6,,0.4,0.59,fail", csv[2].ToCsvLine());
    }

    [Fact]
    public async Task Separate048StripesIgnoreLegacyStepReferencesWhenGroupHasOnlyFlux()
    {
        using var files = new MtfResults();
        var rows = Stripe048();
        rows[0]!["name"] = "outer";
        rows[0]!["mtfValue"] = 0.25;
        files.Add(new JObject { ["result"] = rows });
        var ctx = files.CreateContext();
        ctx.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.UtcNow, new OpticalCalibration { Name = "Flux", FluxLumens = 20 });
        var horizontal = new MTFH048Process();
        var vertical = new MTFV048Process();
        horizontal.SetProcessConfig("""{"Key9":"outer","Reference9":0.5}""");
        vertical.SetProcessConfig("""{"Key9":"outer","Reference2":0.5}""");
        Assert.True(await horizontal.Execute(ctx), ctx.Result.Msg);
        Assert.False(ctx.Result.Result);
        var h = ctx.ObjectiveTestResult.DynamicTestResults["MTFH"];
        Assert.Equal(Enumerable.Range(1, 9).Select(i => $"MTFH{i}"), h.Select(item => item.Name));
        Assert.Equal(0.25, h[8].Value);
        Assert.Equal(0.6, h[1].Value);
        Assert.Equal(new[] { 0.5, 0.4, 0.4, 0.4, 0.4, 0.3, 0.3, 0.3, 0.3 }, h.Select(item => item.LowLimit));
        horizontal.Config.OutputKey = "other";
        var csv = horizontal.GetObjectiveCsvRows(ctx.Result);
        Assert.Equal(9, csv.Count);
        Assert.Equal("MTFH,MTFH9,0.25,,0.3,0,fail", csv[8].ToCsvLine());
        Assert.True(await vertical.Execute(ctx), ctx.Result.Msg);
        var v = ctx.ObjectiveTestResult.DynamicTestResults["MTFV"];
        Assert.Equal(Enumerable.Range(1, 9).Select(i => $"MTFV{i}"), v.Select(item => item.Name));
        Assert.Equal(0.6, v[1].Value);
        Assert.Equal(0.25, v[8].Value);
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Same(h, ctx.ObjectiveTestResult.DynamicTestResults["MTFH"]);
        var summary = Assert.IsType<Mtf048Result>(ctx.ObjectiveTestResult.Mtf048);
        Assert.Equal(new Mtf048Minimum("MTFH9", 0.25), summary.ModuleMin);
        Assert.Null(summary.WaveguideMin);
        Assert.Null(summary.H!.WaveguideMin);
        Assert.All(summary.H.Waveguide, value => Assert.Null(value));
        Assert.Null(summary.V!.WaveguideMin);
        Assert.All(summary.V.Waveguide, value => Assert.Null(value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stripe048UsesOneFrozenCalibrationAndFindsMinimaAfterPointwiseCorrection(bool horizontalFirst)
    {
        using var hFiles = new MtfResults();
        using var vFiles = new MtfResults();
        var hRows = Stripe048();
        var vRows = Stripe048();
        hRows[0]!["mtfValue"] = 0.45; // P9
        vRows[6]!["mtfValue"] = 0.25; // P3
        hFiles.Add(new JObject { ["result"] = hRows });
        vFiles.Add(new JObject { ["result"] = vRows });
        var calibration = new OpticalCalibration
        {
            Name = "Engine 7",
            Points = Enumerable.Range(1, 9).Select(i => new OpticalMtfPoint(
                i == 9 ? 1 : i == 2 ? 0.8 : 0.4, i == 3 ? 0.5 : 0.8, 0.7)).ToList()
        };
        var firstCtx = (horizontalFirst ? hFiles : vFiles).CreateContext();
        var secondCtx = (horizontalFirst ? vFiles : hFiles).CreateContext();
        var objective = ObjectiveTestResult.StartSession(DateTime.UtcNow, calibration);
        firstCtx.ObjectiveTestResult = secondCtx.ObjectiveTestResult = objective;
        calibration.Points.Clear();
        var h = new MTFH048Process();
        h.Config.OutputKey = "LeftH";
        h.Config.RecipeConfig.Point2 = new(0.4, 0.5, 0.5, 0.1);
        var v = new MTFV048Process();
        v.Config.OutputKey = "LeftV";
        MTF048Process first = horizontalFirst ? h : v;
        MTF048Process second = horizontalFirst ? v : h;
        Assert.True(await first.Execute(firstCtx), firstCtx.Result.Msg);
        Assert.Null(objective.Mtf048!.ModuleMin);
        Assert.Null(objective.Mtf048.WaveguideMin);
        var firstRows = first.GetObjectiveCsvRows(firstCtx.Result);
        Assert.DoesNotContain(firstRows, row => row.TestScreen == "MTF048");
        Assert.True(await second.Execute(secondCtx), secondCtx.Result.Msg);
        Assert.True(objective.TotalResult);
        Assert.Equal(9, objective.DynamicTestResults["LeftH"].Count);
        Assert.Equal(0.5, objective.DynamicTestResults["LeftH"][1].Value);
        Assert.Equal(0.5, objective.DynamicTestResults["LeftV"][2].Value);
        var restored = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(objective))!;
        var summary = Assert.IsType<Mtf048Result>(restored.Mtf048);
        Assert.Equal(new Mtf048Minimum("MTFH2", 0.4), summary.H!.ModuleMin);
        Assert.Equal(new Mtf048Minimum("MTFH9", 0.45), summary.H.WaveguideMin);
        Assert.Equal(1.5, summary.H.Waveguide[0]!.Value, 12);
        Assert.Equal(new Mtf048Minimum("MTFV3", 0.25), summary.V!.ModuleMin);
        Assert.Equal(new Mtf048Minimum("MTFV3", 0.5), summary.V.WaveguideMin);
        Assert.Equal(summary.V.ModuleMin, summary.ModuleMin);
        Assert.Equal(summary.H.WaveguideMin, summary.WaveguideMin);

        var steps = firstRows.Concat(second.GetObjectiveCsvRows(secondCtx.Result)).ToArray();
        Assert.Equal(18, steps.Count(r => r.TestItem.EndsWith("_Module", StringComparison.Ordinal)));
        Assert.Equal(18, steps.Count(r => r.TestItem.EndsWith("_Waveguide", StringComparison.Ordinal)));
        Assert.Equal("MTFV3", Assert.Single(steps, r => r.MetricHeader == "MTF048_ModuleMinPoint").TestValue);
        Assert.Equal("MTFH9", Assert.Single(steps, r => r.MetricHeader == "MTF048_WaveguideMinPoint").TestValue);
        var csv = ObjectiveTestResultCsvExporter.CollectRows(restored, false);
        Assert.Equal("0.45", Assert.Single(csv, r => r.MetricHeader == "MTF048_WaveguideMin").TestValue);
        var metrics = ObjectiveTestResultMetricCollector.Collect(restored);
        Assert.Equal("0.25", Assert.Single(metrics, r => r.Header == "MTF048_ModuleMin").Value);

        Assert.False(await h.ExecuteFailure(horizontalFirst ? firstCtx : secondCtx));
        Assert.Null(objective.Mtf048!.H);
        Assert.NotNull(objective.Mtf048.V);
        Assert.Null(objective.Mtf048.ModuleMin);
        Assert.Null(objective.Mtf048.WaveguideMin);
    }

    [Fact]
    public async Task Stripe048OnlyDividesMatchingFieldsWhenRowsAreRemovedOrReplaced()
    {
        using var files = new MtfResults();
        files.Add(new JObject { ["result"] = Stripe048() });
        var calibration = new OpticalCalibration
        {
            Name = "half",
            MtfFields = [new(.4m, MtfPosition.RightUp), new(.8m, MtfPosition.RightDown), new(.3m, MtfPosition.LeftUp)],
            Points = [new(.75, .5), new(.5, .8), new(.1, .2)]
        };
        var ctx = files.CreateContext();
        ctx.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.Now, calibration);
        var h = new MTFH048Process();
        h.Config.RecipeConfig.Point2 = new(.4, .75, .5, .2);
        Assert.True(await h.Execute(ctx), ctx.Result.Msg);
        Assert.True(await new MTFV048Process().Execute(ctx), ctx.Result.Msg);
        var objective = ctx.ObjectiveTestResult;
        var horizontal = objective.DynamicTestResults["MTFH"];
        var vertical = objective.DynamicTestResults["MTFV"];
        Assert.Equal(.6, horizontal[0].Value);
        Assert.Equal(.5, horizontal[1].Value);
        Assert.Equal(.8, horizontal[2].Value, 10);
        Assert.Equal(1.2, horizontal[8].Value, 10);
        Assert.Equal(.6, vertical[1].Value);
        Assert.Equal(1.2, vertical[2].Value, 10);
        Assert.Equal(.75, vertical[8].Value, 10);
        Assert.Null(objective.Mtf048!.H!.Waveguide[1]);
        Assert.Equal(.8, objective.Mtf048.H.Waveguide[2]!.Value, 10);
        Assert.NotNull(objective.Mtf048.ModuleMin);
        Assert.Null(objective.Mtf048.WaveguideMin);
        Assert.Null(objective.Mtf048.V!.WaveguideMin);
    }

    [Fact]
    public async Task Stripe048HistoryOnlyReportsTheFinalPairWithinEachSession()
    {
        using var files = new MtfResults();
        files.Add(new JObject { ["result"] = Stripe048() });
        var ctx = files.CreateContext();
        var optics = new OpticalCalibration { Name = "A", Points = Enumerable.Repeat(new OpticalMtfPoint(0.9, 0.8), 9).ToList() };
        var h = new MTFH048Process();
        var v = new MTFV048Process();
        var history = new List<ProjectARVRReuslt>();
        async Task Measure(MTF048Process process)
        {
            ctx.Result = new ProjectARVRReuslt
            {
                Id = history.Count + 1, Result = true, ObjectiveSessionKey = ctx.ObjectiveTestResult.ObjectiveSessionKey
            };
            ResultProcessResolver.Capture(ctx.Result, process);
            Assert.True(await process.Execute(ctx), ctx.Result.Msg);
            history.Add(ctx.Result);
        }
        ctx.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.Now, optics);
        await Measure(h);
        await Measure(v);
        h.Config.RecipeConfig.Point3.Fix = 0;
        await Measure(h);
        var rows = ProjectARVRResultCsvExporter.CollectRows(history);
        Assert.Equal("MTFH3", Assert.Single(rows, row => row.MetricHeader == "MTF048_ModuleMinPoint").TestValue);
        h.Config.OutputKey = "SecondPanel";
        await Measure(h);
        Assert.DoesNotContain(ProjectARVRResultCsvExporter.CollectRows(history), row => row.TestScreen == "MTF048");

        ctx.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.Now, optics);
        await Measure(v);
        await Measure(h);
        Assert.Single(ProjectARVRResultCsvExporter.CollectRows(history), row => row.MetricHeader == "MTF048_ModuleMinPoint");
    }

    [Fact]
    public async Task Stripe048RetriesReplaceOnlyTheSameKeyAndDoNotPairMultiplePanels()
    {
        using var files = new MtfResults();
        files.Add(new JObject { ["result"] = Stripe048() });
        var ctx = files.CreateContext();
        var h = new MTFH048Process();
        var v = new MTFV048Process();
        Assert.True(await h.Execute(ctx), ctx.Result.Msg);
        h.Config.RecipeConfig.Point3.Fix = 0;
        Assert.True(await h.Execute(ctx), ctx.Result.Msg);
        Assert.True(await v.Execute(ctx), ctx.Result.Msg);
        Assert.Equal(new Mtf048Minimum("MTFH3", 0), ctx.ObjectiveTestResult.Mtf048!.ModuleMin);
        h.Config.OutputKey = "OtherH";
        Assert.True(await h.Execute(ctx), ctx.Result.Msg);
        Assert.Null(ctx.ObjectiveTestResult.Mtf048.ModuleMin);
        Assert.Equal("OtherH", ctx.ObjectiveTestResult.Mtf048.H!.OutputKey);
        Assert.Equal(3, ctx.ObjectiveTestResult.DynamicTestResults.Count);
        Assert.True(await v.Execute(ctx), ctx.Result.Msg);
        Assert.Null(ctx.ObjectiveTestResult.Mtf048.ModuleMin);
    }

    [Fact]
    public async Task Stripe048UsesFirstResultAndOnlyLogsAdditionalSources()
    {
        using var files = new MtfResults();
        files.Add(new JObject { ["result"] = Stripe048() }, resultName: "MTF_H");
        var vertical = Stripe048();
        vertical[0]!["mtfValue"] = 0.55;
        files.Add(new JObject { ["result"] = vertical }, resultName: "MTF_V");
        var process = new MTFV048Process();
        process.SetProcessConfig("""{"ResultName":"MTF_V"}""");
        var selected = files.CreateContext();
        var logger = (Logger)selected.Log.Logger;
        var hierarchy = (Hierarchy)logger.Repository;
        bool configured = hierarchy.Configured;
        var level = logger.Level;
        var appender = new MemoryAppender();
        try
        {
            hierarchy.Configured = true;
            logger.Level = Level.Info;
            logger.AddAppender(appender);
            Assert.True(await process.Execute(selected), selected.Result.Msg);
            Assert.True(selected.Result.Result);
            Assert.Empty(selected.Result.Msg);
            Assert.Equal(0.6, selected.ObjectiveTestResult.DynamicTestResults["MTFV"][8].Value);
            var entry = Assert.Single(appender.GetEvents(), e => e.RenderedMessage.Contains("MTFV 048 批次ID=31"));
            Assert.Equal(Level.Info, entry.Level);
            Assert.Contains("2 条 MTF 2.0 结果", entry.RenderedMessage);
            Assert.Contains("结果ID=1", entry.RenderedMessage);
        }
        finally
        {
            logger.RemoveAppender(appender);
            appender.Close();
            logger.Level = level;
            hierarchy.Configured = configured;
        }
        Assert.False(await process.ExecuteFailure(selected));
        Assert.Empty(selected.ObjectiveTestResult.DynamicTestResults);
    }

    [Fact]
    public async Task Stripe048DoesNotSkipFailedFirstResult()
    {
        using var files = new MtfResults();
        files.Add(new JObject { ["result"] = Stripe048() }, resultCode: 5);
        files.Add(new JObject { ["result"] = Stripe048() });
        var process = new MTFH048Process();
        var ctx = files.CreateContext();
        Assert.False(await process.Execute(ctx));
        AssertRejected(ctx, process, "ResultCode=5");
    }

    [Fact]
    public async Task No048ReferencesPreservesMeasurementsAndRejectsEqualityAtEachField()
    {
        using var files = new MtfResults();
        var rows = Stripe048();
        foreach (var row in rows)
            row["mtfValue"] = row["name"]!.ToString() switch { "P_1" => 50, "P_2" => 40, "P_9" => 30, _ => 60 };
        files.Add(new JObject { ["result"] = rows });
        var ctx = files.CreateContext();
        var process = new MTFV048Process();
        process.Config.InputScale = MtfScale.Percent;
        Assert.True(await process.Execute(ctx), ctx.Result.Msg);
        var items = ctx.ObjectiveTestResult.DynamicTestResults["MTFV"];
        Assert.Equal(new[] { "MTFV1", "MTFV2", "MTFV9" }, items.Where(item => !item.TestResult).Select(item => item.Name));
        Assert.Equal(0.6, items[2].Value);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
    }

    [Theory]
    [InlineData("limits", "上下限")]
    [InlineData("zero", "MTF 基准")]
    [InlineData("empty", "缺少 MTF 2.0 结果")]
    [InlineData("missing", "P_9")]
    [InlineData("duplicate", "重复")]
    [InlineData("key", "重复")]
    [InlineData("failed", "ResultCode")]
    public async Task Invalid048MeasurementClearsOnlyItsOwnDirection(string reason, string message)
    {
        using var files = new MtfResults();
        var rows = Stripe048();
        if (reason == "missing") rows.RemoveAt(0);
        if (reason == "duplicate") rows.Add(rows[0]!.DeepClone());
        if (reason != "empty") files.Add(new JObject { ["result"] = rows }, reason == "failed" ? 5 : 0);
        var ctx = files.CreateContext();
        if (reason == "zero")
            ctx.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.UtcNow, new OpticalCalibration
            {
                Name = "Invalid",
                Points = Enumerable.Repeat(new OpticalMtfPoint(0, 1), 9).ToList()
            });
        ctx.ObjectiveTestResult.DynamicTestResults["MTFH"] = [new ObjectiveTestItem()];
        ctx.ObjectiveTestResult.DynamicTestResults["MTFV"] = [new ObjectiveTestItem()];
        var process = new MTFH048Process();
        if (reason == "limits") process.Config.RecipeConfig.Point2.Max = 0.4;
        if (reason == "key") process.Config.Key2 = "P_1";
        Assert.False(await process.Execute(ctx));
        AssertRejected(ctx, process, message);
        Assert.False(ctx.ObjectiveTestResult.DynamicTestResults.ContainsKey("MTFH"));
        Assert.Single(ctx.ObjectiveTestResult.DynamicTestResults["MTFV"]);
    }

    private static JArray Stripe048() => new(Enumerable.Range(1, 9).Reverse().Select(i =>
        new JObject { ["name"] = $"P_{i}", ["mtfValue"] = 0.6, ["x"] = i * 30, ["y"] = 10, ["w"] = 20, ["h"] = 20 }));

    internal sealed class MtfResults : IDisposable
    {
        private const int BatchId = 31;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-mtf-058-");

        public MtfResults()
        {
            using var database = Open();
            database.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(DetailCommonModel), typeof(MeasureResultImgModel));
        }

        public string Add(JObject payload, int? resultCode = null, string? resultName = null)
        {
            using var database = Open();
            int masterId = database.Insertable(new AlgResultMasterModel
            {
                BatchId = BatchId, ImgFileType = ViewResultAlgType.MTF, version = "2.0",
                TName = resultName, ResultCode = resultCode, CreateDate = new DateTime(2026, 1, 1),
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
