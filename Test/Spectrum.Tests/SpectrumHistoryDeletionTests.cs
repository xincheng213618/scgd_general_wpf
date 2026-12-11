using ColorVision.UI;
using ColorVision.UI.Tests;
using cvColorVision;
using Spectrum.Data;
using Spectrum.Models;
using SqlSugar;
using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Spectrum.Tests;

[Collection("LocalSpectrumDriver")]
public sealed class SpectrumHistoryDeletionTests
{
    [Fact]
    public void RecentQueryAndLiveRetentionShowNewestFirstWithoutDeletingHistory() => WpfTestHost.Invoke(() =>
    {
        using var fixture = new HistoryFixture();
        using SqlSugarClient db = fixture.OpenDatabase();
        int[] ids = Enumerable.Range(0, 3).Select(_ => db.Insertable(NewMeasurement()).ExecuteReturnIdentity()).ToArray();
        var manager = fixture.Manager;
        manager.Config.Count = 2;

        manager.Query();
        Assert.Equal(new[] { ids[2], ids[1] }, manager.ViewResluts.Select(item => item.Id));
        var latest = manager.SaveMeasurement(NewMeasurement(), null, null, new SpectrumMeasurementProfile());
        Assert.Equal(new[] { latest.Id, ids[2] }, manager.ViewResluts.Select(item => item.Id));
        Assert.Equal(0, manager.ViewReslutsSelectedIndex);

        manager.Config.Count = 0;
        manager.Query();
        Assert.Equal(new[] { latest.Id, ids[2], ids[1], ids[0] }, manager.ViewResluts.Select(item => item.Id));
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DeletingEveryVisibleRowPreservesHiddenHistory(bool filtered, bool rejectDelete) => WpfTestHost.Invoke(() =>
    {
        using var fixture = new HistoryFixture();
        using SqlSugarClient db = fixture.OpenDatabase();
        int[] ids = Enumerable.Range(0, 3).Select(_ => db.Insertable(NewMeasurement()).ExecuteReturnIdentity()).ToArray();
        foreach (int id in ids)
            db.Insertable(new SpectrumMeasurementProfile { SpectrumId = id, IsSuccess = true }).ExecuteCommand();
        db.Insertable(new SpectrumMeasurementProfile { IsSuccess = false }).ExecuteCommand();

        fixture.Manager.LoadAll(filtered ? -1 : 2);
        var list = new ListView { ItemsSource = fixture.Manager.ViewResluts, SelectionMode = SelectionMode.Extended };
        if (filtered)
            list.Items.Filter = item => ((ViewResultSpectrum)item).Id != ids[0];
        list.SelectAll();
        int[] selectedIds = list.SelectedItems.Cast<ViewResultSpectrum>().Select(item => item.Id).ToArray();
        Assert.Equal(new[] { ids[2], ids[1] }, selectedIds);

        if (rejectDelete)
        {
            int rejectedId = selectedIds[^1];
            db.Ado.ExecuteCommand($"""
                CREATE TRIGGER reject_selected_delete BEFORE DELETE ON Sprectrum
                WHEN OLD.id = {rejectedId}
                BEGIN SELECT RAISE(ABORT, 'fixture rejected the second selected delete'); END;
                """);

            Exception failure = Assert.ThrowsAny<Exception>(() => MainWindow.DeleteSelectedHistory(list, fixture.Manager));
            Assert.Contains("fixture rejected the second selected delete", failure.ToString(), StringComparison.Ordinal);
            Assert.Equal(selectedIds, list.SelectedItems.Cast<ViewResultSpectrum>().Select(item => item.Id));
            Assert.Equal(ids, db.Queryable<SprectrumModel>().OrderBy(item => item.Id).ToList().Select(item => item.Id));
            Assert.Equal(new int?[] { ids[0], ids[1], ids[2], null }, ReadProfileIds(db));
            return;
        }

        MainWindow.DeleteSelectedHistory(list, fixture.Manager);

        Assert.Empty(list.Items);
        Assert.Equal(ids[0], db.Queryable<SprectrumModel>().Single().Id);
        Assert.Equal(new int?[] { ids[0], null }, ReadProfileIds(db));
        fixture.Manager.LoadAll(-1);
        Assert.Equal(ids[0], Assert.Single(fixture.Manager.ViewResluts).Id);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingAcrossBatchesKeepsHiddenRecordsAndRollsBackEarlierBatchesOnFailure(bool rejectLastBatch) => WpfTestHost.Invoke(() =>
    {
        using var fixture = new HistoryFixture();
        using SqlSugarClient db = fixture.OpenDatabase();
        db.Insertable(Enumerable.Range(0, 504).Select(_ => NewMeasurement()).ToArray()).ExecuteCommand();
        int[] ids = db.Queryable<SprectrumModel>().OrderBy(item => item.Id).Select(item => item.Id).ToArray();
        db.Insertable(ids.Select(id => new SpectrumMeasurementProfile { SpectrumId = id, IsSuccess = true }).ToArray()).ExecuteCommand();
        db.Insertable(new SpectrumMeasurementProfile { IsSuccess = false }).ExecuteCommand();

        fixture.Manager.LoadAll(-1);
        var list = new ListView { ItemsSource = fixture.Manager.ViewResluts, SelectionMode = SelectionMode.Extended };
        list.Items.Filter = item => ((ViewResultSpectrum)item).Id != ids[0];
        list.SelectAll();
        Assert.Equal(ids.Length - 1, list.SelectedItems.Count);

        if (rejectLastBatch)
        {
            int rejectedId = ((ViewResultSpectrum)list.SelectedItems[^1]!).Id;
            db.Ado.ExecuteCommand($"""
                CREATE TRIGGER reject_last_selected_delete BEFORE DELETE ON Sprectrum
                WHEN OLD.id = {rejectedId}
                BEGIN SELECT RAISE(ABORT, 'fixture rejected the last delete group'); END;
                """);
            Exception failure = Assert.ThrowsAny<Exception>(() => MainWindow.DeleteSelectedHistory(list, fixture.Manager));
            Assert.Contains("fixture rejected the last delete group", failure.ToString(), StringComparison.Ordinal);
            Assert.Equal(ids.Length - 1, list.SelectedItems.Count);
            Assert.Equal(ids, db.Queryable<SprectrumModel>().OrderBy(item => item.Id).Select(item => item.Id).ToArray());
            Assert.Equal(ids.Select(id => (int?)id).Append(null), ReadProfileIds(db));
            return;
        }

        MainWindow.DeleteSelectedHistory(list, fixture.Manager);

        Assert.Empty(list.Items);
        Assert.Equal(ids[0], db.Queryable<SprectrumModel>().Single().Id);
        Assert.Equal(new int?[] { ids[0], null }, ReadProfileIds(db));
    });

    [Fact]
    public void SelectedDeletionSuppressesOnlyItsOwnPendingResultPublication() => WpfTestHost.Invoke(() =>
    {
        using var fixture = new HistoryFixture();
        int retainedId;
        using (Dispatcher.CurrentDispatcher.DisableProcessing())
        {
            // Both captures commit and queue UI updates while this dispatcher is occupied by the query and delete.
            ViewResultSpectrum[] captures = Task.Run(() => new[]
            {
                fixture.Manager.SaveMeasurement(NewMeasurement(), null, null, new SpectrumMeasurementProfile()),
                fixture.Manager.SaveMeasurement(NewMeasurement(), null, null, new SpectrumMeasurementProfile()),
            }).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();

            fixture.Manager.LoadAll(-1);
            var list = new ListView { ItemsSource = fixture.Manager.ViewResluts, SelectionMode = SelectionMode.Extended };
            list.SelectedItem = fixture.Manager.ViewResluts.Single(item => item.Id == captures[0].Id);
            MainWindow.DeleteSelectedHistory(list, fixture.Manager);

            retainedId = captures[1].Id;
            Assert.Equal(retainedId, Assert.IsType<ViewResultSpectrum>(list.SelectedItem).Id);
            fixture.Manager.ViewReslutsClear();
        }

        Dispatcher.CurrentDispatcher.Invoke(() =>
            Assert.Equal(retainedId, Assert.Single(fixture.Manager.ViewResluts).Id), DispatcherPriority.ContextIdle);
        using SqlSugarClient db = fixture.OpenDatabase();
        Assert.Equal(retainedId, db.Queryable<SprectrumModel>().Single().Id);
        Assert.Equal(new int?[] { retainedId }, ReadProfileIds(db));
    });

    private static SprectrumModel NewMeasurement() => new()
    {
        ColorParam = new COLOR_PARA { fPL = [1, 0.5f, 0.25f], fSpect1 = 500, fSpect2 = 502, fInterval = 1, fPlambda = 2 },
    };

    private static IEnumerable<int?> ReadProfileIds(SqlSugarClient db) =>
        db.Queryable<SpectrumMeasurementProfile>().OrderBy(item => item.Id).ToList().Select(item => item.SpectrumId);

    private sealed class HistoryFixture : IDisposable
    {
        private static readonly FieldInfo InitializedField = typeof(ViewResultManager).GetField("_dbInitialized", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? _previousInitialized = InitializedField.GetValue(null);
        private readonly IConfigService _previousConfig = ConfigService.Instance;
        private readonly string _previousDirectory = ViewResultManager.DirectoryPath;
        private readonly string _previousDatabase = ViewResultManager.SqliteDbPath;
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cv-spectrum-history-delete-");
        private readonly string _databasePath;

        public HistoryFixture()
        {
            _databasePath = Path.Combine(_directory.FullName, "History.db");
            try
            {
                ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false, ConfigFilePath = Path.Combine(_directory.FullName, "config.json") });
                ViewResultManager.DirectoryPath = _directory.FullName;
                ViewResultManager.SqliteDbPath = _databasePath;
                InitializedField.SetValue(null, false);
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
            InitializedField.SetValue(null, _previousInitialized);
            ConfigService.SetInstance(_previousConfig);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (FileInfo file in _directory.EnumerateFiles())
                file.Delete();
            _directory.Delete();
        }
    }
}
