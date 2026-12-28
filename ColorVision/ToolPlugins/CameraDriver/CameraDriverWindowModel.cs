using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.UI;
using ColorVision.UI.Desktop.Download;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ToolPlugins.CameraDriver
{
    internal static class CameraDriverText
    {
        internal static string Get(string key) => Properties.Resources.ResourceManager.GetString("CameraDriverWizard" + key, Properties.Resources.Culture) ?? key;
        internal static string Describe(CameraDriverInstallationStatus status) =>
            status.IsInstalled ? string.Format(Get("InstalledFormat"), status.RegisteredVersion)
            : status.HasPartialInstallation ? Get("Incomplete") : Get("Missing");
    }

    internal sealed class CameraDriverPackageDownloader(Func<IDownloadService> resolveService, string cacheDirectory,
        Func<string?> getAuthorization, LocalPackageSearch search)
    {
        private static string GetFileName(string url) => url switch
        {
            CameraDriverInstallationService.DownloadUrl => CameraDriverInstallationService.InstallerFileName,
            CameraDriverInstallationService.HikMvsDownloadUrl => CameraDriverInstallationService.HikMvsInstallerFileName,
            _ => throw new InvalidDataException(CameraDriverText.Get("UnexpectedPath"))
        };

        public IAsyncEnumerable<string> FindLocalAsync(string url, CancellationToken token) =>
            search.FindAsync(Path.Combine(cacheDirectory, "CameraDriver"), GetFileName(url), token);

        public async Task<string> DownloadAsync(string url, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fileName = GetFileName(url);
            IDownloadService service = resolveService();
            string directory = Path.Combine(cacheDirectory, "CameraDriver", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            service.ShowDownloadWindow();
            service.Download(url, directory, getAuthorization(), path => completion.TrySetResult(path));
            string? downloadedPath = await completion.Task.WaitAsync(TimeSpan.FromMinutes(30), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(downloadedPath)) throw new IOException(CameraDriverText.Get("DownloadFailed"));
            string expectedPath = Path.GetFullPath(Path.Combine(directory, fileName));
            if (!string.Equals(Path.GetFullPath(downloadedPath), expectedPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(CameraDriverText.Get("UnexpectedPath"));
            return expectedPath;
        }
    }

    internal sealed record DriverCheck(bool Installed, string Summary, string Details);

    internal sealed class CameraDriverRow(string name, string hint, string downloadUrl, string installedMessage,
        Func<CancellationToken, Task<DriverCheck>> query, Func<string, CancellationToken, Task<int>> install) : ViewModelBase
    {
        public string Name => name;
        public string Hint => hint;
        public string DownloadUrl => downloadUrl;
        public string InstalledMessage => installedMessage;
        public bool Installed => _check?.Installed == true;
        public string Summary => _check?.Summary ?? CameraDriverText.Get(_checking ? "Checking" : "Unknown");
        public string Details => _check?.Details ?? string.Empty;
        public string InstallText => CameraDriverText.Get(Installed ? "ReinstallAction" : "InstallAction");
        public string InstallLabel => $"{Name} · {InstallText}";
        public bool RestartRequired { get; private set; }
        public string Error { get; private set; } = string.Empty;
        private DriverCheck? _check;
        private bool _checking = true;

        public static CameraDriverRow[] Create(ICameraDriverInstallationService qhy) =>
        [
            new("ColorVision (QHY)", CameraDriverText.Get("InstallHint"), CameraDriverInstallationService.DownloadUrl, CameraDriverText.Get("InstalledResult"),
                async token =>
                {
                    var status = await qhy.QueryAsync(token);
                    return new(status.IsInstalled, CameraDriverText.Describe(status),
                        string.Format(CameraDriverText.Get("VersionDetailsFormat"),
                            status.RegisteredVersion?.ToString() ?? "—", status.FirmwareVersion?.ToString() ?? "—", status.IoVersion?.ToString() ?? "—"));
                }, qhy.InstallAsync),
            new(CameraDriverText.Get("HikName"), CameraDriverText.Get("HikHint"), CameraDriverInstallationService.HikMvsDownloadUrl, CameraDriverText.Get("HikResult"),
                async token =>
                {
                    var status = await HikMvsInstallationStatus.QueryAsync(token);
                    string summary = status.IsInstalled ? CameraDriverText.Get("HikInstalled")
                        : CameraDriverText.Get(status.HasPartialInstallation ? "HikIncomplete" : "HikMissing");
                    string missing = CameraDriverText.Get("NotDetected");
                    string found = CameraDriverText.Get("Detected");
                    return new(status.IsInstalled, summary, string.Format(CameraDriverText.Get("HikDetails"),
                        status.RuntimeVersion?.ToString() ?? "—", status.GigE ? found : missing, status.Usb3 ? found : missing,
                        status.FrameGrabbers.Count > 0 ? string.Join(", ", status.FrameGrabbers) : missing));
                }, CameraDriverInstallationService.InstallHikMvsAsync)
        ];

        public async Task RefreshAsync(CancellationToken token)
        {
            _check = null;
            _checking = true;
            Error = string.Empty;
            NotifyStateChanged();
            try { _check = await query(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Error = string.Format(CameraDriverText.Get("ErrorFormat"), ex.Message); }
            finally { _checking = false; NotifyStateChanged(); }
        }

        public async Task<int> InstallAsync(string path, CancellationToken token)
        {
            int exitCode = await install(path, token);
            token.ThrowIfCancellationRequested();
            RestartRequired = exitCode is 3010 or 1641;
            await RefreshAsync(token);
            return exitCode;
        }

        private void NotifyStateChanged()
        {
            OnPropertyChanged(nameof(Summary));
            OnPropertyChanged(nameof(Details));
            OnPropertyChanged(nameof(Error));
            OnPropertyChanged(nameof(InstallText));
            OnPropertyChanged(nameof(InstallLabel));
            OnPropertyChanged(nameof(RestartRequired));
        }
    }

    internal sealed class CameraDriverWindowModel(ICameraDriverInstallationService installationService,
        CameraDriverPackageDownloader downloader) : ViewModelBase
    {
        private bool _isBusy;
        private string _operationMessage = string.Empty;

        public CameraDriverRow[] Drivers { get; } = CameraDriverRow.Create(installationService);
        public string Title => CameraDriverText.Get("Header");
        public string SourceHint => CameraDriverText.Get("SourceHint");
        public string RefreshText => CameraDriverText.Get("RecheckAction");
        public string DownloadPageText => CameraDriverText.Get("DownloadPage");
        public string CloseText => Properties.Resources.ResourceManager.GetString("Close", Properties.Resources.Culture) ?? "Close";
        public bool IsBusy => _isBusy;
        public bool CanRefresh => !IsBusy;
        public bool CanInstall => !IsBusy && !Drivers.Any(row => row.RestartRequired);
        public string OperationMessage => _operationMessage;

        public async Task RefreshAsync(CancellationToken cancellationToken)
        {
            if (IsBusy) return;
            _isBusy = true;
            _operationMessage = string.Empty;
            NotifyStateChanged();
            try
            {
                await Task.WhenAll(Drivers.Select(row => row.RefreshAsync(cancellationToken)));
                if (Drivers.Any(row => row.RestartRequired)) _operationMessage = CameraDriverText.Get("RestartRequired");
            }
            finally { _isBusy = false; NotifyStateChanged(); }
        }

        public async Task InstallAsync(CameraDriverRow driver, CancellationToken cancellationToken)
        {
            if (!CanInstall || !Drivers.Contains(driver)) return;
            _isBusy = true;
            _operationMessage = $"{driver.Name} · {CameraDriverText.Get("Searching")}";
            NotifyStateChanged();
            try
            {
                int exitCode = await InstallFromPackageAsync(driver, cancellationToken);
                _operationMessage = driver.RestartRequired ? CameraDriverText.Get("RestartRequired")
                    : exitCode != 0 ? string.Format(CameraDriverText.Get("ExitCodeFormat"), exitCode)
                    : driver.Error.Length != 0 ? string.Empty
                    : driver.Installed ? driver.InstalledMessage : CameraDriverText.Get("InstallIncomplete");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { _operationMessage = CameraDriverText.Get("Cancelled"); }
            catch (Exception ex) { _operationMessage = string.Format(CameraDriverText.Get("ErrorFormat"), ex.Message); }
            finally { _isBusy = false; NotifyStateChanged(); }
        }

        private async Task<int> InstallFromPackageAsync(CameraDriverRow driver, CancellationToken token)
        {
            async Task<int> InstallFileAsync(string path)
            {
                token.ThrowIfCancellationRequested();
                _operationMessage = $"{driver.Name} · {CameraDriverText.Get("Working")}{Environment.NewLine}{path}";
                NotifyStateChanged();
                return await driver.InstallAsync(path, token);
            }

            await foreach (string path in downloader.FindLocalAsync(driver.DownloadUrl, token))
            {
                try { return await InstallFileAsync(path); }
                // The existing installer rejects wrong content before launch. Never retry UAC or process failures.
                catch (InvalidDataException) { }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }

            token.ThrowIfCancellationRequested();
            _operationMessage = $"{driver.Name} · {CameraDriverText.Get("Downloading")}";
            NotifyStateChanged();
            return await InstallFileAsync(await downloader.DownloadAsync(driver.DownloadUrl, token));
        }

        private void NotifyStateChanged()
        {
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanRefresh));
            OnPropertyChanged(nameof(CanInstall));
            OnPropertyChanged(nameof(OperationMessage));
        }
    }
}
