using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace ColorVision.Core;

/// <summary>One initialized CV_algorithm.dll per absolute provider path. Calls own their handles and outputs.</summary>
public sealed class CvAlgorithmRuntime
{
    private const string OpenCvName = "opencv_world401.dll";
    private const DllImportSearchPath Dependencies = DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32;
    private static readonly Dictionary<string, CvAlgorithmRuntime> Modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly IntPtr module;
    private readonly Create create;
    private readonly Release release;

    public string LibraryPath { get; }
    public string? OpenCvPath { get; }
    public string? Version { get; }

    public static CvAlgorithmRuntime Open(string path, params string[] requiredExports)
    {
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException("服务算法库需要 x64 进程。");
        string fullPath = Path.GetFullPath(path);
        lock (Modules)
        {
            if (!Modules.TryGetValue(fullPath, out var runtime))
            {
                runtime = new CvAlgorithmRuntime(fullPath, requiredExports);
                Modules.Add(fullPath, runtime);
            }
            else runtime.RequireExports(requiredExports);
            return runtime;
        }
    }

    private CvAlgorithmRuntime(string path, string[] requiredExports)
    {
        // Keep the same OpenCV choice regardless of which adapter runs first. Never replace an active binding.
        string appOpenCv = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", OpenCvName);
        var assembly = typeof(CvAlgorithmRuntime).Assembly;
        IntPtr dependency = LoadedOpenCv() == null && File.Exists(appOpenCv)
            ? NativeLibrary.Load(appOpenCv, assembly, Dependencies) : IntPtr.Zero;
        try { module = NativeLibrary.Load(path, assembly, Dependencies); }
        finally { if (dependency != IntPtr.Zero) NativeLibrary.Free(dependency); }
        try
        {
            string? actualPath = FindModulePath(candidate => candidate.BaseAddress == module);
            if (actualPath == null || !string.Equals(actualPath, path, StringComparison.OrdinalIgnoreCase))
                throw new DllNotFoundException($"服务算法库路径不匹配，预期 {path}，实际 {actualPath}。");
            LibraryPath = actualPath;
            Version = FileVersionInfo.GetVersionInfo(actualPath).FileVersion;
            OpenCvPath = LoadedOpenCv();
            create = Export<Create>("CV_Ali_creatHandle");
            release = Export<Release>("CV_Ali_releaseHandle");
            RequireExports(requiredExports);
            Export<Initialize>("CV_Ali_initial")();
        }
        catch { NativeLibrary.Free(module); throw; }
        // The provider owns global state. Keep initialized modules alive until process exit.
    }

    private void RequireExports(string[] names)
    {
        foreach (string name in names) _ = NativeLibrary.GetExport(module, name);
    }

    private static string? FindModulePath(Func<ProcessModule, bool> matches)
    {
        using var process = Process.GetCurrentProcess();
        return process.Modules.Cast<ProcessModule>().FirstOrDefault(matches)?.FileName;
    }

    private static string? LoadedOpenCv() => FindModulePath(module =>
        string.Equals(module.ModuleName, OpenCvName, StringComparison.OrdinalIgnoreCase));

    public T Export<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));

    public IntPtr CreateHandle() => create();
    public void ReleaseHandle(IntPtr handle) => release(handle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void Initialize();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr Create();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Release(IntPtr handle);
}
