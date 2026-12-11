using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.FileIO;

namespace ColorVision.UI.Tests;

internal static class CameraFileTestData
{
    internal static void WriteAcquisition<T>(string path, T acquisition)
        => CVFileMetadata.SetProperties(path, new Dictionary<string, CVFileProperty>
        {
            [CameraFileMetadata.AcquisitionKind] = CameraFileMetadata.CreateProperty(acquisition)
        });

    internal static void WriteCalibration(string path, ColorCalibrationSnapshot calibration, bool canReplay)
        => CVFileMetadata.SetProperties(path, calibration.CreateProperties(canReplay));
}
