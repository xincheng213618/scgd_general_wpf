using ColorVision.Update;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;

namespace ColorVision.UI.Tests
{
    public sealed class AutoUpdatePlanTests
    {
        [Fact]
        public void SameSeriesBuildJumpUsesOrderedIncrementalPackages()
        {
            AutoUpdatePlan? plan = AutoUpdater.BuildUpdatePlan(new Version(1, 4, 7, 11), new Version(1, 4, 9, 14));

            Assert.NotNull(plan);
            Assert.True(plan.IsIncremental);
            Assert.Equal(
                new[] { new Version(1, 4, 8, 1), new Version(1, 4, 9, 1), new Version(1, 4, 9, 14) },
                plan.VersionsToApply);
        }

        [Fact]
        public void DifferentMinorUsesFullPackage()
        {
            AutoUpdatePlan? plan = AutoUpdater.BuildUpdatePlan(new Version(1, 4, 7, 11), new Version(1, 5, 4, 5));

            Assert.NotNull(plan);
            Assert.False(plan.IsIncremental);
            Assert.Equal(new[] { new Version(1, 5, 4, 5) }, plan.VersionsToApply);
        }

        [Theory]
        [InlineData("1.4.9.14", "1.4.9.14")]
        [InlineData("1.4.9.14", "1.4.9.13")]
        public void NonNewerVersionHasNoUpdatePlan(string current, string latest)
        {
            Assert.Null(AutoUpdater.BuildUpdatePlan(new Version(current), new Version(latest)));
        }

        [Fact]
        public void MissingIncrementalPackageRequiresFullInstallerFallback()
        {
            Assert.True(AutoUpdater.RequiresFullInstallerFallback(expectedPackageCount: 3, availablePackageCount: 2));
            Assert.False(AutoUpdater.RequiresFullInstallerFallback(expectedPackageCount: 3, availablePackageCount: 3));
        }

        [Fact]
        public async Task LocalRollbackUsesOnlyTheSelectedPathAndStopsIfItChanged()
        {
            var directory = Directory.CreateTempSubdirectory("ColorVisionLocalRollback-");
            try
            {
                var source = typeof(AutoUpdater).Assembly.Location;
                var version = Version.Parse(FileVersionInfo.GetVersionInfo(source).FileVersion!);
                var current = new Version(version.Major, version.Minor, version.Build, version.Revision + 1);
                var file = new FileInfo(Path.Combine(directory.FullName, AutoUpdater.GetReleasePackageFileName(version)));
                File.Copy(source, file.FullName);
                var selected = new DownloadedApplicationVersion(null, file.FullName, version, file.Length, file.LastWriteTime, null, null);
                Assert.Contains(file.FullName, ManualUpdateConfirmation.ApplicationMessage(current, version, file.FullName, false));
                bool restored = await ApplicationVersionHistory.RestoreAsync(selected, current, () => [], item => item == selected, default);
                Assert.True(restored);
                File.AppendAllText(file.FullName, "changed");
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    ApplicationVersionHistory.RestoreAsync(selected, current, () => [], _ => throw new InvalidOperationException(), default));
            }
            finally { directory.Delete(true); }
        }

        [Fact]
        public void ApplicationPackageCacheRejectsAValidPackageWithTheWrongTargetVersion()
        {
            string tempDirectory = Directory.CreateTempSubdirectory("ColorVisionPackageVersionTest-").FullName;
            string sourceExecutable = typeof(AutoUpdater).Assembly.Location;
            string? fileVersion = FileVersionInfo.GetVersionInfo(sourceExecutable).FileVersion;
            Assert.True(Version.TryParse(fileVersion, out Version? expectedVersion));
            Version wrongVersion = new(expectedVersion.Major, expectedVersion.Minor, expectedVersion.Build, expectedVersion.Revision + 1);
            string packagePath = Path.Combine(tempDirectory, $"ColorVision-Update-[{expectedVersion}].cvx");
            string installerPath = Path.Combine(tempDirectory, $"ColorVision-{expectedVersion}.exe");

            try
            {
                using (ZipArchive archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
                {
                    ZipArchiveEntry entry = archive.CreateEntry("ColorVision.exe");
                    using Stream source = File.OpenRead(sourceExecutable);
                    using Stream destination = entry.Open();
                    source.CopyTo(destination);
                }
                File.Copy(sourceExecutable, installerPath);

                Assert.True(AutoUpdater.IsApplicationPackageFileReady(packagePath, isIncremental: true, expectedVersion));
                Assert.False(AutoUpdater.IsApplicationPackageFileReady(packagePath, isIncremental: true, wrongVersion));
                Assert.True(AutoUpdater.IsApplicationPackageFileReady(installerPath, isIncremental: false, expectedVersion));
                Assert.False(AutoUpdater.IsApplicationPackageFileReady(installerPath, isIncremental: false, wrongVersion));
            }
            finally
            {
                Directory.Delete(tempDirectory, true);
            }
        }
    }
}
