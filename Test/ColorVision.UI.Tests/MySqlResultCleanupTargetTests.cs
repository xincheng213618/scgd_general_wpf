using ColorVision.Database;
using SqlSugar;

namespace ColorVision.UI.Tests;

public sealed class MySqlResultCleanupTargetTests
{
    [Fact]
    public void DisconnectedCleanupTargetRejectsOperations()
    {
        MySqlConnectedEndpoint? current = null;
        int clientsCreated = 0;
        IDatabaseCleanupTargetProvider provider = new MySqlResultCleanupProvider(() => current);
        Assert.Null(provider.CaptureCurrentTarget());
        current = new MySqlConnectedEndpoint(
            endpoint => ReferenceEquals(endpoint, current),
            () =>
            {
                clientsCreated++;
                return new SqlSugarClient(new ConnectionConfig
                {
                    ConnectionString = "Server=first.invalid;Port=3391;Database=result_a;User ID=synthetic-user;Password=synthetic-password",
                    DbType = DbType.MySql,
                    IsAutoCloseConnection = true,
                });
            });

        DatabaseCleanupTarget snapshot = Assert.IsType<DatabaseCleanupTarget>(provider.CaptureCurrentTarget());
        Assert.Contains("first.invalid:3391", snapshot.Description);
        Assert.Contains("result_a", snapshot.Description);
        Assert.DoesNotContain("synthetic-user", snapshot.Description);
        Assert.DoesNotContain("synthetic-password", snapshot.Description);
        Assert.True(snapshot.IsCurrent);
        Assert.Equal(1, clientsCreated);

        current = null;
        Assert.False(snapshot.IsCurrent);
        Assert.Throws<InvalidOperationException>(() => snapshot.Provider.LoadTables());
        Assert.Throws<InvalidOperationException>(() => snapshot.Provider.CleanupHistory(3));
        Assert.Throws<InvalidOperationException>(() => snapshot.Provider.CleanupAll());
        Assert.Throws<InvalidOperationException>(() => ((IDatabaseCleanupSelectionProvider)snapshot.Provider)
            .CleanupTables(MySqlResultCleanupProvider.ResultTableNames));
        Assert.Throws<InvalidOperationException>(() => ((IDatabaseCleanupBackupProvider)snapshot.Provider).CreateBackup());
        Assert.Throws<InvalidOperationException>(() => ((IDatabaseCleanupOptimizationProvider)snapshot.Provider).ExecuteOptimization());
        Assert.Throws<InvalidOperationException>(() => ((IDatabaseCleanupMaintenanceProvider)snapshot.Provider)
            .ExecuteCleanupWithBackup(() => throw new Exception("Cleanup must never be called for a stale target.")));
        Assert.Equal(1, clientsCreated);
    }
}
