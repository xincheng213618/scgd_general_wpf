using ColorVisionServiceHost;
using System.IO;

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

        public void Dispose()
        {
            if (Directory.Exists(_rootDirectory))
                Directory.Delete(_rootDirectory, recursive: true);
        }
    }
}
