using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.RC;
using log4net;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

// AlgorithmPlugin loads CV_algorithm.dll next to itself. Camera has a different DLL with the same name.
internal sealed class ServiceAlgorithmLibrary : IServiceAlgorithmLibrary
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ServiceAlgorithmLibrary));
    private static readonly object LoadLock = new();
    private static ServiceAlgorithmLibrary? loaded;
    private const string OpenCvName = "opencv_world401.dll";
    private const DllImportSearchPath Dependencies = DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32;
    private readonly CreateHandle create;
    private readonly ReleaseHandle release;
    private readonly Calculate mtf, findCross;
    private readonly byte[] output = new byte[4 * 1024 * 1024];

    internal string LibraryPath { get; }
    internal string? OpenCvPath { get; }
    public string? Version { get; }

    internal static string? ResolvePath(string? executable)
    {
        if (string.IsNullOrEmpty(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable)) return null;
        string directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executable))!, "plugin", "Algorithm");
        string library = Path.Combine(directory, "CV_algorithm.dll");
        return File.Exists(Path.Combine(directory, "AlgorithmPlugin.dll")) && File.Exists(library) ? library : null;
    }

    internal static ServiceAlgorithmLibrary? TryOpen()
    {
        if (!Environment.Is64BitProcess) return null;
        lock (LoadLock)
        {
            try
            {
                string? path = ResolvePath(ServiceManagerUitl.GetServiceExecutablePath("CVMainService_x64"));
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

    private static string? FindModulePath(Func<ProcessModule, bool> matches)
    {
        using var process = Process.GetCurrentProcess();
        return process.Modules.Cast<ProcessModule>().FirstOrDefault(matches)?.FileName;
    }

    private static string? LoadedOpenCv() => FindModulePath(module =>
        string.Equals(module.ModuleName, OpenCvName, StringComparison.OrdinalIgnoreCase));

    private ServiceAlgorithmLibrary(string path)
    {
        // Keep the application's OpenCV binding stable even when this is its first native operation.
        string appOpenCv = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", OpenCvName);
        var assembly = typeof(ServiceAlgorithmLibrary).Assembly;
        IntPtr dependency = LoadedOpenCv() == null && File.Exists(appOpenCv)
            ? NativeLibrary.Load(appOpenCv, assembly, Dependencies) : IntPtr.Zero;
        IntPtr module;
        try { module = NativeLibrary.Load(path, assembly, Dependencies); }
        finally { if (dependency != IntPtr.Zero) NativeLibrary.Free(dependency); }
        try
        {
            string? actualPath = FindModulePath(candidate => candidate.BaseAddress == module);
            if (actualPath == null || !string.Equals(actualPath, path, StringComparison.OrdinalIgnoreCase))
                throw new DllNotFoundException($"服务算法库路径不匹配，预期 {path}，实际 {actualPath}。");
            LibraryPath = actualPath;
            Version = FileVersionInfo.GetVersionInfo(actualPath).FileVersion;
            T Export<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
            create = Export<CreateHandle>("CV_Ali_creatHandle");
            release = Export<ReleaseHandle>("CV_Ali_releaseHandle");
            mtf = Export<Calculate>("CV_Ali_calcMtf");
            findCross = Export<Calculate>("CV_Ali_findCross");
            OpenCvPath = LoadedOpenCv();
            Export<Initialize>("CV_Ali_initial")();
            Log.Info($"服务算法库已加载 {path} ({Version}), OpenCV={OpenCvPath}");
        }
        catch { NativeLibrary.Free(module); throw; }
        // Keep the initialized module loaded for the lifetime of this process.
    }

    public string Run(ViewResultAlgType type, LocalFlowFrameLease image, string template, string roi, CancellationToken stop)
    {
        Calculate calculate = type switch
        {
            ViewResultAlgType.MTF => mtf,
            ViewResultAlgType.FindCross => findCross,
            _ => throw new NotSupportedException(type.ToString())
        };
        lock (output)
        {
            stop.ThrowIfCancellationRequested();
            var info = image.Metadata;
            if (info.PrimaryBufferKind != LocalFrameBufferKind.CvRaw || !image.IsRawFlipApplied ||
                info.Width <= 0 || info.Height <= 0 || info.SourceBpp is not (8 or 16) || info.Channels is not (1 or 3) ||
                image.RawPointer == IntPtr.Zero || image.RawLength != checked(info.Width * info.Height * info.Channels * (info.SourceBpp / 8)))
                throw new InvalidOperationException("算法输入需要方向已确定、连续排列的 8/16 位单通道或三通道 RAW 帧。");

            IntPtr handle = create();
            if (handle == IntPtr.Zero) throw new InvalidOperationException($"无法创建 {type} 算法句柄。");
            try
            {
                // Some versions leave resultLength at capacity. Read only the terminated result of this call.
                Array.Clear(output);
                int length = output.Length, bpp = 0, channels = 0;
                int code = calculate(handle, info.Width, info.Height, info.SourceBpp, info.Channels, image.RawPointer,
                    template, roi, output, ref length, ref bpp, ref channels, IntPtr.Zero);
                stop.ThrowIfCancellationRequested();
                if (code != 1) throw new ServiceAlgorithmException(DescribeError(code));
                int end = Array.IndexOf(output, (byte)0);
                if (end <= 0 || length < end || length > output.Length) throw new InvalidDataException($"{type} SDK 返回的结果长度无效。");
                return Encoding.UTF8.GetString(output, 0, end);
            }
            finally { release(handle); }
        }
    }

    private static string DescribeError(int code) => code switch
    {
        0 => "FAILED", 2 => "PART_SUCCESS", -1 => "ERR_LENGTH", -2 => "ERR_FILE", -3 => "ERR_JSON", _ => "UNKNOWN"
    };

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void Initialize();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr CreateHandle();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReleaseHandle(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Calculate(IntPtr handle, int width, int height, int bpp, int channels, IntPtr pixels,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string template, [MarshalAs(UnmanagedType.LPUTF8Str)] string roi,
        [Out] byte[] result, ref int length, ref int showBpp, ref int showChannels, IntPtr showData);
}
