using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using ColorVision.Themes;
using SqlSugar;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class SpectrumHistoryQueryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public Task ExposureColumnUsesDisplayedIpAndUpdatesExistingRows() => WithAdvancedHistory(async view =>
    {
        var list = (ListView)view.FindName("listView1");
        var columns = ((GridView)list.View).Columns;
        Assert.Contains(columns, column => Equals(column.Header, "IP"));
        var exposure = Assert.Single(columns, column => Equals(column.Header, EngineLocalization.Get("Spectrum_ExposureStatus")));

        ViewSpectrum.Config.Height = 360;
        // 6553 and 58982 fall just outside the limits before rounding to 10% and 90%.
        foreach (float? peak in new float?[] { 65876, 6553, 58982, 0, null, float.NaN })
            view.ViewResults.Add(ViewResultSpectrum.CreateHistorySummary(new SpectumResultEntity { fIp = peak }, null));
        view.ViewResults.Add(ViewResultSpectrum.CreateHistorySummary(new SpectumResultEntity { fIp = 65535 }, null, "failed"));
        list.Measure(new Size(900, 360));
        list.Arrange(new Rect(0, 0, 900, 360));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        string Status(int index)
        {
            var row = list.ItemContainerGenerator.ContainerFromIndex(index);
            var presenter = ViewHelper.FindVisualChild<GridViewRowPresenter>(row);
            return CellText(VisualTreeHelper.GetChild(presenter, columns.IndexOf(exposure)));
        }

        static string CellText(DependencyObject node) => node is TextBlock text ? text.Text :
            string.Concat(Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(node)).Select(i => CellText(VisualTreeHelper.GetChild(node, i))));

        string normal = EngineLocalization.Get("正常");
        string under = EngineLocalization.Get("欠曝");
        string over = EngineLocalization.Get("过曝");
        Assert.Contains(over, Status(0));
        Assert.Contains(normal, Status(1));
        Assert.Contains(normal, Status(2));
        Assert.Contains(under, Status(3));
        foreach (var index in new[] { 4, 5, 6 })
        {
            var unknown = Status(index);
            Assert.NotEmpty(unknown);
            Assert.DoesNotContain(new[] { normal, under, over }, state => unknown.Contains(state));
        }
        ViewSpectrum.Config.UnderexposureThreshold = 11;
        ViewSpectrum.Config.OverexposureThreshold = 89;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Contains(under, Status(1));
        Assert.Contains(over, Status(2));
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
    public Task LateDetailsCannotPopulateClearedHistory() => WithAdvancedHistory(async view =>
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
            view.Clear();
        }
        finally { release.TrySetResult(); }
        Assert.False(await load.WaitAsync(Deadline));
        Assert.True(row.NeedsHistoryDetails);
        Assert.Empty(view.ViewResults);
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
