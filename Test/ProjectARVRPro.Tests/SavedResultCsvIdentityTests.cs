using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.OpticCenter;
using System.IO;

namespace ProjectARVRPro.Tests;

[Collection(ProcessManagerPersistenceTestGroup.Name)]
public sealed class SavedResultCsvIdentityTests
{
    [Theory]
    [InlineData(true, "Distortion_W")]
    [InlineData(false, "Optical_Center_R")]
    public void ArchivedDynamicGeometryKeepsItsItemsAndScreenAfterTheTemplatesAreMerged(bool distortion, string screen)
    {
        IProcess old = distortion
            ? new DistortionDynamicProcess { Config = new() { Name = screen } }
            : new OpticCenterDynamicProcess { Config = new() { Name = screen } };
        var step = new ProjectARVRReuslt { Model = "Archived", ViewResultJson = """{"Items":[{"Name":"Saved","Value":2,"TestValue":"2.00"}]}""" };
        ResultProcessResolver.Capture(step, old);
        IProcess[] templates = [new DistortionProcess(), new OpticCenterProcess()];
        var process = ResultProcessResolver.Resolve(step, templates, []);
        Assert.IsType(old.GetType(), process);
        var reader = new ProjectARVRResultCsvExporter.FlowCsvReader(templates);
        var row = Assert.Single(reader.CollectRows([step]));
        Assert.Equal(screen, row.TestScreen);
        Assert.Equal("Saved", row.TestItem);
        Assert.Equal("2.00", row.MetricValue);
        Assert.Equal(old.GetType().FullName, step.ProcessTypeFullName);
    }

    [Theory]
    [InlineData("""{"Key":" Near "}""", "Near")]
    [InlineData("""{"Name":" Far "}""", "Far")]
    [InlineData("""{"Key":" "}""", "Chessboard")]
    public void ArchivedDynamicChessboardUsesItsWrappedItemsAndOriginalScreen(string config, string screen)
    {
        var step = new ProjectARVRReuslt
        {
            Model = "Board",
            ProcessTypeFullName = typeof(ChessboardDynamicProcess).FullName,
            ProcessConfigJson = config,
            ViewResultJson = """
                {"ChessboardViewTestResult":{"ChessboardContrast":{"Name":"Detail","Value":9}},
                 "Items":[{"Name":"SavedContrast","Value":42,"TestValue":"42.00","Unit":"%"}]}
                """
        };
        IProcess[] templates = [new ChessboardProcess()];
        var mapping = new ProcessMeta { FlowTemplate = "Board", Process = new ChessboardProcess { Config = new() { Key = "Today" } } };
        Assert.IsType<ChessboardDynamicProcess>(ResultProcessResolver.ResolveForRender(step, templates, [mapping]));
        var reader = new ProjectARVRResultCsvExporter.FlowCsvReader(templates);
        var row = Assert.Single(reader.CollectRows([step]));
        Assert.Equal((screen, "SavedContrast", "42.00", "%"), (row.TestScreen, row.TestItem, row.MetricValue, row.Unit));
        Assert.Equal(typeof(ChessboardDynamicProcess).FullName, step.ProcessTypeFullName);
        Assert.Equal(config, step.ProcessConfigJson);
    }

    [Fact]
    public void UnavailableSavedProcessorDoesNotExportThroughTheCurrentMapping()
    {
        var template = new OpticCenterProcess();
        var current = new OpticCenterProcess { Config = new() { Key = "Today" } };
        ProjectARVRReuslt step = CreateStep("OptionalVendor.SavedOpticProcessor");
        var mapping = new ProcessMeta { FlowTemplate = step.Model, Process = current };
        // The compatible viewer can read this payload with the current mapping. Its CSV key would be wrong.
        IProcess? compatibility = ResultProcessResolver.Resolve(step, [template], [mapping]);
        Assert.Same(current, compatibility);
        Assert.Equal("Today", Assert.Single(compatibility!.GetObjectiveCsvRows(step)).TestScreen);

        var reader = new ProjectARVRResultCsvExporter.FlowCsvReader([template]);

        Assert.Empty(reader.CollectRows([step]));
        Assert.Empty(reader.CollectMetrics([step], out _));
        Assert.Equal("SN-ARCHIVE", step.SN);
        Assert.Equal("OptionalVendor.SavedOpticProcessor", step.ProcessTypeFullName);
    }

    [Fact]
    public void SavedCsvKeepsTheOutputKeyForAnUnambiguousLegacyTypeName()
    {
        var template = new OpticCenterProcess { Config = new() { Key = "Today" } };
        ProjectARVRReuslt step = CreateStep($"Legacy.Namespace.{nameof(OpticCenterProcess)}");

        var reader = new ProjectARVRResultCsvExporter.FlowCsvReader([template]);
        ObjectiveTestCsvRow row = Assert.Single(reader.CollectRows([step]));

        Assert.Equal("Archive", row.TestScreen);
        Assert.Equal("17", row.MetricValue);
    }

    [Theory]
    [InlineData("{invalid")]
    [InlineData("null")]
    [InlineData("/* legacy comment */ null")]
    [InlineData("""{"Key":{"Unexpected":"Text"}}""")]
    public void UnrestorableSavedConfigurationNeverExportsUnderTheDefaultKey(string config)
    {
        var template = new OpticCenterProcess();
        ProjectARVRReuslt step = CreateStep(typeof(OpticCenterProcess).FullName!);
        step.ProcessConfigJson = config;
        string? originalPayload = step.ViewResultJson;

        var viewer = Assert.IsType<OpticCenterProcess>(ResultProcessResolver.Resolve(step, [template], []));
        Assert.Equal(OpticCenterProcessConfig.DefaultKey, Assert.Single(viewer.GetObjectiveCsvRows(step)).TestScreen);

        var reader = new ProjectARVRResultCsvExporter.FlowCsvReader([template]);
        Assert.Empty(reader.CollectRows([step]));
        Assert.Empty(reader.CollectMetrics([step], out _));
        Assert.Equal(config, step.ProcessConfigJson);
        Assert.Equal(originalPayload, step.ViewResultJson);
    }

    [Fact]
    public void BatchCsvKeepsTheSavedRecordWhenItsStepMetricsAreUnavailable()
    {
        var template = new OpticCenterProcess();
        var reader = new ProjectARVRResultCsvExporter.FlowCsvReader([template]);
        ProjectARVRReuslt step = CreateStep("OptionalVendor.SavedOpticProcessor");
        var record = new ObjectiveTestResultRecord
        {
            Id = 1,
            SN = step.SN,
            CreateTime = new DateTime(2026, 11, 1, 10, 0, 0),
            UpdateTime = new DateTime(2026, 11, 1, 10, 0, 5),
        };
        string path = Path.GetTempFileName();
        try
        {
            ObjectiveTestResultBatchCsvExporter.WriteCsv([record], _ => new([step], reader, null), path);

            Assert.Equal(["SN,开始时间,结束时间", "SN-ARCHIVE,2026-11-01 10:00:00.000,2026-11-01 10:00:05.000"], File.ReadAllLines(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static ProjectARVRReuslt CreateStep(string type) => new()
    {
        Id = 1,
        SN = "SN-ARCHIVE",
        Model = "SharedFlow",
        ProcessTypeFullName = type,
        ProcessConfigJson = """{"Key":"Archive"}""",
        ViewResultJson = JsonConvert.SerializeObject(new OpticCenterTestResult
        {
            OptCenterRotation = new ObjectiveTestItem { Name = "Rotation", Value = 17, TestValue = "17", Unit = "degree" },
        }),
    };
}
