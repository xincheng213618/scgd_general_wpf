using ColorVision.Engine.Services.PhyCameras.Configs;
using System;
using System.IO;

namespace ColorVision.Engine.Services.PhyCameras;

internal static class CalibrationFilePaths
{
    internal const string DefaultImportRoot = @"D:\CVCalibration";

    internal static string GetLegacyDirectory(PhyCamera camera) =>
        Path.Combine(camera.Config.FileServerCfg.FileBasePath, camera.Code, "cfg");

    internal static string? GetDefaultImportDirectory(PhyCamera camera)
    {
        var config = camera.Config.FileServerCfg;
        // The old cross-machine file service still addresses calibration files by the configured root.
        if (config.Endpoint != "127.0.0.1" || string.IsNullOrWhiteSpace(config.FileBasePath)
            || !string.Equals(config.FileBasePath.TrimEnd('\\', '/'), FileSeviceConfig.DefaultFileBasePath, StringComparison.OrdinalIgnoreCase))
            return null;

        return Path.Combine(DefaultImportRoot, camera.Code);
    }

    internal static bool TryResolve(PhyCamera camera, string? storedPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(storedPath)) return false;

        if (Path.IsPathFullyQualified(storedPath))
        {
            fullPath = storedPath;
            return true;
        }

        if (string.IsNullOrWhiteSpace(camera.Config.FileServerCfg.FileBasePath)) return false;
        fullPath = Path.Combine(GetLegacyDirectory(camera), storedPath);
        return true;
    }
}
