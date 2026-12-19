using ColorVision.Update;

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
        var result = StartupUpdatePackageHandler.DispatchPackage(name, (applications, plugins) =>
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
            StartupUpdatePackageHandler.DispatchPackage("other.zip", (_, _) => throw new InvalidOperationException()));
    }
}
