using Newtonsoft.Json;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.OpticCenter;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ProjectARVRPro.Tests;

[Collection(ProcessManagerPersistenceTestGroup.Name)]
public sealed class SavedResultCsvIdentityTests
{
    [Fact]
    public void UnavailableSavedProcessorDoesNotExportThroughTheCurrentMapping()
    {
        var template = new OpticCenterProcess();
        var current = new OpticCenterProcess { Config = new() { Key = "Today" } };
        ProjectARVRReuslt step = CreateStep("OptionalVendor.SavedOpticProcessor");
        var mapping = new ProcessMeta { FlowTemplate = step.Model, Process = current };
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var manager = (ProcessManager)RuntimeHelpers.GetUninitializedObject(typeof(ProcessManager));
        typeof(ProcessManager).GetField("<ProcessGroups>k__BackingField", fields)!
            .SetValue(manager, new ObservableCollection<ProcessGroup>());
        typeof(ProcessManager).GetField("<ResultParserMetas>k__BackingField", fields)!
            .SetValue(manager, new ObservableCollection<ProcessMeta> { mapping });
        FieldInfo singleton = typeof(ProcessManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        object? previous = singleton.GetValue(null);

        try
        {
            singleton.SetValue(null, manager);
            // The compatible viewer can read this payload with the current mapping. Its CSV key would be wrong.
            IProcess? compatibility = ResultProcessResolver.Resolve(step, [template], manager.GetResultProcessMappings());
            Assert.Same(current, compatibility);
            Assert.Equal("Today", Assert.Single(compatibility!.GetObjectiveCsvRows(step)).TestScreen);

            var reader = new ProjectARVRResultCsvExporter.FlowCsvReader([template]);

            Assert.Empty(reader.CollectRows([step]));
            Assert.Empty(reader.CollectMetrics([step], out _));
            Assert.Equal("SN-ARCHIVE", step.SN);
            Assert.Equal("OptionalVendor.SavedOpticProcessor", step.ProcessTypeFullName);
        }
        finally
        {
            singleton.SetValue(null, previous);
        }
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
