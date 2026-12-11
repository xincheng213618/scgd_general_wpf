using CsvHelper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Process.POI;
using ProjectARVRPro.Process.Uniformity;
using ProjectARVRPro.Process.W255;
using ProjectARVRPro.Recipe;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ProjectARVRPro.Tests;

public sealed class ProjectARVRResultCsvExporterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoryCsvUsesRgbCrossSummaryForMissingRows(bool replayStep)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectARVRPro-RgbHistoryCsv-");
        string path = Path.Combine(directory.FullName, "history.csv");
        try
        {
            RgbCrossPoint summaryPoint = new()
            {
                Id = "P1",
                Comparisons = new()
                {
                    ["R-G"] = new() { Value = 1.5, JudgedValue = 2, Judgment = "PASS" },
                    ["B-G"] = new() { Value = 3.12345, Judgment = "MEASURED" }
                }
            };
            RgbCrossPoint missingPoint = new()
            {
                Id = "P2",
                Comparisons = new()
                {
                    ["R-G"] = new() { Judgment = "INVALID" },
                    ["B-G"] = new() { Value = 4.25, Judgment = "FAIL" }
                }
            };
            var summary = new ObjectiveTestResult
            {
                DynamicRgbCrossResults = new()
                {
                    ["Screen"] = new() { ExportName = "RgbCross", AppliedRecipe = new RecipeBase(1, 4), Points = [summaryPoint, missingPoint] }
                }
            };
            var step = new ProjectARVRReuslt
            {
                ViewResultJson = """{"ExportName":"Screen","AppliedRecipe":{"Min":0,"Max":8},"Points":[{"Id":"P1","Comparisons":{"R-G":{"JudgedValue":6,"Judgment":"PASS"},"B-G":{"JudgedValue":7,"Judgment":"PASS"}}}]}"""
            };
            ResultProcessResolver.Capture(step, new RgbCrossProcess());

            ProjectARVRResultCsvExporter.ExportHistoryCsv(replayStep ? [step] : [], summary, path);

            Assert.Equal(new[]
            {
                ProjectARVRResultCsvExporter.Header,
                replayStep ? "Screen,P1_R-G,6.000,px,0,8,PASS" : "Screen,P1_R-G,2.000,px,1,4,PASS",
                replayStep ? "Screen,P1_B-G,7.000,px,0,8,PASS" : "Screen,P1_B-G,3.123,px,1,4,MEASURED",
                "Screen,P2_R-G,,px,1,4,INVALID",
                "Screen,P2_B-G,4.250,px,1,4,FAIL"
            }, File.ReadAllLines(path));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public async Task AutomaticCsvPublishesSameSnAndSecondInSeparateFiles()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectARVRPro-AutoCsv-");
        string fileName = ProjectARVRResultCsvExporter.BuildFileName("sameSN", new DateTime(2026, 11, 28, 16, 0, 0));
        string path = Path.Combine(directory.FullName, fileName);
        try
        {
            var summary = new ObjectiveTestResult { W255TestResult = new() { LuminanceUniformity = PercentageUniformity() } };
            string original = ARVRWindow.WriteAutomaticResultCsv(path, summary, false, () => []);
            Assert.Equal(path, original);
            byte[] originalBytes = File.ReadAllBytes(original);

            var step = new ProjectARVRReuslt { ViewResultJson = """{"OptCenterRotation":{"Name":"Distance","Value":23}}""" };
            ResultProcessResolver.Capture(step, new OpticCenterProcess { Config = new() { Key = "ScreenA" } });
            string[] exports = await Task.WhenAll(
                Task.Run(() => ARVRWindow.WriteAutomaticResultCsv(path, summary, false, () => [step])),
                Task.Run(() => ARVRWindow.WriteAutomaticResultCsv(path, summary, true,
                    () => throw new InvalidOperationException("Legacy output should not query flow results."))));

            Assert.Equal(3, Directory.GetFiles(directory.FullName).Length);
            Assert.Equal(2, exports.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.DoesNotContain(path, exports);
            Assert.Equal(originalBytes, File.ReadAllBytes(original));
            Assert.Contains("W255,PercentUniformity,87.5,", File.ReadAllText(original));
            Assert.Contains("ScreenA,Distance,23,", File.ReadAllText(exports[0]));
            Assert.Contains("TotalResultString", File.ReadAllText(exports[1]));
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData("fixed", false)]
    [InlineData("fixed", true)]
    [InlineData("keyed", false)]
    [InlineData("keyed", true)]
    [InlineData("yw", false)]
    [InlineData("yw", true)]
    public void StandardStepCsvUsesSavedUniformityUnitsWithTextAndGzipSnapshots(string kind, bool streaming)
    {
        var luminance = PercentageUniformity();
        var decimalColor = new ObjectiveTestItem { Name = "DecimalColor", Value = 0.0125, UpLimit = 0.02, Unit = "" };
        var unrelated = new ObjectiveTestItem { Name = "Unrelated", Value = 0.875, LowLimit = 0.75, UpLimit = 0.9, Unit = "%" };
        (IProcess Process, object Data) fixture = kind switch
        {
            "fixed" => (new White255Process { Config = new() { LuminanceUniformityDisplayFormat = UniformityDisplayFormat.Decimal } },
                new W255TestResult { LuminanceUniformity = luminance, ColorUniformity = decimalColor, CenterLunimance = unrelated }),
            "keyed" => (new LuminanceChromaticityProcess(), new LuminanceChromaticityTestResult
            {
                LuminanceUniformity = luminance,
                ColorUniformity = new() { Name = "PercentColor", Value = 0.0125, UpLimit = 0.02, Unit = "%", TestValue = "1.25000" },
                CenterLuminance = unrelated,
            }),
            "yw" => (new LuminanceChromaticityYWProcess(), new LuminanceChromaticityYWTestResult
            {
                LuminanceUniformity12X7 = luminance,
                LuminanceUniformity8X7 = new() { Name = "ZeroUniformity", Value = 0, UpLimit = 0.5, Unit = "%" },
                ColorUniformity12X7 = decimalColor,
                AverageLuminance12X7 = unrelated,
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        string snapshot = JsonConvert.SerializeObject(fixture.Data);
        var result = new ProjectARVRReuslt();
        ResultProcessResolver.Capture(result, fixture.Process);
        using var text = streaming ? ResultJsonPayloadStorage.OpenGzipText(ResultJsonPayloadStorage.Compress(snapshot)!, false) : null;
        result.CsvJsonReader = text;
        result.ViewResultJson = streaming ? null : snapshot;

        var rows = new ProjectARVRResultCsvExporter.FlowCsvReader([fixture.Process]).CollectRows([result]);
        AssertRow("PercentUniformity", "87.5", "75", "90", "%", "87.5000%");
        AssertRow("Unrelated", "0.875", "0.75", "0.9", "%", "0.875");
        if (kind == "keyed")
            AssertRow("PercentColor", "1.25", "0", "2", "%", "1.25000");
        else
            AssertRow("DecimalColor", "0.0125", "0", "0.02", "", "0.0125");
        if (kind == "yw")
            AssertRow("ZeroUniformity", "0", "0", "50", "%", "0");

        var customerRow = Assert.Single(ObjectiveTestCsvRowCollector.FromObject(fixture.Data, "Customer"), row => row.TestItem == "PercentUniformity");
        Assert.Equal(("0.875", "0.75", "0.9"), (customerRow.TestValue, customerRow.LowerLimit, customerRow.UpperLimit));

        void AssertRow(string item, string value, string lower, string upper, string unit, string metricValue)
        {
            var row = Assert.Single(rows, candidate => candidate.TestItem == item);
            Assert.Equal((value, lower, upper, unit, metricValue, "pass"),
                (row.TestValue, row.LowerLimit, row.UpperLimit, row.Unit, row.MetricValue, row.TestResult));
        }
    }

    [Fact]
    public void StandardAggregateExportAppliesSavedUniformityUnitsAndBuiltInLuxKeepsItsScale()
    {
        var result = new ObjectiveTestResult
        {
            W255TestResult = new() { LuminanceUniformity = PercentageUniformity() },
            LuminanceChromaticityTestResults = new() { ["Panel"] = new() { ColorUniformity = PercentageUniformity() } },
            LuminanceChromaticityYWTestResults = new() { ["YW"] = new() { LuminanceUniformity8X7 = PercentageUniformity() } },
        };
        DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-uniformity-csv-");
        string path = Path.Combine(directory.FullName, "result.csv");
        try
        {
            path = ARVRWindow.WriteAutomaticResultCsv(path, result, useLegacyOutput: false, () => []);
            var standard = File.ReadAllLines(path);
            ObjectiveTestResultCsvExporter.WriteCsv(result, path);
            var customer = File.ReadAllLines(path);

            foreach (string screen in new[] { "W255", "Panel", "YW" })
            {
                Assert.Contains($"{screen},PercentUniformity,87.5,%,75,90,pass", standard);
                Assert.Contains($"{screen},PercentUniformity,0.875,%,0.75,0.9,pass", customer);
            }
            Assert.Equal(0.875, result.W255TestResult.LuminanceUniformity.Value);
            Assert.Equal(0.75, result.W255TestResult.LuminanceUniformity.LowLimit);
            Assert.Contains(ObjectiveTestResultMetricCollector.Collect(result), metric =>
                metric.Header == "W255_PercentUniformity" && metric.Value == "87.5000%");
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    private static ObjectiveTestItem PercentageUniformity() => new()
    {
        Name = "PercentUniformity", Value = 0.875, LowLimit = 0.75, UpLimit = 0.9, Unit = "%", TestValue = "87.5000%",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void W255StandardExportKeepsHistoricalMeasurementsAndOmitsDefaultAngle(bool streaming)
    {
        const string snapshot = """
            {
                "HorizontalFieldOfViewAngle":{"Value":24},
                "VerticalFieldOfViewAngle":{"Value":0,"TestValue":"0"},
                "DiagonalFieldOfViewAngle":{"Name":"Diagonal_Field_of_View_Angle","Unit":"degree","Value":0,"LowLimit":0,"UpLimit":0,"TestValue":null},
                "CenterCorrelatedColorTemperature":{"Value":6500,"TestValue":"6500 K"}
            }
            """;
        var process = new White255Process();
        var result = new ProjectARVRReuslt();
        ResultProcessResolver.Capture(result, process);
        using var text = streaming ? ResultJsonPayloadStorage.OpenGzipText(ResultJsonPayloadStorage.Compress(snapshot)!, false) : null;
        result.CsvJsonReader = text;
        result.ViewResultJson = streaming ? null : snapshot;

        var rows = new ProjectARVRResultCsvExporter.FlowCsvReader([process]).CollectRows([result]);
        Assert.Contains(rows, row => row.TestItem == "Horizontal_Field_Of_View_Angle" && row.TestValue == "24" && row.Unit == "degree");
        Assert.Contains(rows, row => row.TestItem == "Vertical_Field of_View_Angle" && row.TestValue == "0" && row.Unit == "degree");
        Assert.DoesNotContain(rows, row => row.TestItem == "Diagonal_Field_of_View_Angle");
        Assert.Contains(rows, row => row.TestItem == "Center_Correlated_Color_Temperature" && row.TestValue == "6500");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedStandardCsvExportDoesNotPublishPartialRows(bool hasPreviousReport)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectARVRPro-StandardCsv-");
        string path = Path.Combine(directory.FullName, "TestResults_A_20261128_160000_.csv");
        byte[] previous = Encoding.UTF8.GetBytes(ProjectARVRResultCsvExporter.Header + "\r\nWhite,Original,1,nit,0,2,PASS\r\n");

        try
        {
            if (hasPreviousReport)
                File.WriteAllBytes(path, previous);

            Assert.Throws<InvalidDataException>(() => ProjectARVRResultCsvExporter.ExportRows(FailingRows(), path));

            if (hasPreviousReport)
            {
                Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(directory.FullName)));
                Assert.Equal(previous, File.ReadAllBytes(path));
            }
            else
            {
                Assert.Empty(Directory.EnumerateFiles(directory.FullName));
            }
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }

        static IEnumerable<ObjectiveTestCsvRow> FailingRows()
        {
            yield return new ObjectiveTestCsvRow("White", "New", "1.2", "1.2", "nit", "0", "2", "PASS");
            throw new InvalidDataException("Synthetic CSV source failed after the first row.");
        }
    }

    [Theory]
    [InlineData(" /* comment */ // end", false, false, true)]
    [InlineData(" null", false, false, false)]
    [InlineData("", true, true, true)]
    [InlineData("", true, false, false)]
    public void GzipCsvParserMatchesStringParserForCommentsExtraContentAndBom(
        string suffix, bool utf16, bool detectBom, bool hasMetrics)
    {
        const string json = """{"OptCenterRotation":{"Name":"OptCenterRotation","Value":1.25}}""";
        byte[] bytes;
        if (utf16)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(Encoding.Unicode.GetPreamble());
                gzip.Write(Encoding.Unicode.GetBytes(json + suffix));
            }
            bytes = output.ToArray();
        }
        else
        {
            bytes = ResultJsonPayloadStorage.Compress("\uFEFF" + json + suffix)!;
        }

        var expected = ObjectiveTestCsvRowCollector.FromJson<OpticCenterTestResult>(
            ResultJsonPayloadStorage.Decompress(bytes, detectBom), "Center");
        using var text = ResultJsonPayloadStorage.OpenGzipText(bytes, detectBom);
        var actual = ObjectiveTestCsvRowCollector.FromReader<OpticCenterTestResult>(text, "Center");
        Assert.Equal(expected, actual);
        Assert.Equal(hasMetrics, actual.Count > 0);
    }

    [Fact]
    public void StreamingCsvChecksCorruptGzipTailEvenWhenJsonFailsFirst()
    {
        byte[] payload = ResultJsonPayloadStorage.Compress("!" + new string(' ', 80 * 1024))!;
        payload[^8] ^= 0x80;

        using var text = ResultJsonPayloadStorage.OpenGzipText(payload, false);
        Assert.Throws<InvalidDataException>(() =>
            ObjectiveTestCsvRowCollector.FromReader<OpticCenterTestResult>(text, "Center"));
    }

    [Fact]
    public void CsvResolverReusesOnlySuccessfullyRestoredExactSnapshots()
    {
        var template = new PoiDynamicProcess();
        var snapshots = new Dictionary<(string ProcessType, string? ConfigJson), IProcess>();
        string exactType = typeof(PoiDynamicProcess).FullName!;
        const string firstConfig = """{"Name":"First"}""";

        IProcess? Resolve(string type, string config) => ResultProcessResolver.ResolveSavedForCsv(
            new ProjectARVRReuslt { ProcessTypeFullName = type, ProcessConfigJson = config }, [template], snapshots);

        var first = Assert.IsType<PoiDynamicProcess>(Resolve(exactType, firstConfig));
        var second = Assert.IsType<PoiDynamicProcess>(Resolve(exactType, """{"Name":"Second"}"""));
        Assert.NotSame(template, first);
        Assert.Equal("First", first.Config.Name);
        Assert.Equal("Second", second.Config.Name);
        Assert.Same(first, Resolve(exactType, firstConfig));

        const string malformed = "{invalid";
        Assert.Null(Resolve(exactType, malformed));
        Assert.DoesNotContain((exactType, malformed), snapshots.Keys);
        string oldType = $"Legacy.{nameof(PoiDynamicProcess)}";
        Assert.NotSame(Resolve(oldType, firstConfig), Resolve(oldType, firstConfig));
        Assert.Equal(2, snapshots.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StandardCsv_KeepsSevenColumnsForCustomNamesAndDecimalValues(bool useSnapshot)
    {
        const string screen = "Near, \"left\"";
        const string itemName = "Brightness\r\ncenter";
        const string unit = "cd/m², corrected";
        const string poiName = "P, \"one\"";
        ObjectiveTestItem[] items =
        [
            new() { Name = itemName, Value = 1.25, LowLimit = 0.5, UpLimit = 2.75, Unit = unit }
        ];
        PoixyuvData[] points = [new() { Name = poiName, Y = 0, x = 0.25, y = 0.5, u = 0.125, v = 0.75 }];
        string path = Path.Combine(Path.GetTempPath(), $"arvr-standard-{Guid.NewGuid():N}.csv");
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            if (useSnapshot)
            {
                var rows = ObjectiveTestCsvRowCollector.FromJson<ObjectiveTestItem[]>(JsonConvert.SerializeObject(items), screen)
                    .Concat(ObjectiveTestCsvRowCollector.FromJson<PoixyuvData[]>(JsonConvert.SerializeObject(points), screen));
                ProjectARVRResultCsvExporter.ExportRows(rows, path);
            }
            else
            {
                var aggregate = new ObjectiveTestResult();
                aggregate.DynamicTestResults[screen] = new(items);
                aggregate.DynamicPoixyuvDatas[screen] = new(points);
                path = ARVRWindow.WriteAutomaticResultCsv(path, aggregate, useLegacyOutput: false, () => []);
            }

            using var csv = new CsvParser(File.OpenText(path), CultureInfo.InvariantCulture);
            Assert.True(csv.Read());
            Assert.Equal(ProjectARVRResultCsvExporter.Header.Split(','), csv.Record);
            Assert.True(csv.Read());
            Assert.Equal([screen, itemName, "1.25", unit, "0.5", "2.75", "pass"], csv.Record!);
            Assert.True(csv.Read());
            Assert.Equal([screen, $"{poiName}(Lv)", "0", "cd/m2", "0", "0", "None"], csv.Record!);
            Assert.True(csv.Read());
            Assert.Equal([screen, $"{poiName}(Cx)", "0.25", "None", "0", "0", "None"], csv.Record!);
            Assert.True(csv.Read());
            Assert.Equal([screen, $"{poiName}(Cy)", "0.5", "None", "0", "0", "None"], csv.Record!);
            Assert.True(csv.Read());
            Assert.Equal([screen, $"{poiName}(u')", "0.125", "None", "0", "0", "None"], csv.Record!);
            Assert.True(csv.Read());
            Assert.Equal([screen, $"{poiName}(v')", "0.75", "None", "0", "0", "None"], csv.Record!);
            Assert.False(csv.Read());
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("{}", "Optical_Center")]
    [InlineData("{\"Key\":\" Center_A \"}", "Center_A")]
    [InlineData("{\"Key\":\"  \"}", "Optical_Center")]
    public void OpticCenterOutputKeyStaysConsistentAcrossSnapshotCsvMetricsAndReportLookup(string configJson, string expectedKey)
    {
        var process = new OpticCenterProcess();
        process.SetProcessConfig(configJson);
        var center = new OpticCenterTestResult
        {
            Key = process.Config.GetOutputKey(),
            OptCenterRotation = new() { Name = "OptCenterRotation", Value = 1 }
        };
        var snapshot = JObject.FromObject(center);
        if (configJson == "{}") snapshot.Remove("Key"); // Old result snapshots have no output-key field.
        var result = new ProjectARVRReuslt { ViewResultJson = snapshot.ToString() };
        ResultProcessResolver.Capture(result, process);
        process.Config.Key = "ChangedLater";
        IProcess restored = Assert.IsType<OpticCenterProcess>(ResultProcessResolver.Resolve(result, [process], []));
        Assert.Equal(expectedKey, Assert.Single(restored.GetObjectiveCsvRows(result)).TestScreen);

        var aggregate = new ObjectiveTestResult { OpticCenterTestResult = JsonConvert.DeserializeObject<OpticCenterTestResult>(result.ViewResultJson)! };
        aggregate = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(aggregate))!;
        ObjectiveTestResultMetric metric = Assert.Single(ObjectiveTestResultMetricCollector.Collect(aggregate));
        Assert.Equal(expectedKey + ObjectiveTestResultMetricCollector.KeySeparator + "OptCenterRotation", metric.Key);
        Assert.Equal(1, new ObjectiveTestResultValueResolver(aggregate).Find(expectedKey, "OptCenterRotation")!.Value);

        string path = Path.Combine(Path.GetTempPath(), $"arvr-standard-{Guid.NewGuid():N}.csv");
        try
        {
            path = ARVRWindow.WriteAutomaticResultCsv(path, aggregate, useLegacyOutput: false, () => []);
            string row = Assert.Single(File.ReadAllLines(path).Skip(1));
            Assert.StartsWith(expectedKey + ",OptCenterRotation,", row, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("SN-123", "TestResults_SN-123_20261023_190236_.csv")]
    [InlineData("P5QD0L??GLJ002Q", "TestResults_P5QD0L__GLJ002Q_20261023_190236_.csv")]
    public void ProductSerialNumberIsFormattedOnlyForTheOutputFile(string serialNumber, string expected)
    {
        string directory = Path.Combine(Path.GetTempPath(), "ArvrSerialNumberExport", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string name = ProjectARVRResultCsvExporter.BuildFileName(serialNumber, new DateTime(2026, 10, 23, 19, 2, 36));
            string path = Path.Combine(directory, name);
            var row = new ObjectiveTestCsvRow(serialNumber, "Luminance", "1", "1", "nit", "0", "0", "PASS");

            ProjectARVRResultCsvExporter.ExportRows([row], path);

            Assert.Equal(expected, name);
            Assert.True(File.Exists(path));
            Assert.Contains(serialNumber, File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }
}
