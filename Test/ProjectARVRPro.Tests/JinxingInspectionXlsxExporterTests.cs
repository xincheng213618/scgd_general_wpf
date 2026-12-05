using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.W255;
using ProjectARVRPro.Process.W51;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class JinxingInspectionXlsxExporterTests
{
    private const string WorkerDirectoryVariable = "COLORVISION_JINXING_TEST_DIRECTORY";
    private const string WorkerGateVariable = "COLORVISION_JINXING_TEST_GATE";
    private const string WorkerNumberVariable = "COLORVISION_JINXING_TEST_WORKER";

    [Fact]
    public void Export_RoundTripsBuiltInWorkbookAndAppendsRows()
    {
        string outputDirectory = Path.Combine(Path.GetTempPath(), $"ProjectARVRPro_Jinxing_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputDirectory);

        try
        {
            var exporter = new JinxingInspectionXlsxExporter();
            string firstPath = exporter.Export(CreateContext(outputDirectory, "SN-001", 0));
            int firstStyleCount;
            int firstFontCount;
            using (FileStream firstInput = File.OpenRead(firstPath))
            using (var firstWorkbook = new XSSFWorkbook(firstInput))
            {
                Assert.Equal("SN-001", firstWorkbook.GetSheet("雷鸟光机测试结果表").GetRow(2).GetCell(2).StringCellValue);
                firstStyleCount = firstWorkbook.NumCellStyles;
                firstFontCount = firstWorkbook.NumberOfFonts;
            }

            string secondPath = exporter.Export(CreateContext(outputDirectory, "SN-002", 1));

            Assert.Equal(firstPath, secondPath);
            Assert.True(File.Exists(secondPath));

            using FileStream input = File.OpenRead(secondPath);
            using var workbook = new XSSFWorkbook(input);
            Assert.Equal(2, workbook.NumberOfSheets);
            Assert.Equal(firstStyleCount, workbook.NumCellStyles);
            Assert.Equal(firstFontCount, workbook.NumberOfFonts);

            ISheet resultSheet = workbook.GetSheet("雷鸟光机测试结果表");
            Assert.NotNull(resultSheet);
            Assert.Equal("Sheet1", workbook.GetSheetAt(1).SheetName);
            Assert.Equal("序号", resultSheet.GetRow(0).GetCell(0).StringCellValue);
            Assert.Equal("P1", resultSheet.GetRow(1).GetCell(6).StringCellValue);

            IRow firstRow = resultSheet.GetRow(2);
            Assert.Equal(1, firstRow.GetCell(0).NumericCellValue);
            Assert.Equal("2026-08-12 01:02:03.456", firstRow.GetCell(1).StringCellValue);
            Assert.Equal("SN-001", firstRow.GetCell(2).StringCellValue);
            Assert.Equal(21.5, firstRow.GetCell(3).NumericCellValue, 6);
            Assert.Equal(0.11, firstRow.GetCell(6).NumericCellValue, 6);
            Assert.Equal(0.65, firstRow.GetCell(35).NumericCellValue, 6);
            Assert.Equal(0.31, firstRow.GetCell(36).NumericCellValue, 6);
            Assert.Equal(0.42, firstRow.GetCell(37).NumericCellValue, 6);
            Assert.Equal(123.4, firstRow.GetCell(38).NumericCellValue, 6);
            Assert.Equal(0.88, firstRow.GetCell(39).NumericCellValue, 6);
            Assert.Equal("0.00%", firstRow.GetCell(39).CellStyle.GetDataFormatString());
            Assert.Equal(0.012, firstRow.GetCell(40).NumericCellValue, 6);

            IRow appendedRow = resultSheet.GetRow(3);
            Assert.Equal(2, appendedRow.GetCell(0).NumericCellValue);
            Assert.Equal("SN-002", appendedRow.GetCell(2).StringCellValue);
            Assert.Equal(22.5, appendedRow.GetCell(3).NumericCellValue, 6);
            Assert.Equal(124.4, appendedRow.GetCell(38).NumericCellValue, 6);

            Assert.Equal(16, resultSheet.NumMergedRegions);
            Assert.Contains(
                Enumerable.Range(0, resultSheet.NumMergedRegions).Select(resultSheet.GetMergedRegion),
                region => region.FirstRow == 0 && region.LastRow == 1 && region.FirstColumn == 0 && region.LastColumn == 0);
            Assert.Contains(
                Enumerable.Range(0, resultSheet.NumMergedRegions).Select(resultSheet.GetMergedRegion),
                region => region.FirstRow == 0 && region.LastRow == 0 && region.FirstColumn == 6 && region.LastColumn == 10);
        }
        finally
        {
            Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [Fact]
    public void Export_KeepsCustomizedPreviousStylesAndUsesStandardStylesForNewRows()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectARVRPro_Jinxing_Styles_");
        try
        {
            var exporter = new JinxingInspectionXlsxExporter();
            string path = exporter.Export(CreateContext(directory.FullName, "SN-001", 0));
            string editedPath = Path.Combine(directory.FullName, "edited.xlsx");
            using (FileStream input = File.OpenRead(path))
            using (var workbook = new XSSFWorkbook(input))
            {
                IRow row = workbook.GetSheetAt(0).GetRow(2);
                ICellStyle wrapped = workbook.CreateCellStyle();
                wrapped.CloneStyleFrom(row.GetCell(0).CellStyle);
                wrapped.WrapText = true;
                row.GetCell(0).CellStyle = wrapped;
                ICellStyle percent = workbook.CreateCellStyle();
                percent.CloneStyleFrom(row.GetCell(39).CellStyle);
                percent.DataFormat = workbook.CreateDataFormat().GetFormat("0.000%");
                row.GetCell(39).CellStyle = percent;
                using FileStream output = File.Create(editedPath);
                workbook.Write(output);
            }
            File.Move(editedPath, path, overwrite: true);

            exporter.Export(CreateContext(directory.FullName, "SN-002", 1));

            using FileStream resultFile = File.OpenRead(path);
            using var result = new XSSFWorkbook(resultFile);
            ISheet sheet = result.GetSheetAt(0);
            Assert.True(sheet.GetRow(2).GetCell(0).CellStyle.WrapText);
            Assert.Equal("0.000%", sheet.GetRow(2).GetCell(39).CellStyle.GetDataFormatString());
            Assert.False(sheet.GetRow(3).GetCell(0).CellStyle.WrapText);
            Assert.Equal("0.00%", sheet.GetRow(3).GetCell(39).CellStyle.GetDataFormatString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Export_ConcurrentAppendsFromDifferentInstancesKeepEveryInspection()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectARVRPro_Jinxing_Concurrent_");
        try
        {
            string path = new JinxingInspectionXlsxExporter().Export(CreateContext(directory.FullName, "SN-000", 0));
            string[] serials = Enumerable.Range(1, 8).Select(index => $"SN-{index:D3}").ToArray();
            Task<string>[] appends = serials.Select((serial, index) => Task.Run(() =>
                new JinxingInspectionXlsxExporter().Export(CreateContext(directory.FullName, serial, index + 1)))).ToArray();

            Assert.All(await Task.WhenAll(appends), result => Assert.Equal(path, result));
            Assert.Equal("inspection.xlsx", Path.GetFileName(path));
            Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(directory.FullName)));
            Assert.Equal(serials.Prepend("SN-000"), ReadSerialNumbers(path).Order(StringComparer.Ordinal));
        }
        finally
        {
            DeleteExportDirectory(directory);
        }
    }

    [Fact]
    public async Task Export_CrossProcessAppendsKeepEveryInspection()
    {
        string? workerDirectory = Environment.GetEnvironmentVariable(WorkerDirectoryVariable);
        if (workerDirectory != null)
        {
            string gate = Environment.GetEnvironmentVariable(WorkerGateVariable)!;
            string number = Environment.GetEnvironmentVariable(WorkerNumberVariable)!;
            using var ready = EventWaitHandle.OpenExisting(gate + number);
            using var peer = EventWaitHandle.OpenExisting(gate + (number == "1" ? "2" : "1"));
            ready.Set();
            Assert.True(peer.WaitOne(TimeSpan.FromSeconds(20)), "The report peer did not reach the export barrier.");
            new JinxingInspectionXlsxExporter().Export(CreateContext(workerDirectory, $"SN-{number}", 1));
            return;
        }

        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-jinxing-append-process-");
        string gateName = $"Local\\ColorVision.JinxingAppendTest.{Guid.NewGuid():N}.";
        using var firstReady = new EventWaitHandle(false, EventResetMode.ManualReset, gateName + "1");
        using var secondReady = new EventWaitHandle(false, EventResetMode.ManualReset, gateName + "2");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            string path = new JinxingInspectionXlsxExporter().Export(CreateContext(directory.FullName, "SN-0", 0));
            await Task.WhenAll(
                RunExportWorkerAsync(directory.FullName, gateName, "1", timeout.Token),
                RunExportWorkerAsync(Path.Combine(directory.FullName, "."), gateName, "2", timeout.Token));

            Assert.Equal(["SN-0", "SN-1", "SN-2"], ReadSerialNumbers(path).Order(StringComparer.Ordinal));
            Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(directory.FullName)));
        }
        finally
        {
            DeleteExportDirectory(directory);
        }
    }

    private static async Task RunExportWorkerAsync(string directory, string gate, string number, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(JinxingInspectionXlsxExporterTests).Assembly.Location);
        start.ArgumentList.Add($"/TestCaseFilter:FullyQualifiedName={typeof(JinxingInspectionXlsxExporterTests).FullName}.{nameof(Export_CrossProcessAppendsKeepEveryInspection)}");
        start.Environment[WorkerDirectoryVariable] = directory;
        start.Environment[WorkerGateVariable] = gate;
        start.Environment[WorkerNumberVariable] = number;
        using var process = System.Diagnostics.Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            Assert.True(process.ExitCode == 0, $"Report worker {number} exited with {process.ExitCode}.\n{await output}\n{await error}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public void Export_LockedWorkbookRetainsPublishedBytesAndCanBeRetried()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectARVRPro_Jinxing_Locked_");
        try
        {
            var exporter = new JinxingInspectionXlsxExporter();
            string path = exporter.Export(CreateContext(directory.FullName, "SN-001", 0));
            byte[] published = File.ReadAllBytes(path);
            var next = CreateContext(directory.FullName, "SN-002", 1);

            Exception? error;
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                error = Record.Exception(() => exporter.Export(next));

            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            Assert.Equal(published, File.ReadAllBytes(path));
            Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(directory.FullName)));
            Assert.Equal(path, exporter.Export(next));
            Assert.Equal(["SN-001", "SN-002"], ReadSerialNumbers(path));
        }
        finally
        {
            DeleteExportDirectory(directory);
        }
    }

    private static string[] ReadSerialNumbers(string path)
    {
        using FileStream input = File.OpenRead(path);
        using var workbook = new XSSFWorkbook(input);
        ISheet sheet = workbook.GetSheet("雷鸟光机测试结果表");
        return Enumerable.Range(2, sheet.LastRowNum - 1).Select(index => sheet.GetRow(index).GetCell(2).StringCellValue).ToArray();
    }

    private static void DeleteExportDirectory(DirectoryInfo directory)
    {
        foreach (FileInfo file in directory.EnumerateFiles())
            file.Delete();
        directory.Delete();
    }

    private static ObjectiveTestResultExportContext CreateContext(string outputDirectory, string serialNumber, double offset)
    {
        return new ObjectiveTestResultExportContext
        {
            Result = CreateResult(offset),
            SerialNumber = serialNumber,
            OutputDirectory = outputDirectory,
            BaseFileName = "inspection",
            ExportTime = new DateTime(2026, 8, 12, 1, 2, 3, 456, DateTimeKind.Local).AddMinutes(offset),
        };
    }

    private static ObjectiveTestResult CreateResult(double offset)
    {
        var result = new ObjectiveTestResult
        {
            W51TestResult = new W51TestResult
            {
                HorizontalFieldOfViewAngle = Item("HorizontalFieldOfViewAngle", 21.5 + offset),
                VerticalFieldOfViewAngle = Item("VerticalFieldOfViewAngle", 18.25 + offset),
                DiagonalFieldOfViewAngle = Item("DiagonalFieldOfViewAngle", 23.75 + offset),
            },
            DistortionTestResult = new DistortionTestResult
            {
                HorizontalTVDistortion = Item("HorizontalTVDistortion", 0.31 + offset),
                VerticalTVDistortion = Item("VerticalTVDistortion", 0.42 + offset),
            },
            W255TestResult = new W255TestResult
            {
                CenterLunimance = Item("CenterLunimance", 123.4 + offset),
                LuminanceUniformity = Item("LuminanceUniformity", 0.88 + offset / 100),
                ColorUniformity = Item("ColorUniformity", 0.012 + offset / 1000),
            },
        };

        AddMtfScreen(result, "MTFV1", "V", "1", 0.11 + offset / 100);
        AddMtfScreen(result, "MTFH1", "H", "1", 0.21 + offset / 100);
        AddMtfScreen(result, "MTFV2", "V", "2", 0.31 + offset / 100);
        AddMtfScreen(result, "MTFH2", "H", "2", 0.41 + offset / 100);
        AddMtfScreen(result, "MTFV4", "V", "4", 0.51 + offset / 100);
        AddMtfScreen(result, "MTFH4", "H", "4", 0.61 + offset / 100);
        return result;
    }

    private static void AddMtfScreen(ObjectiveTestResult result, string screen, string axis, string frequency, double firstValue)
    {
        result.DynamicTestResults[screen] = new ObservableCollection<ObjectiveTestItem>(
            Enumerable.Range(1, 5).Select(point => Item($"P_{point}_{axis}_{frequency}", firstValue + (point - 1) / 100.0)));
    }

    private static ObjectiveTestItem Item(string name, double value)
    {
        return new ObjectiveTestItem
        {
            Name = name,
            TestValue = value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Value = value,
        };
    }
}
