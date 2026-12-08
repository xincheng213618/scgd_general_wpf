using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Process;
using SqlSugar;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class StrayLightProcessTests
{
    [Theory]
    [InlineData(null, "StrayLight")]
    [InlineData("  Fixture  ", "Fixture")]
    public async Task SelectedPoiGroupsRemainSeparateInTheLiveResultAndSavedCsv(string? configuredName, string prefix)
    {
        using var batch = new PoiBatch();
        batch.Add("Main", ViewResultAlgType.POI_XYZ, ("Center", 125), ("Top", 118), ("CenterExtra", 999));
        batch.Add("Main Extra", ViewResultAlgType.POI_XYZ, ("Center", 777));
        batch.Add("Ambient", ViewResultAlgType.POI_XYZ, ("OutsideLeft", 0.15), ("OutsideRight", 0.18));
        batch.Add("Other", ViewResultAlgType.POI_XYZ, ("OutsideLeft", 9), ("Ghost_A", 4.25));
        batch.Add("Second signal", ViewResultAlgType.POI_XYZ, ("Ghost_B", 5.5), ("Ghost_C", 6.5), ("Ghost_C_extra", 44));
        batch.Add("Second signal", ViewResultAlgType.POI_Y, ("Ghost_C", 333));

        var process = new StrayLightProcess();
        if (configuredName != null)
            process.Config.Name = configuredName;
        process.Config.MainImageTemplateName = "MAIN";
        process.Config.MainImagePoiNames = "center, top";
        process.Config.BackgroundLightTemplateName = "ambient";
        process.Config.StrayLightPoiNames = "Ghost_A，gHoSt_B\r\n Ghost_C";
        process.Config.RecipeConfig.UpperLimitPercent = 10;
        var context = batch.CreateContext();

        Assert.True(await process.Execute(context), context.Result.Msg);
        Assert.True(context.Result.Result);
        Assert.True(context.ObjectiveTestResult.TotalResult);
        var groups = context.ObjectiveTestResult.DynamicPoixyuvDatas;
        Assert.Equal(3, groups.Count);
        Assert.Equal(new[] { ("Center", 125d), ("Top", 118d) }, Points("MainImage"));
        Assert.Equal(new[] { ("OutsideLeft", 0.15), ("OutsideRight", 0.18) }, Points("BackgroundLight"));
        Assert.Equal(new[] { ("Ghost_A", 4.25), ("Ghost_B", 5.5), ("Ghost_C", 6.5) }, Points("Signal"));
        double expectedRatio = ((4.25 + 5.5 + 6.5) / 3 - (0.15 + 0.18) / 2) / ((125d + 118) / 2) * 100;
        var ratio = Assert.Single(context.ObjectiveTestResult.StrayLightTestResults!);
        Assert.Equal(prefix, ratio.Key);
        Assert.Equal("Lstray light", ratio.Value.Name);
        Assert.Equal("%", ratio.Value.Unit);
        Assert.Equal(expectedRatio, ratio.Value.Value, 12);

        var liveCsv = ObjectiveTestResultCsvExporter.CollectRows(context.ObjectiveTestResult, useUniformityDisplayUnits: false);
        using var savedJson = new StringReader(context.Result.ViewResultJson!);
        var restoredProcess = new StrayLightProcess();
        restoredProcess.Config.Name = "Renamed";
        restoredProcess.Config.MainImageTemplateName = "Different template";
        var restoredResult = new ProjectARVRReuslt { CsvJsonReader = savedJson };
        var historyCsv = restoredProcess.GetObjectiveCsvRows(restoredResult);
        Assert.Equal(36, liveCsv.Count);
        Assert.Equal(InCsvOrder(liveCsv), InCsvOrder(historyCsv));
        var ratioRow = Assert.Single(historyCsv, row => row.TestScreen == prefix && row.TestItem == "Lstray light");
        Assert.Equal(expectedRatio, double.Parse(ratioRow.MetricValue, CultureInfo.InvariantCulture), 12);
        Assert.Equal("%", ratioRow.Unit);
        Assert.Equal("10", ratioRow.UpperLimit);
        Assert.Equal("pass", ratioRow.TestResult);
        Assert.Equal("125", Luminance("MainImage", "Center").TestValue);
        Assert.Equal("0.15", Luminance("BackgroundLight", "OutsideLeft").TestValue);
        Assert.Equal("4.25", Luminance("Signal", "Ghost_A").TestValue);

        string legacyGroups = JObject.Parse(context.Result.ViewResultJson!).GetValue("Groups", StringComparison.OrdinalIgnoreCase)!.ToString(Formatting.None);
        var legacyRows = restoredProcess.GetObjectiveCsvRows(new ProjectARVRReuslt { ViewResultJson = legacyGroups });
        Assert.Equal(InCsvOrder(historyCsv.Where(row => row != ratioRow)), InCsvOrder(legacyRows));

        (string Name, double Y)[] Points(string suffix) => groups[$"{prefix}_{suffix}"]
            .Select(point => (point.Name, point.Y)).OrderBy(point => point.Name, StringComparer.Ordinal).ToArray();

        ObjectiveTestCsvRow Luminance(string suffix, string pointName) => Assert.Single(historyCsv,
            row => row.TestScreen == $"{prefix}_{suffix}" && row.TestItem == $"{pointName}(Lv)");
    }

    [Theory]
    [InlineData("F0", "Y:@Y:F0")]
    [InlineData("F8", "Y:@Y:F8")]
    public async Task SameTemplateProducesThreeGroupsAndExportsZeroBackground(string numberFormat, string displayTemplate)
    {
        using var batch = new PoiBatch();
        batch.Add("Chart", ViewResultAlgType.POI_XYZ, ("Center", 125), ("Outside", 0), ("Reflection", 4.25), ("Unused", 9));

        var process = CreateSameTemplateProcess();
        process.Config.ShowConfig = numberFormat;
        process.Config.DisplayTemplate = displayTemplate;
        process.Config.RecipeConfig.UpperLimitPercent = 10;
        var context = batch.CreateContext();

        Assert.True(await process.Execute(context), context.Result.Msg);
        var groups = context.ObjectiveTestResult.DynamicPoixyuvDatas;
        Assert.Equal(3, groups.Count);
        Assert.Equal("Center", Assert.Single(groups["StrayLight_MainImage"]).Name);
        var background = Assert.Single(groups["StrayLight_BackgroundLight"]);
        Assert.Equal("Outside", background.Name);
        Assert.Equal(0d, background.Y);
        Assert.Equal("Reflection", Assert.Single(groups["StrayLight_Signal"]).Name);

        var rows = ObjectiveTestResultCsvExporter.CollectRows(context.ObjectiveTestResult, useUniformityDisplayUnits: false);
        var backgroundLuminance = Assert.Single(rows, row => row.TestScreen == "StrayLight_BackgroundLight" && row.TestItem == "Outside(Lv)");
        Assert.Equal("0", backgroundLuminance.TestValue);

        string[] szRows = ExportSzRows(batch, context);
        Assert.Single(szRows, line => line.StartsWith("StrayLight_MainImage,Center(Lv),125,cd/m2,", StringComparison.Ordinal));
        Assert.Single(szRows, line => line.StartsWith("StrayLight_BackgroundLight,Outside(Lv),0,cd/m2,", StringComparison.Ordinal));
        Assert.Single(szRows, line => line.StartsWith("StrayLight_Signal,Reflection(Lv),4.25,cd/m2,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClearingBackgroundUsesZeroBaselineAndReplacesItsPreviousOutput()
    {
        using var batch = new PoiBatch();
        batch.Add("Chart", ViewResultAlgType.POI_XYZ, ("Center", 100), ("Outside", 1), ("Reflection", 4));
        var process = CreateSameTemplateProcess();
        process.Config.RecipeConfig.UpperLimitPercent = 4;
        var context = batch.CreateContext();
        var groups = context.ObjectiveTestResult.DynamicPoixyuvDatas;

        Assert.True(await process.Execute(context), context.Result.Msg);
        Assert.Equal(3d, context.ObjectiveTestResult.StrayLightTestResults!["StrayLight"].Value, 12);
        Assert.True(groups.ContainsKey("StrayLight_BackgroundLight"));

        process.Config.BackgroundLightTemplateName = " ";
        process.Config.BackgroundLightPoiNames = string.Empty;
        Assert.True(await process.Execute(context), context.Result.Msg);

        Assert.True(context.Result.Result);
        Assert.True(context.ObjectiveTestResult.TotalResult);
        Assert.Equal(4d, context.ObjectiveTestResult.StrayLightTestResults!["StrayLight"].Value, 12);
        Assert.Equal(2, groups.Count);
        Assert.Equal("Center", Assert.Single(groups["StrayLight_MainImage"]).Name);
        Assert.Equal("Reflection", Assert.Single(groups["StrayLight_Signal"]).Name);

        var rows = process.GetObjectiveCsvRows(context.Result);
        Assert.DoesNotContain(rows, row => row.TestScreen == "StrayLight_BackgroundLight");
        var ratio = Assert.Single(rows, row => row.TestItem == "Lstray light");
        Assert.Equal("4", ratio.TestValue);
        Assert.Equal("pass", ratio.TestResult);
        var szRows = ExportSzRows(batch, context);
        Assert.DoesNotContain(szRows, line => line.StartsWith("StrayLight_BackgroundLight,", StringComparison.Ordinal));
        Assert.Single(szRows, line => line.StartsWith("StrayLight,Lstray light,4,%,", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Missing background template", "")]
    [InlineData("", "Missing background point")]
    public async Task BackgroundRemainsRequiredWhenEitherSelectorIsSet(string template, string poiName)
    {
        using var batch = new PoiBatch();
        batch.Add("Chart", ViewResultAlgType.POI_XYZ, ("Center", 100), ("Reflection", 4));
        var process = CreateSameTemplateProcess();
        process.Config.BackgroundLightTemplateName = template;
        process.Config.BackgroundLightPoiNames = poiName;
        var context = batch.CreateContext();

        Assert.False(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        Assert.Contains("背景光", context.Result.Msg);
        Assert.True(context.ObjectiveTestResult.StrayLightTestResults!["StrayLight"].MeasurementUnavailable);
        Assert.Empty(process.GetObjectiveCsvRows(context.Result));
    }

    [Theory]
    [InlineData(1.1, null, 0.1, true)]
    [InlineData(1.100001, null, 0.100001, false)]
    [InlineData(1.12, 0.15, 0.12, true)]
    [InlineData(0.95, null, -0.05, true)]
    public async Task RecipeAppliesAnInclusiveUpperLimitToTheSignedPercentage(
        double strayLuminance, double? configuredLimit, double expectedRatio, bool expectedPass)
    {
        using var batch = new PoiBatch();
        batch.Add("Chart", ViewResultAlgType.POI_XYZ, ("Center", 100), ("Outside", 1), ("Reflection", strayLuminance));
        var process = CreateSameTemplateProcess();
        Assert.Equal(0.1, process.Config.RecipeConfig.UpperLimitPercent);
        if (configuredLimit is double limit)
            process.Config.RecipeConfig.UpperLimitPercent = limit;
        var context = batch.CreateContext();

        Assert.True(await process.Execute(context), context.Result.Msg);
        Assert.Equal(expectedPass, context.Result.Result);
        Assert.Equal(expectedPass, context.ObjectiveTestResult.TotalResult);
        var ratio = context.ObjectiveTestResult.StrayLightTestResults!["StrayLight"];
        Assert.Equal(expectedRatio, ratio.Value, 12);
        Assert.Equal(expectedPass, ratio.TestResult);

        string[] szRatio = SzRatioRow(batch, context);
        Assert.Equal(expectedRatio, double.Parse(szRatio[2], CultureInfo.InvariantCulture), 12);
        Assert.Equal("%", szRatio[3]);
        Assert.Equal(configuredLimit ?? 0.1, double.Parse(szRatio[5], CultureInfo.InvariantCulture));
        Assert.Equal(expectedPass ? "pass" : "fail", szRatio[6]);
    }

    [Fact]
    public async Task ZeroMainLuminanceWritesBlankFailInsteadOfANumericRatio()
    {
        using var batch = new PoiBatch();
        batch.Add("Chart", ViewResultAlgType.POI_XYZ, ("Center", 0), ("Outside", 1), ("Reflection", 1.1));
        var process = CreateSameTemplateProcess();
        var context = batch.CreateContext();

        Assert.False(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        Assert.Contains("主像", context.Result.Msg);
        var ratio = context.ObjectiveTestResult.StrayLightTestResults!["StrayLight"];
        Assert.True(ratio.MeasurementUnavailable);
        Assert.False(ratio.TestResult);

        string[] szRatio = SzRatioRow(batch, context);
        Assert.Equal("", szRatio[2]);
        Assert.Equal("%", szRatio[3]);
        Assert.Equal("0.1", szRatio[5]);
        Assert.Equal("fail", szRatio[6]);
    }

    [Fact]
    public async Task MissingMeasuredLuminanceReportsTheAffectedGroupAndPoint()
    {
        using var batch = new PoiBatch();
        batch.Add("Chart", ViewResultAlgType.POI_XYZ, ("Center", 125), ("Outside", null), ("Reflection", 4.25));

        var process = CreateSameTemplateProcess();
        var context = batch.CreateContext();

        Assert.False(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.Contains("背景光", context.Result.Msg);
        Assert.Contains("Outside", context.Result.Msg);
        Assert.Contains("亮度 Y", context.Result.Msg);
        Assert.Empty(context.ObjectiveTestResult.DynamicPoixyuvDatas);
    }

    [Theory]
    [InlineData("", "", "")]
    [InlineData("Unmeasured shape", "", "")]
    [InlineData("", "Signal, SignalExtra", "")]
    [InlineData("Main", "Center", "Center")]
    public async Task UnconfiguredMissingOrOverlappingPointsClearOnlyTheStrayLightGroups(
        string signalTemplate, string signalPoints, string mainPoints)
    {
        using var batch = new PoiBatch();
        batch.Add("Main", ViewResultAlgType.POI_XYZ, ("Center", 125));
        batch.Add("Ambient", ViewResultAlgType.POI_XYZ, ("Outside", 0.15));
        batch.Add("Signal", ViewResultAlgType.POI_XYZ, ("Signal", 4.25));

        var process = new StrayLightProcess();
        process.Config.MainImageTemplateName = "Main";
        process.Config.MainImagePoiNames = mainPoints;
        process.Config.BackgroundLightTemplateName = "Ambient";
        process.Config.StrayLightTemplateName = signalTemplate;
        process.Config.StrayLightPoiNames = signalPoints;
        var context = batch.CreateContext();
        var groups = context.ObjectiveTestResult.DynamicPoixyuvDatas;
        groups["StrayLight_MainImage"] = [new() { Name = "Stale main" }];
        groups["StrayLight_BackgroundLight"] = [new() { Name = "Stale background" }];
        groups["StrayLight_Signal"] = [new() { Name = "Stale signal" }];
        groups["Unrelated"] = [new() { Name = "Keep" }];
        var unrelatedRatio = new ObjectiveTestItem { Name = "Other ratio", Value = 1 };
        context.ObjectiveTestResult.StrayLightTestResults = new()
        {
            ["StrayLight"] = new() { Name = "Lstray light", Value = 0.05 },
            ["Unrelated"] = unrelatedRatio
        };

        Assert.False(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        Assert.False(string.IsNullOrWhiteSpace(context.Result.Msg));
        Assert.Equal("Unrelated", Assert.Single(groups).Key);
        Assert.Equal("Keep", Assert.Single(groups["Unrelated"]).Name);
        var ratios = context.ObjectiveTestResult.StrayLightTestResults!;
        Assert.True(ratios["StrayLight"].MeasurementUnavailable);
        Assert.Same(unrelatedRatio, ratios["Unrelated"]);
        Assert.Empty(process.GetObjectiveCsvRows(context.Result));
    }

    private static StrayLightProcess CreateSameTemplateProcess()
    {
        var process = new StrayLightProcess();
        process.Config.MainImageTemplateName = "Chart";
        process.Config.MainImagePoiNames = "Center";
        process.Config.BackgroundLightTemplateName = "Chart";
        process.Config.BackgroundLightPoiNames = "Outside";
        process.Config.StrayLightTemplateName = "Chart";
        process.Config.StrayLightPoiNames = "Reflection";
        return process;
    }

    private static ObjectiveTestCsvRow[] InCsvOrder(IEnumerable<ObjectiveTestCsvRow> rows) => rows
        .OrderBy(row => row.TestScreen, StringComparer.Ordinal).ThenBy(row => row.TestItem, StringComparer.Ordinal).ToArray();

    private static string[] ExportSzRows(PoiBatch batch, IProcessExecutionContext context)
    {
        string path = CustomTestResultExportService.Export(new ObjectiveTestResultExportContext
        {
            Result = context.ObjectiveTestResult,
            SerialNumber = "SZ-STRAY",
            OutputDirectory = batch.OutputDirectory,
            BaseFileName = "SZ-STRAY",
        }, CustomTestResultOutputProfile.SZ_CSV);
        return File.ReadAllLines(path);
    }

    private static string[] SzRatioRow(PoiBatch batch, IProcessExecutionContext context) => Assert.Single(
        ExportSzRows(batch, context), line => line.StartsWith("StrayLight,Lstray light,", StringComparison.Ordinal)).Split(',');

    private sealed class PoiBatch : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-stray-light-");
        internal string OutputDirectory => directory.FullName;

        internal PoiBatch()
        {
            using var database = Open();
            database.CodeFirst.InitTables(typeof(MeasureResultImgModel), typeof(AlgResultMasterModel), typeof(PoiPointResultModel));
        }

        internal IProcessExecutionContext CreateContext() => new(Open)
        {
            Batch = new MeasureBatchModel { Id = 1 },
            Result = new ProjectARVRReuslt(),
            ObjectiveTestResult = new ObjectiveTestResult(),
        };

        internal void Add(string templateName, ViewResultAlgType type, params (string Name, double? Luminance)[] points)
        {
            using var database = Open();
            int masterId = database.Insertable(new AlgResultMasterModel
            {
                BatchId = 1, ImgFileType = type, TName = templateName, ResultCode = 0, CreateDate = new DateTime(2026, 1, 1),
            }).ExecuteReturnIdentity();
            var settings = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };
            foreach (var (point, index) in points.Select((point, index) => (point, index)))
            {
                database.Insertable(new PoiPointResultModel
                {
                    Pid = masterId, PoiId = index + 1, PoiName = point.Name, PoiX = index + 1, PoiY = 1, PoiWidth = 3, PoiHeight = 3,
                    Value = JsonConvert.SerializeObject(new { X = 1, Y = point.Luminance, Z = 1, x = 0.3, y = 0.4, u = 0.2, v = 0.4 }, settings),
                }).ExecuteCommand();
            }
        }

        private SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(directory.FullName, "batch.db")};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });

        public void Dispose()
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }
}
