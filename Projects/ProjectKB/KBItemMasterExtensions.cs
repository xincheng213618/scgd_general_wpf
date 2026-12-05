using System.Globalization;
using System.IO;
using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ColorVision.Engine.FlowProcessing;

namespace ProjectKB
{
    public enum KBCsvDataType
    {
        Lv,
        Lc,
    }

    public static class KBItemMasterExtensions
    {
        private const string FalloutLabel = "Fallout=";
        private static readonly SearchValues<char> RecordDelimiters = SearchValues.Create("\"\r\n");
        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
        private static readonly object CsvWriteGate = new();
        private static readonly Regex DailyCsvName = new(@"_[0-9]{8}(?:_[0-9A-F]{12})?-(LV|LC)\.csv\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        public static void SaveCsv(this KBItemMaster KBItems, string FileName, KBCsvDataType dataType, bool appendFalloutSummary = false)
            => WriteCsv(KBItems, FileName, dataType, appendFalloutSummary, automatic: false);

        internal static string SaveDailyCsv(this KBItemMaster item, string fileName, KBCsvDataType dataType, bool appendFalloutSummary)
            => WriteCsv(item, fileName, dataType, appendFalloutSummary, automatic: true);

        internal static string? GetCsvExportBlockReason(this KBItemMaster item)
            => item.FlowStatus is FlowStatus.Failed or FlowStatus.OverTime or FlowStatus.Canceled
                ? DisplayText.Get("此流程未完成检测，无法导出测量 CSV。")
                : null;

        internal static string? GetCsvDetailsBlockReason(this KBItemMaster item)
            => item.FlowStatus == FlowStatus.Completed && item.Items is not { Count: > 0 }
                ? DisplayText.Get("该检测记录缺少按键测量明细，无法导出 CSV。")
                : KBResultPayloadStorage.GetInvalidItemsReason(item.Items);

        private static string WriteCsv(KBItemMaster item, string fileName, KBCsvDataType dataType, bool appendFalloutSummary, bool automatic)
        {
            if ((item.GetCsvExportBlockReason() ?? item.GetCsvDetailsBlockReason()) is string reason)
                throw new InvalidDataException(reason);

            string destination = Path.GetFullPath(fileName);
            string primaryDestination = destination;
            string type = dataType == KBCsvDataType.Lv ? "LV" : "LC";
            Match namedType = DailyCsvName.Match(Path.GetFileName(destination));
            if (namedType.Success && !string.Equals(namedType.Groups[1].Value, type, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"目标 CSV 文件名标记为 {namedType.Groups[1].Value}，请选择用于 {type} 导出的文件。{Environment.NewLine}{destination}");

            // LvFailures 是单键亮度上下限失败的按键数量
            // LocalContrastFailures 是局部对比度上下限失败的按键数量
            // DarkKeyLocalContrast 是最暗Key的Lc
            // BrightKeyLocalContrast 是最亮Key的Lc

            //LocalDarkestKey  判定的是Lc 是最小Key
            //LocalBrightestKey  判定的是Lc 是最大Key

            //ColorDifference 是彩色才有，目前还是空

            List<string> properties = new()
    {
        "Id","Model", "SerialNumber", "POISet", "AvgLv", "MinLv", "MaxLv", "LvUniformity",
        "DarkestKey", "BrightestKey", "ColorDifference", "NbrFailedPts", "LvFailures",
        "LocalContrastFailures", "DarkKeyLocalContrast", "BrightKeyLocalContrast",
        "LocalDarkestKey", "LocalBrightestKey", "StrayLight", "Result", "DateTime"
    };

            //    "ESC", "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
            //"HOME", "END", "DELETE", "calculator", "(", ")", "MOON", "~", "1", "2", "3", "4",
            //"5", "6", "7", "8", "9", "0", "-", "=", "Backspace", "Num lock", "NUM /",
            //"NUM *", "NUM -", "Tab", "Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P", "[",
            //"]", "\\", "Num 7", "Num 8", "Num 9", "Num +", "Capslk", "A", "S", "D", "F", "G", 
            //"Pgup", "Up", "Pgdn", "Num 0", "Num .", "LEFT", "DN", "RIGHT",
            List<string> properyties1 = new List<string>()
            { "LimitProfile",
        "MinKeyLv", "MaxKeyLv", "MinAvgLv", "MaxAvgLv", "MinLvUniformity",
        "MaxDarkLocalContrast", "MaxBrightLocalContrast", "MaxNbrFailedPoints",
        "MaxColorDifference", "MaxStrayLight", "MinInterKeyUniformity",
        "MinInterKeyColorUniformity"
            };

            for (int i = 0; i < item.Items.Count; i++)
            {
                properties.Add(EscapeCsv(item.Items[i].Name));
            }
            properties.AddRange(properyties1);

            string newHeaders = string.Join(",", properties);
            KBRecipeSnapshot? recipeSnapshot = item.RecipeSnapshot;
            KBRecipeConfig? recipe = recipeSnapshot?.Recipe;
            var darkestByLv = item.Items.OrderBy(x => x.Lv).FirstOrDefault();
            var brightestByLv = item.Items.OrderByDescending(x => x.Lv).FirstOrDefault();
            var darkestByLc = item.Items.OrderBy(x => x.Lc).FirstOrDefault();
            var brightestByLc = item.Items.OrderByDescending(x => x.Lc).FirstOrDefault();

            string lvFailures = recipe == null
                ? string.Empty
                : (recipe.EnableKeyLvLimit
                    ? item.Items.Count(key => key.Lv < recipe.MinKeyLv || key.Lv > recipe.MaxKeyLv)
                    : 0).ToString(CultureInfo.InvariantCulture);

            string localContrastFailures = recipe == null
                ? string.Empty
                : (recipe.EnableKeyLcLimit
                    ? item.Items.Count(key => key.Lc < recipe.MinKeyLc / 100 || key.Lc > recipe.MaxKeyLc / 100)
                    : 0).ToString(CultureInfo.InvariantCulture);
            List<string> values = new()
                {
                    item.Id.ToString(),
                    EscapeCsv(item.Model),
                    EscapeCsv(item.SN),
                    EscapeCsv(item.KBTemplate),
                    item.AvgLv.ToString("F2",CultureInfo.InvariantCulture),
                    item.MinLv.ToString("F2",CultureInfo.InvariantCulture),
                    item.MaxLv.ToString("F2",CultureInfo.InvariantCulture),
                    item.LvUniformity.ToString("F2",CultureInfo.InvariantCulture),
                    EscapeCsv(item.DrakestKey),
                    EscapeCsv(item.BrightestKey),
                    "",
                    item.NbrFailPoints.ToString(CultureInfo.InvariantCulture),
                    lvFailures,
                    localContrastFailures,
                    ((darkestByLv?.Lc ?? 0) * 100).ToString("F2", CultureInfo.InvariantCulture),
                    ((brightestByLv?.Lc ?? 0) * 100).ToString("F2", CultureInfo.InvariantCulture),
                    EscapeCsv(darkestByLc?.Name ?? string.Empty),
                    EscapeCsv(brightestByLc?.Name ?? string.Empty),
                    "",
                    item.Result.ToString(),
                    item.CreateTime.ToString("yyyy-MM-dd HH:mm:ss"),
                };

            for (int i = 0; i < item.Items.Count; i++)
            {
                double value = dataType == KBCsvDataType.Lv
                    ? item.Items[i].Lv
                    : item.Items[i].Lc * 100;
                values.Add(value.ToString("F2", CultureInfo.InvariantCulture));
            }
            values.Add(EscapeCsv(GetLimitProfile(recipeSnapshot)));
            values.Add(FormatRecipeValue(recipe, value => value.MinKeyLv));
            values.Add(FormatRecipeValue(recipe, value => value.MaxKeyLv));
            values.Add(FormatRecipeValue(recipe, value => value.MinAvgLv));
            values.Add(FormatRecipeValue(recipe, value => value.MaxAvgLv));
            values.Add(FormatRecipeValue(recipe, value => value.MinUniformity));
            values.Add(FormatRecipeValue(recipe, value => value.MinKeyLc));
            values.Add(FormatRecipeValue(recipe, value => value.MaxKeyLc));
            values.Add(string.Empty);
            values.Add(string.Empty);
            values.Add(string.Empty);
            values.Add(string.Empty);
            values.Add(string.Empty);

            string directory = Path.GetDirectoryName(destination)!;
            // Serialize this process's automatic and manual exports before acquiring a destination lease.
            lock (CsvWriteGate)
            {
                if (automatic)
                    Directory.CreateDirectory(directory);

                string model = item.Model ?? string.Empty;
                bool isModelPartition = false;
                while (true)
                {
                    // Keep the read and replacement under the same lease, including for a new file.
                    using FileStream lease = AcquireCsvWriteLease(destination);
                    List<ReadOnlyMemory<char>>? records = LoadAppendableRecords(destination, newHeaders);
                    if (records == null)
                    {
                        if (!automatic || destination != primaryDestination)
                            throw new IOException($"现有 CSV 的表头与本次结果不同，请选择新的文件名或移动原文件。{Environment.NewLine}{destination}");

                        destination = BuildPartitionPath(primaryDestination, type, newHeaders);
                        continue;
                    }

                    if (namedType.Success && HasDifferentModel(records, model))
                    {
                        if (!automatic)
                            throw new IOException($"日报文件中已有其他机种的记录，请选择新的文件名。{Environment.NewLine}{destination}");
                        if (isModelPartition)
                            throw new IOException($"日报文件中已有其他机种的记录，请检查导出目录。{Environment.NewLine}{destination}");

                        string identity = $"{model.Length.ToString(CultureInfo.InvariantCulture)}:{model}{newHeaders}";
                        destination = BuildPartitionPath(primaryDestination, type, identity);
                        isModelPartition = true;
                        continue;
                    }

                    records.Add(string.Join(",", values).AsMemory());
                    if (appendFalloutSummary)
                        records.Add(BuildFalloutSummary(records, properties.IndexOf("Result")).AsMemory());

                    // Stage beside the destination to keep replacement on the same volume.
                    string stagingPath = Path.Combine(directory, $".{Guid.NewGuid():N}.kbcsv.tmp");
                    try
                    {
                        using (var writer = new StreamWriter(stagingPath, append: false, Encoding.UTF8))
                        {
                            writer.WriteLine(newHeaders);
                            foreach (ReadOnlyMemory<char> record in records)
                                writer.WriteLine(record.Span);
                        }
                        File.Move(stagingPath, destination, overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(stagingPath))
                            File.Delete(stagingPath);
                    }

                    return destination;
                }
            }
        }

        internal static string BuildCsvWriteLeasePath(string destination)
        {
            string fileName = Path.GetFileName(destination).ToUpperInvariant();
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fileName)));
            return Path.Combine(Path.GetDirectoryName(destination)!, $".kbcsv-{key}.lock");
        }

        private static FileStream AcquireCsvWriteLease(string destination)
        {
            const int retryCount = 20;
            const int retryDelayMilliseconds = 50;
            string leasePath = BuildCsvWriteLeasePath(destination);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Windows closes and removes the exclusive file together to avoid handover races.
                    return new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
                {
                    if (attempt == retryCount)
                        throw new IOException($"同一 CSV 正在导出，请稍后重试。{Environment.NewLine}{destination}", ex);

                    Thread.Sleep(retryDelayMilliseconds);
                }
            }
        }

        private static string BuildPartitionPath(string path, string type, string partitionKey)
        {
            string partitionHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(partitionKey)))[..12];
            string stem = Path.GetFileNameWithoutExtension(path);
            string typeSuffix = $"-{type}";
            int suffixStart = stem.EndsWith(typeSuffix, StringComparison.OrdinalIgnoreCase) ? stem.Length - typeSuffix.Length : stem.Length;
            return Path.Combine(Path.GetDirectoryName(path)!, $"{stem[..suffixStart]}_{partitionHash}{stem[suffixStart..]}{Path.GetExtension(path)}");
        }

        private static bool HasDifferentModel(List<ReadOnlyMemory<char>> records, string model)
        {
            foreach (ReadOnlyMemory<char> record in records)
            {
                ReadOnlySpan<char> remaining = record.Span;
                ReadOnlySpan<char> id = DecodeCsvField(TakeCsvField(ref remaining, out bool hasModel));
                if (!hasModel || !int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) continue;
                ReadOnlySpan<char> recordedModel = DecodeCsvField(TakeCsvField(ref remaining, out _));
                if (!recordedModel.IsWhiteSpace() && !recordedModel.Equals(model, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static string GetLimitProfile(KBRecipeSnapshot? snapshot)
        {
            if (snapshot == null)
                return string.Empty;

            return snapshot.Origin == KBRecipeSnapshotOrigin.RebuiltFromCurrentRecipe
                ? $"{snapshot.RecipeName} (RebuiltFromCurrentRecipe)"
                : snapshot.RecipeName;
        }

        private static string FormatRecipeValue(KBRecipeConfig? recipe, Func<KBRecipeConfig, double> selector)
        {
            return recipe == null
                ? string.Empty
                : selector(recipe).ToString("F2", CultureInfo.InvariantCulture);
        }

        private static string ReadExistingCsv(string fileName)
        {
            using FileStream input = File.OpenRead(fileName);
            Span<byte> prefix = stackalloc byte[4];
            int bytesRead = input.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
            Encoding encoding = prefix[..bytesRead] switch
            {
                [0xFF, 0xFE, 0, 0] => new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true),
                [0, 0, 0xFE, 0xFF] => new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true),
                [0xFF, 0xFE, ..] => new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
                [0xFE, 0xFF, ..] => new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
                _ => StrictUtf8,
            };
            input.Position = 0;
            // Automatic BOM detection can replace a strict decoder with a replacement-fallback encoding.
            using var reader = new StreamReader(input, encoding, detectEncodingFromByteOrderMarks: false);
            try
            {
                const int minPooledBytes = 64 * 1024;
                const int maxPooledBytes = 4 * 1024 * 1024;
                long byteLength = input.Length;
                if (byteLength is < minPooledBytes or > maxPooledBytes)
                    return reader.ReadToEnd();

                // UTF-8, UTF-16 and UTF-32 produce at most one UTF-16 character per input byte.
                int capacity = (int)byteLength;
                char[] buffer = ArrayPool<char>.Shared.Rent(capacity);
                try
                {
                    int count = reader.ReadBlock(buffer, 0, capacity);
                    if (count < capacity || reader.Peek() < 0)
                        return new string(buffer, 0, count);

                    return string.Concat(buffer.AsSpan(0, count), reader.ReadToEnd().AsSpan());
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(buffer, clearArray: true);
                }
            }
            catch (DecoderFallbackException ex)
            {
                throw new IOException($"现有 CSV 包含无效的 {encoding.WebName} 编码字节，请修复文件或选择新的文件名。{Environment.NewLine}{fileName}", ex);
            }
        }

        private static List<ReadOnlyMemory<char>>? LoadAppendableRecords(string fileName, string headers)
        {
            string csv;
            try
            {
                csv = ReadExistingCsv(fileName);
            }
            catch (FileNotFoundException)
            {
                return [];
            }

            if (csv.Length == 0 || csv.Equals(headers, StringComparison.Ordinal))
                return [];
            if (!csv.StartsWith(headers, StringComparison.Ordinal) || csv[headers.Length] is not ('\r' or '\n'))
                return null;

            int start = headers.Length + 1;
            if (csv[headers.Length] == '\r' && start < csv.Length && csv[start] == '\n')
                start++;

            List<ReadOnlyMemory<char>> records = [];
            bool inQuotes = false;
            for (int index = start; index < csv.Length; index++)
            {
                int delimiter = csv.AsSpan(index).IndexOfAny(RecordDelimiters);
                if (delimiter < 0)
                    break;
                index += delimiter;
                char character = csv[index];
                if (character == '"')
                    inQuotes = !inQuotes;
                if (inQuotes || character is not ('\r' or '\n'))
                    continue;

                records.Add(csv.AsMemory(start, index - start));
                if (character == '\r' && index + 1 < csv.Length && csv[index + 1] == '\n')
                    index++;
                start = index + 1;
            }

            if (inQuotes)
                throw new IOException($"现有 CSV 包含未闭合的引号，请检查原文件或选择新的文件名。{Environment.NewLine}{fileName}");
            if (start < csv.Length)
                records.Add(csv.AsMemory(start));

            TrimTrailingSummaryLines(records);
            return records;
        }

        private static void TrimTrailingSummaryLines(List<ReadOnlyMemory<char>> lines)
        {
            while (lines.Count > 0 && lines[^1].Span.IsWhiteSpace())
            {
                lines.RemoveAt(lines.Count - 1);
            }

            if (lines.Count > 0 && IsFalloutSummaryLine(lines[^1].Span))
            {
                lines.RemoveAt(lines.Count - 1);
            }

            while (lines.Count > 0 && lines[^1].Span.IsWhiteSpace())
            {
                lines.RemoveAt(lines.Count - 1);
            }
        }

        private static bool IsFalloutSummaryLine(ReadOnlySpan<char> line)
            => IsFalloutSummaryField(TakeCsvField(ref line, out _));

        private static bool IsFalloutSummaryField(ReadOnlySpan<char> field)
            => DecodeCsvField(field).Equals(FalloutLabel, StringComparison.OrdinalIgnoreCase);

        private static string BuildFalloutSummary(List<ReadOnlyMemory<char>> dataLines, int resultColumnIndex)
        {
            int totalCount = 0;
            int passCount = 0;

            foreach (ReadOnlyMemory<char> line in dataLines)
            {
                // Only the summary marker and Result matter. Other columns can be skipped as spans.
                ReadOnlySpan<char> remaining = line.Span;
                for (int column = 0; ; column++)
                {
                    ReadOnlySpan<char> field = TakeCsvField(ref remaining, out bool hasNextField);
                    if (column == 0 && IsFalloutSummaryField(field))
                        break;
                    if (column == resultColumnIndex)
                    {
                        if (bool.TryParse(DecodeCsvField(field), out bool result))
                        {
                            totalCount++;
                            if (result)
                                passCount++;
                        }
                        break;
                    }
                    if (!hasNextField)
                        break;
                }
            }

            string passRate = totalCount == 0
                ? "0.00"
                : ((double)(totalCount-passCount) / totalCount * 100).ToString("F2", CultureInfo.InvariantCulture);

            return string.Join(",", new[]
            {
                EscapeCsv(FalloutLabel),
                EscapeCsv($"{passRate}% ({totalCount-passCount}/{totalCount})")
            });
        }

        private static string EscapeCsv(string? value)
        {
            string text = value ?? string.Empty;
            if (text.Contains(',') || text.Contains('"') || text.Contains('\r') || text.Contains('\n'))
            {
                return $"\"{text.Replace("\"", "\"\"")}\"";
            }

            return text;
        }

        private static ReadOnlySpan<char> TakeCsvField(ref ReadOnlySpan<char> remaining, out bool hasNextField)
        {
            bool inQuotes = false;
            for (int index = 0; index < remaining.Length; index++)
            {
                int delimiter = remaining[index..].IndexOfAny(',', '"');
                if (delimiter < 0)
                    break;
                index += delimiter;
                if (remaining[index] == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (!inQuotes)
                {
                    ReadOnlySpan<char> field = remaining[..index];
                    remaining = remaining[(index + 1)..];
                    hasNextField = true;
                    return field;
                }
            }

            hasNextField = false;
            return remaining;
        }

        private static ReadOnlySpan<char> DecodeCsvField(ReadOnlySpan<char> field)
        {
            if (!field.Contains('"'))
                return field;
            if (field.Length >= 2 && field[0] == '"' && field[^1] == '"' && !field[1..^1].Contains('"'))
                return field[1..^1];

            // Historical files may contain doubled quotes or unquoted text around a quoted portion.
            var decoded = new StringBuilder(field.Length);
            bool inQuotes = false;
            for (int i = 0; i < field.Length; i++)
            {
                char current = field[i];
                if (current == '"')
                {
                    if (inQuotes && i + 1 < field.Length && field[i + 1] == '"')
                    {
                        decoded.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                    continue;
                }
                decoded.Append(current);
            }
            return decoded.ToString().AsSpan();
        }
    }
}
