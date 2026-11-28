using ColorVision.Engine.Services;
using ColorVision.UI.LogImp;
using Newtonsoft.Json.Linq;
using System.IO;

namespace ColorVision.UI.Tests
{
    public sealed class FeedbackLogCollectorTests
    {
        [Fact]
        public void ConfigurationSnapshotCollectorRedactsSecretsAndKeepsGuideState()
        {
            JObject source = JObject.Parse("""
            {
              "MainWindowConfig": { "HasShownNewUserGuide": true },
              "ColorVision.MainWindowConfig": { "HasShownNewUserGuide": true },
              "ColorVision.UI.Authorizations.Authorization": { "SensitiveState": "private-value" },
              "CopilotConfig": { "ApiKey": "api-secret", "RequestTokenBudget": 1048576, "McpBearerToken": "bearer-secret" },
              "MySqlConfig": { "Host": "127.0.0.1", "UserPwd": "db-secret" },
              "RCServiceConfig": { "AppSecret": "app-secret", "ServiceToken": "service-secret" },
              "DownloadFileConfig": { "Authorization": "user:password" },
              "Nested": [{ "ConnectionString": "server=secret", "api.key": "dotted-secret" }]
            }
            """);

            JToken snapshot = FeedbackConfigurationSnapshot.CreateRedactedSnapshot(source);

            Assert.True(snapshot["MainWindowConfig"]!.Value<bool>("HasShownNewUserGuide"));
            Assert.True(snapshot["ColorVision.MainWindowConfig"]!.Value<bool>("HasShownNewUserGuide"));
            Assert.Equal("[REDACTED]", snapshot.Value<string>("ColorVision.UI.Authorizations.Authorization"));
            Assert.Equal(1048576, snapshot["CopilotConfig"]!.Value<int>("RequestTokenBudget"));
            Assert.Equal("127.0.0.1", snapshot["MySqlConfig"]!.Value<string>("Host"));
            Assert.Equal("[REDACTED]", snapshot["CopilotConfig"]!.Value<string>("ApiKey"));
            Assert.Equal("[REDACTED]", snapshot["CopilotConfig"]!.Value<string>("McpBearerToken"));
            Assert.Equal("[REDACTED]", snapshot["MySqlConfig"]!.Value<string>("UserPwd"));
            Assert.Equal("[REDACTED]", snapshot["RCServiceConfig"]!.Value<string>("AppSecret"));
            Assert.Equal("[REDACTED]", snapshot["RCServiceConfig"]!.Value<string>("ServiceToken"));
            Assert.Equal("[REDACTED]", snapshot["DownloadFileConfig"]!.Value<string>("Authorization"));
            Assert.Equal("[REDACTED]", snapshot["Nested"]![0]!.Value<string>("ConnectionString"));
            Assert.Equal("[REDACTED]", snapshot["Nested"]![0]!.Value<string>("api.key"));
        }

        [Fact]
        public void AppLogCollectorDefaultsToSevenDays()
        {
            var collector = new AppLogCollector();

            Assert.IsAssignableFrom<IFeedbackLogTimeRangeCollector>(collector);
            Assert.Equal(7, collector.RecentDays);
        }

        [Fact]
        public void AppLogCollectorFiltersFilesBySelectedDayRange()
        {
            string tempDirectory = Path.Combine(Path.GetTempPath(), $"ColorVision_AppLogCollectorTests_{Guid.NewGuid():N}");
            string fullTempDirectory = Path.GetFullPath(tempDirectory);
            Directory.CreateDirectory(fullTempDirectory);

            try
            {
                DateTime utcNow = new(2026, 7, 28, 12, 0, 0, DateTimeKind.Utc);
                string recentPath = Path.Combine(fullTempDirectory, "recent.log");
                string oldPath = Path.Combine(fullTempDirectory, "old.log");
                File.WriteAllText(recentPath, "recent");
                File.WriteAllText(oldPath, "old");
                File.SetLastWriteTimeUtc(recentPath, utcNow.AddDays(-6));
                File.SetLastWriteTimeUtc(oldPath, utcNow.AddDays(-8));

                IReadOnlyList<FileInfo> files = AppLogCollector.GetRecentLogFiles(fullTempDirectory, 7, utcNow);

                FileInfo file = Assert.Single(files);
                Assert.Equal(recentPath, file.FullName, ignoreCase: true);
            }
            finally
            {
                if (Directory.Exists(fullTempDirectory)
                    && fullTempDirectory.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(fullTempDirectory, true);
                }
            }
        }

        [Theory]
        [InlineData(0, "AppLogs/Current/active.txt")]
        [InlineData(1, "AppLogs/Tails/Current/active.txt")]
        public void AppLogCollectorPreservesRecentContentAtAndAboveSizeLimit(int extraBytes, string expectedEntry)
        {
            const int limit = 50 * 1024 * 1024;
            string directory = Path.Combine(Path.GetTempPath(), $"ColorVision_AppLogBoundary_{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            string sourcePath = Path.Combine(directory, "active.txt");
            IReadOnlyList<(string EntryPath, string FilePath)> collected = [];

            try
            {
                using var activeLog = new FileStream(sourcePath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                activeLog.Write("字|"u8);
                activeLog.Position = limit + extraBytes - "latest"u8.Length;
                activeLog.Write("latest"u8);
                activeLog.Flush();

                var recent = AppLogCollector.GetRecentApplicationLogFiles(directory,
                    Path.Combine(directory, "AppData"), Path.Combine(directory, "Application"), 1, DateTime.UtcNow);
                collected = AppLogCollector.CopyLogFiles(recent);
                var entry = Assert.Single(collected);
                Assert.Equal(expectedEntry, entry.EntryPath);

                using var copy = File.OpenRead(entry.FilePath);
                Assert.Equal(extraBytes == 0 ? limit : limit - 2, copy.Length);
                if (extraBytes == 0)
                {
                    byte[] firstCharacter = new byte[3];
                    copy.ReadExactly(firstCharacter);
                    Assert.Equal("字"u8.ToArray(), firstCharacter);
                }
                Assert.Equal((int)'|', copy.ReadByte());
                byte[] end = new byte["latest"u8.Length];
                copy.Seek(-end.Length, SeekOrigin.End);
                copy.ReadExactly(end);
                Assert.Equal("latest"u8.ToArray(), end);
                Assert.Equal(limit + extraBytes, activeLog.Length);
            }
            finally
            {
                foreach (var file in collected)
                    File.Delete(file.FilePath);
                File.Delete(sourcePath);
                Directory.Delete(directory);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("AppData")]
        [InlineData("Installation")]
        [InlineData("Current")]
        public void AppLogCollectorIncludesBothLocationsWithoutDuplicateDirectoriesOrEntryNames(string? currentSource)
        {
            string tempDirectory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"ColorVision_AppLogSourcesTests_{Guid.NewGuid():N}"));
            string appDataDirectory = Path.Combine(tempDirectory, "AppData");
            string applicationDirectory = Path.Combine(tempDirectory, "Program Files", "ColorVision");
            var directories = new Dictionary<string, string>
            {
                ["AppData"] = Path.Combine(appDataDirectory, "ColorVision", "Log"),
                ["Installation"] = Path.Combine(applicationDirectory, "log"),
                ["Current"] = Path.Combine(tempDirectory, "CustomLog"),
            };

            try
            {
                DateTime utcNow = new(2026, 9, 2, 4, 0, 0, DateTimeKind.Utc);
                foreach (var (source, directory) in directories)
                {
                    Directory.CreateDirectory(directory);
                    string recentPath = Path.Combine(directory, "20260902.txt");
                    string oldPath = Path.Combine(directory, "old.log");
                    File.WriteAllText(recentPath, source);
                    File.WriteAllText(oldPath, "old");
                    File.SetLastWriteTimeUtc(recentPath, utcNow.AddHours(-1));
                    File.SetLastWriteTimeUtc(oldPath, utcNow.AddDays(-8));
                }

                string? currentDirectory = currentSource == null ? null : directories[currentSource].ToUpperInvariant() + Path.DirectorySeparatorChar;
                var files = AppLogCollector.GetRecentApplicationLogFiles(currentDirectory, appDataDirectory, applicationDirectory, 7, utcNow);

                string[] expectedSources = currentSource == "Current" ? ["AppData", "Installation", "Current"] : ["AppData", "Installation"];
                Assert.Equal(expectedSources.Length, files.Count);
                foreach (string source in expectedSources)
                {
                    var collected = Assert.Single(files, file => file.EntryPath == $"AppLogs/{source}/20260902.txt");
                    Assert.Equal(source, File.ReadAllText(collected.File.FullName));
                }
            }
            finally
            {
                if (Directory.Exists(tempDirectory)
                    && tempDirectory.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                    Directory.Delete(tempDirectory, true);
            }
        }

        [Fact]
        public void AppLogCollectorIncludesInstallationLogsWhenOtherDirectoriesAreMissing()
        {
            string tempDirectory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"ColorVision_AppLogMissingSourcesTests_{Guid.NewGuid():N}"));
            string applicationDirectory = Path.Combine(tempDirectory, "Program Files", "ColorVision");
            string logDirectory = Path.Combine(applicationDirectory, "log");
            Directory.CreateDirectory(logDirectory);

            try
            {
                DateTime utcNow = new(2026, 9, 2, 4, 0, 0, DateTimeKind.Utc);
                string logPath = Path.Combine(logDirectory, "20260902.txt");
                File.WriteAllText(logPath, "update restart log");
                File.SetLastWriteTimeUtc(logPath, utcNow);

                var files = AppLogCollector.GetRecentApplicationLogFiles(
                    Path.Combine(tempDirectory, "MissingCurrent"), Path.Combine(tempDirectory, "MissingAppData"), applicationDirectory, 7, utcNow);

                var collected = Assert.Single(files);
                Assert.Equal("AppLogs/Installation/20260902.txt", collected.EntryPath);
                Assert.Equal(logPath, collected.File.FullName, ignoreCase: true);
            }
            finally
            {
                if (Directory.Exists(tempDirectory)
                    && tempDirectory.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                    Directory.Delete(tempDirectory, true);
            }
        }

        [Fact]
        public void UpdateLogCollectorIncludesRecentPerInstallationLogs()
        {
            string tempDirectory = Path.Combine(Path.GetTempPath(), $"ColorVision_UpdateLogCollectorTests_{Guid.NewGuid():N}");
            string fullTempDirectory = Path.GetFullPath(tempDirectory);
            Directory.CreateDirectory(fullTempDirectory);

            try
            {
                DateTime utcNow = new(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc);
                string recentDirectory = Path.Combine(fullTempDirectory, "CURRENTINSTALL01");
                string oldDirectory = Path.Combine(fullTempDirectory, "OLDINSTALL000001");
                Directory.CreateDirectory(recentDirectory);
                Directory.CreateDirectory(oldDirectory);
                string recentPath = Path.Combine(recentDirectory, "update.log");
                string oldPath = Path.Combine(oldDirectory, "update.log");
                File.WriteAllText(recentPath, "recent updater failure");
                File.WriteAllText(oldPath, "old updater failure");
                File.SetLastWriteTimeUtc(recentPath, utcNow.AddDays(-1));
                File.SetLastWriteTimeUtc(oldPath, utcNow.AddDays(-8));

                IReadOnlyList<FileInfo> files = UpdateLogCollector.GetRecentUpdateLogs(fullTempDirectory, 7, utcNow);

                FileInfo file = Assert.Single(files);
                Assert.Equal(recentPath, file.FullName, ignoreCase: true);
                Assert.IsAssignableFrom<IFeedbackLogCollector>(new UpdateLogCollector());
            }
            finally
            {
                if (Directory.Exists(fullTempDirectory)
                    && fullTempDirectory.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(fullTempDirectory, true);
                }
            }
        }

        [Fact]
        public void ServiceLogCollectorDefaultsToSevenDays()
        {
            var collector = new ServiceLogCollector();

            Assert.IsAssignableFrom<IFeedbackLogTimeRangeCollector>(collector);
            Assert.Equal(7, collector.RecentDays);
        }

        [Fact]
        public void ServiceLogCollectorIncludesAllRecentModuleLogs()
        {
            string tempDirectory = Path.Combine(Path.GetTempPath(), $"ColorVision_ServiceLogCollectorTests_{Guid.NewGuid():N}");
            string fullTempDirectory = Path.GetFullPath(tempDirectory);
            Directory.CreateDirectory(fullTempDirectory);

            try
            {
                DateTime utcNow = new(2026, 8, 18, 12, 0, 0, DateTimeKind.Utc);
                string[] moduleNames = ["camera", "Algorithm", "CVOLED", "Spectrum", "Sensor", "CustomModule"];
                foreach (string moduleName in moduleNames)
                {
                    string moduleDirectory = Path.Combine(fullTempDirectory, moduleName);
                    Directory.CreateDirectory(moduleDirectory);
                    for (int index = 0; index < 2; index++)
                    {
                        string path = Path.Combine(moduleDirectory, $"{moduleName}_{index}.log");
                        File.WriteAllText(path, moduleName);
                        File.SetLastWriteTimeUtc(path, utcNow.AddDays(-6));
                    }
                }

                string nonLogExtensionPath = Path.Combine(fullTempDirectory, "CustomModule.trace");
                File.WriteAllText(nonLogExtensionPath, "custom");
                File.SetLastWriteTimeUtc(nonLogExtensionPath, utcNow.AddDays(-1));

                string oldPath = Path.Combine(fullTempDirectory, "old.log");
                File.WriteAllText(oldPath, "old");
                File.SetLastWriteTimeUtc(oldPath, utcNow.AddDays(-8));

                IReadOnlyList<FileInfo> files = ServiceLogCollector.GetRecentLogFiles(fullTempDirectory, 7, utcNow);

                Assert.Equal(13, files.Count);
                Assert.Contains(files, file => string.Equals(file.FullName, nonLogExtensionPath, StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(files, file => string.Equals(file.FullName, oldPath, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                if (Directory.Exists(fullTempDirectory)
                    && fullTempDirectory.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(fullTempDirectory, true);
                }
            }
        }
    }
}
