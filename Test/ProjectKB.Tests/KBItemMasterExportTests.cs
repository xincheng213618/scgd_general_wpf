using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.FlowProcessing;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using Xunit;

namespace ProjectKB.Tests;

public class KBItemMasterExportTests
{
    [Fact]
    public void CsvExportUsesCapturedRecipeSnapshotAndWritesACompleteRow()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-Export-{Guid.NewGuid():N}.csv");
        try
        {
            var recipe = new KBRecipeConfig
            {
                EnableKeyLvLimit = true,
                MinKeyLv = 10,
                MaxKeyLv = 20,
                EnableKeyLcLimit = true,
                MinKeyLc = 15,
                MaxKeyLc = 25,
            };
            var result = new KBItemMaster
            {
                Model = "MODEL-A",
                SN = "SN-1",
                Items = new ObservableCollection<KBItem>
                {
                    new() { Name = "A", Lv = 5, Lc = 0.10, Result = false },
                    new() { Name = "B", Lv = 15, Lc = 0.20, Result = true },
                },
                RecipeSnapshot = KBRecipeSnapshot.Capture("MODEL-A", recipe),
            };
            recipe.MinKeyLv = 0;
            recipe.MinKeyLc = 0;

            result.SaveCsv(filePath, KBCsvDataType.Lv);

            string[] lines = File.ReadAllLines(filePath);
            string[] headers = lines[0].Split(',');
            string[] values = lines[1].Split(',');
            Assert.Equal(headers.Length, values.Length);
            Assert.Equal("1", values[Array.IndexOf(headers, "LvFailures")]);
            Assert.Equal("1", values[Array.IndexOf(headers, "LocalContrastFailures")]);
            Assert.Equal("MODEL-A", values[Array.IndexOf(headers, "LimitProfile")]);
            Assert.Equal("10.00", values[Array.IndexOf(headers, "MinKeyLv")]);
            Assert.Equal("15.00", values[Array.IndexOf(headers, "MaxDarkLocalContrast")]);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Fact]
    public void LegacyCsvExportLeavesRecipeDerivedFieldsBlank()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-LegacyExport-{Guid.NewGuid():N}.csv");
        try
        {
            var result = new KBItemMaster
            {
                Model = "LEGACY",
                Items = new ObservableCollection<KBItem>
                {
                    new() { Name = "A", Lv = 5, Lc = 0.10, Result = false },
                },
            };

            result.SaveCsv(filePath, KBCsvDataType.Lv);

            string[] lines = File.ReadAllLines(filePath);
            string[] headers = lines[0].Split(',');
            string[] values = lines[1].Split(',');
            Assert.Equal(string.Empty, values[Array.IndexOf(headers, "LvFailures")]);
            Assert.Equal(string.Empty, values[Array.IndexOf(headers, "LocalContrastFailures")]);
            Assert.Equal(string.Empty, values[Array.IndexOf(headers, "LimitProfile")]);
            Assert.Equal(string.Empty, values[Array.IndexOf(headers, "MinKeyLv")]);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [Fact]
    public void CsvExportWritesLvAndLcKeyValuesInTheirRequestedUnits()
    {
        string lvFilePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-LvExport-{Guid.NewGuid():N}.csv");
        string lcFilePath = Path.Combine(Path.GetTempPath(), $"ProjectKB-LcExport-{Guid.NewGuid():N}.csv");
        try
        {
            var result = new KBItemMaster
            {
                Model = "MODEL-A",
                Items = new ObservableCollection<KBItem>
                {
                    new() { Name = "A", Lv = 12.34, Lc = -0.1234 },
                    new() { Name = "B", Lv = 56.78, Lc = 0.5678 },
                },
            };

            result.SaveCsv(lvFilePath, KBCsvDataType.Lv);
            result.SaveCsv(lcFilePath, KBCsvDataType.Lc);

            string[] lvValues = File.ReadAllLines(lvFilePath)[1].Split(',');
            string[] lcValues = File.ReadAllLines(lcFilePath)[1].Split(',');
            string[] headers = File.ReadAllLines(lvFilePath)[0].Split(',');
            int firstKeyIndex = Array.IndexOf(headers, "A");

            Assert.Equal("12.34", lvValues[firstKeyIndex]);
            Assert.Equal("56.78", lvValues[firstKeyIndex + 1]);
            Assert.Equal("-12.34", lcValues[firstKeyIndex]);
            Assert.Equal("56.78", lcValues[firstKeyIndex + 1]);
            Assert.Equal(lvValues[..firstKeyIndex], lcValues[..firstKeyIndex]);
            Assert.Equal(lvValues[(firstKeyIndex + 2)..], lcValues[(firstKeyIndex + 2)..]);
        }
        finally
        {
            if (File.Exists(lvFilePath))
                File.Delete(lvFilePath);
            if (File.Exists(lcFilePath))
                File.Delete(lcFilePath);
        }
    }

    [Fact]
    public void CsvPathsUseLvAndLcSuffixes()
    {
        var result = new KBItemMaster
        {
            Model = "MODEL:A",
            CreateTime = new DateTime(2026, 8, 12),
        };

        string lvPath = ViewResultManager.BuildCsvPath(result, @"C:\Exports\Lv", KBCsvDataType.Lv);
        string lcPath = ViewResultManager.BuildCsvPath(result, @"C:\Exports\Lc", KBCsvDataType.Lc);

        Assert.Equal(@"C:\Exports\Lv\MODELA_20260812-LV.csv", lvPath);
        Assert.Equal(@"C:\Exports\Lc\MODELA_20260812-LC.csv", lcPath);
    }

    [Fact]
    public void DailyCsvKeepsTheExistingLayoutAndAppendsToTheMatchingAlternate()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("ProjectKB-Layout-");
        string directory = Path.Combine(root.FullName, "exports");
        try
        {
            var original = CreateResult("ORIGINAL", "A");
            var first = CreateResult("FIRST,\n\"quoted\"", "B\n1", result: false);
            var second = CreateResult("SECOND", "B\n1");
            string path = ViewResultManager.BuildCsvPath(original, directory, KBCsvDataType.Lv);

            Assert.Equal(path, original.SaveDailyCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true));
            byte[] originalBytes = File.ReadAllBytes(path);

            IOException error = Assert.Throws<IOException>(() => first.SaveCsv(path, KBCsvDataType.Lv));
            Assert.Contains(path, error.Message);
            string alternate = first.SaveDailyCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true);
            Assert.Equal(alternate, second.SaveDailyCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true));

            Assert.Matches(@"^MODEL-A_20261120_[0-9A-F]{12}-LV\.csv$", Path.GetFileName(alternate));
            Assert.Equal(originalBytes, File.ReadAllBytes(path));
            Assert.True(File.ReadAllBytes(alternate).AsSpan().StartsWith(Encoding.UTF8.Preamble));
            string csv = File.ReadAllText(alternate);
            Assert.Contains("\"B\n1\"", csv);
            Assert.Contains("\"FIRST,\n\"\"quoted\"\"\"", csv);
            Assert.Contains(",SECOND,", csv);
            Assert.EndsWith($"Fallout=,50.00% (1/2){Environment.NewLine}", csv);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                    File.Delete(file);
                Directory.Delete(directory);
            }
            root.Delete();
        }
    }

    [Fact]
    public void ConcurrentCsvAppendsKeepEveryResultAndOneFalloutSummary()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ProjectKB-Concurrent-{Guid.NewGuid():N}.csv");
        try
        {
            Parallel.For(0, 16, index =>
                CreateResult($"SN-{index}", "A", result: index % 2 == 0)
                    .SaveCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true));

            string[] lines = File.ReadAllLines(path);
            Assert.Equal(18, lines.Length);
            Assert.Equal("Fallout=,50.00% (8/16)", lines[^1]);
            Assert.Equal(16, lines[1..^1].Select(line => line.Split(',')[2]).Distinct().Count());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void CsvAppendPreservesHistoricalEscapesAndCountsOnlyValidFalloutResults()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ProjectKB-Historical-{Guid.NewGuid():N}.csv");
        try
        {
            KBItemMaster result = CreateResult("NEW", "A", result: false);
            result.SaveCsv(path, KBCsvDataType.Lv);
            string[] template = File.ReadAllLines(path);
            string[] fields = template[1].Split(',');
            int resultColumn = Array.IndexOf(template[0].Split(','), "Result");
            fields[2] = "\"历史,\r\n\"\"旧\"\"\"";
            fields[resultColumn] = "T\"ru\"e";
            string passed = string.Join(",", fields);
            fields[2] = "Legacy";
            fields[resultColumn] = "\" False \"";
            string failed = string.Join(",", fields);
            fields[resultColumn] = "unknown";
            string unknown = string.Join(",", fields);
            fields[0] = "\"faLLout=\"";
            fields[resultColumn] = "True";
            string formerSummary = string.Join(",", fields);

            File.WriteAllText(path, $"{template[0]}\r{passed}\n{formerSummary}\r\n{failed}\r\n{unknown}\n \r\"Fallout=\",removed\r\n\t", Encoding.UTF8);
            result.SaveCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true);

            string expected = string.Join(Environment.NewLine,
                template[0], passed, formerSummary, failed, unknown, template[1], "Fallout=,66.67% (2/3)", string.Empty);
            Assert.Equal(expected, File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("UTF-8", false)]
    [InlineData("UTF-8 BOM", false)]
    [InlineData("UTF-16 LE", false)]
    [InlineData("UTF-16 BE", false)]
    [InlineData("UTF-32 LE", false)]
    [InlineData("UTF-32 BE", false)]
    [InlineData("UTF-8", true)]
    [InlineData("UTF-8 BOM", true)]
    [InlineData("UTF-16 LE", true)]
    [InlineData("UTF-16 BE", true)]
    [InlineData("UTF-32 LE", true)]
    [InlineData("UTF-32 BE", true)]
    public void CsvAppendRejectsInvalidEncodingAndCanRetryAfterRepair(string encodingName, bool largeReport)
    {
        (Encoding encoding, byte[] invalidBytes) = encodingName switch
        {
            "UTF-8" => (new UTF8Encoding(false), new byte[] { 0xFF }),
            "UTF-8 BOM" => (Encoding.UTF8, new byte[] { 0xFF }),
            "UTF-16 LE" => (Encoding.Unicode, new byte[] { 0x00, 0xD8 }),
            "UTF-16 BE" => (Encoding.BigEndianUnicode, new byte[] { 0xD8, 0x00 }),
            "UTF-32 LE" => (Encoding.UTF32, new byte[] { 0x00, 0x00, 0x11, 0x00 }),
            "UTF-32 BE" => (new UTF32Encoding(true, true), new byte[] { 0x00, 0x11, 0x00, 0x00 }),
            _ => throw new ArgumentOutOfRangeException(nameof(encodingName))
        };
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-InvalidCsvEncoding-");
        string path = Path.Combine(directory.FullName, "results.csv");
        try
        {
            const string oldSerialNumber = "OLD-键盘";
            var first = CreateResult(oldSerialNumber, "A");
            first.FlowStatus = FlowStatus.Completed;
            first.SaveCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true);
            string validCsv = File.ReadAllText(path);
            if (largeReport)
                validCsv += new string(' ', 70 * 1024);

            int serialStart = validCsv.IndexOf(oldSerialNumber, StringComparison.Ordinal);
            Assert.True(serialStart >= 0);
            byte[] invalidCsv = largeReport
                ? [.. encoding.GetPreamble(), .. encoding.GetBytes(validCsv), .. invalidBytes]
                : [.. encoding.GetPreamble(), .. encoding.GetBytes(validCsv[..serialStart]),
                    .. invalidBytes, .. encoding.GetBytes(validCsv[(serialStart + 1)..])];
            File.WriteAllBytes(path, invalidCsv);

            var second = CreateResult("NEW-键盘", "A", result: false);
            second.FlowStatus = FlowStatus.Completed;
            IOException error = Assert.Throws<IOException>(() => second.SaveCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true));
            Assert.Contains(path, error.Message, StringComparison.Ordinal);
            Assert.IsType<DecoderFallbackException>(error.InnerException);
            Assert.Equal(invalidCsv, File.ReadAllBytes(path));
            Assert.Empty(Directory.EnumerateFiles(directory.FullName, "*.kbcsv.tmp"));

            File.WriteAllText(path, validCsv, encoding);
            second.SaveCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true);

            Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
            string[] rows = File.ReadAllLines(path);
            Assert.Equal(4, rows.Length);
            Assert.Contains(oldSerialNumber, rows[1], StringComparison.Ordinal);
            Assert.Contains(second.SN, rows[2], StringComparison.Ordinal);
            Assert.Equal("Fallout=,50.00% (1/2)", rows[3]);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory.FullName))
                File.Delete(file);
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(FlowStatus.Failed, KBCsvDataType.Lv, false)]
    [InlineData(FlowStatus.OverTime, KBCsvDataType.Lc, false)]
    [InlineData(FlowStatus.Canceled, KBCsvDataType.Lv, true)]
    public void IncompleteMeasurementsCannotChangeAnExistingCsv(FlowStatus status, KBCsvDataType dataType, bool automatic)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-IncompleteExport-");
        string path = Path.Combine(directory.FullName, "results.csv");
        try
        {
            KBItemMaster original = CreateResult("MEASURED", "A");
            original.FlowStatus = FlowStatus.Completed;
            original.Items.Add(new KBItem { Name = "B", Lv = 7, Lc = 0.12, Result = true });
            original.SaveCsv(path, dataType, appendFalloutSummary: true);
            byte[] originalBytes = File.ReadAllBytes(path);

            KBItemMaster incomplete = CreateResult("INCOMPLETE", "A", result: false);
            incomplete.FlowStatus = status;
            incomplete.Items.Add(new KBItem { Name = "B" });
            void Export()
            {
                if (automatic)
                    incomplete.SaveDailyCsv(path, dataType, appendFalloutSummary: true);
                else
                    incomplete.SaveCsv(path, dataType, appendFalloutSummary: true);
            }

            Assert.Throws<InvalidDataException>(Export);
            Assert.Equal(originalBytes, File.ReadAllBytes(path));
            Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(directory.FullName)));
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory.FullName))
                File.Delete(file);
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(FlowStatus.Completed, KBCsvDataType.Lv)]
    [InlineData(FlowStatus.Ready, KBCsvDataType.Lc)]
    public void CompletedNgAndLegacyRowsStillExportExplicitZero(FlowStatus status, KBCsvDataType dataType)
    {
        string path = Path.Combine(Path.GetTempPath(), $"ProjectKB-Measurements-{Guid.NewGuid():N}.csv");
        try
        {
            KBItemMaster result = CreateResult("PRODUCT-NG", "A", result: false);
            result.FlowStatus = status;
            result.Items[0].Lv = 0;
            result.Items[0].Lc = 0;
            result.SaveCsv(path, dataType, appendFalloutSummary: true);

            string[] lines = File.ReadAllLines(path);
            Assert.Equal(3, lines.Length);
            string[] headers = lines[0].Split(',');
            string[] values = lines[1].Split(',');
            Assert.Equal("0.00", values[Array.IndexOf(headers, "A")]);
            Assert.Equal("False", values[Array.IndexOf(headers, "Result")]);
            Assert.Equal("Fallout=,100.00% (1/1)", lines[2]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticCsvKeepsDifferentModelsSeparateWhenTheirFileNamesOverlap(bool usesExistingLayoutPartition)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-ExportModel-");
        try
        {
            const KBCsvDataType dataType = KBCsvDataType.Lv;
            KBItemMaster firstModel = CreateResult("MODEL-ONE", "A");
            firstModel.Model = "MODEL:A";
            KBItemMaster secondModel = CreateResult("MODEL-TWO", "A", result: false);
            secondModel.Model = "MODELA";
            string primary = ViewResultManager.BuildCsvPath(firstModel, directory.FullName, dataType);
            Assert.Equal(primary, ViewResultManager.BuildCsvPath(secondModel, directory.FullName, dataType));

            if (usesExistingLayoutPartition)
            {
                KBItemMaster oldLayout = CreateResult("OLDER-LAYOUT", "B");
                oldLayout.Model = firstModel.Model;
                Assert.Equal(primary, oldLayout.SaveDailyCsv(primary, dataType, appendFalloutSummary: true));
            }
            string firstPath = firstModel.SaveDailyCsv(primary, dataType, appendFalloutSummary: true);
            Assert.Equal(usesExistingLayoutPartition, firstPath != primary);
            byte[] before = File.ReadAllBytes(firstPath);

            string secondPath = secondModel.SaveDailyCsv(primary, dataType, appendFalloutSummary: true);
            Assert.NotEqual(firstPath, secondPath);
            secondModel.SN = "NEXT-MODEL-TWO";
            secondModel.Result = true;
            Assert.Equal(secondPath, secondModel.SaveDailyCsv(primary, dataType, appendFalloutSummary: true));

            Assert.Equal(before, File.ReadAllBytes(firstPath));
            string[] rows = File.ReadAllLines(secondPath);
            Assert.Equal(4, rows.Length);
            Assert.Contains(",MODELA,MODEL-TWO,", rows[1]);
            Assert.Contains(",MODELA,NEXT-MODEL-TWO,", rows[2]);
            Assert.Equal("Fallout=,50.00% (1/2)", rows[3]);
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(KBCsvDataType.Lv, false)]
    [InlineData(KBCsvDataType.Lv, true)]
    [InlineData(KBCsvDataType.Lc, false)]
    [InlineData(KBCsvDataType.Lc, true)]
    public void ManualExportKeepsDifferentModelsOutOfAnExistingDailyCsv(KBCsvDataType dataType, bool usesLayoutPartition)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-ManualDailyModel-");
        try
        {
            KBItemMaster original = CreateResult("ORIGINAL", "A");
            original.Model = "MODEL:A";
            KBItemMaster otherModel = CreateResult("OTHER-MODEL", "A", result: false);
            otherModel.Model = "MODELA";
            string primary = ViewResultManager.BuildCsvPath(original, directory.FullName, dataType);
            Assert.Equal(primary, ViewResultManager.BuildCsvPath(otherModel, directory.FullName, dataType));

            if (usesLayoutPartition)
            {
                KBItemMaster oldLayout = CreateResult("OTHER-LAYOUT", "B");
                oldLayout.Model = original.Model;
                oldLayout.SaveDailyCsv(primary, dataType, appendFalloutSummary: true);
            }
            string target = original.SaveDailyCsv(primary, dataType, appendFalloutSummary: true);
            Assert.Equal(usesLayoutPartition, target != primary);
            byte[] before = File.ReadAllBytes(target);

            var error = Assert.Throws<IOException>(() => otherModel.SaveCsv(target, dataType, appendFalloutSummary: true));
            Assert.Contains("其他机种", error.Message);
            Assert.Contains(target, error.Message);
            Assert.Equal(before, File.ReadAllBytes(target));

            original.SN = "SAME-MODEL";
            original.SaveCsv(target, dataType, appendFalloutSummary: true);
            string[] rows = File.ReadAllLines(target);
            Assert.Equal(4, rows.Length);
            Assert.Contains(",MODEL:A,ORIGINAL,", rows[1]);
            Assert.Contains(",MODEL:A,SAME-MODEL,", rows[2]);
            Assert.Equal("Fallout=,0.00% (0/2)", rows[3]);
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void CustomCsvNameWithoutProductionDateStillAcceptsTheSelectedMeasurementAndMixedModels()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ProjectKB-Custom-{Guid.NewGuid():N}-LC.csv");
        try
        {
            CreateResult("ORIGINAL", "A").SaveCsv(path, KBCsvDataType.Lv);
            KBItemMaster otherModel = CreateResult("NEXT", "A");
            otherModel.Model = "MODEL-B";
            otherModel.SaveCsv(path, KBCsvDataType.Lv);
            string[] rows = File.ReadAllLines(path);
            Assert.Equal(3, rows.Length);
            Assert.Contains(",MODEL-A,ORIGINAL,", rows[1]);
            Assert.Contains(",MODEL-B,NEXT,", rows[2]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(KBCsvDataType.Lv, false)]
    [InlineData(KBCsvDataType.Lc, true)]
    public void ManualExportCannotMixMeasurementTypesInAProductionNamedCsv(KBCsvDataType savedType, bool usesLayoutSuffix)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-ExportUnit-");
        try
        {
            KBItemMaster original = CreateResult("ORIGINAL", "A");
            string primary = ViewResultManager.BuildCsvPath(original, directory.FullName, savedType);
            if (usesLayoutSuffix)
                CreateResult("OTHER-LAYOUT", "B").SaveDailyCsv(primary, savedType, appendFalloutSummary: true);
            string target = original.SaveDailyCsv(primary, savedType, appendFalloutSummary: true);
            Assert.Equal(usesLayoutSuffix, target != primary);
            byte[] before = File.ReadAllBytes(target);

            KBCsvDataType proposedType = savedType == KBCsvDataType.Lv ? KBCsvDataType.Lc : KBCsvDataType.Lv;
            var error = Assert.Throws<IOException>(() => CreateResult("OPPOSITE", "A")
                .SaveCsv(target, proposedType, appendFalloutSummary: true));
            Assert.Contains(target, error.Message);
            Assert.Equal(before, File.ReadAllBytes(target));
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void DailyCsvWaitsForExclusiveDestinationAndCanRetryAfterContention()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-CsvLease-");
        string path = Path.Combine(directory.FullName, "MODEL-A_20261120-LV.csv");
        try
        {
            CreateResult("PRIMARY", "A").SaveDailyCsv(path, KBCsvDataType.Lv, appendFalloutSummary: false);
            byte[] primaryBytes = File.ReadAllBytes(path);
            string partition = CreateResult("FIRST", "B").SaveDailyCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true);
            byte[] partitionBytes = File.ReadAllBytes(partition);
            var second = CreateResult("SECOND", "B", result: false);

            string caseVariant = Path.Combine(directory.FullName, Path.GetFileName(partition).ToLowerInvariant());
            string leasePath = KBItemMasterExtensions.BuildCsvWriteLeasePath(caseVariant);
            // Simulate an independent exporter holding the selected partition through its read and write.
            using (new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                var error = Assert.Throws<IOException>(() => second.SaveDailyCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true));
                Assert.Contains("正在导出", error.Message);
                Assert.Equal(primaryBytes, File.ReadAllBytes(path));
                Assert.Equal(partitionBytes, File.ReadAllBytes(partition));
            }

            Assert.Equal(partition, second.SaveDailyCsv(path, KBCsvDataType.Lv, appendFalloutSummary: true));
            string[] rows = File.ReadAllLines(partition);
            Assert.Equal(4, rows.Length);
            Assert.Contains(",FIRST,", rows[1]);
            Assert.Contains(",SECOND,", rows[2]);
            Assert.Equal("Fallout=,50.00% (1/2)", rows[3]);
            Assert.Equal(primaryBytes, File.ReadAllBytes(path));
            Assert.Equal(2, directory.EnumerateFiles().Count());
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void FailedCsvReplacementLeavesExistingBytesAndRemovesTheStagingFile()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-FileInUse-");
        string path = Path.Combine(directory.FullName, "results.csv");
        try
        {
            CreateResult("ORIGINAL", "A").SaveCsv(path, KBCsvDataType.Lv);
            byte[] original = File.ReadAllBytes(path);

            Exception? error;
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                error = Record.Exception(() => CreateResult("SECOND", "A").SaveCsv(path, KBCsvDataType.Lv));

            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(directory.FullName)));
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory.FullName))
                File.Delete(file);
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(false, false, "Summary")]
    [InlineData(false, true, "Summary,LV CSV")]
    [InlineData(true, true, "TXT,Summary,LV CSV")]
    public void AutomaticOutputKeepsValidLcCsvAndIdentifiesEachFailedOutput(bool failText, bool failLv, string expectedFailures)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-OutputPaths-");
        string blockedPath = Path.Combine(directory.FullName, "not-a-directory");
        try
        {
            File.WriteAllText(blockedPath, "existing file");
            var config = new ViewResultManagerConfig
            {
                SaveText = failText,
                TextSavePath = blockedPath,
                SaveSummary = true,
                SummarySavePath = blockedPath,
                AutoSaveLvCsv = failLv,
                CsvSavePath = blockedPath,
                AutoSaveLcCsv = true,
                LcCsvSavePath = directory.FullName,
                AppendFalloutSummary = true,
            };
            var item = CreateResult("SN-MEASURED", "A");
            item.FlowStatus = FlowStatus.Completed;
            var messages = new List<string>();

            var failures = KBResultFileOutputs.Write(item, config, ProjectKBWindow.BuildSummaryText, messages.Add);

            Assert.Equal(expectedFailures.Split(','), failures.Select(failure => failure.Kind));
            foreach (KBResultFileOutputFailure failure in failures)
            {
                Assert.Equal(failure.Kind != "Summary", failure.BlocksCompletion);
                Assert.IsAssignableFrom<IOException>(failure.Error);
                Assert.StartsWith(failure.Kind + " ", failure.Details);
                Assert.Contains(blockedPath, failure.Details);
            }
            Assert.Equal(failText || failLv, failures.Any(failure => failure.BlocksCompletion));

            string lcPath = ViewResultManager.BuildCsvPath(item, config.LcCsvSavePath, KBCsvDataType.Lc);
            Assert.Equal($"writecsv:{lcPath}", Assert.Single(messages));
            string[] rows = File.ReadAllLines(lcPath);
            Assert.Contains(",SN-MEASURED,", rows[1]);
            Assert.Equal("10.00", rows[1].Split(',')[21]);
            Assert.Equal("Fallout=,0.00% (0/1)", rows[2]);
            Assert.Equal("existing file", File.ReadAllText(blockedPath));
            Assert.Equal(FlowStatus.Completed, item.FlowStatus);
            Assert.True(item.Result);
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void AutomaticOutputsPreserveBothTextFormatsWhenTheirPathsOverlap(bool saveText, bool fallbackAlreadyExists, bool failFirstSummaryLog)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-TextCollision-");
        var item = CreateResult("SN-TEXT", "A");
        item.FlowStatus = FlowStatus.Completed;
        string summaryRoot = Path.Combine(directory.FullName, "Summary");
        string outputDirectory = Path.Combine(summaryRoot, item.Model);
        string stem = $"{item.SN}-{item.CreateTime:yyyyMMddHHmmssffff}";
        string normalPath = Path.Combine(outputDirectory, stem + ".txt");
        string fallbackPath = Path.Combine(outputDirectory, stem + "_Summary.txt");
        try
        {
            Directory.CreateDirectory(outputDirectory);
            if (fallbackAlreadyExists)
                File.WriteAllText(fallbackPath, "Earlier summary must remain intact.");
            var config = new ViewResultManagerConfig
            {
                SaveText = saveText,
                TextSavePath = Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(summaryRoot, item.Model.ToLowerInvariant(), ".")),
                SaveSummary = true,
                SummarySavePath = summaryRoot,
                AutoSaveLvCsv = false,
                AutoSaveLcCsv = false,
            };

            if (failFirstSummaryLog)
            {
                var failed = KBResultFileOutputs.Write(item, config, ProjectKBWindow.BuildSummaryText, message =>
                {
                    if (message.StartsWith("Summary ", StringComparison.Ordinal))
                        throw new IOException("Simulated Summary log failure.");
                });
                KBResultFileOutputFailure diagnostic = Assert.Single(failed);
                Assert.Equal("Summary", diagnostic.Kind);
                Assert.False(diagnostic.BlocksCompletion);
                Assert.Contains("Simulated Summary log failure.", diagnostic.Details);
                Assert.Equal(normalPath, Assert.Single(Directory.EnumerateFiles(outputDirectory)));
            }

            var errors = KBResultFileOutputs.Write(item, config, ProjectKBWindow.BuildSummaryText, _ => { });

            Assert.Empty(errors);
            string resolvedSummary = saveText ? fallbackPath : normalPath;
            if (saveText)
                Assert.Equal("SN-TEXT,Pass, ,", File.ReadAllText(normalPath));
            if (fallbackAlreadyExists)
            {
                Assert.Equal("Earlier summary must remain intact.", File.ReadAllText(fallbackPath));
                resolvedSummary = Path.Combine(outputDirectory, stem + "_Summary_2.txt");
            }
            Assert.Equal(ProjectKBWindow.BuildSummaryText(item), File.ReadAllText(resolvedSummary));
        }
        finally
        {
            if (Directory.Exists(outputDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(outputDirectory))
                    File.Delete(file);
                Directory.Delete(outputDirectory);
            }
            if (Directory.Exists(summaryRoot))
                Directory.Delete(summaryRoot);
            directory.Delete();
        }
    }

    [Theory]
    [InlineData("Junction")]
    [InlineData("HardLink")]
    [InlineData("SymbolicLink")]
    public void AutomaticOutputsPreserveShortTextThroughPhysicalFileAliases(string linkType)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-TextAlias-");
        var item = CreateResult("SN-ALIASED", "A");
        item.FlowStatus = FlowStatus.Completed;
        string physicalSummaryRoot = Path.Combine(directory.FullName, "summary");
        string physicalSummaryModel = Path.Combine(physicalSummaryRoot, item.Model);
        bool parentLink = linkType == "Junction";
        string summaryRoot = parentLink ? Path.Combine(directory.FullName, "junction") : physicalSummaryRoot;
        string textDirectory = parentLink ? physicalSummaryModel : Path.Combine(directory.FullName, "text");
        string stem = $"{item.SN}-{item.CreateTime:yyyyMMddHHmmssffff}";
        string shortPath = Path.Combine(textDirectory, stem + ".txt");
        string summaryPath = Path.Combine(summaryRoot, item.Model, stem + ".txt");
        try
        {
            Directory.CreateDirectory(physicalSummaryModel);
            Directory.CreateDirectory(textDirectory);
            if (parentLink)
            {
                CreateWindowsLink(linkType, summaryRoot, physicalSummaryRoot);
            }
            else
            {
                File.WriteAllText(shortPath, "Previous short result");
                if (linkType == "SymbolicLink")
                {
                    try { File.CreateSymbolicLink(summaryPath, shortPath); }
                    catch (UnauthorizedAccessException) { return; }
                    catch (IOException error) when ((error.HResult & 0xFFFF) == 1314) { return; }
                }
                else
                {
                    CreateWindowsLink(linkType, summaryPath, shortPath);
                }
            }

            Assert.False(string.Equals(Path.GetFullPath(shortPath), Path.GetFullPath(summaryPath), StringComparison.OrdinalIgnoreCase));
            var config = new ViewResultManagerConfig
            {
                SaveText = true, TextSavePath = textDirectory, SaveSummary = true, SummarySavePath = summaryRoot,
                AutoSaveLvCsv = false, AutoSaveLcCsv = false,
            };

            var failures = KBResultFileOutputs.Write(item, config, ProjectKBWindow.BuildSummaryText, _ => { });

            Assert.Empty(failures);
            Assert.Equal("SN-ALIASED,Pass, ,", File.ReadAllText(shortPath));
            Assert.Equal("SN-ALIASED,Pass, ,", File.ReadAllText(summaryPath));
            Assert.Equal(ProjectKBWindow.BuildSummaryText(item), File.ReadAllText(Path.Combine(summaryRoot, item.Model, stem + "_Summary.txt")));
        }
        finally
        {
            if (parentLink && Directory.Exists(summaryRoot))
                Directory.Delete(summaryRoot);
            DeleteOwnedFiles(physicalSummaryModel);
            if (!parentLink)
                DeleteOwnedFiles(textDirectory);
            if (Directory.Exists(physicalSummaryRoot))
                Directory.Delete(physicalSummaryRoot);
            directory.Delete();
        }

        static void DeleteOwnedFiles(string path)
        {
            if (!Directory.Exists(path)) return;
            foreach (string file in Directory.EnumerateFiles(path))
                File.Delete(file);
            Directory.Delete(path);
        }
    }

    private static void CreateWindowsLink(string kind, string path, string target)
    {
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        start.Environment["KB_TEST_LINK_KIND"] = kind;
        start.Environment["KB_TEST_LINK_PATH"] = path;
        start.Environment["KB_TEST_LINK_TARGET"] = target;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("New-Item -ItemType $env:KB_TEST_LINK_KIND -Path $env:KB_TEST_LINK_PATH -Target $env:KB_TEST_LINK_TARGET -ErrorAction Stop | Out-Null");
        using var process = Process.Start(start)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private static KBItemMaster CreateResult(string serialNumber, string keyName, bool result = true)
        => new()
        {
            Model = "MODEL-A",
            SN = serialNumber,
            CreateTime = new DateTime(2026, 11, 20),
            Result = result,
            Items = new ObservableCollection<KBItem>
            {
                new() { Name = keyName, Lv = 5, Lc = 0.10, Result = result },
            },
        };
}
