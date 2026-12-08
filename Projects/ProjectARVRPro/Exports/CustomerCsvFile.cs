using ColorVision.Common.Utilities;
using System.IO;

namespace ProjectARVRPro.Exports;

internal static class CustomerCsvFile
{
    internal static string GetSerialFileName(string serialNumber) => Tool.SanitizeFileName($"C_{serialNumber}.csv");

    internal static string Write(string directory, string fileName, IEnumerable<ObjectiveTestCsvRow> rows)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, fileName);
        IEnumerable<string> lines = rows.Select(static row => row.ToCsvLine()).Prepend(ProjectARVRResultCsvExporter.Header);
        AtomicResultFile.Write(path, stagingPath => File.WriteAllLines(stagingPath, lines));
        return path;
    }
}
