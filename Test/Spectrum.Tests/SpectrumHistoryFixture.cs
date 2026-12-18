using ColorVision.UI;
using Spectrum.Data;
using SqlSugar;
using System.IO;

namespace Spectrum.Tests;

internal sealed class SpectrumHistoryFixture : IDisposable
{
    private readonly IConfigService _previousConfig = ConfigService.Instance;
    private readonly string _previousDirectory = ViewResultManager.DirectoryPath;
    private readonly string _previousDatabase = ViewResultManager.SqliteDbPath;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cv-spectrum-history-delete-");
    private readonly string _databasePath;

    public SpectrumHistoryFixture()
    {
        _databasePath = Path.Combine(_directory.FullName, "History.db");
        try
        {
            ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false, ConfigFilePath = Path.Combine(_directory.FullName, "config.json") });
            ViewResultManager.DirectoryPath = _directory.FullName;
            ViewResultManager.SqliteDbPath = _databasePath;
            Manager = new ViewResultManager();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ViewResultManager Manager { get; }

    public SqlSugarClient OpenDatabase() => new(new ConnectionConfig
    {
        ConnectionString = $"Data Source={_databasePath};Pooling=False",
        DbType = DbType.Sqlite,
        IsAutoCloseConnection = true,
    });

    public void Dispose()
    {
        ViewResultManager.DirectoryPath = _previousDirectory;
        ViewResultManager.SqliteDbPath = _previousDatabase;
        ConfigService.SetInstance(_previousConfig);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (FileInfo file in _directory.EnumerateFiles())
            file.Delete();
        _directory.Delete();
    }
}
