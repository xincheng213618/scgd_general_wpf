using System;
using System.IO;

namespace ColorVision.Update
{
    internal enum StartupUpdatePackageKind
    {
        None,
        Application,
        Plugin,
    }

    internal enum StartupUpdateOutcome { NotHandled, Failed, HandedOff }

    /// <summary>
    /// Handles update packages before application modules, configuration, plugins, or windows are initialized.
    /// </summary>
    internal static class StartupUpdatePackageHandler
    {
        internal static StartupUpdatePackageKind Classify(string? inputPath)
        {
            if (string.IsNullOrWhiteSpace(inputPath))
                return StartupUpdatePackageKind.None;

            string extension = Path.GetExtension(inputPath);
            if (string.Equals(extension, ".cvx", StringComparison.OrdinalIgnoreCase))
                return StartupUpdatePackageKind.Application;
            if (string.Equals(extension, ".cvxp", StringComparison.OrdinalIgnoreCase))
                return StartupUpdatePackageKind.Plugin;
            return StartupUpdatePackageKind.None;
        }

        internal static StartupUpdateOutcome HandleIfUpdatePackage(string? inputPath,
            Func<string[], string[]?, bool>? start = null)
        {
            StartupUpdatePackageKind kind = Classify(inputPath);
            if (kind == StartupUpdatePackageKind.None)
                return StartupUpdateOutcome.NotHandled;

            string packagePath = Path.GetFullPath(inputPath!);
            start ??= (applications, plugins) => AutoUpdater.TryStartIncrementalApplicationUpdate(
                applications, plugins, restartApplication: true, allowElevationFallback: true, showErrors: true);
            bool started = kind == StartupUpdatePackageKind.Application
                ? start([packagePath], null)
                : start([], [packagePath]);
            return started ? StartupUpdateOutcome.HandedOff : StartupUpdateOutcome.Failed;
        }
    }
}
