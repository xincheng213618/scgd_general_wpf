using ColorVision.Recovery;
using System.IO;

namespace ColorVision.UI.Tests
{
    public sealed class StartupRecoveryPluginScannerTests : IDisposable
    {
        private readonly string _tempDirectory = Path.Combine(
            Path.GetTempPath(),
            $"ColorVisionStartupRecoveryTests-{Guid.NewGuid():N}");

        public StartupRecoveryPluginScannerTests()
        {
            Directory.CreateDirectory(_tempDirectory);
        }

        [Fact]
        public void ScanIncludesLegacyAndInvalidManifestDirectories()
        {
            Directory.CreateDirectory(Path.Combine(_tempDirectory, "LegacyPlugin"));
            string invalidDirectory = Path.Combine(_tempDirectory, "BrokenManifest");
            Directory.CreateDirectory(invalidDirectory);
            File.WriteAllText(Path.Combine(invalidDirectory, "manifest.json"), "{ invalid json");

            IReadOnlyList<StartupRecoveryPluginItem> items =
                StartupRecoveryPluginScanner.Scan(_tempDirectory);

            StartupRecoveryPluginItem legacy = Assert.Single(items, item => item.DirectoryName == "LegacyPlugin");
            StartupRecoveryPluginItem invalid = Assert.Single(items, item => item.DirectoryName == "BrokenManifest");
            Assert.True(legacy.IsLegacy);
            Assert.False(legacy.HasInvalidManifest);
            Assert.True(invalid.IsLegacy);
            Assert.True(invalid.HasInvalidManifest);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDirectory))
                Directory.Delete(_tempDirectory, recursive: true);
        }
    }
}
