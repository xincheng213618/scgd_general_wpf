#pragma warning disable
using System;
using System.Runtime.InteropServices;

namespace cvColorVision
{
    public partial class cvCameraCSLib
    {
        [DllImport(LIBRARY_CVCAMERA, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
        public static extern unsafe int CM_ConvertHikBayerRg16Q2(ushort* raw, nuint rawSamples,
            ushort* rgb, nuint rgbSamples, int width, int height);

        [DllImport(LIBRARY_CVCAMERA, CharSet = CharSet.Auto, EntryPoint = "CM_SetCallBack",  CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_SetCallBack(IntPtr handle, QHYCCDProcCallBack callback, IntPtr obj);

        [DllImport(LIBRARY_CVCAMERA, CharSet = CharSet.Auto, EntryPoint = "CM_UnregisterCallBack", CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_UnregisterCallBack(IntPtr handle);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_GetSrcFrameInfo", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public unsafe static extern uint CM_GetSrcFrameInfo(IntPtr handle, ref uint w, ref uint h, ref uint bpp, ref uint channels);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_SetCameraROI", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public unsafe static extern int CM_SetCameraROI(IntPtr handle, UInt32 ex, UInt32 ey, UInt32 ew, UInt32 eh);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_GetCameraROI",
           CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public unsafe static extern int CM_GetCameraROI(IntPtr handle, ref UInt32 ex, ref UInt32 ey, ref UInt32 ew, ref UInt32 eh);
    }
}
