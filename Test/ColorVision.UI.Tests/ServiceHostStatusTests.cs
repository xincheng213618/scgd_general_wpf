using ColorVision.ServiceHost;
using ColorVision.UI.ServiceHost;
using System.IO;
using System.Text.Json;

namespace ColorVision.UI.Tests
{
    public sealed class ServiceHostStatusTests
    {
        private const string InstalledPath = @"C:\ProgramData\ColorVision\ServiceHost\ColorVisionServiceHost.exe";

        [Theory]
        [InlineData(unchecked((int)0xC0000005), "0xC0000005")]
        [InlineData(unchecked((int)0x80131506), "0x80131506")]
        public async Task PowerShellCrashWithEmptyStderrRemainsVisibleUntilSuccessfulMaintenance(int exitCode, string code)
        {
            ServiceHostOperationResult result = await ColorVisionServiceHostManager.RunPowerShellScriptAsync($"exit {exitCode}", false, CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(exitCode, result.ExitCode);
            Assert.Empty(result.Output);
            Assert.Contains("PowerShell", result.Error, StringComparison.Ordinal);
            Assert.Contains(exitCode.ToString(), result.Error, StringComparison.Ordinal);
            Assert.Contains(code, result.Error, StringComparison.Ordinal);
            Assert.Contains(code, result.Summary, StringComparison.Ordinal);
            Assert.Equal(result.Error, ColorVisionServiceHostManager.LastDeploymentFailure);

            ServiceHostOperationResult recovered = await ColorVisionServiceHostManager.RunPowerShellScriptAsync("Write-Output 'maintenance helper check'", false, CancellationToken.None);
            Assert.True(recovered.Success, recovered.Summary);
            Assert.Contains("maintenance helper check", recovered.Output, StringComparison.Ordinal);
            Assert.Empty(ColorVisionServiceHostManager.LastDeploymentFailure);
        }

        [Fact]
        public void PowerShellScriptFailureKeepsItsOriginalError()
        {
            string failure = ColorVisionServiceHostManager.BuildPowerShellFailure("pwsh.exe", 1, "Copy-Item: Access denied");

            Assert.Contains("PowerShell 7", failure, StringComparison.Ordinal);
            Assert.Contains("0x00000001", failure, StringComparison.Ordinal);
            Assert.Contains("Copy-Item: Access denied", failure, StringComparison.Ordinal);
        }

        [Fact]
        public void DeploymentFailureRemainsVisibleAlongsideRuntimeMismatch()
        {
            // The window resolves implicit styles from Application resources owned by the shared WPF host thread.
            WpfTestHost.Invoke(() =>
            {
                ServiceHostManagerWindow window = new();
                try
                {
                    ServiceHostStatus status = new()
                    {
                        State = ServiceHostInstallState.Running,
                        RuntimeIntegrity = new ServiceHostRuntimeIntegrity
                        {
                            CanEvaluate = true,
                            MismatchedInstalledFiles = ["ColorVisionServiceHost.dll"],
                        },
                    };
                    string failure = ColorVisionServiceHostManager.BuildPowerShellFailure("powershell.exe", unchecked((int)0xC0000005), string.Empty);
                    window.UpdateHealthView(status, failure);
                    window.UpdateHealthView(status, failure);

                    var description = (System.Windows.Controls.TextBlock)window.FindName("HealthDescriptionText");
                    var hint = (System.Windows.Controls.TextBlock)window.FindName("ActionHintText");
                    Assert.Equal(System.Windows.Visibility.Visible, hint.Visibility);
                    Assert.Contains("0xC0000005", description.Text, StringComparison.Ordinal);
                    Assert.Contains("Windows PowerShell", description.Text, StringComparison.Ordinal);

                    window.UpdateHealthView(status, string.Empty);
                    Assert.DoesNotContain("0xC0000005", description.Text, StringComparison.Ordinal);
                    Assert.Equal(System.Windows.Visibility.Visible, hint.Visibility);

                    window.UpdateHealthView(CreateStatus(new Version(1, 4, 10, 7)), string.Empty);
                    Assert.Equal(System.Windows.Visibility.Collapsed, hint.Visibility);
                    window.UpdateHealthView(status, failure);
                    Assert.Equal(System.Windows.Visibility.Visible, hint.Visibility);
                }
                finally
                {
                    window.Close();
                }
            });
        }

        [Fact]
        public void SupportedRunningServiceCanSelfUpdate()
        {
            ServiceHostStatus status = CreateStatus(new Version(1, 4, 10, 5));

            Assert.True(status.NeedsUpdate);
            Assert.True(status.CanSelfUpdate);
        }

        [Fact]
        public void SameVersionDifferentPackageCanSelfUpdateWithoutElevation()
        {
            ServiceHostStatus status = new()
            {
                State = ServiceHostInstallState.Running,
                PackageExecutablePath = Environment.ProcessPath ?? typeof(ServiceHostStatusTests).Assembly.Location,
                InstalledExecutablePath = InstalledPath,
                PackageVersion = new Version(1, 4, 12, 37),
                InstalledVersion = new Version(1, 4, 12, 37),
                RunningVersion = new Version(1, 4, 12, 37),
                RunningProcessPath = InstalledPath,
                PackageSha256 = new string('a', 64),
                InstalledSha256 = new string('b', 64),
            };

            Assert.True(status.HasPackageContentMismatch);
            Assert.True(status.NeedsUpdate);
            Assert.False(status.HasCurrentOrNewerInstalledVersion);
            Assert.True(status.CanSelfUpdate);
            Assert.Equal(ServiceHostStartupAction.SelfUpdate, ServiceHostStartupUpdateChecker.ResolveAction(status));
        }

        [Fact]
        public void UnknownRunningVersionCannotSelfUpdate()
        {
            ServiceHostStatus status = CreateStatus(null);

            Assert.True(status.NeedsUpdate);
            Assert.False(status.CanSelfUpdate);
        }

        [Fact]
        public void InstallScriptKeepsInheritedPermissionsAndWritesDiagnosticLog()
        {
            string script = ColorVisionServiceHostManager.CreateInstallScript();

            Assert.DoesNotContain("icacls", script, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("inheritance:r", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("install.log", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Copy-Item", script, StringComparison.Ordinal);
            Assert.Contains("Service host restarted after failed installation.", script, StringComparison.Ordinal);
        }

        [Fact]
        public void InstallScriptRecreatesStaleServiceRegistrationAfterConfigurationError2()
        {
            string script = ColorVisionServiceHostManager.CreateInstallScript();

            int initialDisposeIndex = script.IndexOf("$service.Dispose()", StringComparison.Ordinal);
            int copyIndex = script.IndexOf("Copy-Item", StringComparison.Ordinal);
            int configureIndex = script.IndexOf("& sc.exe config", StringComparison.Ordinal);
            int recoveryConditionIndex = script.IndexOf("$serviceConfigExitCode -eq 2", StringComparison.Ordinal);
            int configureDisposeIndex = script.IndexOf("$service.Dispose()", configureIndex, StringComparison.Ordinal);
            int deleteIndex = script.IndexOf("& sc.exe delete", StringComparison.Ordinal);
            int recreateIndex = script.IndexOf("Existing service registration was recreated", StringComparison.Ordinal);

            Assert.True(initialDisposeIndex >= 0);
            Assert.True(copyIndex > initialDisposeIndex);
            Assert.True(configureIndex >= 0);
            Assert.True(configureDisposeIndex > configureIndex);
            Assert.True(recoveryConditionIndex > configureDisposeIndex);
            Assert.True(deleteIndex > recoveryConditionIndex);
            Assert.True(recreateIndex > deleteIndex);
            Assert.Contains("$deleteExitCode -ne 1060", script, StringComparison.Ordinal);
            Assert.Contains("$deleteExitCode -ne 1072", script, StringComparison.Ordinal);
            Assert.Contains("pending deletion. Restart Windows", script, StringComparison.Ordinal);
            Assert.Contains("Failed to configure service: $serviceConfigExitCode", script, StringComparison.Ordinal);
        }

        [Fact]
        public void StoppedCurrentServiceStartsBeforeRepair()
        {
            ServiceHostStatus status = new()
            {
                State = ServiceHostInstallState.Stopped,
                PackageExecutablePath = Environment.ProcessPath ?? typeof(ServiceHostStatusTests).Assembly.Location,
                InstalledExecutablePath = InstalledPath,
                PackageVersion = new Version(1, 4, 10, 7),
                InstalledVersion = new Version(1, 4, 10, 7),
            };

            Assert.False(status.NeedsUpdate);
            Assert.True(status.NeedsRepair);
            Assert.Equal(ServiceHostStartupAction.Start, ServiceHostStartupUpdateChecker.ResolveAction(status));
        }

        [Fact]
        public void RunningServiceIsReadyOnlyWithPipeVersionAndInstalledPath()
        {
            ServiceHostStatus ready = CreateStatus(new Version(1, 4, 10, 7));
            ServiceHostStatus missingVersion = CopyWith(ready, null, ready.RunningProcessPath);
            ServiceHostStatus wrongPath = CopyWith(ready, ready.RunningVersion, @"C:\Temp\ColorVisionServiceHost.exe");

            Assert.True(ready.IsReady);
            Assert.True(ColorVisionServiceHostManager.IsReadyForPackagedVersion(ready));
            Assert.Equal(ServiceHostStartupAction.None, ServiceHostStartupUpdateChecker.ResolveAction(ready));
            Assert.False(missingVersion.IsReady);
            Assert.Equal(ServiceHostStartupAction.InstallOrRepair, ServiceHostStartupUpdateChecker.ResolveAction(missingVersion));
            Assert.False(wrongPath.IsReady);
            Assert.True(wrongPath.NeedsRepair);
            Assert.Equal(ServiceHostStartupAction.InstallOrRepair, ServiceHostStartupUpdateChecker.ResolveAction(wrongPath));
        }

        [Fact]
        public void ReadyPathComparisonNormalizesQuotesSegmentsAndCase()
        {
            ServiceHostStatus status = CopyWith(
                CreateStatus(new Version(1, 4, 10, 7)),
                new Version(1, 4, 10, 7),
                @"""c:\PROGRAMDATA\ColorVision\ServiceHost\..\ServiceHost\ColorVisionServiceHost.exe""");

            Assert.True(status.HasExpectedRunningPath);
            Assert.True(status.IsReady);
        }

        [Fact]
        public void NewerStoppedInstallIsStartedWithoutPackageDowngrade()
        {
            ServiceHostStatus status = new()
            {
                State = ServiceHostInstallState.Stopped,
                PackageExecutablePath = Environment.ProcessPath ?? typeof(ServiceHostStatusTests).Assembly.Location,
                InstalledExecutablePath = InstalledPath,
                PackageVersion = new Version(1, 4, 10, 7),
                InstalledVersion = new Version(1, 4, 10, 8),
            };

            Assert.True(status.HasCurrentOrNewerInstalledVersion);
            Assert.True(status.WouldInstallDowngrade);
            Assert.Equal(ServiceHostStartupAction.Start, ServiceHostStartupUpdateChecker.ResolveAction(status));
        }

        [Fact]
        public void WrongPathNewerRunningServiceIsNotRepairedFromOlderPackage()
        {
            ServiceHostStatus status = new()
            {
                State = ServiceHostInstallState.Running,
                PackageExecutablePath = Environment.ProcessPath ?? typeof(ServiceHostStatusTests).Assembly.Location,
                InstalledExecutablePath = InstalledPath,
                PackageVersion = new Version(1, 4, 10, 7),
                InstalledVersion = new Version(1, 4, 10, 8),
                RunningVersion = new Version(1, 4, 10, 8),
                RunningProcessPath = @"D:\Other\ColorVisionServiceHost.exe",
            };

            Assert.False(status.IsReady);
            Assert.True(status.WouldInstallDowngrade);
            Assert.Equal(ServiceHostStartupAction.None, ServiceHostStartupUpdateChecker.ResolveAction(status));
        }

        [Fact]
        public void OlderRunningProcessDoesNotSelfUpdateOverNewerInstalledExecutable()
        {
            ServiceHostStatus status = new()
            {
                State = ServiceHostInstallState.Running,
                PackageExecutablePath = Environment.ProcessPath ?? typeof(ServiceHostStatusTests).Assembly.Location,
                InstalledExecutablePath = InstalledPath,
                PackageVersion = new Version(1, 4, 10, 7),
                InstalledVersion = new Version(1, 4, 10, 8),
                RunningVersion = new Version(1, 4, 10, 5),
                RunningProcessPath = InstalledPath,
            };

            Assert.True(status.NeedsUpdate);
            Assert.True(status.WouldInstallDowngrade);
            Assert.Equal(ServiceHostStartupAction.None, ServiceHostStartupUpdateChecker.ResolveAction(status));
        }

        [Fact]
        public void OperationalOldServiceStillRequiresPackagedVersionUpdate()
        {
            ServiceHostStatus status = CreateStatus(new Version(1, 4, 10, 5));

            Assert.True(status.IsReady);
            Assert.False(ColorVisionServiceHostManager.IsReadyForPackagedVersion(status));
            Assert.Equal(ServiceHostStartupAction.SelfUpdate, ServiceHostStartupUpdateChecker.ResolveAction(status));
        }

        [Fact]
        public void HealthyInstalledServiceDoesNotRequirePackageToRemainReady()
        {
            ServiceHostStatus status = new()
            {
                State = ServiceHostInstallState.Running,
                PackageExecutablePath = @"Z:\missing\ColorVisionServiceHost.exe",
                InstalledExecutablePath = InstalledPath,
                InstalledVersion = new Version(1, 4, 10, 8),
                RunningVersion = new Version(1, 4, 10, 8),
                RunningProcessPath = InstalledPath,
            };

            Assert.False(status.IsPackageAvailable);
            Assert.True(status.IsReady);
            Assert.True(ColorVisionServiceHostManager.IsReadyForPackagedVersion(status));
            Assert.Equal(ServiceHostStartupAction.None, ServiceHostStartupUpdateChecker.ResolveAction(status));
        }

        [Fact]
        public void NewerServiceUsesItsOwnDependenciesAndStillRequiresAHealthyRunningInstance()
        {
            using var root = new TemporaryServiceRuntime();
            string package = root.Create("package", typeof(ServiceHostProtocol).Assembly.Location);
            string installed = root.Create("installed", typeof(System.IO.Compression.ZipFile).Assembly.Location);
            string executable = Path.Combine(installed, ServiceHostProtocol.ExecutableName);
            Version current = ServiceHostProtocol.GetExecutableVersion(executable)!;
            File.WriteAllText(Path.Combine(package, "retired.dll"), "only the old desktop build needs this");
            File.WriteAllText(Path.Combine(installed, "System.Management.dll"), "newer implementation");

            ServiceHostStatus ReadStatus(Version? running, ServiceHostInstallState state = ServiceHostInstallState.Running)
            {
                var integrity = ServiceHostRuntimeIntegrityChecker.Inspect(package, installed);
                return new ServiceHostStatus
                {
                    State = state, PackageExecutablePath = Path.Combine(package, ServiceHostProtocol.ExecutableName),
                    InstalledExecutablePath = executable, RunningProcessPath = executable, RunningVersion = running,
                    InstalledVersion = integrity.InstalledVersion, PackageVersion = integrity.PackageVersion, RuntimeIntegrity = integrity,
                };
            }

            ServiceHostStatus healthy = ReadStatus(current);
            Assert.True(healthy.WouldInstallDowngrade);
            Assert.True(healthy.RuntimeIntegrity.UsesNewerInstalledVersion);
            Assert.True(healthy.RuntimeIntegrity.IsInstalledComplete);
            Assert.True(ColorVisionServiceHostManager.IsReadyForPackagedVersion(healthy));
            Assert.False(healthy.NeedsRepair);
            Assert.False(healthy.NeedsUpdate);
            Assert.False(healthy.CanSelfUpdate);
            Assert.Equal(ServiceHostStartupAction.None, ServiceHostStartupUpdateChecker.ResolveAction(healthy));
            Assert.Equal(ServiceHostStartupAction.Start, ServiceHostStartupUpdateChecker.ResolveAction(ReadStatus(null, ServiceHostInstallState.Stopped)));
            Assert.False(ColorVisionServiceHostManager.IsReadyForPackagedVersion(ReadStatus(null)));
            Assert.False(ColorVisionServiceHostManager.IsReadyForPackagedVersion(ReadStatus(healthy.PackageVersion)));

            WpfTestHost.Invoke(() =>
            {
                var window = new ServiceHostManagerWindow();
                try
                {
                    window.UpdateHealthView(healthy, string.Empty);
                    Assert.Equal(DisplayText.Get("已安装的权限服务版本较新，当前程序可继续使用，无需降级。"), window.HealthDescriptionText.Text);
                    Assert.Equal(System.Windows.Visibility.Collapsed, window.ActionHintText.Visibility);
                }
                finally { window.Close(); }
            });

            File.Delete(Path.Combine(installed, "System.Management.dll"));
            ServiceHostStatus incomplete = ReadStatus(current);
            Assert.Contains("System.Management.dll", incomplete.RuntimeIntegrity.MissingInstalledFiles);
            Assert.False(incomplete.IsReady);
            Assert.False(incomplete.CanSelfUpdate);
            Assert.Equal(ServiceHostStartupAction.None, ServiceHostStartupUpdateChecker.ResolveAction(incomplete));

            File.WriteAllText(Path.Combine(installed, "System.Management.dll"), "restored");
            File.WriteAllText(Path.Combine(installed, "ColorVisionServiceHost.deps.json"), "{}");
            Assert.Contains("ColorVisionServiceHost.deps.json", ReadStatus(current).RuntimeIntegrity.MismatchedInstalledFiles);
            File.Copy(healthy.PackageExecutablePath, Path.Combine(installed, "ColorVisionServiceHost.dll"), overwrite: true);
            Assert.Contains("ColorVisionServiceHost.dll", ReadStatus(current).RuntimeIntegrity.MismatchedInstalledFiles);
        }

        [Fact]
        public void SameVersionRuntimeStillDetectsUnexpectedContent()
        {
            using var root = new TemporaryServiceRuntime();
            string package = root.Create("package", typeof(ServiceHostProtocol).Assembly.Location);
            string installed = root.Create("installed", typeof(ServiceHostProtocol).Assembly.Location);
            File.WriteAllText(Path.Combine(installed, "System.Management.dll"), "MANAGEMENT");
            var integrity = ServiceHostRuntimeIntegrityChecker.Inspect(package, installed);
            Assert.False(integrity.UsesNewerInstalledVersion);
            Assert.Contains("System.Management.dll", integrity.MismatchedInstalledFiles);
        }

        private sealed class TemporaryServiceRuntime : IDisposable
        {
            private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ColorVisionServiceVersions-");

            public string Create(string name, string versionedBinary)
            {
                string directory = _root.CreateSubdirectory(name).FullName;
                WriteRuntimeFixture(directory);
                File.Copy(versionedBinary, Path.Combine(directory, ServiceHostProtocol.ExecutableName), overwrite: true);
                File.Copy(versionedBinary, Path.Combine(directory, "ColorVisionServiceHost.dll"), overwrite: true);
                string deps = Path.Combine(directory, "ColorVisionServiceHost.deps.json");
                Version version = ServiceHostProtocol.GetExecutableVersion(versionedBinary)!;
                File.WriteAllText(deps, File.ReadAllText(deps).Replace("ColorVisionServiceHost/1.0.0", $"ColorVisionServiceHost/{version}", StringComparison.Ordinal));
                return directory;
            }

            public void Dispose() => _root.Delete(recursive: true);
        }

        [Fact]
        public void MissingInstalledRuntimeFileRequiresRepair()
        {
            string root = Path.Combine(Path.GetTempPath(), $"ColorVision-ServiceHostIntegrity-{Guid.NewGuid():N}");
            string packageDirectory = Path.Combine(root, "package");
            string installedDirectory = Path.Combine(root, "installed");
            Directory.CreateDirectory(packageDirectory);
            Directory.CreateDirectory(installedDirectory);
            try
            {
                WriteRuntimeFixture(packageDirectory);
                CopyDirectory(packageDirectory, installedDirectory);
                File.Delete(Path.Combine(installedDirectory, "System.Management.dll"));

                ServiceHostRuntimeIntegrity integrity = ServiceHostRuntimeIntegrityChecker.Inspect(packageDirectory, installedDirectory);
                ServiceHostStatus status = new()
                {
                    State = ServiceHostInstallState.Running,
                    PackageExecutablePath = Path.Combine(packageDirectory, "ColorVisionServiceHost.exe"),
                    InstalledExecutablePath = Path.Combine(installedDirectory, "ColorVisionServiceHost.exe"),
                    PackageVersion = new Version(1, 4, 13, 13),
                    InstalledVersion = new Version(1, 4, 13, 13),
                    RunningVersion = new Version(1, 4, 13, 13),
                    RunningProcessPath = Path.Combine(installedDirectory, "ColorVisionServiceHost.exe"),
                    RuntimeIntegrity = integrity,
                };

                Assert.True(integrity.IsPackageComplete);
                Assert.False(integrity.IsInstalledComplete);
                Assert.Contains("System.Management.dll", integrity.MissingInstalledFiles);
                Assert.True(status.HasIncompleteInstalledRuntime);
                Assert.True(status.NeedsRepair);
                Assert.False(status.IsReady);
                Assert.Equal(ServiceHostStartupAction.SelfUpdate, ServiceHostStartupUpdateChecker.ResolveAction(status));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void MissingPackageDependencyIsReportedBeforeInstall()
        {
            string root = Path.Combine(Path.GetTempPath(), $"ColorVision-ServiceHostPackage-{Guid.NewGuid():N}");
            string packageDirectory = Path.Combine(root, "package");
            string installedDirectory = Path.Combine(root, "installed");
            Directory.CreateDirectory(packageDirectory);
            Directory.CreateDirectory(installedDirectory);
            try
            {
                WriteRuntimeFixture(packageDirectory);
                File.Delete(Path.Combine(packageDirectory, "System.Management.dll"));

                ServiceHostRuntimeIntegrity integrity = ServiceHostRuntimeIntegrityChecker.Inspect(packageDirectory, installedDirectory);

                Assert.False(integrity.IsPackageComplete);
                Assert.Contains("System.Management.dll", integrity.MissingPackageFiles);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private static ServiceHostStatus CreateStatus(Version? runningVersion) => new()
        {
            State = ServiceHostInstallState.Running,
            PackageExecutablePath = Environment.ProcessPath ?? typeof(ServiceHostStatusTests).Assembly.Location,
            InstalledExecutablePath = InstalledPath,
            PackageVersion = new Version(1, 4, 10, 7),
            InstalledVersion = runningVersion ?? new Version(1, 4, 10, 4),
            RunningVersion = runningVersion,
            RunningProcessPath = InstalledPath,
        };

        private static ServiceHostStatus CopyWith(
            ServiceHostStatus source,
            Version? runningVersion,
            string runningProcessPath)
        {
            return new ServiceHostStatus
            {
                State = source.State,
                RawOutput = source.RawOutput,
                PackageExecutablePath = source.PackageExecutablePath,
                InstalledExecutablePath = source.InstalledExecutablePath,
                PackageVersion = source.PackageVersion,
                InstalledVersion = source.InstalledVersion,
                RunningVersion = runningVersion,
                RunningProcessPath = runningProcessPath,
                PackageSha256 = source.PackageSha256,
                InstalledSha256 = source.InstalledSha256,
                RuntimeIntegrity = source.RuntimeIntegrity,
            };
        }

        private static void WriteRuntimeFixture(string directory)
        {
            File.WriteAllText(Path.Combine(directory, "ColorVisionServiceHost.exe"), "host-exe");
            File.WriteAllText(Path.Combine(directory, "ColorVisionServiceHost.dll"), "host-dll");
            File.WriteAllText(Path.Combine(directory, "ColorVisionServiceHost.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(directory, "System.Management.dll"), "management");
            File.WriteAllText(
                Path.Combine(directory, "ColorVisionServiceHost.deps.json"),
                JsonSerializer.Serialize(new
                {
                    targets = new Dictionary<string, object>
                    {
                        [".NETCoreApp,Version=v10.0"] = new Dictionary<string, object>
                        {
                            ["ColorVisionServiceHost/1.0.0"] = new
                            {
                                runtime = new Dictionary<string, object>
                                {
                                    ["ColorVisionServiceHost.dll"] = new { },
                                },
                            },
                            ["System.Management/10.0.0"] = new
                            {
                                runtime = new Dictionary<string, object>
                                {
                                    ["lib/net10.0/System.Management.dll"] = new { },
                                },
                            },
                        },
                    },
                }));
        }

        private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
        {
            foreach (string sourceFile in Directory.EnumerateFiles(sourceDirectory))
                File.Copy(sourceFile, Path.Combine(destinationDirectory, Path.GetFileName(sourceFile)));
        }
    }
}
