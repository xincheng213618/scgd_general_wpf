extern alias HikMvsSdk;
using MyCamera = HikMvsSdk::MvCamCtrl.NET.MyCamera;
using cvColorVision;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal static class HikCameraNetwork
{
    internal static HikIpSnapshot Scan()
    {
        var hosts = new List<HikHostAddress>();
        var reserved = new HashSet<uint>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4)) continue;
            var properties = adapter.GetIPProperties();
            foreach (var gateway in properties.GatewayAddresses)
                if (gateway.Address.AddressFamily == AddressFamily.InterNetwork) reserved.Add(Number(gateway.Address));
            foreach (var ip in properties.UnicastAddresses)
            {
                if (ip.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                bool eligible = adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                    && ip.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred;
                hosts.Add(new(Number(ip.Address), Number(ip.IPv4Mask), eligible));
            }
        }
        return new(cvCameraCSLib.WithHikDeviceList(Discover), hosts, reserved);
    }

    private static uint Number(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static List<HikIpDevice> Discover()
    {
        // CM_Open already initialized MVS. Do not finalize the process-wide runtime here.
        MyCamera.MV_CC_DEVICE_INFO_LIST list = new();
        Check(MyCamera.MV_CC_EnumDevices_NET(MyCamera.MV_GIGE_DEVICE, ref list), "EnumDevices");
        var devices = new List<HikIpDevice>();
        for (int i = 0; i < list.nDeviceNum; i++)
        {
            var native = Marshal.PtrToStructure<MyCamera.MV_CC_DEVICE_INFO>(list.pDeviceInfo[i]);
            if (native.nTLayerType != MyCamera.MV_GIGE_DEVICE) continue;
            var info = (MyCamera.MV_GIGE_DEVICE_INFO)MyCamera.ByteToStruct(native.SpecialInfo.stGigEInfo, typeof(MyCamera.MV_GIGE_DEVICE_INFO));
            ulong mac = ((ulong)native.nMacAddrHigh << 32) | native.nMacAddrLow;
            var camera = new HikCameraAddress(info.chSerialNumber.TrimEnd('\0'), mac, info.nCurrentIp, info.nCurrentSubNetMask, info.nNetExport);
            devices.Add(new(camera, (ip, mask) => ForceIp(native, ip, mask)));
        }
        return devices;
    }

    private static void ForceIp(MyCamera.MV_CC_DEVICE_INFO device, uint ip, uint mask)
    {
        var camera = new MyCamera();
        Check(camera.MV_CC_CreateDevice_NET(ref device), "CreateDevice");
        try
        {
            // Set the current on-link address only. Do not switch the camera to persistent/static IP mode.
            Check(camera.MV_GIGE_ForceIpEx_NET(ip, mask, 0), "ForceIpEx");
        }
        finally
        {
            int result = camera.MV_CC_DestroyDevice_NET();
            if (result != 0) log4net.LogManager.GetLogger(typeof(HikCameraNetwork)).Warn($"[HikCameraIp] DestroyDevice=0x{result:X8}");
        }
    }

    private static void Check(int result, string operation)
    {
        if (result != 0) throw new InvalidOperationException($"MVS {operation} (0x{result:X8})");
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint SendARP(uint destination, uint source, out ulong mac, ref uint length);

    internal static bool HasArpReply(uint host, uint ip)
    {
        uint length = sizeof(ulong);
        uint result = SendARP(BinaryPrimitives.ReverseEndianness(ip), BinaryPrimitives.ReverseEndianness(host), out _, ref length);
        return result switch
        {
            0 => true,
            67 => false, // ERROR_BAD_NET_NAME: no ARP response on the selected local subnet.
            _ => throw new Win32Exception((int)result)
        };
    }
}
