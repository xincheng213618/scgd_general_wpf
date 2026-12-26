using ColorVision.Core;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.RC;
using log4net;
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Algorithm.Local;

internal sealed class ServiceAlgorithmException(string code) : InvalidOperationException($"SDK return failed => {code}")
{
    internal string Code => code;
}

internal interface IServiceAlgorithmLibrary
{
    string? Version { get; }
    string Run(ViewResultAlgType type, LocalFlowFrameLease image, string template, string roi, CancellationToken stop);
}

/// <summary>Locate the installed algorithm provider without loading any SDK exports.</summary>
public static class ServiceAlgorithmLocator
{
    public static string? FindInstalled(bool includeDevelopmentService = false)
    {
        if (!Environment.Is64BitProcess) return null;
        return FindService("CVMainService_x64") ?? (includeDevelopmentService ? FindService("CVMainService_dev") : null);
    }

    internal static string? FindKeyboardLibrary() => Environment.Is64BitProcess
        ? FindService("CVMainService_x64", "CVAlgorithm.dll") : null;

    private static string? FindService(string name, string library = "CV_algorithm.dll")
    {
        try { return ResolvePath(ServiceManagerUitl.GetServiceExecutablePath(name), library); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            LogManager.GetLogger(typeof(ServiceAlgorithmLocator)).Warn($"无法定位 {name} 的算法库。", ex);
            return null;
        }
    }

    // AlgorithmPlugin loads CV_algorithm.dll next to itself. Camera has a different DLL with the same name.
    internal static string? ResolvePath(string? executable, string fileName = "CV_algorithm.dll")
    {
        if (string.IsNullOrEmpty(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable)) return null;
        string directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executable))!, "plugin", "Algorithm");
        string library = Path.Combine(directory, fileName);
        return File.Exists(Path.Combine(directory, "AlgorithmPlugin.dll")) && File.Exists(library) ? library : null;
    }
}

internal sealed class ServiceAlgorithmLibrary : IServiceAlgorithmLibrary
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ServiceAlgorithmLibrary));
    private static readonly object LoadLock = new();
    private static ServiceAlgorithmLibrary? loaded;
    private readonly CvAlgorithmRuntime runtime;
    private readonly Calculate mtf, findCross;
    private const int ResultCapacity = 4 * 1024 * 1024;
    // Keep two warm buffers for paired measurements. Additional calls rent independently.
    private static readonly ArrayPool<byte> ResultBuffers = ArrayPool<byte>.Create(ResultCapacity, maxArraysPerBucket: 2);

    internal string LibraryPath => runtime.LibraryPath;
    internal string? OpenCvPath => runtime.OpenCvPath;
    public string? Version => runtime.Version;

    internal static ServiceAlgorithmLibrary? TryOpen()
    {
        if (!Environment.Is64BitProcess) return null;
        lock (LoadLock)
        {
            try
            {
                string? path = ServiceAlgorithmLocator.FindInstalled();
                if (path == null) return null;
                if (loaded == null) loaded = new ServiceAlgorithmLibrary(path);
                // Do not silently reuse the old provider after a change of service installation.
                return string.Equals(loaded.LibraryPath, path, StringComparison.OrdinalIgnoreCase) ? loaded : null;
            }
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
                or IOException or UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
            {
                Log.Warn("无法加载本机服务的算法库，继续使用算法服务。", error);
                return null;
            }
        }
    }

    private ServiceAlgorithmLibrary(string path)
    {
        const string mtfEntry = "CV_Ali_calcMtf", crossEntry = "CV_Ali_findCross";
        runtime = CvAlgorithmRuntime.Open(path, mtfEntry, crossEntry);
        mtf = runtime.Export<Calculate>(mtfEntry);
        findCross = runtime.Export<Calculate>(crossEntry);
        Log.Info($"本地流程使用服务算法库 {LibraryPath} ({Version}), OpenCV={OpenCvPath}");
    }

    public string Run(ViewResultAlgType type, LocalFlowFrameLease image, string template, string roi, CancellationToken stop)
    {
        Calculate calculate = type switch
        {
            ViewResultAlgType.MTF => mtf,
            ViewResultAlgType.FindCross => findCross,
            _ => throw new NotSupportedException(type.ToString())
        };
        stop.ThrowIfCancellationRequested();
        var info = image.Metadata;
        if (info.PrimaryBufferKind != LocalFrameBufferKind.CvRaw || !image.IsRawFlipApplied ||
            info.Width <= 0 || info.Height <= 0 || info.SourceBpp is not (8 or 16) || info.Channels is not (1 or 3) ||
            image.RawPointer == IntPtr.Zero || image.RawLength != checked(info.Width * info.Height * info.Channels * (info.SourceBpp / 8)))
            throw new InvalidOperationException("算法输入需要方向已确定、连续排列的 8/16 位单通道或三通道 RAW 帧。");

        IntPtr handle = runtime.CreateHandle();
        if (handle == IntPtr.Zero) throw new InvalidOperationException($"无法创建 {type} 算法句柄。");
        try
        {
            return RunWithResultBuffer(type, output =>
            {
                int length = ResultCapacity, bpp = 0, channels = 0;
                int code = calculate(handle, info.Width, info.Height, info.SourceBpp, info.Channels, image.RawPointer,
                    template, roi, output, ref length, ref bpp, ref channels, IntPtr.Zero);
                stop.ThrowIfCancellationRequested();
                return (code, length);
            });
        }
        finally { runtime.ReleaseHandle(handle); }
    }

    internal static string RunWithResultBuffer(ViewResultAlgType type, Func<byte[], (int Code, int Length)> calculate)
    {
        byte[] output = ResultBuffers.Rent(ResultCapacity);
        try
        {
            // The SDK may leave resultLength at capacity. Never read a previous call's suffix.
            Array.Clear(output, 0, ResultCapacity);
            var (code, length) = calculate(output);
            if (code != 1) throw new ServiceAlgorithmException(DescribeError(code));
            int end = Array.IndexOf(output, (byte)0, 0, ResultCapacity);
            if (end <= 0 || length < end || length > ResultCapacity) throw new InvalidDataException($"{type} SDK 返回的结果长度无效。");
            return Encoding.UTF8.GetString(output, 0, end);
        }
        finally { ResultBuffers.Return(output); }
    }

    private static string DescribeError(int code) => code switch
    {
        0 => "FAILED", 2 => "PART_SUCCESS", -1 => "ERR_LENGTH", -2 => "ERR_FILE", -3 => "ERR_JSON", _ => "UNKNOWN"
    };

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Calculate(IntPtr handle, int width, int height, int bpp, int channels, IntPtr pixels,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string template, [MarshalAs(UnmanagedType.LPUTF8Str)] string roi,
        [Out] byte[] result, ref int length, ref int showBpp, ref int showChannels, IntPtr showData);
}
