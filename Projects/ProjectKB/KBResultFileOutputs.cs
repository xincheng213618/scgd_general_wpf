using ColorVision.Common.Utilities;
using System.IO;
using System.Text.RegularExpressions;

namespace ProjectKB;

internal sealed record KBResultFileOutputFailure(string Kind, Exception Error, bool BlocksCompletion)
{
    internal string Details => $"{Kind} {Error.Message}";
}

internal static class KBResultFileOutputs
{
    private static readonly Regex InvalidModelPathCharacters = new(
        $"[{Regex.Escape(new string(Path.GetInvalidFileNameChars()) + new string(Path.GetInvalidPathChars()))}]");

    internal static IReadOnlyList<KBResultFileOutputFailure> Write(KBItemMaster item, ViewResultManagerConfig config,
        Func<KBItemMaster, string> buildSummary, Action<string> logWrite)
    {
        var failures = new List<KBResultFileOutputFailure>();
        if (config.SaveText)
            TryWrite("TXT", blocksCompletion: true, () =>
            {
                string path = Path.Combine(config.TextSavePath, BuildTextFileName(item));
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                string result = $"{item.SN},{(item.Result ? "Pass" : "Fail")}, ,";
                logWrite($"结果正在写入{path},result:{result}");
                File.WriteAllText(path, result);
            });

        if (config.SaveSummary)
            TryWrite("Summary", blocksCompletion: false, () =>
            {
                string model = InvalidModelPathCharacters.Replace(item.Model ?? string.Empty, string.Empty);
                string directory = Path.Combine(config.SummarySavePath, model);
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, BuildTextFileName(item));
                string summary = buildSummary(item);
                logWrite($"Summary 正在写入 {path}");
                File.WriteAllText(path, summary);
            });

        if (config.AutoSaveLvCsv)
            TryWrite("LV CSV", blocksCompletion: true, () => WriteCsv(config.CsvSavePath, KBCsvDataType.Lv));
        if (config.AutoSaveLcCsv)
            TryWrite("LC CSV", blocksCompletion: true, () => WriteCsv(config.LcCsvSavePath, KBCsvDataType.Lc));

        return failures;

        void TryWrite(string kind, bool blocksCompletion, Action write)
        {
            try
            {
                write();
            }
            catch (Exception ex)
            {
                failures.Add(new(kind, ex, blocksCompletion));
            }
        }

        void WriteCsv(string savePath, KBCsvDataType dataType)
        {
            string path = ViewResultManager.BuildCsvPath(item, savePath, dataType);
            string savedPath = item.SaveDailyCsv(path, dataType, config.AppendFalloutSummary);
            logWrite($"writecsv:{savedPath}");
        }
    }

    private static string BuildTextFileName(KBItemMaster item) => Tool.SanitizeFileName($"{item.SN}-{item.CreateTime:yyyyMMddHHmmssffff}.txt");
}
