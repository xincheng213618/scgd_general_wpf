#pragma warning disable
using System;
using System.Runtime.InteropServices;

namespace cvColorVision
{
    public partial class cvCameraCSLib
    {
        // Operation results preserve signed native error codes as int (success 1).
        // Only state/availability predicates use a bool return declaration.
        private const string LIBRARY_CVCAMERA = "cvCamera.dll";

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_ReleaseCameraManager", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public unsafe static extern int ReleaseCameraManager(IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int QHYCCDProcCallBack(int imageType, IntPtr pData, int nW, int nH, int lss, int bpp, int channels, IntPtr usrData);

        private static InvalidOperationException NativeError(string operation, int code)
        {
            string message = string.Empty;
            _ = CM_GetErrorMessage(code, ref message);
            return new InvalidOperationException($"{operation} failed: {code} {message}");
        }

    }
}
