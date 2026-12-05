using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using System;
using System.IO;

namespace ColorVision.Engine.Services.Devices.Spectrum;

internal static class SpectrumResultFiles
{
    internal static float[] ReadSamples(SpectumResultEntity row, SpectrumMeasurementFileRoots? roots)
    {
        if (!string.IsNullOrWhiteSpace(row.fPL_file_name))
        {
            var fileRoots = roots ?? new(null, null, Environment.CurrentDirectory);
            string? path = FindExistingPath(row.fPL_file_name, fileRoots);
            if (path != null)
            {
                var fileSamples = SpectrumStoredJson.ReadSamples(File.ReadAllText(path));
                if (fileSamples is { Length: > 0 }) return fileSamples;
            }
        }

        return SpectrumStoredJson.ReadSamples(row.fPL) ?? [];
    }

    internal static string? FindExistingPath(string fileName, SpectrumMeasurementFileRoots roots)
    {
        if (Path.IsPathRooted(fileName))
        {
            if (!roots.AllowWorkingDirectory && !Path.IsPathFullyQualified(fileName)) return null;
            string absolute = Path.GetFullPath(fileName, roots.WorkingDirectory);
            return File.Exists(absolute) ? absolute : null;
        }

        return FindUnder(roots.DataRoot) ?? FindUnder(roots.ServiceDirectory)
            ?? (roots.AllowWorkingDirectory && string.IsNullOrWhiteSpace(roots.DataRoot) ? FindUnder(roots.WorkingDirectory) : null);

        string? FindUnder(string? root)
        {
            if (string.IsNullOrWhiteSpace(root)) return null;
            string candidate = Path.GetFullPath(Path.Combine(root, fileName), roots.WorkingDirectory);
            return File.Exists(candidate) ? candidate : null;
        }
    }
}
