using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Engine.Services.Devices.Camera;

// Inspect the installation without loading MVS, initializing the SDK or enumerating live cameras.
public sealed record HikMvsInstallationStatus(Version? RuntimeVersion, bool GigE, bool Usb3,
    IReadOnlyList<string> FrameGrabbers, bool HasPartialInstallation)
{
    public bool IsInstalled => RuntimeVersion != null && (GigE || Usb3 || FrameGrabbers.Count > 0);

    public static Task<HikMvsInstallationStatus> QueryAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Query(cancellationToken), cancellationToken);

    internal static HikMvsInstallationStatus Query(CancellationToken token = default) =>
        Inspect(Environment.SystemDirectory, RuntimeDirectories(), token);

    private static IEnumerable<string> RuntimeDirectories()
    {
        foreach (string common in new[] { Environment.SpecialFolder.CommonProgramFilesX86, Environment.SpecialFolder.CommonProgramFiles }
            .Select(Environment.GetFolderPath).Where(path => path.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return Path.Combine(common, "MVS", "Runtime", "Win64_x64");
    }

    internal static HikMvsInstallationStatus Inspect(string systemDirectory, IEnumerable<string> runtimeDirectories, CancellationToken token)
    {
        string store = Path.Combine(systemDirectory, "DriverStore", "FileRepository");
        bool HasDriver(string inf, string sys)
        {
            token.ThrowIfCancellationRequested();
            // USB and PCIe packages can be staged before a device is connected, with no active service yet.
            return Exists(Path.Combine(systemDirectory, "drivers", sys)) ||
                (Directory.Exists(store) && Directory.EnumerateDirectories(store, inf + "_amd64_*")
                    .Any(dir => Exists(Path.Combine(dir, inf)) && Exists(Path.Combine(dir, sys))));
        }

        bool gigE = HasDriver("neugevsf.inf", "neugevfilter.sys");
        bool usb3 = HasDriver("mvu3v.inf", "mvu3v.sys");
        var cards = new List<string>();
        foreach (string type in new[] { "CML", "CXP", "GEV", "XoF" })
        {
            string name = "Mv" + (type == "GEV" ? "GigE" : type) + "FrameGrabber";
            if (HasDriver(name + ".inf", name + ".sys")) cards.Add(type);
        }

        bool partial = gigE || usb3 || cards.Count != 0;
        Version? version = null;
        foreach (string directory in runtimeDirectories)
        {
            token.ThrowIfCancellationRequested();
            bool Has(string file) => Exists(Path.Combine(directory, file));
            string runtime = Path.Combine(directory, "MvCameraControl.dll");
            if (!File.Exists(runtime)) continue;
            partial = true;
            if (!IsX64(runtime) || CameraDriverInstallationService.ReadFileVersion(runtime) is not Version current) continue;
            version ??= current;
            // Direct GigE/USB enumeration uses the transport DLLs. Only frame grabbers require GenTL producers.
            bool hasGigE = gigE && Has("MVGigEVisionSDK.dll");
            bool hasUsb3 = usb3 && Has("MvUsb3vTL.dll");
            var matched = cards.Where(type => Has($"MvFGProducer{type}.cti")).ToArray();
            if (hasGigE || hasUsb3 || matched.Length != 0)
                return new(current, hasGigE, hasUsb3, matched, false);
        }
        return new(version, false, false, [], partial);
    }

    private static bool Exists(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    private static bool IsX64(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            return pe.PEHeaders.CoffHeader.Machine == Machine.Amd64;
        }
        catch (BadImageFormatException) { return false; }
    }
}
