using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.ToolPlugins.CameraDriver;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class CameraDriverTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("ColorVision-Driver-");

    [Fact]
    public void HikRequiresNativeRuntimeAndMatchingTransportEvenWhenUsbDriverIsStaged()
    {
        string runtime = root.CreateSubdirectory("Win64_x64").FullName;
        HikMvsInstallationStatus Inspect() => HikMvsInstallationStatus.Inspect(root.FullName, [runtime], CancellationToken.None);
        File.WriteAllText(Path.Combine(runtime, "MvCameraControl.Net.dll"), "binding");
        Assert.False(Inspect().IsInstalled);
        Assert.False(Inspect().HasPartialInstallation);

        var package = root.CreateSubdirectory(@"DriverStore\FileRepository\mvu3v.inf_amd64_fixture");
        File.WriteAllText(Path.Combine(package.FullName, "mvu3v.inf"), "inf");
        File.WriteAllText(Path.Combine(package.FullName, "mvu3v.sys"), "driver");
        File.Copy(Path.Combine(Environment.SystemDirectory, "kernel32.dll"), Path.Combine(runtime, "MvCameraControl.dll"));
        File.WriteAllText(Path.Combine(runtime, "MVGigEVisionSDK.dll"), "GigE");
        var mismatch = Inspect();
        Assert.True(mismatch.HasPartialInstallation);
        Assert.False(mismatch.IsInstalled);

        File.WriteAllText(Path.Combine(runtime, "MvUsb3vTL.dll"), "USB");
        var installed = Inspect();
        Assert.True(installed.IsInstalled);
        Assert.True(installed.Usb3);
        Assert.False(installed.GigE);
        Assert.Empty(installed.FrameGrabbers);
    }

    [Fact]
    public void FrameGrabberNeedsItsOwnProducerAndDriver()
    {
        File.Copy(Path.Combine(Environment.SystemDirectory, "kernel32.dll"), Path.Combine(root.FullName, "MvCameraControl.dll"));
        string drivers = root.CreateSubdirectory("drivers").FullName;
        File.WriteAllText(Path.Combine(drivers, "MvGigEFrameGrabber.sys"), "GEV");
        File.WriteAllText(Path.Combine(root.FullName, "MvFGProducerCML.cti"), "CML");
        Assert.False(HikMvsInstallationStatus.Inspect(root.FullName, [root.FullName], default).IsInstalled);
        File.WriteAllText(Path.Combine(root.FullName, "MvFGProducerGEV.cti"), "GEV");
        var installed = HikMvsInstallationStatus.Inspect(root.FullName, [root.FullName], default);
        Assert.True(installed.IsInstalled);
        Assert.Equal("GEV", Assert.Single(installed.FrameGrabbers));
        Assert.False(installed.GigE);
    }

    [Fact]
    public async Task ChoosingHikDownloadsOnlyHikAndRejectsAnUnverifiedExecutable()
    {
        var download = new DownloadStub();
        var model = new CameraDriverWindowModel(new CameraDriverInstallationService(),
            new CameraDriverPackageDownloader(() => download, root.FullName, () => null));
        var hik = Assert.Single(model.Drivers, row => row.DownloadUrl == CameraDriverInstallationService.HikMvsDownloadUrl);
        var qhy = Assert.Single(model.Drivers, row => row.DownloadUrl == CameraDriverInstallationService.DownloadUrl);
        var pending = model.InstallAsync(hik, default);
        Assert.False(model.CanInstall);
        await model.InstallAsync(qhy, default);
        Assert.Equal(CameraDriverInstallationService.HikMvsDownloadUrl, Assert.Single(download.Urls));
        download.Complete(CameraDriverInstallationService.HikMvsInstallerFileName);
        await pending;
        Assert.Contains("checksum mismatch", model.OperationMessage);
        Assert.True(model.CanInstall);

        var second = model.InstallAsync(qhy, default);
        Assert.Equal(CameraDriverInstallationService.DownloadUrl, download.Urls.Last());
        download.Complete(CameraDriverInstallationService.HikMvsInstallerFileName);
        await second;
        Assert.Contains(CameraDriverText.Get("UnexpectedPath"), model.OperationMessage);
    }

    [Fact]
    public async Task ClosingDuringDownloadDoesNotLaunchInstallerWhenDownloadManagerFinishes()
    {
        var download = new DownloadStub();
        var qhy = new QhyStub();
        var model = new CameraDriverWindowModel(qhy, new CameraDriverPackageDownloader(() => download, root.FullName, () => null));
        var driver = Assert.Single(model.Drivers, row => row.DownloadUrl == CameraDriverInstallationService.DownloadUrl);
        await driver.RefreshAsync(default);
        Assert.Empty(download.Urls);
        using var lifetime = new CancellationTokenSource();
        var task = model.InstallAsync(driver, lifetime.Token);
        lifetime.Cancel();
        download.Complete(CameraDriverInstallationService.InstallerFileName);
        await task;
        Assert.False(qhy.Launched);
        Assert.False(model.IsBusy);
    }

    [Fact]
    public async Task QhyRechecksAfterInstallationAndDoesNotReportSuccessFromExitCodeAlone()
    {
        var download = new DownloadStub();
        var model = new CameraDriverWindowModel(new QhyStub(), new CameraDriverPackageDownloader(() => download, root.FullName, () => null));
        var driver = Assert.Single(model.Drivers, row => row.DownloadUrl == CameraDriverInstallationService.DownloadUrl);
        await driver.RefreshAsync(default);
        Assert.True(driver.Installed);
        var pending = model.InstallAsync(driver, default);
        download.Complete(CameraDriverInstallationService.InstallerFileName);
        await pending;
        Assert.False(driver.Installed);
        Assert.Equal(CameraDriverText.Get("InstallIncomplete"), model.OperationMessage);
    }

    private sealed class QhyStub : ICameraDriverInstallationService
    {
        public bool Launched { get; private set; }
        public Task<CameraDriverInstallationStatus> QueryAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CameraDriverInstallationStatus(new Version(1, 0), new Version(1, 0), Launched ? null : new Version(1, 0), true));

        public Task<int> InstallAsync(string installerPath, CancellationToken cancellationToken)
        {
            Launched = true;
            return Task.FromResult(0);
        }
    }

    private sealed class DownloadStub : IDownloadService
    {
        public List<string> Urls { get; } = [];
        private string directory = string.Empty;
        private Action<string?>? callback;
        public void Download(string url, string saveDir, string? authorization, Action<string?>? onCompleted)
        {
            Urls.Add(url);
            directory = saveDir;
            callback = onCompleted;
        }

        public void Complete(string fileName)
        {
            string path = Path.Combine(directory, fileName);
            File.WriteAllText(path, "incomplete download");
            callback!(path);
        }

        public void ShowDownloadWindow() { }
        public void CloseDownloadWindow() { }
    }

    public void Dispose() => root.Delete(recursive: true);
}
