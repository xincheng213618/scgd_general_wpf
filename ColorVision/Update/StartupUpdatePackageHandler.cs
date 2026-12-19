using ColorVision.UI.Plugins;
using log4net;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Update
{
    internal enum StartupUpdatePackageKind
    {
        None,
        Application,
        Plugin,
    }

    internal enum StartupUpdateOutcome { NotHandled, Cancelled, Forwarded, Failed, HandedOff }

    /// <summary>
    /// Handles update packages before application modules, configuration, plugins, or windows are initialized.
    /// </summary>
    internal static class StartupUpdatePackageHandler
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(StartupUpdatePackageHandler));
        private static bool _openingPackage;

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

        internal static StartupUpdateOutcome HandleIfUpdatePackage(string? inputPath, string launchDirectory, bool silent)
        {
            if (Classify(inputPath) == StartupUpdatePackageKind.None)
                return StartupUpdateOutcome.NotHandled;

            try
            {
                string path = Path.GetFullPath(inputPath!, launchDirectory);
                if (ApplicationUpdateProcessCoordinator.GetPackageRecipientWindow() is IntPtr recipient)
                {
                    if (!silent && recipient != IntPtr.Zero && SingleInstanceCommandLineTransport.TrySendUpdatePackage(recipient, path))
                        return StartupUpdateOutcome.Forwarded;
                    throw new InvalidOperationException(DisplayText.Get("无法交给正在运行的 ColorVision 安装。请保存工作并关闭同一安装目录的其他窗口后重试。"));
                }

                return InstallLocalPackage(path, silent, owner: null);
            }
            catch (Exception ex)
            {
                return ReportFailure(ex, silent);
            }
        }

        // Acknowledge WM_COPYDATA before showing the prompt. Otherwise the sender remains alive
        // during the peer check or times out while the user is deciding.
        internal static bool TryQueueInteractivePackage(Window owner, string[] arguments)
        {
            if (_openingPackage || !owner.IsLoaded || !owner.IsEnabled || ApplicationUpdateOperation.IsPreparing
                || ApplicationUpdateOperation.IsCommitted || arguments is not [string path, string sender]
                || !Path.IsPathFullyQualified(path) || Classify(path) == StartupUpdatePackageKind.None
                || !int.TryParse(sender, NumberStyles.None, CultureInfo.InvariantCulture, out int senderId)
                || senderId <= 0 || senderId == Environment.ProcessId)
                return false;

            _openingPackage = true;
            _ = owner.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try
                    {
                        using Process process = Process.GetProcessById(senderId);
                        await process.WaitForExitAsync(timeout.Token);
                    }
                    catch (ArgumentException) { } // The forwarding process has already exited.
                    if (owner.IsLoaded && !owner.Dispatcher.HasShutdownStarted)
                        InstallLocalPackage(path, silent: false, owner);
                }
                catch (Exception ex)
                {
                    ReportFailure(ex, silent: false);
                }
                finally
                {
                    _openingPackage = false;
                }
            });
            return true;
        }

        internal static StartupUpdateOutcome InstallLocalPackage(string path, bool silent, Window? owner,
            Func<string, bool>? confirm = null, Func<string[], string[]?, bool>? start = null)
        {
            var kind = Classify(path);
            if (kind == StartupUpdatePackageKind.None) return StartupUpdateOutcome.NotHandled;
            try
            {
                using var readLock = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Version current = AutoUpdater.CurrentVersion ?? throw new InvalidOperationException();
                Version? target = null;
                string message;
                if (kind == StartupUpdatePackageKind.Application)
                {
                    if (!AutoUpdater.IsIncrementalPackageFileReady(path) || AutoUpdater.GetIncrementalPackageVersion(path) is not { } version)
                        throw new InvalidDataException(DisplayText.Get("无法识别增量包中的主程序版本。"));
                    if (version < current && !ApplicationVersionHistory.CanRestore(current, version, incremental: true))
                        throw new InvalidDataException(DisplayText.Get("只能回退到同一检查点的旧版本。"));
                    target = version;
                    message = ManualUpdateConfirmation.ApplicationMessage(current, version, path, incremental: true);
                }
                else
                {
                    if (!PluginUpdater.IsPluginPackageFileReady(path))
                        throw new InvalidDataException(DisplayText.Get("不是有效的插件包。"));
                    message = ManualUpdateConfirmation.PluginMessage(current, path, PluginUpdater.ReadPackageManifestForInstall(path));
                }

                if (!silent && !(confirm?.Invoke(message) ?? ManualUpdateConfirmation.Ask(message, owner)))
                    return StartupUpdateOutcome.Cancelled;

                start ??= (applications, plugins) => owner != null && plugins != null
                    ? PluginUpdater.TryUpdatePlugin(plugins)
                    : AutoUpdater.TryStartIncrementalApplicationUpdate(applications, plugins, restartApplication: true,
                        allowElevationFallback: !silent, showErrors: !silent, expectedHostVersion: target);
                return DispatchPackage(path, start);
            }
            catch (Exception ex)
            {
                return ReportFailure(ex, silent);
            }
        }

        private static StartupUpdateOutcome ReportFailure(Exception error, bool silent)
        {
            Log.Warn("Could not start local package installation.", error);
            if (!silent) MessageBox.Show(error.Message, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Warning);
            return StartupUpdateOutcome.Failed;
        }

        internal static StartupUpdateOutcome DispatchPackage(string inputPath, Func<string[], string[]?, bool> start)
        {
            StartupUpdatePackageKind kind = Classify(inputPath);
            if (kind == StartupUpdatePackageKind.None)
                return StartupUpdateOutcome.NotHandled;

            string packagePath = Path.GetFullPath(inputPath);
            bool started = kind == StartupUpdatePackageKind.Application
                ? start([packagePath], null)
                : start([], [packagePath]);
            return started ? StartupUpdateOutcome.HandedOff : StartupUpdateOutcome.Failed;
        }
    }
}
