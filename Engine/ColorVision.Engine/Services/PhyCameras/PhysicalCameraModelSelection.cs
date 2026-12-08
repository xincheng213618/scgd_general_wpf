using ColorVision.Common.Utilities;
using cvColorVision;
using log4net;
using System;
using System.Data.Common;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.Services.PhyCameras;

internal static class PhysicalCameraModelSelection
{
    private static readonly ILog log = LogManager.GetLogger(typeof(PhysicalCameraModelSelection));

    private static CameraModel Family(CameraModel model) => model switch
    {
        CameraModel.HK_USB or CameraModel.HK_CARD or CameraModel.HK_FG_CARD => CameraModel.HK_USB,
        CameraModel.MIL_CL_CARD or CameraModel.MIL_CXP_CARD => CameraModel.MIL_CL_CARD,
        _ => model
    };

    internal static bool Allows(CameraModel? anchor, CameraModel candidate) =>
        anchor == null || Family(anchor.Value) == Family(candidate);

    internal static bool IsValidObservation(cvCameraCSLib.CameraDiscoveryItem camera) =>
        Enum.IsDefined(camera.CameraModel) && !string.IsNullOrWhiteSpace(camera.CameraId)
        && string.Equals(Tool.GetMD5(camera.CameraId), camera.MD5Id, StringComparison.OrdinalIgnoreCase);

    internal static CameraModel? FindDiscoveredModel(string? cameraCode)
    {
        try
        {
            return SingleFamilyModel(PhysicalCameraDiscoveryStore.Local.GetModels(cameraCode));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException)
        {
            log.Warn("Failed to read the local camera discovery cache.", ex);
            return null;
        }
    }

    internal static CameraModel? SingleFamilyModel(CameraModel[] models) =>
        models.Length > 0 && models.All(model => Allows(models[0], model)) ? models[0] : null;
}
