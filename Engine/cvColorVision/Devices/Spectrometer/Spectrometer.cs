using System;
using System.Runtime.InteropServices;
using System.Text;

#pragma warning disable CA2101 // 按 cvCamera.dll 的 ABI 封送各入口。波长和幅值文件加载使用宽字符路径。

namespace cvColorVision
{
    /// <summary>
    /// 光谱仪相关操作
    /// </summary>
    public static class Spectrometer
    {
        private const string LIBRARY_CVCAMERA = "cvCamera.dll";
        public const int CloseFailedErrorCode = -13013;
        public const int SdkFaultErrorCode = -13025;
        public const int AutoExposureCancelledErrorCode = -13026;
        public const int AutoExposureNotConvergedErrorCode = -13027;
        public const int AutoExposureInvalidErrorCode = -13028;
        public const int RawCaptureInvalidArgumentErrorCode = -13029;
        public const int RawCaptureBufferTooSmallErrorCode = -13030;
        public const int GaolitongUsbSerialErrorCode = -13031;

        // EXPORTC MYDLL BOOL STDCALL CM_GetErrorMessage(int nErr, char* szMsg, int& strLen);
        [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        public static extern int CM_GetErrorMessage( int nErr, StringBuilder szMsg, ref int strLen);

        /// <summary>
        /// 根据错误码获取对应的错误描述信息
        /// </summary>
        /// <param name="errorCode">CM_ 系列函数返回的错误码</param>
        /// <returns>可读的错误信息；成功(1)时返回空字符串</returns>
        public static string GetErrorMessage(int errorCode)
        {
            if (errorCode == 1) return string.Empty;
            if (errorCode == CloseFailedErrorCode) return "光谱仪驱动关闭设备失败，端口可能仍被占用。请重启程序后再连接。";
            if (errorCode == SdkFaultErrorCode) return "光谱仪底层 SDK 发生异常，已停止调用该驱动。请重启程序后重新连接；若仍失败，请发送反馈。";
            if (errorCode == AutoExposureCancelledErrorCode) return "光谱仪自动曝光已停止。";
            if (errorCode == AutoExposureNotConvergedErrorCode) return "自动曝光无法收敛，请检查光路、亮度和 ND 设置，或改用手动积分时间。";
            if (errorCode == AutoExposureInvalidErrorCode) return "自动曝光参数或光谱数据无效，请检查积分时间上限、起始时间和设备状态。";
            if (errorCode == RawCaptureInvalidArgumentErrorCode) return "原始光谱采集参数无效，请检查积分时间、平均次数和采样缓冲区。";
            if (errorCode == RawCaptureBufferTooSmallErrorCode) return "原始光谱采样点数超出缓冲区容量。";
            if (errorCode == GaolitongUsbSerialErrorCode) return "高利通 USB 序列号为空、未找到或重复。请核对设备列表并选择唯一的序列号。";
            try
            {
                const int bufferSize = 1024;
                StringBuilder sb = new StringBuilder(bufferSize);
                int len = bufferSize;
                int lookupResult = CM_GetErrorMessage(errorCode, sb, ref len);
                if (lookupResult != 1) return $"未知错误 (错误码: {errorCode})";
                string msg = sb.ToString();
                return string.IsNullOrEmpty(msg) ? $"未知错误 (错误码: {errorCode})" : $"{errorCode} ErrorMessage:{msg}" ;
            }
            catch
            {
                return $"未知错误 (错误码: {errorCode})";
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int Emission_CallBack(IntPtr strText, int nLen);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_CreateEmission", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public static extern IntPtr CM_CreateEmission(int nType, Emission_CallBack lpCallBack);

        public static IntPtr CM_CreateEmission(SpectrometerType type, Emission_CallBack lpCallBack) => CM_CreateEmission((int)type, lpCallBack);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_ReleaseEmission", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_ReleaseEmission(IntPtr handle);

        [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_SetEmissionSP100(IntPtr handle, bool bEnable, int nStartPos, int nEndPos, double m_dMeanThreshold);

        [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_Emission_SetSmoothingMethod(IntPtr handle, int method);

        //连接光谱仪
        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Emission_Init", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_Emission_Init(IntPtr handle, int nComPort, int dwBaudRate);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "spectrometerOpenGaolitongUsb", ExactSpelling = true,
            CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true, CallingConvention = CallingConvention.StdCall)]
        private static extern int OpenGaolitongUsb(IntPtr handle, string serialNumber);

        public static int CM_Emission_InitGaolitongUsb(IntPtr handle, string serialNumber)
        {
            if (string.IsNullOrWhiteSpace(serialNumber) || serialNumber.Contains('\0'))
                return GaolitongUsbSerialErrorCode;
            return OpenGaolitongUsb(handle, serialNumber.Trim());
        }

        //关闭光谱仪
        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Emission_Close", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_Emission_Close(IntPtr handle);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Emission_LoadWavaLengthFileW", CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_Emission_LoadWavaLengthFile(IntPtr handle, string szFileName);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Emission_LoadMagiudeFileW", CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_Emission_LoadMagiudeFile(IntPtr handle, string szFileName);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Emission_GetSerialNumber", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_GetSpectrSerialNumber(IntPtr handle, StringBuilder szSerialNum);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Emission_GetAllSN", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_Emission_GetAllSN(int nType, int nComPort, StringBuilder sn, int len);

        public static int CM_Emission_GetAllSN(SpectrometerType type, int nComPort, StringBuilder sn, int len) => CM_Emission_GetAllSN((int)type, nComPort, sn, len);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Emission_CaptureRaw", ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
        private static extern int CaptureRawNative(IntPtr handle, float integrationTimeMs, int numberOfAverage, [Out] double[] samples, int sampleCapacity, out int sampleCount);

        /// <summary>Samples the current optical path. Only the returned prefix of the buffer is valid.</summary>
        public static int CaptureRawSamples(IntPtr handle, float integrationTimeMs, int numberOfAverage, double[] destination, out int sampleCount)
        {
            ArgumentNullException.ThrowIfNull(destination);
            return CaptureRawNative(handle, integrationTimeMs, numberOfAverage, destination, destination.Length, out sampleCount);
        }

        /// <summary>Captures samples for the float calibration interfaces and clears unused slots on success.</summary>
        public static int CaptureRawSamples(IntPtr handle, float integrationTimeMs, int numberOfAverage, float[] destination, out int sampleCount)
        {
            ArgumentNullException.ThrowIfNull(destination);
            var samples = new double[destination.Length];
            int code = CaptureRawSamples(handle, integrationTimeMs, numberOfAverage, samples, out sampleCount);
            if (code != 1) return code;

            for (int i = 0; i < sampleCount; i++)
                destination[i] = (float)samples[i];
            Array.Clear(destination, sampleCount, destination.Length - sampleCount);
            return code;
        }

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Emission_GetData", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_Emission_GetData(IntPtr handle, TRIGGER_MODE TriggerMode, float fIntTime, int iAveNum, int iFilterBW, float[] fDarkData, float fDx, float fDy, float fSetWL1, float fSetWL2, ref COLOR_PARA dPara);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int AutoTime_CallBack(int time, double spectum);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate int EmissionCancellationCallback();

        [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_Emission_GetAutoTimeCancelable(IntPtr handle, ref float fIntTime, int iLimitTime, float fTimeB, int nSaturation, EmissionCancellationCallback? cancelled);

        [DllImport(LIBRARY_CVCAMERA, EntryPoint = "CM_Emission_GetAutoTimeEx", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
        public static extern int CM_Emission_GetAutoTimeEx(IntPtr handle, ref float fIntTime, int iLimitTime, float fTimeB, float dMaxva1, AutoTime_CallBack autoTime_CallBack);

    }
}
#pragma warning restore CA2101
