using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Exports.Lux;
using ProjectARVRPro.Exports.Sz;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.Uniformity;
using System.IO;
using MtfResults = ProjectARVRPro.Tests.FixedMtfProcessTests.MtfResults;

namespace ProjectARVRPro.Tests;

public sealed class CustomMTFProcessTests
{
    [Fact]
    public async Task LionLayoutMatchesAllElevenSourcePointsByNameAndExportsBothAxesOnce()
    {
        string[] points = [
            "Center_0F", "Left_0.4F", "Up_0.4F", "Right_0.4F", "Down_0.4F",
            "Left_0.65F", "Right_0.65F", "LeftUp_0.8F", "RightUp_0.8F", "RightDown_0.8F", "LeftDown_0.8F"];
        using var files = new MtfResults();
        files.Add(JObject.FromObject(new
        {
            resultChild = points.Select((name, i) => new { name, horizontalAverage = 0.70 + i * 0.01, verticalAverage = 0.85 + i * 0.01 }).Reverse()
        }));
        var context = files.CreateContext();
        var process = new CustomMTFProcess();

        Assert.True(await process.Execute(context), context.Result.Msg);
        Assert.True(context.Result.Result);
        Assert.True(context.ObjectiveTestResult.TotalResult);
        var items = context.ObjectiveTestResult.CustomMTFTestResults!["MTF_Lion"];
        Assert.Equal(22, items.Count);
        for (int i = 0; i < points.Length; i++)
        {
            string suffix = points[i].Replace('.', '_');
            Assert.Equal(0.70 + i * 0.01, items[$"MTF_H_{suffix}"].Value, 12);
            Assert.Equal(0.85 + i * 0.01, items[$"MTF_V_{suffix}"].Value, 12);
        }

        var history = process.GetObjectiveCsvRows(context.Result);
        Assert.Equal(items.Keys.Order(), history.Select(row => row.TestItem).Order());
        Assert.All(history, row => Assert.Equal("MTF_Lion", row.TestScreen));
        var standard = ObjectiveTestResultCsvExporter.CollectRows(context.ObjectiveTestResult, useUniformityDisplayUnits: false);
        var sz = SzCsvProjector.CollectRows(context.ObjectiveTestResult, null, UniformityDisplayFormat.Decimal);
        Assert.Equal(history.Select(row => row.ToCsvLine()).Order(), standard.Select(row => row.ToCsvLine()).Order());
        Assert.Equal(history.Select(row => row.ToCsvLine()).Order(), sz.Select(row => row.ToCsvLine()).Order());
    }

    [Theory]
    [InlineData("H")]
    [InlineData("V")]
    public async Task EditedSingleAxisUsesFlatValuesAndRetainsTheConfiguredFieldAndLimits(string axis)
    {
        var process = new CustomMTFProcess();
        process.Config.OutputKey = "Side";
        process.Config.Direction = axis;
        process.Config.Fields = [new() { Radius = 0.65m, Left = true, Right = true, Min = 0.60, Max = 0.90 }];
        process.Config.Fields[0].Radius = 0.55m;
        process.Config.Fields[0].Mappings["Right"] = new() { SourceName = "P_9", K = 2, B = 0.25 };
        process.SetProcessConfig(JsonConvert.SerializeObject(process.Config));
        using var files = new MtfResults();
        files.Add(JObject.Parse($$"""
            {"result":[{"name":"Left_0.65F_{{axis}}","mtfValue":0.80},{"name":"Left_0.55F_{{axis}}","mtfValue":0.54},{"name":"P_9","mtfValue":0.25}],
             "resultChild":[{"name":"Left_0.55F","horizontalAverage":0.75,"verticalAverage":0.77}]}
            """));
        var context = files.CreateContext();

        Assert.True(await process.Execute(context), context.Result.Msg);
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        string left = $"MTF_{axis}_Left_0_55F", right = $"MTF_{axis}_Right_0_55F";
        var items = context.ObjectiveTestResult.CustomMTFTestResults!["Side"];
        Assert.Equal(new[] { left, right }, items.Keys.Order());
        Assert.Equal(items.Keys.Order(), process.Config.GetMetricKeys().Order());
        Assert.Equal(0.54, items[left].Value);
        Assert.Equal(0.60, items[left].LowLimit);
        Assert.Equal(0.90, items[left].UpLimit);
        Assert.False(items[left].MeasurementUnavailable);
        Assert.Equal(0.75, items[right].Value);
        Assert.True(items[right].TestResult);
        var row = Assert.Single(process.GetObjectiveCsvRows(context.Result), item => item.TestItem == left);
        Assert.Equal("fail", row.TestResult);
        Assert.NotEmpty(row.TestValue);
    }

    [Fact]
    public void ConflictingScreensAndAmbiguousLayoutsAreRejected()
    {
        var a = new CustomMTFProcess();
        var b = new CustomMTFProcess { Config = new() { OutputKey = "mtf_lion" } };
        var group = new ProcessGroup();
        group.ProcessMetas.Add(new ProcessMeta { Name = "Left", Process = a });
        group.ProcessMetas.Add(new ProcessMeta { Name = "Right", Process = b });
        Assert.NotNull(group.GetCustomMtfError());
        Assert.Throws<InvalidOperationException>(() => ProcessResultCodeExporter.GenerateCustomMtf([a.Config, b.Config]));
        group.ProcessMetas[1].IsEnabled = false;
        Assert.Null(group.GetCustomMtfError());
        group.ProcessMetas[1].IsEnabled = true;
        b.Config.OutputKey = "Second";
        b.Config.Direction = "H";
        Assert.Throws<InvalidOperationException>(() => ProcessResultCodeExporter.GenerateCustomMtf([a.Config, b.Config]));
        b.Config.ResultClassName = "SecondTestResult";
        b.Config.Fields[2].Radius = .40m;
        Assert.NotNull(group.GetCustomMtfError());
        b.Config.Fields[2].Radius = .65m;
        b.Config.Fields[2].Mappings["Left"] = new() { SourceName = "center_0F_H" };
        Assert.NotNull(group.GetCustomMtfError());
    }

    [Fact]
    public async Task DistinctScreensUseTheirOwnMastersWithoutMixingValuesAcrossReports()
    {
        using var files = new MtfResults();
        foreach (var (name, value) in new[] { ("S", .73), ("T", .82) })
            files.Add(JObject.FromObject(new { result = new[] { new { name = "Center_0F_V", mtfValue = value } } }), resultName: name);
        var process = new CustomMTFProcess { Config = new() { Direction = "V", Fields = [new() { Center = true }] } };
        var context = files.CreateContext();
        Assert.False(await process.Execute(context));
        context = files.CreateContext();
        var total = context.ObjectiveTestResult;
        Assert.Empty(Assert.IsType<JObject>(JObject.FromObject(total)["CustomMTFTestResults"]));
        var luxRows = LuxCsvProjector.CollectRows(total, default).Select(row => row.ToCsvLine()).ToArray();
        foreach (string screen in new[] { "S", "T" })
        {
            process.Config.OutputKey = "MTF048" + screen;
            process.Config.ResultName = screen;
            Assert.True(await process.Execute(context), context.Result.Msg);
        }
        var resolver = new ObjectiveTestResultValueResolver(total);
        Assert.Equal(.73, resolver.Find("mtf048s", "MTF_V_Center_0F")!.Value);
        Assert.Equal(.82, resolver.Find("MTF048T", "mtf_v_center_0f")!.Value);
        Assert.Equal(2, ObjectiveTestResultMetricCollector.Collect(total).Count(m => m.Header.EndsWith("_MTF_V_Center_0F", StringComparison.Ordinal)));
        Assert.Equal(luxRows, LuxCsvProjector.CollectRows(total, default).Select(row => row.ToCsvLine()));
        Assert.False(await process.ExecuteFailure(context));
        Assert.True(resolver.Find("MTF048T", "MTF_V_Center_0F")!.MeasurementUnavailable);
        Assert.Equal(.73, resolver.Find("MTF048S", "MTF_V_Center_0F")!.Value);
    }

    [Fact]
    public async Task MissingAxisCannotReuseLastValueAndDoesNotEraseMeasuredAxis()
    {
        using var files = new MtfResults();
        string path = files.Add(JObject.Parse("""
            {"resultChild":[{"name":"Center_0F","horizontalAverage":0.78,"verticalAverage":0.83}]}
            """));
        var process = new CustomMTFProcess();
        process.Config.Fields = [new() { Center = true, Radius = 0, Min = 0.50, Max = 1 }];
        var context = files.CreateContext();
        Assert.True(await process.Execute(context), context.Result.Msg);
        Assert.True(context.Result.Result);

        File.WriteAllText(path, """{"resultChild":[{"name":"Center_0F","horizontalAverage":0.72}]}""");
        Assert.False(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        var items = context.ObjectiveTestResult.CustomMTFTestResults!["MTF_Lion"];
        Assert.Equal(0.72, items["MTF_H_Center_0F"].Value);
        Assert.True(items["MTF_V_Center_0F"].MeasurementUnavailable);
        var row = Assert.Single(process.GetObjectiveCsvRows(context.Result), row => row.TestResult == "fail");
        Assert.Equal("MTF_V_Center_0F", row.TestItem);
        Assert.Empty(row.TestValue);
        Assert.Empty(row.MetricValue);
    }
}
