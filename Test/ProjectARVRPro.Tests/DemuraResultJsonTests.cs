using ColorVision.Engine;
using ColorVision.SocketProtocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.IntegrationDemo;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Demura;
using SqlSugar;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace ProjectARVRPro.Tests;

public class DemuraResultJsonTests
{
    // CSV delivery must not inherit the tool/burning requirements, including when loading old configs.
    [Fact]
    public void CsvOnlyDefaultsOnAndFullProcessingCanBeRestoredExplicitly()
    {
        var process = new DemuraProcess();
        Assert.True(process.Config.ReturnCsvOnly);
        process.SetProcessConfig("""{"PrepareDemuraTool":true,"BurnAfterGenerate":true}""");
        Assert.True(process.Config.ReturnCsvOnly);

        process.Config.ReturnCsvOnly = false;
        var restored = new DemuraProcess();
        restored.SetProcessConfig(JsonConvert.SerializeObject(process.Config));
        Assert.False(restored.Config.ReturnCsvOnly);
        Assert.True(restored.Config.PrepareDemuraTool);
        Assert.True(restored.Config.BurnAfterGenerate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CsvOnlyRequiresOnlyTheW128File(bool fileExists)
    {
        var process = new DemuraProcess();
        process.Config.RequireMergedBin = true;
        var view = new DemuraViewTestResult
        {
            W128 = new DemuraCsvFileResult { SourceExists = fileExists, ValueCount = 1 }
        };

        process.RebuildItems(view);

        ObjectiveTestItem item = Assert.Single(view.Items);
        Assert.Equal("W128FileExists", item.Name);
        Assert.Equal(fileExists, item.TestResult);
    }

    [Fact]
    public void FullProcessingRetainsW255ToolAndBurnRequirements()
    {
        var process = new DemuraProcess();
        process.Config.ReturnCsvOnly = false;
        var view = new DemuraViewTestResult
        {
            W128 = new DemuraCsvFileResult { SourceExists = true, ValueCount = 640 * 480 }
        };

        process.RebuildItems(view);

        Assert.False(Assert.Single(view.Items, item => item.Name == "W255FileExists").TestResult);
        Assert.False(Assert.Single(view.Items, item => item.Name == "DemuraToolPrepared").TestResult);
        Assert.False(Assert.Single(view.Items, item => item.Name == "DemuraBurnSendFile").TestResult);
    }

    [Theory]
    [InlineData(null, true, false, false, false)]
    [InlineData("  ", true, false, false, false)]
    [InlineData("DemuraStatic.bin", true, false, false, false)]
    [InlineData("DemuraMerged.bin", true, false, false, false)]
    [InlineData(".\\demuradynamic.bin", true, false, false, false)]
    [InlineData("DemuraDynamic.bin", true, false, true, false)]
    [InlineData(null, true, true, false, true)]
    [InlineData(null, false, false, false, true)]
    [InlineData("External\\DemuraDynamic.bin", true, false, false, true)]
    [InlineData("External\\DemuraDynamic.bin", true, false, true, true)]
    public void SelectBurnSourceRequiresCurrentBuiltInBinWhenGenerationWasRequested(
        string? configuredSource, bool generateBin, bool generationSucceeded, bool absolute, bool allowed)
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("cv-demura-bin-choice-");
        DirectoryInfo external = files.CreateSubdirectory("External");
        var view = new DemuraViewTestResult
        {
            WorkDirectory = files.FullName,
            StaticBinFile = Path.Combine(files.FullName, "DemuraStatic.bin"),
            DynamicBinFile = Path.Combine(files.FullName, "DemuraDynamic.bin"),
            MergedBinFile = Path.Combine(files.FullName, "DemuraMerged.bin"),
            BinGenerated = generationSucceeded
        };
        string customFile = Path.Combine(external.FullName, "DemuraDynamic.bin");
        var process = new DemuraProcess();
        process.Config.GenerateBinWithDll = generateBin;
        if (configuredSource != null)
            process.Config.BurnSourceBinName = absolute ? Path.Combine(files.FullName, configuredSource) : configuredSource;

        string[] inputFiles = [view.StaticBinFile, view.DynamicBinFile, view.MergedBinFile, customFile];
        try
        {
            foreach (string inputFile in inputFiles)
                File.WriteAllText(inputFile, inputFile);

            Assert.Equal(allowed, process.TrySelectBurnSource(view, process.Config.GenerateBinWithDll, null));
            if (allowed)
            {
                Assert.Equal(configuredSource == null ? view.DynamicBinFile : customFile, view.BurnSourceFile);
                Assert.Empty(view.BurnMessage);
            }
            else
            {
                Assert.Empty(view.BurnSourceFile);
                Assert.Contains("本轮Demura bin生成未成功", view.BurnMessage);
                Assert.False(view.BurnSucceeded);
            }

            Assert.All(inputFiles, file => Assert.Equal(file, File.ReadAllText(file)));
        }
        finally
        {
            foreach (string inputFile in inputFiles) File.Delete(inputFile);
            external.Delete();
            files.Delete();
        }
    }

    [Theory]
    [InlineData("NaN", true, false, true, false)]
    [InlineData("Infinity", false, false, true, false)]
    [InlineData("-Infinity", true, false, false, false)]
    [InlineData("1e999", false, false, true, false)]
    [InlineData("0", true, false, true, true)]
    [InlineData("1e39", true, false, true, true)]
    [InlineData("NaN", true, true, true, true)]
    [InlineData("1e39", true, true, true, true)]
    public async Task ExecuteRejectsNonfiniteDemuraPixelsOnlyInFullMode(
        string pixel, bool useW128, bool csvOnly, bool validateInputSize, bool expectedPass)
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("cv-demura-pixels-");
        string w128 = Path.Combine(files.FullName, "W128.csv");
        string w255 = Path.Combine(files.FullName, "W255.csv");
        string source = $"1,{pixel}\r\n";
        const int batchId = 41;

        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(files.FullName, "results.db")};Pooling=False",
            DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute
        });

        try
        {
            await File.WriteAllTextAsync(w128, useW128 ? source : "2,3\r\n");
            await File.WriteAllTextAsync(w255, useW128 ? "2,3\r\n" : source);
            using (var database = Open())
            {
                database.CodeFirst.InitTables(typeof(MeasureResultImgModel), typeof(AlgResultMasterModel), typeof(AlgResultImageModel));
                database.Insertable(new[] { w128, w255 }.Select(file => new AlgResultMasterModel
                {
                    BatchId = batchId,
                    ImgFileType = ViewResultAlgType.ImageConvert,
                    ResultImagFile = file,
                    CreateDate = DateTime.Now
                }).ToList()).ExecuteCommand();
            }

            var context = new IProcessExecutionContext(Open)
            {
                Batch = new MeasureBatchModel { Id = batchId },
                Result = new ProjectARVRReuslt { Result = true },
                ObjectiveTestResult = new ObjectiveTestResult { TotalResult = true }
            };
            var process = new DemuraProcess();
            process.Config.ReturnCsvOnly = csvOnly;
            process.Config.ValidateInputSize = validateInputSize;
            process.Config.PrepareDemuraTool = false;
            process.Config.BurnAfterGenerate = false;
            process.Config.InputWidth = 2;
            process.Config.InputHeight = 1;

            Assert.True(await process.Execute(context));
            Assert.Equal(expectedPass, context.Result.Result);
            var snapshot = Assert.IsType<DemuraViewTestResult>(
                JsonConvert.DeserializeObject<DemuraViewTestResult>(context.Result.ViewResultJson!));
            if (!expectedPass)
            {
                string gray = useW128 ? "W128" : "W255";
                Assert.Contains(gray, context.Result.Msg);
                Assert.Contains("非有限", context.Result.Msg);
                Assert.Contains(pixel, context.Result.Msg);
                Assert.False(Assert.Single(snapshot.Items, item => item.Name == "DemuraCsvPixelsFinite").TestResult);
                Assert.All(snapshot.Items, item => Assert.True(double.IsFinite(item.Value)));
            }
            else if (csvOnly)
            {
                Assert.Equal(source, context.ObjectiveTestResult.DemuraTestResults[process.Config.Name].Data);
                Assert.Equal(source, snapshot.Data);
            }
        }
        finally
        {
            foreach (FileInfo file in files.EnumerateFiles()) file.Delete();
            files.Delete();
        }
    }

    [Theory]
    [InlineData("1e200", 1e-200, true)]
    [InlineData("1e39", 1d, false)]
    [InlineData("-1e39", 1d, true)]
    [InlineData("1e38", 0.1d, false)]
    public void RejectsUnrepresentableCalibratedCsvAndPreservesBothPreviousFiles(string pixel, double exposure, bool useW128)
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("cv-demura-calibration-");
        string w128 = Path.Combine(files.FullName, "W128.csv");
        string w255 = Path.Combine(files.FullName, "W255.csv");
        string g128 = Path.Combine(files.FullName, "G128.csv");
        string g255 = Path.Combine(files.FullName, "G255.csv");
        string badInput = $"0\r\n{pixel}\r\n";

        try
        {
            File.WriteAllText(w128, useW128 ? badInput : "4,5\r\n");
            File.WriteAllText(w255, useW128 ? "4,5\r\n" : badInput);
            File.WriteAllText(g128, "2,3\r\n");
            File.WriteAllText(g255, "6,7\r\n");
            var result = new DemuraViewTestResult();
            result.W128.SourceFile = w128;
            result.W128.ExposureTime = useW128 ? exposure : 1;
            result.W255.SourceFile = w255;
            result.W255.ExposureTime = useW128 ? 1 : exposure;

            Assert.False(DemuraProcess.TryPrepareCalibratedCsv(result, files.FullName, null));
            Assert.Contains(useW128 ? "W128" : "W255", result.Message);
            Assert.Contains("第 2 行", result.Message);
            Assert.Contains(pixel, result.Message);
            Assert.Empty(result.W128.PreparedFile);
            Assert.Empty(result.W255.PreparedFile);
            Assert.Equal("2,3\r\n", File.ReadAllText(g128));
            Assert.Equal("6,7\r\n", File.ReadAllText(g255));
            Assert.Equal(4, files.EnumerateFiles().Count());
        }
        finally
        {
            foreach (FileInfo file in files.EnumerateFiles()) file.Delete();
            files.Delete();
        }
    }

    [Fact]
    public void PrepareCalibratedCsvRetainsExposureAndGeneratorRounding()
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("cv-demura-calibration-valid-");
        var result = new DemuraViewTestResult();
        result.W128.SourceFile = Path.Combine(files.FullName, "W128.csv");
        result.W128.ExposureTime = 10;
        result.W255.SourceFile = Path.Combine(files.FullName, "W255.csv");

        try
        {
            File.WriteAllText(result.W128.SourceFile, "80;2.5\t-10,0,1e39\r\n");
            File.WriteAllText(result.W255.SourceFile, "3.40282355e38,1e-99\r\n");

            Assert.True(DemuraProcess.TryPrepareCalibratedCsv(result, files.FullName, null));

            Assert.Equal("8;0.25\t-1,0,9.9999999999999998E+37", File.ReadLines(result.W128.PreparedFile).Single());
            var finite = File.ReadLines(result.W255.PreparedFile).Single().Split(',');
            Assert.Equal("3.4028235499999999E+38", finite[0]);
            Assert.True(double.Parse(finite[0], CultureInfo.InvariantCulture) > float.MaxValue);
            Assert.Equal(float.MaxValue, float.Parse(finite[0], CultureInfo.InvariantCulture));
            Assert.Equal(0f, float.Parse(finite[1], CultureInfo.InvariantCulture));
        }
        finally
        {
            foreach (FileInfo file in files.EnumerateFiles()) file.Delete();
            files.Delete();
        }
    }

    [Fact]
    public void PrepareCalibratedCsvPreservesNonNumericTextDelimitersAndOutputEncoding()
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("cv-demura-calibration-encoding-");
        try
        {
            var result = new DemuraViewTestResult();
            result.W128.SourceFile = Path.Combine(files.FullName, "W128.csv");
            result.W128.ExposureTime = 10;
            result.W255.SourceFile = Path.Combine(files.FullName, "W255.csv");
            File.WriteAllText(result.W128.SourceFile, "RGB128:-40e0;A-9 xyz3_4, 2.50, +1.000E+02, １２ 😀\n\n-0", new UTF8Encoding(true));
            File.WriteAllText(result.W255.SourceFile, "\t+6e0");

            Assert.True(DemuraProcess.TryPrepareCalibratedCsv(result, files.FullName, null));

            string expected = string.Join(Environment.NewLine, "RGB128:-4;A-9 xyz3_4, 0.25, 10, １２ 😀", "", "-0", "");
            Assert.Equal(Encoding.UTF8.GetBytes(expected), File.ReadAllBytes(result.W128.PreparedFile));
            Assert.Equal(Encoding.UTF8.GetBytes("\t6" + Environment.NewLine), File.ReadAllBytes(result.W255.PreparedFile));
        }
        finally
        {
            foreach (FileInfo file in files.EnumerateFiles()) file.Delete();
            files.Delete();
        }
    }

    [Fact]
    public async Task CsvOnlyFlowFailureDoesNotRunPgPowerOffCleanup()
    {
        var process = new DemuraProcess();
        var ctx = new IProcessExecutionContext
        {
            Result = new ProjectARVRReuslt { Msg = "采集失败" },
            ObjectiveTestResult = new ObjectiveTestResult()
        };

        Assert.False(await process.ExecuteFailure(ctx));
        Assert.False(ctx.Result.Result);
        Assert.False(ctx.ObjectiveTestResult.TotalResult);
        Assert.Equal("采集失败", ctx.Result.Msg);
        Assert.Equal("采集失败", ctx.ObjectiveTestResult.Msg);
    }

    // Protect the external file contract, including large text and JSON escaping.
    [Fact]
    public async Task W128Source_RoundTripsLargeFileAsFileNameAndDataOnly()
    {
        string path = Path.Combine(Path.GetTempPath(), $"Demura-W128-{Guid.NewGuid():N}.cvraw");
        string row = string.Join(",", Enumerable.Repeat("1890.1234", 640)) + "\r\n";
        string content = "\"W128\" \\ 文本 {[]}\r\n" + string.Concat(Enumerable.Repeat(row, 480));
        try
        {
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(true));
            DemuraTestResult? file = await DemuraProcess.ReadW128FileAsync(new DemuraCsvFileResult
            {
                SourceFile = path,
                SourceExists = true,
                PreparedFile = Path.Combine(Path.GetTempPath(), "G128.csv")
            });
            Assert.NotNull(file);
            Assert.Equal(Path.GetFileName(path), file.FileName);
            Assert.Equal(content, file.Data);

            var objective = new ObjectiveTestResult();
            objective.DemuraTestResults["Demura"] = file;
            objective.DemuraTestResults["DemuraOther"] = new DemuraTestResult { FileName = "other_W128.csv", Data = "3,4\n" };
            string json = JsonConvert.SerializeObject(new SocketResponse
            {
                EventName = "ProjectARVRResult",
                Data = objective
            });
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var reader = new JsonStreamMessageReader(stream);
            Assert.Equal(json, await reader.ReadMessageAsync());
            var root = JObject.Parse(json);
            var payload = Assert.IsType<JObject>(root["Data"]?["DemuraTestResults"]?["Demura"]);
            Assert.Equal(new[] { "FileName", "Data" }, payload.Properties().Select(property => property.Name));
            Assert.Equal(content, payload["Data"]?.Value<string>());
            ObjectiveTestResult? restored = root["Data"]?.ToObject<ObjectiveTestResult>();
            Assert.NotNull(restored);
            Assert.Equal(2, restored.DemuraTestResults.Count);
            Assert.Equal(file.FileName, restored.DemuraTestResults["Demura"].FileName);
            Assert.Equal(content, restored.DemuraTestResults["Demura"].Data);
            Assert.Equal("3,4\n", restored.DemuraTestResults["DemuraOther"].Data);
            Assert.True(restored?.TotalResult);
            Assert.Empty(ObjectiveTestResultMetricCollector.Collect(objective));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task W128Source_MissingFileHasNoPayload()
    {
        Assert.Null(await DemuraProcess.ReadW128FileAsync(new DemuraCsvFileResult()));
    }

    [Fact]
    public async Task W128Source_ReadFailureDoesNotReturnPartialFile()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await Assert.ThrowsAsync<IOException>(() => DemuraProcess.ReadW128FileAsync(new DemuraCsvFileResult
            {
                SourceFile = path,
                SourceExists = true
            }));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // UTF-8 characters, escapes and framing state must survive every possible byte boundary.
    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public async Task JsonStreamReader_PreservesSplitStringsAndFollowingMessages(int readSize)
    {
        string first = JsonConvert.SerializeObject(new DemuraTestResult
        {
            FileName = "W128_亮度.cvraw",
            Data = "1,2\r\n\"value } {\" \\ 亮度"
        });
        const string second = "{\"EventName\":\"Next\"}";
        using var stream = new FragmentedStream(Encoding.UTF8.GetBytes(" \r\n" + first + " \n" + second), readSize);
        var reader = new JsonStreamMessageReader(stream);

        Assert.Equal(first, await reader.ReadMessageAsync());
        Assert.Equal(second, await reader.ReadMessageAsync());
        Assert.Null(await reader.ReadMessageAsync());
    }

    // Moving diagnostic fields to the view type must preserve historical flat snapshots and CSV rows.
    [Fact]
    public void HistoricalViewJson_RetainsDiagnosticsAndObjectiveCsv()
    {
        const string json = """
            {"W128":{"SourceFile":"W128_Y.cvraw","SourceExists":true,"ValueCount":307200},
             "Items":[{"Name":"W128FileExists","Value":1,"LowLimit":1,"UpLimit":1}],
             "ToolDirectory":"DemuraTool","BurnSucceeded":true}
            """;
        DemuraViewTestResult? view = JsonConvert.DeserializeObject<DemuraViewTestResult>(json);
        Assert.NotNull(view);
        Assert.Equal(307200, view.W128.ValueCount);
        Assert.Equal("DemuraTool", view.ToolDirectory);
        Assert.True(view.BurnSucceeded);
        Assert.Empty(view.FileName);
        Assert.Empty(view.Data);

        var process = new DemuraProcess();
        ObjectiveTestCsvRow row = Assert.Single(process.GetObjectiveCsvRows(new ProjectARVRReuslt { ViewResultJson = json }));
        Assert.Equal("W128FileExists", row.TestItem);
        Assert.Equal("pass", row.TestResult);

        view.FileName = "W128_Y.cvraw";
        view.Data = "1,2\r\n";
        JObject current = JObject.Parse(JsonConvert.SerializeObject(view));
        Assert.Equal(view.W128.SourceFile, current["W128"]?["SourceFile"]?.Value<string>());
        Assert.Equal(view.Data, current["Data"]?.Value<string>());
        DemuraTestResult? publicResult = current.ToObject<DemuraTestResult>();
        Assert.Equal(new[] { "FileName", "Data" }, JObject.FromObject(publicResult!).Properties().Select(property => property.Name));
    }

    private sealed class FragmentedStream(byte[] bytes, int readSize) : MemoryStream(bytes)
    {
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, readSize), cancellationToken);
    }
}
