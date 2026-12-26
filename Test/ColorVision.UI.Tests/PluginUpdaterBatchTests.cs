using ColorVision.UI.Plugins;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ColorVision.UI.Tests
{
    public sealed class PluginUpdaterBatchTests : IDisposable
    {
        private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), $"ColorVisionPluginUpdaterTests-{Guid.NewGuid():N}");

        public PluginUpdaterBatchTests()
        {
            Directory.CreateDirectory(_tempDirectory);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        [Fact]
        public void PluginDeletionTargetMustBeDirectChildOfPluginsDirectory()
        {
            string pluginsDirectory = Path.Combine(_tempDirectory, "Plugins");

            Assert.True(PluginUpdater.TryGetPluginTargetDirectory(pluginsDirectory, "Pattern", out string validTarget));
            Assert.Equal(Path.Combine(pluginsDirectory, "Pattern"), validTarget);
            Assert.False(PluginUpdater.TryGetPluginTargetDirectory(pluginsDirectory, @"..\Other", out _));
            Assert.False(PluginUpdater.TryGetPluginTargetDirectory(pluginsDirectory, @"Group\Pattern", out _));
            Assert.False(PluginUpdater.TryGetPluginTargetDirectory(pluginsDirectory, _tempDirectory, out _));
            Assert.False(PluginUpdater.TryGetPluginTargetDirectory(pluginsDirectory, "Pattern.", out _));
            Assert.False(PluginUpdater.TryGetPluginTargetDirectory(pluginsDirectory, "Pattern ", out _));
        }

        [Fact]
        public void BatchStagingRejectsDuplicatePluginIds()
        {
            string firstPackage = CreatePluginPackage("First", "third.party", wrapped: false);
            string secondPackage = CreatePluginPackage("Second", "third.party", wrapped: true);

            Assert.Throws<InvalidDataException>(() => StagePackages(
                [firstPackage, secondPackage], Path.Combine(_tempDirectory, "Stage", "Plugins")));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void FullPackageCannotBorrowMissingOrEmptyEntryFromAnotherStage(string? contents)
        {
            string stage = Path.Combine(_tempDirectory, "Stage");
            string existing = Directory.CreateDirectory(Path.Combine(stage, "third.party")).FullName;
            File.WriteAllText(Path.Combine(existing, "ThirdParty.dll"), "older");
            string package = CreatePluginPackage("MissingEntry", "third.party", wrapped: true);
            using (var archive = ZipFile.Open(package, ZipArchiveMode.Update))
            {
                const string entry = "MissingEntry/ThirdParty.dll";
                archive.GetEntry(entry)!.Delete();
                if (contents != null) archive.CreateEntry(entry);
            }

            Assert.Throws<InvalidDataException>(() => StagePackages([package], stage));
            Assert.Equal("older", File.ReadAllText(Path.Combine(existing, "ThirdParty.dll")));
        }

        [Fact]
        public void PluginPackageReadinessRejectsInProgressDamagedAndWrongExtensionFiles()
        {
            string packagePath = CreatePluginPackage("Ready", "third.party", wrapped: false);
            Assert.True(PluginUpdater.IsPluginPackageFileReady(packagePath));

            File.WriteAllText(packagePath + ".aria2", string.Empty);
            Assert.False(PluginUpdater.IsPluginPackageFileReady(packagePath));
            File.Delete(packagePath + ".aria2");

            string zipPath = Path.ChangeExtension(packagePath, ".zip");
            File.Copy(packagePath, zipPath);
            Assert.True(PluginUpdater.IsPluginPackageFileReady(zipPath));

            string wrongExtensionPath = Path.ChangeExtension(packagePath, ".bin");
            File.Copy(packagePath, wrongExtensionPath);
            Assert.False(PluginUpdater.IsPluginPackageFileReady(wrongExtensionPath));

            string damagedPackagePath = Path.Combine(_tempDirectory, "Damaged.cvxp");
            File.WriteAllText(damagedPackagePath, "not a zip archive");
            Assert.False(PluginUpdater.IsPluginPackageFileReady(damagedPackagePath));
        }

        private PluginPackageStagingPlan StagePackages(IEnumerable<string> packagePaths, string manifestStagingRoot) =>
            PluginUpdater.StagePluginPackagesForUpdate(packagePaths, manifestStagingRoot,
                Path.Combine(_tempDirectory, "LegacyOverlay"), Path.Combine(_tempDirectory, "Extract"));

        private string CreatePluginPackage(string packageName, string pluginId, bool wrapped)
        {
            string sourceRoot = Path.Combine(_tempDirectory, $"Source-{Guid.NewGuid():N}");
            string pluginRoot = wrapped ? Path.Combine(sourceRoot, packageName) : sourceRoot;
            Directory.CreateDirectory(pluginRoot);
            File.WriteAllText(
                Path.Combine(pluginRoot, "manifest.json"),
                $$"""{"id":"{{pluginId}}","name":"Third Party","version":"1.0","dllpath":"ThirdParty.dll"}""");
            File.WriteAllText(Path.Combine(pluginRoot, "ThirdParty.dll"), "test");

            string packagePath = Path.Combine(_tempDirectory, $"{packageName}-{Guid.NewGuid():N}.cvxp");
            ZipFile.CreateFromDirectory(sourceRoot, packagePath);
            return packagePath;
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDirectory))
                Directory.Delete(_tempDirectory, recursive: true);
        }
    }
}
