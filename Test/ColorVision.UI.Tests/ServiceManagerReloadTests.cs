using ColorVision.Engine.Services;
using ColorVision.Database;

namespace ColorVision.UI.Tests;

public sealed class ServiceManagerReloadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstCatalogueUsePinsStandaloneSourceButNormalStartupWaitsForDatabaseValidation(bool runDatabaseInitializer)
    {
        var target = new MySqlDatabaseTarget("STATION", 3306, "production");
        MySqlConnectedEndpoint? connected = null;
        var session = new WorkstationConfigurationSession(() => WorkstationConfigurationSelection.Capture(
            WorkstationConfigurationSource.AutomaticAtStartup, target, connected));
        Assert.Equal(WorkstationConfigurationSource.Local, session.Preview.Source);

        if (runDatabaseInitializer) session.BeginStartup();
        Assert.Equal(WorkstationConfigurationSource.Local, session.ForUse.Source);
        connected = Endpoint(target);
        if (runDatabaseInitializer) session.CompleteStartup();
        var pinned = session.ForUse;
        Assert.Equal(runDatabaseInitializer ? WorkstationConfigurationSource.MySql : WorkstationConfigurationSource.Local, pinned.Source);
        connected = null;
        Assert.Same(pinned, session.ForUse);
        Assert.Same(pinned, session.Preview);
    }

    private static MySqlConnectedEndpoint Endpoint(MySqlDatabaseTarget target, bool current = true) =>
        new(_ => current, () => throw new InvalidOperationException("The directory must not perform a database operation."), target);
}
