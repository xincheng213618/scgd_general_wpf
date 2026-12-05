using ColorVision.Common.Utilities;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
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
        string? textPath = null;
        if (config.SaveText)
            TryWrite("TXT", blocksCompletion: true, () =>
            {
                textPath = Path.GetFullPath(Path.Combine(config.TextSavePath, BuildTextFileName(item)));
                Directory.CreateDirectory(Path.GetDirectoryName(textPath)!);
                string result = $"{item.SN},{(item.Result ? "Pass" : "Fail")}, ,";
                logWrite($"结果正在写入{textPath},result:{result}");
                File.WriteAllText(textPath, result);
            });

        if (config.SaveSummary)
            TryWrite("Summary", blocksCompletion: false, () =>
            {
                string model = InvalidModelPathCharacters.Replace(item.Model ?? string.Empty, string.Empty);
                string path = Path.GetFullPath(Path.Combine(config.SummarySavePath, model, BuildTextFileName(item)));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string summary = buildSummary(item);
                if (IsSameOutputFile(path, textPath))
                {
                    WriteDistinctSummary(path, summary, logWrite);
                    return;
                }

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

    private static bool IsSameOutputFile(string path, string? textPath)
    {
        if (textPath == null)
            return false;
        if (string.Equals(path, textPath, StringComparison.OrdinalIgnoreCase))
            return true;

        // The short TXT has already been written. A directory or file alias can now resolve to its file ID.
        try
        {
            FileIdInformation summary = ReadFileIdentity(path);
            FileIdInformation text = ReadFileIdentity(textPath);
            return summary.VolumeSerialNumber == text.VolumeSerialNumber && summary.IdLow == text.IdLow && summary.IdHigh == text.IdHigh;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static FileIdInformation ReadFileIdentity(string path)
    {
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        const int fileIdInfo = 18;
        if (GetFileInformationByHandleEx(handle, fileIdInfo, out FileIdInformation information, (uint)Marshal.SizeOf<FileIdInformation>()))
            return information;

        var error = new Win32Exception(Marshal.GetLastWin32Error());
        throw new IOException($"无法读取结果文件身份 {path} {error.Message}", error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInformation
    {
        public ulong VolumeSerialNumber;
        public ulong IdLow;
        public ulong IdHigh;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileIdInformation information, uint size);

    private static void WriteDistinctSummary(string path, string summary, Action<string> logWrite)
    {
        string stem = Path.ChangeExtension(path, null) + "_Summary";
        string extension = Path.GetExtension(path);
        string stagingPath = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.kbsum.tmp");
        FileStream staging = File.Open(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (staging)
            using (var writer = new StreamWriter(staging))
            {
                writer.Write(summary);
            }

            for (int suffix = 1; ; suffix++)
            {
                string candidate = suffix == 1 ? stem + extension : $"{stem}_{suffix.ToString(CultureInfo.InvariantCulture)}{extension}";
                if (File.Exists(candidate))
                    continue;

                logWrite($"Summary 正在写入 {candidate}");
                try
                {
                    File.Move(stagingPath, candidate);
                    return;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                    // Another exporter published this name first.
                }
            }
        }
        catch (Exception writeError)
        {
            try
            {
                File.Delete(stagingPath);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"{writeError.Message}{Environment.NewLine}无法清除汇总暂存文件 {stagingPath} {cleanupError.Message}",
                    new AggregateException(writeError, cleanupError));
            }
            throw;
        }
    }

    private static string BuildTextFileName(KBItemMaster item) => Tool.SanitizeFileName($"{item.SN}-{item.CreateTime:yyyyMMddHHmmssffff}.txt");
}
