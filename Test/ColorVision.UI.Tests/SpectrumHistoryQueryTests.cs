using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using ColorVision.Themes;
using SqlSugar;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class SpectrumHistoryQueryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AdvancedBackgroundQueryCapturesFiltersAndPreservesRowsOnCancellation(bool cancel) => WpfTestHost.Invoke(async () =>
    {
        using var dialogDb = OpenHistory();
        using var lifetime = new CancellationTokenSource();
        var dispatcher = Application.Current.Dispatcher;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new List<SpectumResultEntity> { new() { Id = 99 } };
        var query = new GenericQuery<SpectumResultEntity, SpectumResultEntity>(dialogDb, output, row =>
        {
            Assert.False(dispatcher.CheckAccess());
            return row;
        })
        {
            BackgroundQueryClientFactory = () =>
            {
                Assert.False(dispatcher.CheckAccess());
                reading.SetResult();
                releaseRead.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
                return OpenHistory();
            },
        };
        query.AddPropertyInfo(typeof(SpectumResultEntity).GetProperty(nameof(SpectumResultEntity.DataType))!);
        QueryCondition condition = Assert.Single(query.QueryConditions);
        condition.Value = false;

        Task loading = query.QueryDBAsync(lifetime.Token);
        try
        {
            await reading.Task.WaitAsync(Deadline);
            Assert.Equal(99, Assert.Single(output).Id);
            condition.Value = true;
            if (cancel) lifetime.Cancel();
        }
        finally { releaseRead.TrySetResult(); }

        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading.WaitAsync(Deadline));
            Assert.Equal(99, Assert.Single(output).Id);
        }
        else
        {
            await loading.WaitAsync(Deadline);
            Assert.False(Assert.Single(output).DataType);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LateDetailsCannotPopulateClearedOrReboundHistory(bool changeSource) => WithAdvancedHistory(async view =>
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0;
        view.Device.ResultDatabaseEndpoint = new MySqlConnectedEndpoint(_ => true, () =>
        {
            if (Interlocked.Increment(ref opens) == 3)
            {
                Assert.False(view.Dispatcher.CheckAccess());
                started.SetResult();
                release.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            }
            return OpenAdvancedHistory(8);
        });
        using var query = view.CreateAdvancedHistoryQuery();
        query.AddPropertyInfo(typeof(SpectumResultEntity).GetProperty(nameof(SpectumResultEntity.BatchId))!);
        Assert.Single(query.QueryConditions).InputText = "5";
        await query.QueryDBAsync(CancellationToken.None).WaitAsync(Deadline);
        var row = Assert.Single(view.ViewResults);
        Assert.Equal(5, row.Id);
        var load = view.EnsureHistoryDetailsAsync([row]);
        try
        {
            await started.Task.WaitAsync(Deadline);
            if (changeSource)
                view.Device.ResultDatabaseEndpoint = new MySqlConnectedEndpoint(_ => true,
                    () => throw new InvalidOperationException("Must not follow the device to a new database."));
            else
                view.Clear();
        }
        finally { release.TrySetResult(); }
        Assert.False(await load.WaitAsync(Deadline));
        Assert.True(row.NeedsHistoryDetails);
        if (changeSource) Assert.Same(row, Assert.Single(view.ViewResults));
        else Assert.Empty(view.ViewResults);
    });

    private static Task WithAdvancedHistory(Func<ViewSpectrum, Task> test) => WpfTestHost.Invoke(async () =>
    {
        IConfigService previous = ConfigService.Instance;
        List<ResourceDictionary> dictionaries = [];
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
            {
                var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                dictionaries.Add(dictionary);
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
            }
            using var device = new DeviceSpectrum(new SysResourceModel { Id = -2, Code = "spec_unit", Value = "{}" });
            using var view = new ViewSpectrum(device);
            await test(view);
        }
        finally
        {
            foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            TestEnvironment.SetConfig(previous);
        }
    });

    private static SqlSugarClient OpenAdvancedHistory(int count)
    {
        var db = new SqlSugarClient(new ConnectionConfig
        {
            DbType = DbType.Sqlite, ConnectionString = "Data Source=:memory:", IsAutoCloseConnection = false,
            InitKeyType = InitKeyType.Attribute,
        });
        db.CodeFirst.InitTables<SpectumResultEntity>();
        db.Ado.ExecuteCommand("""
            WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM seq WHERE x<@count)
            INSERT INTO t_scgd_measure_result_spectrometer
                (id,data_type,device_code,batch_id,create_date,fPL,fSpect1,fSpect2,fInterval,fPlambda,cie_data_ex)
            SELECT x,0,'spec_unit',x,'2026-12-19 06:41:19',CASE WHEN x=4 THEN '[bad' ELSE '[1,-0.5,0.25]' END,
                500,502,1,2,'{"fCIEx":42}' FROM seq
            """, new { count });
        return db;
    }

    private static SqlSugarClient OpenHistory(string? samples = null, string? code = null)
    {
        var db = new SqlSugarClient(new ConnectionConfig
        {
            DbType = DbType.Sqlite, ConnectionString = "Data Source=:memory:", IsAutoCloseConnection = false,
            InitKeyType = InitKeyType.Attribute,
        });
        try
        {
            db.CodeFirst.InitTables<SpectumResultEntity>();
            db.Insertable(new[]
            {
                new SpectumResultEntity { DataType = false, fPL = "[0,1]", fSpect1 = 500, fSpect2 = 501, fInterval = 1 },
                new SpectumResultEntity { DataType = true, DeviceCode = code, fPL_file_name = samples, fPL = "[0,0.25]", fSpect1 = 500, fSpect2 = 501, fInterval = 1 },
            }).ExecuteCommand();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }
}
