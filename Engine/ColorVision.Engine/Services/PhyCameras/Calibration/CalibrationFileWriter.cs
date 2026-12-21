using log4net;
using System.IO;

namespace ColorVision.Engine.Services.PhyCameras.Calibration;

internal static class CalibrationFileWriter
{
    private static readonly ILog log = LogManager.GetLogger(typeof(CalibrationFileWriter));

    internal static void Replace(string temporary, string destination, string? backup = null)
    {
        File.Replace(temporary, destination, backup);
        log.Info($"标定文件已保存，文件={destination}");
    }
}
