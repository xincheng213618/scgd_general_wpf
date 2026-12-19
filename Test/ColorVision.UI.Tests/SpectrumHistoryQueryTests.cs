using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using ColorVision.Themes;
using ColorVision.UI;
using SqlSugar;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class SpectrumHistoryQueryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false, "owner")]
    [InlineData(false, "other")]
    [InlineData(false, "unknown")]
    [InlineData(true, "owner")]
    public Task RecentHistoryKeepsTheLatestQueryAndPreservesTheListOnFaultOrEndpointChange(bool retireEndpoint, string rowSource) => WpfTestHost.Invoke(async () =>
    {
        IConfigService previous = ConfigService.Instance;
        List<ResourceDictionary> dictionaries = [];
        string samples = Path.GetTempFileName();
        File.WriteAllText(samples, "[1,0.5]");
        var otherRoot = Directory.CreateTempSubdirectory("spectrum-history-");
        string otherSamples = Path.Combine(otherRoot.FullName, Path.GetFileName(samples));
        File.WriteAllText(otherSamples, "[3,4]");
        var managerField = typeof(ServiceManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousManager = ServiceManager.Current;
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
            {
                var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                dictionaries.Add(dictionary);
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
            }

            var device = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
            string code = $"spectrum-history-{Guid.NewGuid():N}";
            device.SysResourceModel = new SysResourceModel { Id = 1, Code = code };
            device.Config = new ConfigSpectrum { Code = code };
            device.Config.FileServerCfg.DataBasePath = Path.GetDirectoryName(samples)!;
            string otherCode = code + ".OTHER";
            string rowCode = rowSource switch { "owner" => code, "other" => otherCode, _ => code + ".UNKNOWN" };
            device.DisplayConfig.IsLuminousFluxMode = false;
            using var view = new ViewSpectrum(device);
            var firstOpening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int openings = 0;
            bool originalCurrent = true;
            device.ResultDatabaseEndpoint = new MySqlConnectedEndpoint(_ => Volatile.Read(ref originalCurrent), () =>
            {
                Assert.False(view.Dispatcher.CheckAccess());
                int attempt = Interlocked.Increment(ref openings);
                if (attempt == 1)
                {
                    firstOpening.SetResult();
                    releaseFirst.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
                }
                if (attempt == 3) throw new IOException("Synthetic history read failure.");
                return OpenHistory(Path.GetFileName(samples), rowCode);
            });

            var otherDevice = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
            otherDevice.SysResourceModel = new SysResourceModel { Id = 2, Code = otherCode };
            otherDevice.Config = new ConfigSpectrum { Code = otherCode };
            otherDevice.Config.FileServerCfg.DataBasePath = otherRoot.FullName;
            otherDevice.ResultDatabaseEndpoint = device.ResultDatabaseEndpoint;
            var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
            manager.DeviceServices = [device, otherDevice];
            managerField.SetValue(null, manager);

            var previousResult = new ViewResultSpectrum { Id = 99 };
            view.AddViewResultSpectrum(previousResult);
            Task oldRequest = view.LoadRecentHistoryAsync();
            try
            {
                await firstOpening.Task.WaitAsync(Deadline);
                Assert.Same(previousResult, Assert.Single(view.ViewResults));
                if (retireEndpoint)
                {
                    Volatile.Write(ref originalCurrent, false);
                    device.ResultDatabaseEndpoint = new MySqlConnectedEndpoint(_ => true,
                        () => throw new InvalidOperationException("An old query must never open a replacement database."));
                }
                else
                {
                    device.DisplayConfig.IsLuminousFluxMode = true;
                    await view.LoadRecentHistoryAsync().WaitAsync(Deadline);
                }
            }
            finally { releaseFirst.TrySetResult(); }

            await oldRequest.WaitAsync(Deadline);
            if (retireEndpoint)
            {
                Assert.Same(previousResult, Assert.Single(view.ViewResults));
                Assert.Equal(1, openings);
                return;
            }
            ViewResultSpectrum latest = Assert.Single(view.ViewResults);
            Assert.True(latest.AcquisitionFluxMode);
            float[] expected = rowSource switch { "owner" => [1, .5f], "other" => [3, 4], _ => [0, .25f] };
            Assert.Equal(expected, latest.fPL);
            Assert.Equal(expected, latest.CreateRawExportRecord(false).Samples);
            await Assert.ThrowsAsync<IOException>(() => view.LoadRecentHistoryAsync());
            Assert.Same(latest, Assert.Single(view.ViewResults));
        }
        finally
        {
            managerField.SetValue(null, previousManager);
            File.Delete(samples);
            File.Delete(otherSamples);
            otherRoot.Delete();
            foreach (ResourceDictionary dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            TestEnvironment.SetConfig(previous);
        }
    });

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

    [Fact]
    public Task AdvancedHistoryReadsOnlySummariesThenCoalescesRequestedRowsAfterDialogCloses() => WithAdvancedHistory(async view =>
    {
        int reads = 0;
        view.Device.ResultDatabaseEndpoint = new MySqlConnectedEndpoint(_ => true, () =>
        {
            var db = OpenAdvancedHistory(4001);
            db.Aop.OnLogExecuting = (sql, _) =>
            {
                if (sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref reads);
            };
            return db;
        });
        var changes = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        view.ViewResults.CollectionChanged += (_, e) => changes.Add(e.Action);
        using (var query = view.CreateAdvancedHistoryQuery())
        {
            query.QueryConfig.Count = 4000;
            await query.QueryDBAsync(CancellationToken.None).WaitAsync(Deadline);
            Assert.DoesNotMatch(@"(?i)\b(fPL|fRi|cie_data_ex|params)\b", query.Sql);
        }

        Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, Assert.Single(changes));
        Assert.Equal(4000, view.ViewResults.Count);
        var first = view.ViewResults[0];
        var last = view.ViewResults[^1];
        Assert.Equal(4001, first.Id);
        Assert.Equal(2, last.Id);
        Assert.Equal(2, last.BatchID);
        Assert.True(await view.EnsureHistoryDetailsAsync([first]).WaitAsync(Deadline));
        Assert.True(last.NeedsHistoryDetails);
        Assert.Throws<InvalidOperationException>(() => last.CreateRawExportRecord(false));
        var samples = last.SpectralDatas;
        Assert.Empty(samples);
        Assert.Equal(2, reads);
        var load = view.EnsureHistoryDetailsAsync([last, view.ViewResults[^2]]);
        var duplicate = view.EnsureHistoryDetailsAsync([last]);
        Assert.True(await load.WaitAsync(Deadline));
        Assert.True(await duplicate.WaitAsync(Deadline));
        Assert.True(await view.EnsureHistoryDetailsAsync([last]));
        Assert.Equal(3, reads);
        Assert.Same(last, view.ViewResults[^1]);
        Assert.Equal(new float[] { 1, -.5f, .25f }, last.CreateRawExportRecord(false).Samples);
        Assert.Same(samples, last.SpectralDatas);
        Assert.Equal(0, last.SpectralDatas[1].RelativeSpectrum);
        Assert.Equal(-1, last.SpectralDatas[1].AbsoluteSpectrum);
        Assert.Equal(42, last.fCIEx);
        Assert.True(view.ViewResults[100].NeedsHistoryDetails);

        var broken = view.ViewResults[^3];
        var valid = view.ViewResults[^4];
        Assert.False(await view.EnsureHistoryDetailsAsync([broken, valid]).WaitAsync(Deadline));
        Assert.NotNull(broken.HistoryDetailError);
        Assert.True(broken.NeedsHistoryDetails);
        Assert.Equal(last.fPL, valid.fPL);
        Assert.Single(changes);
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
            var device = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
            device.SysResourceModel = new SysResourceModel { Id = 1, Code = "spec_unit" };
            device.Config = new ConfigSpectrum { Code = "spec_unit" };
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
