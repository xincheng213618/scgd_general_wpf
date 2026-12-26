using ColorVision.Engine.Services.Devices.Camera.Local;
using log4net;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Algorithm.Local;

// The KB provider is CVAlgorithm.dll, not the handle-based CV_algorithm.dll used for MTF.
internal sealed class KeyboardAlgorithmLibrary
{
    private static readonly object LoadLock = new();
    private readonly object runLock = new();
    private static KeyboardAlgorithmLibrary? loaded;
    private readonly string path;
    private readonly Calculate calculate;
    internal string? Version { get; }

    internal static KeyboardAlgorithmLibrary? TryOpen()
    {
        try { return Open(); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or IOException or UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            LogManager.GetLogger(typeof(KeyboardAlgorithmLibrary)).Warn("本机 KB 算法库不可用，继续使用算法服务。", e);
            return null;
        }
    }

    internal static KeyboardAlgorithmLibrary Open()
    {
        string path = ServiceAlgorithmLocator.FindKeyboardLibrary()
            ?? throw new DllNotFoundException("找不到本机 KB 算法库，请检查 CVMainService_x64 的 plugin\\Algorithm\\CVAlgorithm.dll。");
        lock (LoadLock)
        {
            loaded ??= new KeyboardAlgorithmLibrary(path);
            if (!string.Equals(loaded.path, path, StringComparison.OrdinalIgnoreCase))
                throw new DllNotFoundException("KB 算法库安装路径已变更，请重启应用。");
            return loaded;
        }
    }

    private KeyboardAlgorithmLibrary(string library)
    {
        path = Path.GetFullPath(library);
        // Match the camera and MTF loader even when KB is the first algorithm used in the process.
        const string openCv = "opencv_world401.dll";
        const DllImportSearchPath search = DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32;
        string bundled = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", openCv);
        var assembly = typeof(KeyboardAlgorithmLibrary).Assembly;
        using var process = Process.GetCurrentProcess();
        bool alreadyLoaded = process.Modules.Cast<ProcessModule>().Any(m => string.Equals(m.ModuleName, openCv, StringComparison.OrdinalIgnoreCase));
        IntPtr dependency = !alreadyLoaded && File.Exists(bundled) ? NativeLibrary.Load(bundled, assembly, search) : IntPtr.Zero;
        IntPtr module;
        try { module = NativeLibrary.Load(path, assembly, search); }
        catch (DllNotFoundException error)
        {
            throw new DllNotFoundException("无法加载 KB 算法库。请检查随包的 OpenCV 4.0.1 是否包含 photo 模块，及本机算法目录中的 CVAlgorithm.dll、cvOled.dll 和依赖。", error);
        }
        finally { if (dependency != IntPtr.Zero) NativeLibrary.Free(dependency); }
        try
        {
            process.Refresh();
            var actual = process.Modules.Cast<ProcessModule>().FirstOrDefault(m => m.BaseAddress == module)?.FileName;
            if (!string.Equals(actual, path, StringComparison.OrdinalIgnoreCase))
                throw new DllNotFoundException($"KB 算法库路径不匹配：{actual}");
            Version = FileVersionInfo.GetVersionInfo(path).FileVersion;
            T Export<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
            var setMainPath = Export<SetMainPath>("CV_SetMainPath");
            var initialize = Export<Initialize>("CV_Init");
            calculate = Export<Calculate>("CVA_CM_CalcKeyBoardBySocketGray");
            setMainPath("Algorithm", Path.GetDirectoryName(path) + Path.DirectorySeparatorChar);
            initialize(string.Empty);
        }
        catch { NativeLibrary.Free(module); throw; }
        // The SDK holds process-wide state. Keep the initialized module loaded for the process lifetime.
    }

    internal (ushort[] Values, uint[] Counts, byte[] Annotation) Run(LocalFlowFrameLease image, KeyboardTemplate template, CancellationToken stop)
    {
        var info = image.Metadata;
        int keyCount = template.Keys.Length;
        int width = keyCount, height = 2;
        ushort[] values = new ushort[checked(keyCount * 2 * info.Channels)];
        uint[] counts = new uint[checked(keyCount * 2)];
        byte[] annotation = new byte[checked(info.Width * info.Height * 3)];
        int code;
        // Unlike MTF, this API has no per-request handle.
        lock (runLock)
        {
            stop.ThrowIfCancellationRequested();
            code = calculate(info.Width, info.Height, info.SourceBpp, info.Channels, image.RawPointer, template.Json,
                ref width, ref height, values, counts, annotation);
        }
        stop.ThrowIfCancellationRequested();
        if (code != 1 || width != keyCount || height != 2)
            throw new ServiceAlgorithmException($"KB ({code}, {width}×{height})");
        // The SDK may leave empty regions unwritten. Do not persist uninitialized samples.
        for (int i = 0; i < counts.Length; i++)
            if (counts[i] == 0) Array.Clear(values, i * info.Channels, info.Channels);
        return (values, counts, annotation);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate void SetMainPath(string app, string directory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate void Initialize(string dllPath);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int Calculate(int width, int height, int bpp, int channels, IntPtr pixels, string json,
        ref int resultWidth, ref int resultHeight, [Out] ushort[] values, [Out] uint[] counts, [Out] byte[] annotation);
}
