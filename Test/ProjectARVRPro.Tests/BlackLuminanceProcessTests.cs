using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.Testing;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Black;
using ProjectARVRPro.Process.BlackLuminance;
using ProjectARVRPro.Process.W255;
using System.Globalization;
using System.IO;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Tests;

public sealed class BlackLuminanceProcessTests
{
    private const string ResultKey = "BlackLuminance";

    [Theory]
    [InlineData(null)]
    [InlineData("MaximumLuminance")]
    [InlineData("MinimumLuminance")]
    [InlineData("Ldark")]
    public async Task BlackLuminanceUsesMeasuredZeroAndJudgesEachRecipeWithoutFofo(string? failingItem)
    {
        using var batch = new BlackLuminanceBatch();
        var process = new BlackLuminanceProcess();
        var context = batch.CreateContext(
            (ViewResultAlgType.POI_XYZ, 0, [Point("P1", """{"Y":0,"y":0.35}""")]),
            (ViewResultAlgType.POI_Y, null,
            [
                Point("P2", """{"Y":"0.125"}"""),
                Point("P3", """{"Y":0.0625}"""),
                Point("P4", """{"Y":0.125}"""),
                Point("P5", """{"Y":0.0625}"""),
                Point("P6", """{"Y":0.0625}"""),
                Point("P7", """{"Y":0.0625}"""),
                Point("P8", """{"Y":0.03125}"""),
                Point("P9", """{"Y":0.03125}""")
            ]));
        var recipe = process.Config.RecipeConfig;
        recipe.MaximumLuminance.Fix = 2;
        recipe.MaximumLuminance.B = 0.125;
        recipe.MaximumLuminance.Max = failingItem == "MaximumLuminance" ? 0.25 : 0.375;
        recipe.MinimumLuminance.Fix = 0.5;
        recipe.MinimumLuminance.B = 0.03125;
        recipe.MinimumLuminance.Min = failingItem == "MinimumLuminance" ? 0.0625 : 0.03125;
        recipe.Ldark.Fix = 2;
        recipe.Ldark.B = 0.03125;
        recipe.Ldark.Max = failingItem == "Ldark" ? 0.125 : 0.15625;

        Assert.True(await process.Execute(context), context.Result.Msg);
        Assert.Equal(failingItem == null, context.Result.Result);
        Assert.Equal(failingItem == null, context.ObjectiveTestResult.TotalResult);
        Assert.Null(context.ObjectiveTestResult.BlackTestResult);
        Assert.Null(context.ObjectiveTestResult.W255TestResult);
        var items = context.ObjectiveTestResult.DynamicTestResults[ResultKey];
        Assert.Equal(3, items.Count);
        ResultProcessResolver.Capture(context.Result, process);
        var rows = new ProjectARVRResultCsvExporter.FlowCsvReader([new BlackLuminanceProcess()]).CollectRows([context.Result]);
        var expected = new[]
        {
            (Name: "MaximumLuminance", Value: 0.375, Low: 0d, High: recipe.MaximumLuminance.Max),
            (Name: "MinimumLuminance", Value: 0.03125, Low: recipe.MinimumLuminance.Min, High: 0d),
            (Name: "Ldark", Value: 0.15625, Low: 0d, High: recipe.Ldark.Max),
        };

        string[] szRows = ExportSzRows(context.ObjectiveTestResult);
        StaTest.Run(() =>
        {
            var paragraph = new Paragraph();
            process.GenText(context, paragraph, Brushes.Black, 12);
            string details = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
            foreach (var (name, value, low, high) in expected)
            {
                bool passed = name != failingItem;
                var item = Assert.Single(items, item => item.Name == name);
                Assert.Equal(value, item.Value);
                Assert.Equal(passed, item.TestResult);

                var row = Assert.Single(rows, row => row.TestItem == name);
                Assert.Equal(ResultKey, row.TestScreen);
                Assert.Equal(value.ToString("R", CultureInfo.InvariantCulture), row.TestValue);
                Assert.Equal("nit", row.Unit);
                Assert.Equal(low.ToString("R", CultureInfo.InvariantCulture), row.LowerLimit);
                Assert.Equal(high.ToString("R", CultureInfo.InvariantCulture), row.UpperLimit);
                Assert.Equal(passed ? "pass" : "fail", row.TestResult);
                Assert.Contains(row.ToCsvLine(), szRows);
                Assert.Contains($"{name}:{item.TestValue} nit LowLimit:{low} UpLimit:{high},Result:{(passed ? "PASS" : "FAIL")}", details);
            }
        });
    }

    [Fact]
    public void LegacyBlackLuminanceSnapshotReplaysOnlyTheRecordedExtrema()
    {
        var process = new BlackLuminanceProcess();
        var result = new ProjectARVRReuslt
        {
            ViewResultJson = """
                {
                    "MaximumLuminance": {"Name":"MaximumLuminance","TestValue":"0.1250","Value":0.125,"Unit":"nit"},
                    "MinimumLuminance": {"Name":"MinimumLuminance","TestValue":"0.0000","Value":0,"Unit":"nit"}
                }
                """
        };
        ResultProcessResolver.Capture(result, process);
        var rows = new ProjectARVRResultCsvExporter.FlowCsvReader([process]).CollectRows([result]);

        Assert.Collection(rows,
            maximum => Assert.Equal("BlackLuminance,MaximumLuminance,0.125,nit,0,0,pass", maximum.ToCsvLine()),
            minimum => Assert.Equal("BlackLuminance,MinimumLuminance,0,nit,0,0,pass", minimum.ToCsvLine()));
    }

    [Theory]
    [InlineData(-1, """{"Y":0.25}""")]
    [InlineData(0, """{"y":0.34}""")]
    [InlineData(null, """{"Y":"NaN"}""")]
    public async Task FailedOrUnmeasuredPoiClearsOnlyItsOwnOutput(int? status, string payload)
    {
        using var batch = new BlackLuminanceBatch();
        var process = new BlackLuminanceProcess();
        var context = batch.CreateContext(
            (ViewResultAlgType.POI_XYZ, 0, [Point("valid", """{"Y":0.125}""")]),
            (ViewResultAlgType.POI_XYZ, status, [Point("invalid", payload)]));
        var black = new BlackTestResult { FOFOContrast = new ObjectiveTestItem { Value = 204800 } };
        var white = new W255TestResult();
        context.ObjectiveTestResult.BlackTestResult = black;
        context.ObjectiveTestResult.W255TestResult = white;
        context.Result.ViewResultJson = "old black luminance snapshot";
        var results = context.ObjectiveTestResult.DynamicTestResults;
        results[ResultKey] = [new() { Name = "Stale" }];
        results["Unrelated"] = [new() { Name = "Keep" }];

        Assert.False(await process.Execute(context));

        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        Assert.False(string.IsNullOrWhiteSpace(context.Result.Msg));
        Assert.Empty(context.Result.ViewResultJson!);
        Assert.Empty(process.GetObjectiveCsvRows(context.Result));
        Assert.Same(black, context.ObjectiveTestResult.BlackTestResult);
        Assert.Same(white, context.ObjectiveTestResult.W255TestResult);
        Assert.Equal("Unrelated", Assert.Single(results).Key);
    }

    [Fact]
    public void BlackLuminanceIsASeparateRecipeProcess()
    {
        var luminance = new BlackLuminanceProcess();
        var options = ProcessTypeCatalog.CreateOptions([luminance, new BlackProcess()]);
        var luminanceOption = Assert.Single(options, option => option.Process == luminance);
        Assert.Equal(ProcessTypeCatalog.LuminanceSubcategory, luminanceOption.Subcategory);
        Assert.NotEqual(Assert.Single(options, option => option.Process is BlackProcess).DisplayName, luminanceOption.DisplayName);
        var recipe = luminance.Config.RecipeConfig;
        Assert.All(new[] { recipe.MaximumLuminance, recipe.MinimumLuminance, recipe.Ldark }, limit =>
            Assert.Equal((0d, 0d, 1d, 0d), (limit.Min, limit.Max, limit.Fix, limit.B)));
    }

    private static string[] ExportSzRows(ObjectiveTestResult result)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-black-luminance-");
        try
        {
            string path = CustomTestResultExportService.Export(new ObjectiveTestResultExportContext
            {
                Result = result, SerialNumber = "SZ-Ldark", BaseFileName = "SZ-Ldark", OutputDirectory = directory.FullName,
            }, CustomTestResultOutputProfile.SZ_CSV);
            return File.ReadAllLines(path);
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    private sealed class BlackLuminanceBatch : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-black-luminance-batch-");

        internal IProcessExecutionContext CreateContext(
            params (ViewResultAlgType Type, int? Status, PoiPointResultModel[] Points)[] records)
        {
            var masters = new List<AlgResultMasterModel>();
            var points = new List<PoiPointResultModel>();
            foreach (var record in records)
            {
                int id = masters.Count + 1;
                masters.Add(new AlgResultMasterModel { Id = id, ImgFileType = record.Type, ResultCode = record.Status });
                foreach (PoiPointResultModel point in record.Points)
                {
                    point.Pid = id;
                    points.Add(point);
                }
            }

            return new IProcessExecutionContext(ScopedProcessBatch.Create(directory, 1, masters, points: points))
            {
                Batch = new MeasureBatchModel { Id = 1 },
                Result = new ProjectARVRReuslt { Result = true },
                ObjectiveTestResult = new ObjectiveTestResult(),
            };
        }

        public void Dispose() => ScopedProcessBatch.Delete(directory);
    }

    private static PoiPointResultModel Point(string name, string payload) => new() { PoiName = name, Value = payload };
}
