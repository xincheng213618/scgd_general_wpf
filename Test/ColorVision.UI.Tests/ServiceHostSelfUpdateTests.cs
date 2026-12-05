using ColorVisionServiceHost;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests
{
    public sealed class ServiceHostSelfUpdateTests : IDisposable
    {
        private readonly string _rootDirectory = Path.Combine(Path.GetTempPath(), $"ColorVisionServiceHostUpdate-{Guid.NewGuid():N}");

        public ServiceHostSelfUpdateTests()
        {
            Directory.CreateDirectory(_rootDirectory);
        }

        [Fact]
        public void PackageIsCopiedToPrivateStagingDirectory()
        {
            string packageDirectory = Path.Combine(_rootDirectory, "Package");
            string nestedDirectory = Path.Combine(packageDirectory, "Tasks");
            string updateDirectory = Path.Combine(_rootDirectory, "Updates");
            Directory.CreateDirectory(nestedDirectory);
            File.WriteAllText(Path.Combine(packageDirectory, "ColorVisionServiceHost.exe"), "host");
            File.WriteAllText(Path.Combine(nestedDirectory, "task.ps1"), "task");

            string stagedDirectory = ServiceHostCommandHandler.StageServiceHostPackage(packageDirectory, updateDirectory);

            Assert.StartsWith(Path.Combine(updateDirectory, "Packages"), stagedDirectory, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("host", File.ReadAllText(Path.Combine(stagedDirectory, "ColorVisionServiceHost.exe")));
            Assert.Equal("task", File.ReadAllText(Path.Combine(stagedDirectory, "Tasks", "task.ps1")));
        }

        [Fact]
        public void SelfUpdateScriptOwnsAndCleansItsPrivateStage()
        {
            string script = ServiceHostCommandHandler.CreateSelfUpdateScript(
                @"C:\ProgramData\ColorVision\ServiceHost\Updates\Packages\package",
                @"C:\ProgramData\ColorVision\ServiceHost",
                @"C:\ProgramData\ColorVision\ServiceHost\Updates\self-update.ps1",
                @"C:\ProgramData\ColorVision\ServiceHost\Updates\self-update.log");

            Assert.Contains("Start-Sleep -Milliseconds 750", script, StringComparison.Ordinal);
            Assert.Contains("Get-ChildItem -LiteralPath $source -Force | Copy-Item", script, StringComparison.Ordinal);
            Assert.Contains("Remove-Item -LiteralPath $source -Recurse -Force", script, StringComparison.Ordinal);
            Assert.Contains("Remove-Item -LiteralPath $scriptPath -Force", script, StringComparison.Ordinal);
            Assert.Contains("Service host restarted after failed self update.", script, StringComparison.Ordinal);
            Assert.Contains("exit $exitCode", script, StringComparison.Ordinal);

            int stopService = script.IndexOf("Stop-Service", StringComparison.Ordinal);
            int copyPayload = script.IndexOf("Get-ChildItem -LiteralPath $source -Force | Copy-Item", StringComparison.Ordinal);
            int startService = script.IndexOf("Start-Service", StringComparison.Ordinal);
            Assert.True(stopService >= 0, "The self-update script must synchronously stop the service.");
            string stopServiceLine = Assert.Single(
                script.Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries),
                line => line.Contains("Stop-Service", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("-NoWait", stopServiceLine, StringComparison.OrdinalIgnoreCase);
            Assert.True(stopService < copyPayload, "The service must stop before the staged payload is copied.");
            Assert.True(copyPayload < startService, "The staged payload must be copied before the service restarts.");
        }

        [Fact]
        public void SelfUpdateScriptIsValidForSelectedPowerShell()
        {
            string scriptPath = Path.Combine(_rootDirectory, "self-update.ps1");
            string script = ServiceHostCommandHandler.CreateSelfUpdateScript(
                @"D:\Update Stage\ServiceHost",
                @"C:\ProgramData\ColorVision\ServiceHost",
                scriptPath,
                Path.Combine(_rootDirectory, "self-update.log"));
            File.WriteAllText(scriptPath, script);

            string parserCommand = string.Join(' ',
                "$tokens = $null; $errors = $null;",
                $"[System.Management.Automation.Language.Parser]::ParseFile('{EscapePowerShellLiteral(scriptPath)}', [ref]$tokens, [ref]$errors) | Out-Null;",
                "if ($errors.Count -gt 0) { $errors | ForEach-Object { [Console]::Error.WriteLine($_.Message) }; exit 1 }");
            ProcessStartInfo startInfo = new(ServiceHostCommandHandler.ResolveSelfUpdatePowerShellExecutable())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(parserCommand);

            using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start the selected PowerShell.");
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(30000), "PowerShell parser did not exit within 30 seconds.");
            Assert.True(process.ExitCode == 0, $"PowerShell parser rejected the generated script.{Environment.NewLine}{output}{Environment.NewLine}{error}");
        }

        [Fact]
        public void EqualServiceHostAssembliesAreAlreadyCurrent()
        {
            string sourceExecutable = Path.Combine(_rootDirectory, "Source", "ColorVisionServiceHost.exe");
            string installedExecutable = Path.Combine(_rootDirectory, "Installed", "ColorVisionServiceHost.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(sourceExecutable)!);
            Directory.CreateDirectory(Path.GetDirectoryName(installedExecutable)!);
            File.WriteAllText(Path.ChangeExtension(sourceExecutable, ".dll"), "same-content");
            File.WriteAllText(Path.ChangeExtension(installedExecutable, ".dll"), "same-content");

            Assert.True(ServiceHostCommandHandler.AreServiceHostBinariesCurrent(sourceExecutable, installedExecutable));
        }

        [Fact]
        public void ChangedServiceHostAssemblyRequiresSelfUpdate()
        {
            string sourceExecutable = Path.Combine(_rootDirectory, "Source", "ColorVisionServiceHost.exe");
            string installedExecutable = Path.Combine(_rootDirectory, "Installed", "ColorVisionServiceHost.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(sourceExecutable)!);
            Directory.CreateDirectory(Path.GetDirectoryName(installedExecutable)!);
            File.WriteAllText(Path.ChangeExtension(sourceExecutable, ".dll"), "new-content");
            File.WriteAllText(Path.ChangeExtension(installedExecutable, ".dll"), "old-content");

            Assert.False(ServiceHostCommandHandler.AreServiceHostBinariesCurrent(sourceExecutable, installedExecutable));
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public void RetiredCalibrationAssociationRemovesOnlyItsOwnRegistration(bool ownsDefault, bool hasOtherApp)
        {
            const string extension = ".cvcal";
            const string legacy = "ColorVision.Launcher.cvcal";
            const string other = "OtherApp.Calibration";
            // RegLoadAppKey creates a private registry file, independent of HKCR, HKLM and HKCU.
            Assert.Equal(0, RegLoadAppKey(Path.Combine(_rootDirectory, "classes.dat"), out var handle, 0xF003F, 1, 0));
            using RegistryKey classes = RegistryKey.FromHandle(handle);
            using (RegistryKey entry = classes.CreateSubKey(extension))
            using (RegistryKey openWith = entry.CreateSubKey("OpenWithProgids"))
            {
                entry.SetValue("", ownsDefault ? legacy : other);
                entry.SetValue("Content Type", hasOtherApp ? "application/other" : "application/x-zip-compressed");
                entry.SetValue("PerceivedType", "compressed");
                openWith.SetValue("CompressedFolder", "");
                openWith.SetValue(legacy, "");
                if (hasOtherApp) openWith.SetValue(other, "");
            }
            classes.CreateSubKey(legacy + @"\shell\open\command").Dispose();
            classes.CreateSubKey(other).Dispose();

            RetiredCalibrationFileAssociation.Remove(classes);
            RetiredCalibrationFileAssociation.Remove(classes);

            Assert.DoesNotContain(legacy, classes.GetSubKeyNames());
            Assert.Contains(other, classes.GetSubKeyNames());
            using RegistryKey? result = classes.OpenSubKey(extension);
            if (!hasOtherApp)
            {
                Assert.Null(result);
                return;
            }

            Assert.NotNull(result);
            Assert.Equal(ownsDefault ? null : other, result.GetValue(""));
            Assert.Equal("application/other", result.GetValue("Content Type"));
            Assert.Equal(ownsDefault ? null : "compressed", result.GetValue("PerceivedType"));
            using RegistryKey? choices = result.OpenSubKey("OpenWithProgids");
            Assert.NotNull(choices);
            Assert.Null(choices.GetValue(legacy));
            Assert.Equal("", choices.GetValue(other));
            Assert.Equal(ownsDefault ? null : "", choices.GetValue("CompressedFolder"));
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegLoadAppKey(string file, out SafeRegistryHandle handle, int access, int options, int reserved);

        private static string EscapePowerShellLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);

        public void Dispose()
        {
            if (Directory.Exists(_rootDirectory))
                Directory.Delete(_rootDirectory, recursive: true);
        }
    }
}
