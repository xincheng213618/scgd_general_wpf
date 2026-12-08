extern alias HikMvsSdk;
using PixelType = HikMvsSdk::MvCamCtrl.NET.MyCamera.MvGvspPixelType;
using cvColorVision;
using System;

namespace ColorVision.Engine.Services.Devices.Camera.Diagnostics;

internal static class HikBayerConversion
{
    internal const string AcceleratedRoute = "CustomQ2";

    internal static bool CanAccelerate(PixelType format, uint width, uint height) =>
        format == PixelType.PixelType_Gvsp_BayerRG16 && width >= 32 && width % 16 == 0 && height >= 4 && height % 2 == 0;

    internal static unsafe bool TryAccelerate(ReadOnlySpan<ushort> raw, Span<ushort> rgb, uint width, uint height)
    {
        try
        {
            fixed (ushort* source = raw)
            fixed (ushort* destination = rgb)
                return cvCameraCSLib.CM_ConvertHikBayerRg16Q2(source, (nuint)raw.Length, destination, (nuint)rgb.Length,
                    checked((int)width), checked((int)height)) == cvErrorDefine.CV_ERR_SUCCESS;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }
}
