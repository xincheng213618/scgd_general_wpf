using MvCamCtrl.NET;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Conoscope.MVS;

// Keep the SDK descriptor with its display name. Filtering the list must never
// change which native device the selected row opens.
internal sealed record MvsPreviewDevice(string DisplayName, MyCamera.MV_CC_DEVICE_INFO Info)
{
    public static int Enumerate(bool onlyCs200, out List<MvsPreviewDevice> devices)
    {
        devices = [];
        MyCamera.MV_CC_DEVICE_INFO_LIST list = new();
        int result = MyCamera.MV_CC_EnumDevices_NET(MyCamera.MV_GIGE_DEVICE | MyCamera.MV_USB_DEVICE, ref list);
        if (result != MyCamera.MV_OK)
        {
            return result;
        }

        for (int i = 0; i < list.nDeviceNum; i++)
        {
            var device = Marshal.PtrToStructure<MyCamera.MV_CC_DEVICE_INFO>(list.pDeviceInfo[i]);
            if (TryBuildDeviceListItem(device, out string displayName, out string modelName)
                && (!onlyCs200 || modelName.Contains("CS200", StringComparison.OrdinalIgnoreCase)))
            {
                devices.Add(new MvsPreviewDevice(displayName, device));
            }
        }

        return result;
    }

    private static bool TryBuildDeviceListItem(MyCamera.MV_CC_DEVICE_INFO device, out string displayName, out string modelName)
    {
        displayName = string.Empty;
        modelName = string.Empty;

        if (device.nTLayerType == MyCamera.MV_GIGE_DEVICE)
        {
            MyCamera.MV_GIGE_DEVICE_INFO_EX gigeInfo = (MyCamera.MV_GIGE_DEVICE_INFO_EX)MyCamera.ByteToStruct(device.SpecialInfo.stGigEInfo, typeof(MyCamera.MV_GIGE_DEVICE_INFO_EX));
            modelName = DecodeDeviceText(gigeInfo.chModelName);
            displayName = BuildDeviceDisplayName("GEV", DecodeDeviceText(gigeInfo.chUserDefinedName), DecodeDeviceText(gigeInfo.chManufacturerName), modelName, DecodeDeviceText(gigeInfo.chSerialNumber));
            return true;
        }

        if (device.nTLayerType == MyCamera.MV_USB_DEVICE)
        {
            MyCamera.MV_USB3_DEVICE_INFO_EX usbInfo = (MyCamera.MV_USB3_DEVICE_INFO_EX)MyCamera.ByteToStruct(device.SpecialInfo.stUsb3VInfo, typeof(MyCamera.MV_USB3_DEVICE_INFO_EX));
            modelName = DecodeDeviceText(usbInfo.chModelName);
            displayName = BuildDeviceDisplayName("U3V", DecodeDeviceText(usbInfo.chUserDefinedName), DecodeDeviceText(usbInfo.chManufacturerName), modelName, DecodeDeviceText(usbInfo.chSerialNumber));
            return true;
        }

        return false;
    }

    private static string BuildDeviceDisplayName(string prefix, string userDefinedName, string manufacturerName, string modelName, string serialNumber)
    {
        string modelDisplayName = FormatObservationCameraModelName(modelName);
        string name = !string.IsNullOrWhiteSpace(modelDisplayName)
            ? modelDisplayName
            : (!string.IsNullOrWhiteSpace(userDefinedName) ? userDefinedName : manufacturerName);

        return string.IsNullOrWhiteSpace(serialNumber)
            ? $"{prefix}: {name}"
            : $"{prefix}: {name} ({serialNumber})";
    }

    private static string FormatObservationCameraModelName(string modelName)
    {
        return modelName.Contains("CS200", StringComparison.OrdinalIgnoreCase) ? "MV-CS200" : modelName.Trim();
    }

    private static string DecodeDeviceText(byte[] value)
    {
        if (value.Length == 0 || value[0] == '\0')
        {
            return string.Empty;
        }

        Encoding encoding = MyCamera.IsTextUTF8(value) ? Encoding.UTF8 : Encoding.Default;
        return encoding.GetString(value).TrimEnd('\0').Trim();
    }

    private static string DecodeDeviceText(string value)
    {
        return value?.TrimEnd('\0').Trim() ?? string.Empty;
    }
}
