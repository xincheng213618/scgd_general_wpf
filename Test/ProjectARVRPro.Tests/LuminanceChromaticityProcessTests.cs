using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.SocketProtocol;
using ColorVision.Testing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Calibration;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.Uniformity;
using ProjectARVRPro.Process.W255;
using System.Globalization;
using SqlSugar;
using System.IO;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Tests;

public sealed class LuminanceChromaticityProcessTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task NinePointWaveguideUsesSnapshotRatiosAndPreservesModuleItems(bool keyed, bool percent)
    {
        using var data = new BatchData();
        data.Points.AddRange(Enumerable.Range(1, 9).Select(i => CreatePoint($"P_{i}", 75 + 2.5 * i)));
        const double moduleUniformity = 77.5 / 97.5;
        var ctx = CreateContext(data.OpenDatabase());
        var profile = new OpticalCalibration { Name = "optics", FluxLumens = 2.5, Uniformity = 0.75 };
        ctx.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.Now, profile);
        profile.FluxLumens = 20;
        var format = percent ? UniformityDisplayFormat.Percentage : UniformityDisplayFormat.Decimal;
        IProcess process;
        if (keyed)
        {
            var parser = new LuminanceChromaticityProcess();
            parser.Config.LuminanceUniformityDisplayFormat = format;
            parser.Config.RecipeConfig.WaveguideEfficiency.Min = 36;
            process = parser;
        }
        else
        {
            var parser = new White255Process();
            parser.Config.LuminanceUniformityDisplayFormat = format;
            parser.Config.RecipeConfig.WaveguideUniformity.Max = 1.1;
            process = parser;
        }
        Assert.True(await process.Execute(ctx), ctx.Result.Msg);
        Assert.Equal(!keyed, ctx.Result.Result);
        var white = ctx.ObjectiveTestResult.W255TestResult;
        Assert.Equal(87.5, white.AverageLuminance!.Value);
        Assert.Equal(moduleUniformity, white.LuminanceUniformity.Value, 10);
        Assert.Equal(35, white.WaveguideEfficiency!.Value);
        Assert.Equal("nit/lm", white.WaveguideEfficiency.Unit);
        Assert.Equal(moduleUniformity / 0.75, white.WaveguideUniformity!.Value, 10);
        Assert.Equal(percent ? "%" : "", white.WaveguideUniformity.Unit);
        Assert.Equal(!keyed, white.WaveguideEfficiency.TestResult);
        var summary = ObjectiveTestResultCsvExporter.CollectRows(ctx.ObjectiveTestResult, true);
        foreach (var rows in new[] { process.GetObjectiveCsvRows(ctx.Result), summary })
        {
            var row = Assert.Single(rows, row => row.TestItem == "WaveguideUniformity");
            Assert.Equal(moduleUniformity / 0.75 * (percent ? 100 : 1), double.Parse(row.TestValue, CultureInfo.InvariantCulture), 8);
            Assert.Equal("35", Assert.Single(rows, row => row.TestItem == "WaveguideEfficiency").TestValue);
        }
    }

    [Fact]
    public async Task IncompleteLightScreenDoesNotReportNinePointEfficiencyOrPassAnExplicitLimit()
    {
        using var data = new BatchData();
        data.Points.AddRange(Enumerable.Range(1, 8).Select(i => CreatePoint($"P_{i}", 100)));
        var ctx = CreateContext(data.OpenDatabase());
        ctx.ObjectiveTestResult = ObjectiveTestResult.StartSession(DateTime.Now, new OpticalCalibration { Name = "LE", FluxLumens = 1 });
        var parser = new LuminanceChromaticityProcess();
        Assert.True(await parser.Execute(ctx), ctx.Result.Msg);
        Assert.Null(ctx.ObjectiveTestResult.W255TestResult.WaveguideEfficiency);
        Assert.DoesNotContain("Waveguide", ctx.Result.ViewResultJson);
        parser.Config.RecipeConfig.WaveguideEfficiency.Min = 1;
        Assert.False(await parser.Execute(ctx));
        Assert.Contains("9 个", ctx.Result.Msg);
        Assert.Null(ctx.ObjectiveTestResult.W255TestResult);
    }

    private const string PassingFovJson = """{"result":{"clolorVisionH_Fov":24,"clolorVisionV_Fov":18,"D_Fov":30}}""";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task UniformityIgnoresOverwrittenAnalysisAndPreservesDisplayUnits(bool keyed, bool luminancePercent)
    {
        using var data = new BatchData();
        data.Points.AddRange([CreatePoint("P_5", 100), CreatePoint("corner", 80)]);
        data.Points[1].Value = """{"X":90,"Y":80,"Z":110,"u":0.22,"v":0.47}""";
        data.AddUniformityRecord(2, "Luminance_uniformity", 0, """{"result":{"Content":"Average"}}""");
        data.AddUniformityRecord(3, "Color_uniformity", 0, """{"result":{"Value":0.9}}""");
        var luminanceFormat = luminancePercent ? UniformityDisplayFormat.Percentage : UniformityDisplayFormat.Decimal;
        var colorFormat = luminancePercent ? UniformityDisplayFormat.Decimal : UniformityDisplayFormat.Percentage;
        var ctx = CreateContext(data.OpenDatabase());
        IProcess process;
        if (keyed)
        {
            var configured = new LuminanceChromaticityProcess();
            configured.Config.LuminanceUniformityDisplayFormat = luminanceFormat;
            configured.Config.ColorUniformityDisplayFormat = colorFormat;
            process = configured;
        }
        else
        {
            var configured = new White255Process();
            configured.Config.LuminanceUniformityDisplayFormat = luminanceFormat;
            configured.Config.ColorUniformityDisplayFormat = colorFormat;
            process = configured;
        }

        Assert.True(await process.Execute(ctx), ctx.Result.Msg);
        Assert.True(ctx.Result.Result);
        Assert.Empty(data.DetailReads);
        var white = ctx.ObjectiveTestResult.W255TestResult;
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        CheckMetric(white.LuminanceUniformity, 0.8, luminancePercent, "F4");
        CheckMetric(white.ColorUniformity, 0.01, !luminancePercent, "F5");

        void CheckMetric(ObjectiveTestItem item, double expected, bool percent, string format)
        {
            double scale = percent ? 100 : 1;
            Assert.Equal(expected, item.Value, 6);
            Assert.Equal(percent ? "%" : "", item.Unit);
            Assert.Equal((expected * scale).ToString(format), item.TestValue);
            Assert.True(item.TestResult);
            var row = Assert.Single(rows, r => r.TestItem == item.Name);
            Assert.Equal(item.Unit, row.Unit);
            Assert.Equal(item.Value * scale, double.Parse(row.TestValue, CultureInfo.InvariantCulture), 10);
            Assert.Equal(item.LowLimit * scale, double.Parse(row.LowerLimit, CultureInfo.InvariantCulture));
            Assert.Equal(item.UpLimit * scale, double.Parse(row.UpperLimit, CultureInfo.InvariantCulture));
        }
    }

    [Theory]
    [InlineData(false, 320, 330, 467, 98, null)]
    [InlineData(true, 300, 320, 467, 98, null)]
    [InlineData(true, 321, 330, 467, 98, "AverageLuminance")]
    [InlineData(false, 300, 319, 467, 98, "AverageLuminance")]
    [InlineData(true, 320, 330, 466, 98, "MaximumLuminance")]
    [InlineData(false, 320, 330, 467, 99, "MinimumLuminance")]
    public async Task KeyedLuminanceStatisticsApplyEachRecipeToCorrectedPointsAndGateTheStep(
        bool includeAnalysis, int averageMin, int averageMax, int maximumMax, int minimumMin, string? failingItem)
    {
        using var data = new BatchData();
        data.Points.AddRange([CreatePoint("P_5", 100), CreatePoint("P_1", 90), CreatePoint("P_2", 110)]);
        if (includeAnalysis)
            data.AddUniformityFiles();

        var process = new LuminanceChromaticityProcess();
        var recipe = process.Config.RecipeConfig;
        recipe.CenterLuminance.Fix = 2;
        recipe.CenterLuminance.B = 10;
        recipe.AverageLuminance.Fix = 1.5;
        recipe.AverageLuminance.B = 5;
        recipe.AverageLuminance.Min = averageMin;
        recipe.AverageLuminance.Max = averageMax;
        recipe.MaximumLuminance.Fix = 2;
        recipe.MaximumLuminance.B = 7;
        recipe.MaximumLuminance.Min = 400;
        recipe.MaximumLuminance.Max = maximumMax;
        recipe.MinimumLuminance.Fix = 0.5;
        recipe.MinimumLuminance.B = 3;
        recipe.MinimumLuminance.Min = minimumMin;
        recipe.MinimumLuminance.Max = 120;
        var ctx = CreateContext(data.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.Equal(failingItem == null, ctx.Result.Result);
        var measured = ctx.ObjectiveTestResult.LuminanceChromaticityTestResults["White"];
        var average = Assert.IsType<ObjectiveTestItem>(measured.AverageLuminance);
        var maximum = Assert.IsType<ObjectiveTestItem>(measured.MaximumLuminance);
        var minimum = Assert.IsType<ObjectiveTestItem>(measured.MinimumLuminance);

        var white = Assert.IsType<W255TestResult>(ctx.ObjectiveTestResult.W255TestResult);
        Assert.Same(average, white.AverageLuminance);
        Assert.Same(maximum, white.MaximumLuminance);
        Assert.Same(minimum, white.MinimumLuminance);

        var rows = process.GetObjectiveCsvRows(ctx.Result);
        var expected = new[]
        {
            (Item: average, Name: "AverageLuminance", Value: 320, Min: averageMin, Max: averageMax),
            (Item: maximum, Name: "MaximumLuminance", Value: 467, Min: 400, Max: maximumMax),
            (Item: minimum, Name: "MinimumLuminance", Value: 98, Min: minimumMin, Max: 120),
        };
        foreach (var (item, name, value, lower, upper) in expected)
        {
            bool passed = name != failingItem;
            Assert.Equal(value, item.Value);
            Assert.Equal(passed, item.TestResult);
            var row = Assert.Single(rows, row => row.TestItem == name);
            Assert.Equal(value.ToString(CultureInfo.InvariantCulture), row.TestValue);
            Assert.Equal(lower.ToString(CultureInfo.InvariantCulture), row.LowerLimit);
            Assert.Equal(upper.ToString(CultureInfo.InvariantCulture), row.UpperLimit);
            Assert.Equal(passed ? "pass" : "fail", row.TestResult);
        }

        StaTest.Run(() =>
        {
            var paragraph = new Paragraph();
            process.GenText(ctx, paragraph, Brushes.Black, 12);
            string summary = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
            foreach (var (item, name, _, lower, upper) in expected)
            {
                string status = name == failingItem ? "Fail" : "PASS";
                Assert.Contains($"{name}:{item.TestValue}nit LowLimit:{lower} UpLimit:{upper},Result:{status}", summary);
            }
        });
    }

    [Fact]
    public async Task KeyedLuminanceStatisticsRetainZeroAfterCorrection()
    {
        using var data = new BatchData();
        var center = CreatePoint("P_5", 100);
        data.Points.AddRange([center, CreatePoint("corner", 100)]);
        data.AddUniformityFiles();
        var process = new LuminanceChromaticityProcess();
        process.Config.RecipeConfig.CenterLuminance.B = -new PoiResultCIExyuvData(center).Y;
        process.Config.RecipeConfig.CenterCorrelatedColorTemperature.Min = 0;
        process.Config.RecipeConfig.CenterCorrelatedColorTemperature.Max = 0;
        var ctx = CreateContext(data.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.All(new[] { "AverageLuminance", "MaximumLuminance", "MinimumLuminance" }, name =>
            Assert.Equal("0", Assert.Single(rows, row => row.TestItem == name).TestValue));
    }

    [Fact]
    public void SavedKeyedResultWithoutLuminanceStatisticsDoesNotExportSyntheticValues()
    {
        var process = new LuminanceChromaticityProcess();
        var saved = new ProjectARVRReuslt
        {
            ViewResultJson = """{"CenterLuminance":{"Name":"CenterLuminance","Value":120,"Unit":"nit"}}"""
        };

        var rows = process.GetObjectiveCsvRows(saved);

        Assert.Contains(rows, row => row.TestItem == "CenterLuminance" && row.TestValue == "120");
        Assert.DoesNotContain(rows, row => row.TestItem is "AverageLuminance" or "MaximumLuminance" or "MinimumLuminance");
    }

    [Theory]
    [InlineData(false, "missing", "缺少已配置中心点")]
    [InlineData(false, "null", "缺少实测数据")]
    [InlineData(true, "uppercase-only", "实测字段 y")]
    [InlineData(false, "nonfinite", "实测字段 CCT")]
    public async Task PassingUniformityCannotSubstituteForAMissingCenter(bool keyed, string failure, string reason)
    {
        using var data = new BatchData();
        data.AddUniformityFiles();
        data.Points.AddRange([CreatePoint("corner-1", 95), CreatePoint("corner-2", 98)]);
        if (failure != "missing")
        {
            data.Points.Add(new PoiPointResultModel
            {
                PoiName = "P_5",
                Value = failure switch
                {
                    "uppercase-only" => """{"X":90,"Y":100,"Z":110,"x":0.32,"u":0.21,"v":0.47,"CCT":6500}""",
                    "nonfinite" => """{"X":90,"Y":100,"Z":110,"x":0.32,"y":0.33,"u":0.21,"v":0.47,"CCT":"NaN"}""",
                    _ => null,
                },
            });
        }

        IProcess process = keyed ? new LuminanceChromaticityProcess() : new White255Process();
        var ctx = CreateContext(data.OpenDatabase());
        ctx.Result.ViewResultJson = "previous success";
        var other = new LuminanceChromaticityTestResult();
        KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, "Red", other);
        if (keyed)
            KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, "white", new LuminanceChromaticityTestResult());
        else
            ctx.ObjectiveTestResult.W255TestResult = new();

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains("P_5", ctx.Result.Msg);
        Assert.Contains(reason, ctx.Result.Msg);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Null(ctx.ObjectiveTestResult.W255TestResult);
        Assert.Same(other, Assert.Single(ctx.ObjectiveTestResult.LuminanceChromaticityTestResults).Value);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CenterAndUniformityAlwaysUseCurrentPoi(bool keyed, bool includeAnalysis)
    {
        using var data = new BatchData();
        if (includeAnalysis)
            data.AddUniformityFiles();
        var center = CreatePoint(keyed ? "CENTER" : "center", 100);
        data.Points.AddRange([center, CreatePoint("corner", 95)]);
        var normalizedCenter = new PoiResultCIExyuvData(center);

        IProcess process;
        if (keyed)
        {
            var configured = new LuminanceChromaticityProcess();
            configured.Config.CenterKey = "center";
            configured.Config.RecipeConfig.CenterCIE1931ChromaticCoordinatesx.B = 0.01;
            process = configured;
        }
        else
        {
            var configured = new White255Process();
            configured.Config.Key_Center = "center";
            configured.Config.RecipeConfig.CenterCIE1931ChromaticCoordinatesx.B = 0.01;
            process = configured;
        }
        var ctx = CreateContext(data.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        var white = Assert.IsType<W255TestResult>(ctx.ObjectiveTestResult.W255TestResult);
        Assert.Equal(white.CenterCorrelatedColorTemperature.TestResult, ctx.Result.Result);
        Assert.Equal(normalizedCenter.Y, white.CenterLunimance.Value);
        Assert.NotNull(white.CenterLunimance.TestValue);
        Assert.Equal(normalizedCenter.x + 0.01, white.CenterCIE1931ChromaticCoordinatesx.Value, 5);
        Assert.Equal(normalizedCenter.y, white.CenterCIE1931ChromaticCoordinatesy.Value, 5);
        Assert.Equal(normalizedCenter.CCT, white.CenterCorrelatedColorTemperature.Value);
        Assert.Equal(0.95, white.LuminanceUniformity.Value, 6);
        Assert.Empty(data.DetailReads);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        Assert.NotEmpty(rows);
        Assert.DoesNotContain(rows, row => row.TestItem is "Horizontal_Field_Of_View_Angle"
            or "Vertical_Field of_View_Angle" or "Diagonal_Field_of_View_Angle");
    }

    [Theory]
    [InlineData(false, "single", "至少需要两个POI")]
    [InlineData(false, "missing-u", "实测字段 u")]
    [InlineData(true, "missing-v", "实测字段 v")]
    [InlineData(true, "nonfinite", "实测字段 Y")]
    public async Task ValidAnalysisCannotMaskInvalidPoi(bool keyed, string failure, string reason)
    {
        using var data = new BatchData();
        data.Points.Add(CreatePoint("P_5", 100));
        if (failure != "single")
            data.Points.Add(new PoiPointResultModel
            {
                PoiName = "corner",
                Value = failure switch
                {
                    "missing-u" => """{"Y":80,"v":0.47}""",
                    "missing-v" => """{"Y":80,"u":0.21}""",
                    _ => """{"Y":"NaN","u":0.21,"v":0.47}""",
                }
            });
        data.AddUniformityFiles();
        IProcess process = keyed ? new LuminanceChromaticityProcess() : new White255Process();
        var ctx = CreateContext(data.OpenDatabase());
        ctx.Result.ViewResultJson = "old snapshot";
        var unrelated = new LuminanceChromaticityTestResult();
        KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, "Red", unrelated);
        if (keyed)
            KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, "White", new LuminanceChromaticityTestResult());
        else
            ctx.ObjectiveTestResult.W255TestResult = new();

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains(reason, ctx.Result.Msg);
        Assert.Empty(data.DetailReads);
        Assert.Empty(ctx.Result.ViewResultJson!);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
        Assert.Null(ctx.ObjectiveTestResult.W255TestResult);
        Assert.Same(unrelated, Assert.Single(ctx.ObjectiveTestResult.LuminanceChromaticityTestResults).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPoiCannotUseOlderCenterOrReplaceTheResultImage(bool keyed)
    {
        using var data = new BatchData();
        data.Points.Add(CreatePoint("P_5", 100));
        data.AddUniformityFiles();
        string failedImage = data.AddFailedPoiRecord(4);
        IProcess process = keyed ? new LuminanceChromaticityProcess() : new White255Process();
        var ctx = CreateContext(data.OpenDatabase());
        ctx.Result.FileName = "capture.cvcie";

        Assert.False(await process.Execute(ctx));
        Assert.Contains("亮色度 POI记录 4", ctx.Result.Msg);
        Assert.Contains("执行码 -1", ctx.Result.Msg);
        Assert.Equal([1], data.PoiReads);
        Assert.True(File.Exists(failedImage));
        Assert.Equal("capture.cvcie", ctx.Result.FileName);
        Assert.Null(ctx.ObjectiveTestResult.W255TestResult);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task UniformityIgnoresFailedOrZeroAnalysisInBothPoiModes(bool keyed, bool recalculate)
    {
        using var data = new BatchData();
        data.Points.AddRange([CreatePoint("P_5", 100), CreatePoint("corner", 100)]);
        data.AddUniformityRecord(2, "Color_uniformity", null, """{"Result":{"value":"0"}}""");
        data.AddUniformityRecord(3, "Luminance_uniformity", -1, """{"result":{"Value":0}}""");
        data.AddUniformityRecord(4, "Chessboard_Contrast", -1, null);

        IProcess process;
        if (keyed)
        {
            var configured = new LuminanceChromaticityProcess();
            configured.Config.CalculateUniformityFromCorrectedPoi = recalculate;
            configured.Config.RecipeConfig.LuminanceUniformity.Min = 0;
            process = configured;
        }
        else
        {
            var configured = new White255Process();
            configured.Config.CalculateUniformityFromCorrectedPoi = recalculate;
            configured.Config.RecipeConfig.LuminanceUniformity.Min = 0;
            process = configured;
        }
        var ctx = CreateContext(data.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var measured = Assert.IsType<W255TestResult>(ctx.ObjectiveTestResult.W255TestResult);
        Assert.Equal(1d, measured.LuminanceUniformity.Value);
        Assert.Equal(0d, measured.ColorUniformity.Value);
        Assert.Empty(data.DetailReads);
    }

    [Theory]
    [InlineData(5999, false, false)]
    [InlineData(6000, false, true)]
    [InlineData(7000, false, true)]
    [InlineData(7001, false, false)]
    [InlineData(7001, true, true)]
    public async Task FixedWhite255AppliesConfiguredCctLimitsToTheStepAndKeepsItsReport(int correctedCct, bool disableLimits, bool passed)
    {
        using var data = new BatchData();
        data.AddUniformityFiles();
        const int cctOffset = 50;
        data.Points.AddRange([CreatePoint("P_5", 100, correctedCct - cctOffset), CreatePoint("corner", 95)]);

        var process = new White255Process();
        var recipe = process.Config.RecipeConfig.CenterCorrelatedColorTemperature;
        recipe.B = cctOffset;
        if (disableLimits)
        {
            recipe.Min = 0;
            recipe.Max = 0;
        }
        var ctx = CreateContext(data.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.Equal(passed, ctx.Result.Result);
        var cct = ctx.ObjectiveTestResult.W255TestResult.CenterCorrelatedColorTemperature;
        Assert.Equal(correctedCct, cct.Value);
        Assert.Equal(passed, cct.TestResult);

        var row = Assert.Single(process.GetObjectiveCsvRows(ctx.Result), item => item.TestItem == "Center_Correlated_Color_Temperature");
        Assert.Equal(correctedCct.ToString(CultureInfo.InvariantCulture), row.TestValue);
        Assert.Equal(recipe.Min.ToString(CultureInfo.InvariantCulture), row.LowerLimit);
        Assert.Equal(recipe.Max.ToString(CultureInfo.InvariantCulture), row.UpperLimit);
        Assert.Equal("K", row.Unit);
        Assert.Equal(passed ? "pass" : "fail", row.TestResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NinePointWhiteReturnsAverageAlongsideExtremaInSocketResult(bool keyed)
    {
        using var data = new BatchData();
        int[] values = [90, 93, 94, 95, 100, 98, 99, 103, 110];
        data.Points.AddRange(values.Select((value, index) => CreatePoint($"P_{index + 1}", value)));
        data.AddUniformityFiles();
        IProcess process = keyed ? new LuminanceChromaticityProcess() : new White255Process();
        var ctx = CreateContext(data.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        var response = new SocketResponse { EventName = "ProjectARVRResult", Data = ctx.ObjectiveTestResult };
        var json = JObject.Parse(JsonConvert.SerializeObject(response));
        var white = Assert.IsType<JObject>(json.SelectToken("Data.W255TestResult"));
        Assert.Equal(9, Assert.IsType<JArray>(white["PoixyuvDatas"]).Count);
        Assert.Equal(100d, (double?)white.SelectToken("CenterLunimance.Value"));
        Assert.Equal(110d, (double?)white.SelectToken("MaximumLuminance.Value"));
        Assert.Equal(90d, (double?)white.SelectToken("MinimumLuminance.Value"));
        Assert.Equal(98d, (double?)white.SelectToken("AverageLuminance.Value"));
        Assert.Equal("nit", (string?)white.SelectToken("AverageLuminance.Unit"));
        Assert.True((bool?)white.SelectToken("AverageLuminance.TestResult"));
    }

    [Theory]
    [InlineData(true, 320, 330, 467, 98, null)]
    [InlineData(false, 300, 320, 467, 98, null)]
    [InlineData(true, 321, 330, 467, 98, "AverageLuminance")]
    [InlineData(false, 300, 319, 467, 98, "AverageLuminance")]
    [InlineData(true, 320, 330, 466, 98, "MaximumLuminance")]
    [InlineData(false, 320, 330, 467, 99, "MinimumLuminance")]
    public async Task FixedWhite255LuminanceStatisticsApplyEachRecipeToCorrectedPointsAndGateTheStep(
        bool includeAnalysis, int averageMin, int averageMax, int maximumMax, int minimumMin, string? failingItem)
    {
        using var data = new BatchData();
        data.Points.AddRange([CreatePoint("P_5", 100), CreatePoint("P_1", 90), CreatePoint("P_2", 110)]);
        if (includeAnalysis)
            data.AddUniformityFiles();
        data.AddFov(4, 0, PassingFovJson);

        var process = new White255Process();
        var recipe = process.Config.RecipeConfig;
        recipe.CenterLunimance.Fix = 2;
        recipe.CenterLunimance.B = 10;
        recipe.AverageLuminance.Fix = 1.5;
        recipe.AverageLuminance.B = 5;
        recipe.AverageLuminance.Min = averageMin;
        recipe.AverageLuminance.Max = averageMax;
        recipe.MaximumLuminance.Fix = 2;
        recipe.MaximumLuminance.B = 7;
        recipe.MaximumLuminance.Min = 400;
        recipe.MaximumLuminance.Max = maximumMax;
        recipe.MinimumLuminance.Fix = 0.5;
        recipe.MinimumLuminance.B = 3;
        recipe.MinimumLuminance.Min = minimumMin;
        recipe.MinimumLuminance.Max = 120;
        var ctx = CreateContext(data.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.Equal(failingItem == null, ctx.Result.Result);
        var measured = Assert.IsType<W255TestResult>(ctx.ObjectiveTestResult.W255TestResult);
        Assert.Equal(24, measured.HorizontalFieldOfViewAngle.Value);
        var rows = process.GetObjectiveCsvRows(ctx.Result);
        string summary = string.Empty;
        StaTest.Run(() =>
        {
            var paragraph = new Paragraph();
            process.GenText(ctx, paragraph, Brushes.Black, 12);
            summary = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
        });
        var expected = new[]
        {
            (Item: measured.AverageLuminance, Name: "AverageLuminance", Value: 320, Min: averageMin, Max: averageMax),
            (Item: measured.MaximumLuminance, Name: "MaximumLuminance", Value: 467, Min: 400, Max: maximumMax),
            (Item: measured.MinimumLuminance, Name: "MinimumLuminance", Value: 98, Min: minimumMin, Max: 120),
        };
        foreach (var (result, name, value, lower, upper) in expected)
        {
            var item = Assert.IsType<ObjectiveTestItem>(result);
            bool passed = name != failingItem;
            Assert.Equal(value, item.Value);
            Assert.Equal(passed, item.TestResult);
            var row = Assert.Single(rows, row => row.TestItem == name);
            Assert.Equal(value.ToString(CultureInfo.InvariantCulture), row.TestValue);
            Assert.Equal("nit", row.Unit);
            Assert.Equal(lower.ToString(CultureInfo.InvariantCulture), row.LowerLimit);
            Assert.Equal(upper.ToString(CultureInfo.InvariantCulture), row.UpperLimit);
            Assert.Equal(passed ? "pass" : "fail", row.TestResult);
            Assert.Contains($"{name}:{item.TestValue} nit LowLimit:{lower} UpLimit:{upper},Result:{(passed ? "PASS" : "FAIL")}", summary);
        }
    }

    [Fact]
    public void FixedWhite255LoadsExistingRecipesAndResultsWithoutLuminanceStatistics()
    {
        var process = new White255Process();
        process.SetProcessConfig("""{"RecipeConfig":{"CenterLunimance":{"Min":150}}}""");
        var recipe = Assert.IsType<W255RecipeConfig>(process.GetRecipeConfig());
        Assert.Equal(150, recipe.CenterLunimance.Min);
        Assert.All(new[] { recipe.AverageLuminance, recipe.MaximumLuminance, recipe.MinimumLuminance }, limit =>
            Assert.Equal((0d, 0d, 1d, 0d), (limit.Min, limit.Max, limit.Fix, limit.B)));

        var saved = new ProjectARVRReuslt
        {
            ViewResultJson = """{"CenterLunimance":{"Name":"CenterLunimance","Value":175,"Unit":"nit"}}"""
        };
        var rows = process.GetObjectiveCsvRows(saved);
        Assert.Contains(rows, row => row.TestItem == "CenterLunimance" && row.TestValue == "175");
        Assert.DoesNotContain(rows, row => row.TestItem is "AverageLuminance" or "MaximumLuminance" or "MinimumLuminance");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task FixedWhite255RejectsFailedFovDespitePassingColor(bool hasEarlierSuccess, bool failedRecordHasMeasurement)
    {
        using var data = new BatchData();
        data.Points.AddRange([CreatePoint("P_5", 100), CreatePoint("corner", 95)]);
        if (hasEarlierSuccess)
            data.AddFov(4, 0, PassingFovJson);
        data.AddFov(5, -1, failedRecordHasMeasurement ? [PassingFovJson] : []);
        var process = new White255Process();
        var ctx = CreateContext(data.OpenDatabase());
        ctx.Result.ViewResultJson = "previous success";
        ctx.ObjectiveTestResult.W255TestResult = new();

        Assert.False(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Contains("视场角记录 5", ctx.Result.Msg);
        Assert.Contains("执行码 -1", ctx.Result.Msg);
        Assert.Equal(string.Empty, ctx.Result.ViewResultJson);
        Assert.Null(ctx.ObjectiveTestResult.W255TestResult);
        Assert.Empty(process.GetObjectiveCsvRows(ctx.Result));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task FixedWhite255RequiresOneDetailForEachFovRecord(int detailCount)
    {
        using var data = new BatchData();
        data.Points.AddRange([CreatePoint("P_5", 100), CreatePoint("corner", 95)]);
        data.AddFov(4, 0, PassingFovJson);
        data.AddFov(5, 0, Enumerable.Repeat(PassingFovJson, detailCount).ToArray());
        var process = new White255Process();
        var ctx = CreateContext(data.OpenDatabase());

        Assert.False(await process.Execute(ctx));
        Assert.Contains("视场角记录 5 需要一条结果明细", ctx.Result.Msg);
        Assert.Null(ctx.ObjectiveTestResult.W255TestResult);
    }

    [Theory]
    [InlineData("""{"result":{"clolorVisionV_Fov":18,"D_Fov":30}}""", "ClolorVisionH_Fov")]
    [InlineData("""{"result":{"clolorVisionH_Fov":24,"clolorVisionV_Fov":"NaN","D_Fov":30}}""", "ClolorVisionV_Fov")]
    [InlineData("""{"result":{"clolorVisionH_Fov":24,"clolorVisionV_Fov":18,"D_Fov":"Infinity"}}""", "D_Fov")]
    public async Task FixedWhite255RequiresFiniteMeasurementsEvenWithoutFovLimits(string resultJson, string field)
    {
        using var data = new BatchData();
        data.Points.AddRange([CreatePoint("P_5", 100), CreatePoint("corner", 95)]);
        data.AddFov(4, null, resultJson);
        var process = new White255Process();
        var recipes = process.Config.RecipeConfig;
        foreach (var recipe in new[] { recipes.HorizontalFieldOfViewAngle, recipes.VerticalFieldOfViewAngle, recipes.DiagonalFieldOfViewAngle })
        {
            recipe.Min = 0;
            recipe.Max = 0;
        }
        var ctx = CreateContext(data.OpenDatabase());

        Assert.False(await process.Execute(ctx));
        Assert.Contains($"实测字段 {field}", ctx.Result.Msg);
        Assert.Null(ctx.ObjectiveTestResult.W255TestResult);
    }

    [Theory]
    [InlineData(null, 12, 23.5, 24)]
    [InlineData(0, 12, 23.5, 24)]
    [InlineData(0, 0, 0, 0)]
    public async Task FixedWhite255AppliesFovRecipeToExplicitMeasurements(int? resultCode, double measuredHorizontal, double lowerLimit, double expected)
    {
        using var data = new BatchData();
        data.Points.AddRange([CreatePoint("P_5", 100), CreatePoint("corner", 95)]);
        string payload = FormattableString.Invariant($$$"""{"result":{"CLOLORVISIONH_FOV":"{{{measuredHorizontal}}}","clolorVisionV_Fov":18,"D_Fov":30}}""");
        data.AddFov(4, resultCode, payload);
        var process = new White255Process();
        var horizontal = process.Config.RecipeConfig.HorizontalFieldOfViewAngle;
        horizontal.Fix = 2;
        horizontal.Min = lowerLimit;
        if (lowerLimit == 0)
            horizontal.Max = 0;
        var ctx = CreateContext(data.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.True(ctx.Result.Result);
        var result = Assert.IsType<W255TestResult>(ctx.ObjectiveTestResult.W255TestResult);
        Assert.Equal(expected, result.HorizontalFieldOfViewAngle.Value);
        Assert.Equal(18, result.VerticalFieldOfViewAngle.Value);
        Assert.Equal(30, result.DiagonalFieldOfViewAngle.Value);
        var row = Assert.Single(process.GetObjectiveCsvRows(ctx.Result), item => item.TestItem == "Horizontal_Field_Of_View_Angle");
        Assert.Equal(expected.ToString(CultureInfo.InvariantCulture), row.TestValue);
        Assert.Equal("degree", row.Unit);
        Assert.Equal("pass", row.TestResult);
    }

    [Fact]
    public async Task FixedWhite255ChecksLimitsAcrossFovRecordsInBatchOrder()
    {
        using var data = new BatchData();
        data.Points.AddRange([CreatePoint("P_5", 100), CreatePoint("corner", 95)]);
        data.AddFov(4, 0, """{"result":{"clolorVisionH_Fov":22,"clolorVisionV_Fov":18,"D_Fov":30}}""");
        data.AddFov(5, 0, PassingFovJson);
        var process = new White255Process();
        var ctx = CreateContext(data.OpenDatabase());

        Assert.True(await process.Execute(ctx));
        Assert.False(ctx.Result.Result);
        Assert.Equal(24, ctx.ObjectiveTestResult.W255TestResult.HorizontalFieldOfViewAngle.Value);
    }

    [Fact]
    public async Task RejectingWhitePreservesAnIndependentLegacyOrKeyedResult()
    {
        var ctx = CreateContext();
        var independent = new W255TestResult();
        var keyed = new LuminanceChromaticityTestResult();
        KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, "White", keyed);
        ctx.ObjectiveTestResult.W255TestResult = independent;

        Assert.False(await new LuminanceChromaticityProcess().ExecuteFailure(ctx));
        Assert.Same(independent, ctx.ObjectiveTestResult.W255TestResult);
        Assert.Empty(ctx.ObjectiveTestResult.LuminanceChromaticityTestResults);

        KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, "White", keyed);
        ctx.ObjectiveTestResult.W255TestResult = independent;
        Assert.False(await new White255Process().ExecuteFailure(ctx));
        Assert.Same(keyed, ctx.ObjectiveTestResult.LuminanceChromaticityTestResults["White"]);
        Assert.Same(keyed.CenterLuminance, ctx.ObjectiveTestResult.W255TestResult.CenterLunimance);
    }

    private static IProcessExecutionContext CreateContext(Func<SqlSugarClient>? openDatabase = null) => new(openDatabase)
    {
        Batch = new MeasureBatchModel { Id = 1 },
        Result = new ProjectARVRReuslt { Result = true },
        ObjectiveTestResult = new ObjectiveTestResult(),
    };

    private static PoiPointResultModel CreatePoint(string name, double luminance, int cct = 6500) => new()
    {
        PoiName = name,
        Value = FormattableString.Invariant($$"""{"X":90,"Y":"{{luminance}}","Z":110,"x":0.32,"y":0.34,"u":0.21,"v":0.47,"CCT":{{cct}}}"""),
    };

    private sealed class BatchData : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-luminance-center-");
        private readonly List<AlgResultMasterModel> masters = [new() { Id = 1, ImgFileType = ViewResultAlgType.POI_XYZ }];
        private readonly Dictionary<int, List<DetailCommonModel>> details = [];

        internal List<PoiPointResultModel> Points { get; } = [];
        internal List<int> PoiReads { get; } = [];
        internal List<int> DetailReads { get; } = [];
        internal Func<SqlSugarClient> OpenDatabase()
        {
            foreach (PoiPointResultModel point in Points)
                point.Pid = masters[0].Id;

            return ScopedProcessBatch.Create(directory, 1, masters, details.Values.SelectMany(rows => rows), Points,
                observeDetailQuery: (sql, id) =>
                {
                    if (sql.Contains(ScopedProcessBatch.PoiTable, StringComparison.OrdinalIgnoreCase))
                        PoiReads.Add(id);
                    if (sql.Contains(ScopedProcessBatch.CommonDetailTable, StringComparison.OrdinalIgnoreCase))
                        DetailReads.Add(id);
                });
        }

        internal void AddUniformityFiles()
        {
            AddUniformityRecord(2, "Luminance_uniformity", null, """{"result":{"Value":0.9}}""");
            AddUniformityRecord(3, "Color_uniformity", null, """{"result":{"Value":0.01}}""");
        }

        internal void AddUniformityRecord(int id, string name, int? resultCode, string? json)
        {
            masters.Add(new AlgResultMasterModel { Id = id, ImgFileType = ViewResultAlgType.PoiAnalysis, TName = name, ResultCode = resultCode });
            details.Add(id, json == null ? [] : [WriteDetail(id, $"uniformity-{id}", json)]);
        }

        internal string AddFailedPoiRecord(int id)
        {
            string image = Path.Combine(directory.FullName, $"poi-{id}.cvcie");
            File.WriteAllBytes(image, [1]);
            masters.Add(new AlgResultMasterModel { Id = id, ImgFileType = ViewResultAlgType.POI_XYZ, ImgFile = image, ResultCode = -1 });
            return image;
        }

        internal void AddFov(int id, int? resultCode, params string[] payloads)
        {
            masters.Add(new AlgResultMasterModel { Id = id, ImgFileType = ViewResultAlgType.FOV, ResultCode = resultCode });
            details.Add(id, payloads.Select((payload, index) => WriteDetail(id, $"fov-{id}-{index}", payload)).ToList());
        }

        private DetailCommonModel WriteDetail(int masterId, string name, string json)
        {
            string path = Path.Combine(directory.FullName, name + ".json");
            File.WriteAllText(path, json);
            return new() { PId = masterId, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }) };
        }

        public void Dispose()
        {
            ScopedProcessBatch.Delete(directory);
        }
    }
}
