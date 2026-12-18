using ColorVision.Recovery;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace ColorVision.UI.Tests;

public sealed class StartupRegistryCheckerTests : IDisposable
{
    private readonly string _registryPath = $@"Software\ColorVision\Tests\StartupRecovery-{Guid.NewGuid():N}";

    [Fact]
    public void RenderingPreferenceFollowsInstallationAndDoesNotPersistTheOneTimeArgument()
    {
        const string directory = @"C:\Test\ColorVision";
        var once = new StartupRenderingMode(["--software-rendering"], directory, _registryPath);
        Assert.Equal(RenderMode.SoftwareOnly, once.Mode);
        Assert.False(once.AlwaysUseSoftware);
        Assert.Null(Registry.CurrentUser.OpenSubKey(_registryPath));

        var normal = new StartupRenderingMode([], directory, _registryPath);
        Assert.Equal(RenderMode.Default, normal.Mode);
        normal.SavePreference(true);
        Assert.Equal(RenderMode.SoftwareOnly, new StartupRenderingMode([], @"c:\test\ColorVision\", _registryPath).Mode);
        Assert.Equal(RenderMode.Default, new StartupRenderingMode([], @"C:\Test\Other", _registryPath).Mode);
        var forced = new StartupRenderingMode(["--software-rendering"], directory, _registryPath);
        forced.SavePreference(false);
        Assert.Equal(RenderMode.SoftwareOnly, forced.Mode);
        Assert.Equal(RenderMode.Default, new StartupRenderingMode([], directory, _registryPath).Mode);
    }

    [Fact]
    public void RecoverySavesTheModeForStartupAndRespectsLiveSessionGuards()
    {
        WpfTestHost.Invoke(() =>
        {
            const string directory = @"C:\Test\ColorVision";
            RenderMode original = RenderOptions.ProcessRenderMode;
            var rendering = new StartupRenderingMode([], directory, _registryPath);
            try
            {
                using var window = new StartupRecoveryWindow(null, true, rendering: rendering);
                window.SoftwareRenderingCheckBox.IsChecked = true;
                window.SoftwareRenderingCheckBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.True(rendering.AlwaysUseSoftware);
                Assert.Equal(RenderMode.SoftwareOnly, rendering.Mode);
                Assert.True(window.CanContinueStartup);
                window.Close();
                rendering.Apply();
                Assert.Equal(RenderMode.SoftwareOnly, RenderOptions.ProcessRenderMode);

                bool blocked = true;
                using var runtime = new StartupRecoveryWindow(null, true, true,
                    () => { if (blocked) throw new InvalidOperationException("busy"); }, rendering: rendering);
                Assert.True(runtime.SoftwareRenderingCheckBox.IsChecked);
                runtime.SoftwareRenderingCheckBox.IsChecked = false;
                runtime.SoftwareRenderingCheckBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.True(runtime.SoftwareRenderingCheckBox.IsChecked);
                Assert.True(rendering.AlwaysUseSoftware);
                blocked = false;
                runtime.SoftwareRenderingCheckBox.IsChecked = false;
                runtime.SoftwareRenderingCheckBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.Equal(RenderMode.SoftwareOnly, RenderOptions.ProcessRenderMode);
                Assert.Equal(RenderMode.Default, new StartupRenderingMode([], directory, _registryPath).Mode);
                runtime.Close();
            }
            finally { RenderOptions.ProcessRenderMode = original; }
        });
    }

    [Fact]
    public void FastExitBeforeFirstRenderBecomesARecoveryAttempt()
    {
        const string installationKey = "FastExitInstallation";
        using (RegistryKey root = Registry.CurrentUser.CreateSubKey(_registryPath))
        using (RegistryKey attempt = root.CreateSubKey($@"StartupAttempts\{installationKey}\attempt-1"))
        {
            attempt.SetValue("ProcessId", int.MaxValue, RegistryValueKind.DWord);
            attempt.SetValue("Version", "1.4.13.12", RegistryValueKind.String);
            attempt.SetValue("Stage", "LoadingPlugin", RegistryValueKind.String);
            attempt.SetValue("Component", "camera.plugin", RegistryValueKind.String);
            attempt.SetValue("StartedAt", DateTimeOffset.UtcNow.ToString("O"), RegistryValueKind.String);
        }

        using RegistryKey testRoot = Registry.CurrentUser.OpenSubKey(_registryPath, writable: true)!;
        StartupFailureInfo failure = Assert.Single(
            StartupRegistryChecker.ReadAndRemoveIncompleteAttempts(testRoot, installationKey));

        Assert.Equal("1.4.13.12", failure.Version);
        Assert.Equal("LoadingPlugin", failure.Stage);
        Assert.Equal("camera.plugin", failure.Component);
        Assert.Null(testRoot.OpenSubKey($@"StartupAttempts\{installationKey}\attempt-1"));
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_registryPath, throwOnMissingSubKey: false);
    }
}
