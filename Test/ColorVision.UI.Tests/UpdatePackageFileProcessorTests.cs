using ColorVision.Update;
using System.ComponentModel;
using System.Reflection;

namespace ColorVision.UI.Tests;

public sealed class UpdatePackageFileProcessorTests
{
    [Theory]
    [InlineData("Update.cvx", true, false)]
    [InlineData("Update.cvx", false, false)]
    [InlineData("Plugin.cvxp", true, true)]
    [InlineData("Plugin.cvxp", false, true)]
    public void StartupPackageRecognitionAndHandoffHaveIndependentResults(string name, bool accepted, bool plugin)
    {
        int calls = 0;
        var result = StartupUpdatePackageHandler.HandleIfUpdatePackage(name, (applications, plugins) =>
        {
            calls++;
            Assert.Equal(System.IO.Path.GetFullPath(name), Assert.Single(plugin ? plugins! : applications));
            if (plugin) Assert.Empty(applications);
            else Assert.Null(plugins);
            return accepted;
        });
        Assert.Equal(1, calls);
        Assert.Equal(accepted ? StartupUpdateOutcome.HandedOff : StartupUpdateOutcome.Failed, result);

        Assert.Equal(StartupUpdateOutcome.NotHandled,
            StartupUpdatePackageHandler.HandleIfUpdatePackage("other.zip", (_, _) => throw new InvalidOperationException()));
    }

    [Fact]
    public void UpdatePackagesAreRegisteredAsDirectInstallActions()
    {
        IEnumerable<string> extensions = typeof(PluginPackageFileProcessor).Assembly.GetTypes()
            .Where(type => typeof(IFileOpenActionProcessor).IsAssignableFrom(type) && !type.IsAbstract)
            .Select(type => type.GetCustomAttribute<FileExtensionAttribute>())
            .OfType<FileExtensionAttribute>()
            .SelectMany(attribute => attribute.Extensions);

        Assert.Contains(extensions, extension => string.Equals(extension, ".cvx", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(extensions, extension => string.Equals(extension, ".cvxp", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(@"H:\ColorVision\Update\ColorVision-Update-[1.4.10.93].cvx", (int)StartupUpdatePackageKind.Application)]
    [InlineData(@"H:\ColorVision\Update\ColorVision.Plugin.cvxp", (int)StartupUpdatePackageKind.Plugin)]
    [InlineData(@"H:\ColorVision\Update\COLORVISION.CVXP", (int)StartupUpdatePackageKind.Plugin)]
    [InlineData(@"H:\ColorVision\Update\ColorVision.zip", (int)StartupUpdatePackageKind.None)]
    [InlineData(@"H:\ColorVision\Data\Measurement.cvcie", (int)StartupUpdatePackageKind.None)]
    [InlineData(@"H:\ColorVision\Data\Capture.cvraw", (int)StartupUpdatePackageKind.None)]
    [InlineData(null, (int)StartupUpdatePackageKind.None)]
    public void StartupUpdatePackageClassificationRunsBeforeNormalResourceRouting(
        string? inputPath,
        int expected)
    {
        Assert.Equal((StartupUpdatePackageKind)expected, StartupUpdatePackageHandler.Classify(inputPath));
    }
}
