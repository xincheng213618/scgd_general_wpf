using ColorVision.UI.Tests;
using cvColorVision;
using Spectrum.Data;
using Spectrum.Models;
using SqlSugar;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Spectrum.Tests;

[Collection("LocalSpectrumDriver")]
public sealed class SpectrumHistoryDeletionTests
{
    [Fact]
    public Task HistoryQueryPublishesOnceOnTheRequestingDispatcherAndDropsStaleResults() => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new SpectrumHistoryFixture();
        using var db = fixture.OpenDatabase();
        var manager = fixture.Manager;
        var dispatcher = Dispatcher.CurrentDispatcher;
        db.Insertable(Enumerable.Range(0, 12).Select(_ => NewMeasurement()).ToArray()).ExecuteCommand();
        manager.Config.Count = 10;
        int resets = 0;
        manager.ViewResluts.CollectionChanged += (_, args) =>
        {
            Assert.True(dispatcher.CheckAccess());
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
        };

        Assert.True(await manager.QueryAsync());
        Assert.Equal(1, resets);
        Assert.Equal(10, manager.ViewResluts.Count);
        var previous = manager.ViewResluts[0];
        var older = manager.QueryAsync();
        manager.Config.Count = 4;
        var newest = manager.QueryAsync();
        Assert.False(await older);
        Assert.True(await newest);
        Assert.Equal(4, manager.ViewResluts.Count);
        Assert.Equal(2, resets);

        var stale = manager.QueryAsync();
        var latest = manager.SaveMeasurement(NewMeasurement(), null, null, new SpectrumMeasurementProfile());
        Assert.False(await stale);
        Assert.Same(latest, manager.ViewResluts[0]);
        Assert.NotSame(previous, manager.ViewResluts[0]);
        var queued = manager.QueryAsync();
        manager.ViewReslutsClear();
        Assert.False(await queued);
        Assert.Empty(manager.ViewResluts);
    });

    [Fact]
    public Task MalformedHistoryDoesNotClearLastSuccessfulQuery() => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new SpectrumHistoryFixture();
        using var db = fixture.OpenDatabase();
        var manager = fixture.Manager;
        db.Insertable(NewMeasurement()).ExecuteCommand();
        Assert.True(await manager.QueryAsync());
        var visible = Assert.Single(manager.ViewResluts);
        db.Ado.ExecuteCommand("UPDATE Sprectrum SET ColorParamJson = 'invalid-json'");
        await Assert.ThrowsAnyAsync<Newtonsoft.Json.JsonException>(() => manager.QueryAsync());
        Assert.Same(visible, Assert.Single(manager.ViewResluts));
    });

    [Fact]
    public void InvalidHistoricalJsonCannotDisableStartupAndSavingNewMeasurements() => WpfTestHost.Invoke(() =>
    {
        using var fixture = new SpectrumHistoryFixture();
        using var db = fixture.OpenDatabase();
        var corrupt = new SprectrumModel { ColorParamJson = "invalid-json" };
        int invalidId = db.Insertable(corrupt).ExecuteReturnIdentity();
        int goodId = db.Insertable(NewMeasurement()).ExecuteReturnIdentity();

        var restarted = new ViewResultManager();
        Assert.Equal(goodId, Assert.Single(restarted.ViewResluts).Id);
        Assert.Contains($"ID {invalidId}", restarted.HistoryWarning);
        var result = restarted.SaveMeasurement(NewMeasurement(), null, null, new SpectrumMeasurementProfile());
        Assert.True(result.Id > goodId);
        Assert.Equal("invalid-json", db.Queryable<SprectrumModel>().Single(x => x.Id == invalidId).ColorParamJson);
        Assert.Equal(3, db.Queryable<SprectrumModel>().Count());
        restarted.LoadAll(1);
        Assert.Empty(restarted.HistoryWarning);
        Assert.Equal(result.Id, Assert.Single(restarted.ViewResluts).Id);
    });

    [Fact]
    public void HistoryDecoderMatchesStoredSinglesAndSupportsLegacyNumbers()
    {
        var data = new COLOR_PARA
        {
            fPL = Enumerable.Range(0, 4001).Select(i => (float)Math.Sin(i * .001)).Concat(
                new[] { -0f, float.Epsilon, float.MaxValue, float.MinValue, float.NaN, float.PositiveInfinity, float.NegativeInfinity }).ToArray(),
            fRi = [-10.5f, 90, float.NaN], fSpect1 = 380, fSpect2 = 780, fInterval = 0.1f
        };
        string json = new SprectrumModel { ColorParam = data }.ColorParamJson;
        var expected = Newtonsoft.Json.JsonConvert.DeserializeObject<COLOR_PARA>(json);
        var model = new SprectrumModel { ColorParamJson = json };
        Assert.Equal(expected.fPL.Select(BitConverter.SingleToInt32Bits), model.ColorParam.fPL.Select(BitConverter.SingleToInt32Bits));
        Assert.Equal(expected.fRi, model.ColorParam.fRi);
        Assert.Equal(expected.fInterval, model.ColorParam.fInterval);
        model.ColorParamJson = """{'fPL': [NaN, 2.5], 'fSpect1': 381}""";
        Assert.Equal(381, model.ColorParam.fSpect1);
        Assert.True(float.IsNaN(model.ColorParam.fPL[0]));
        Assert.Equal(2.5f, model.ColorParam.fPL[1]);
    }

    [Fact]
    public void RecentQueryAndLiveRetentionShowNewestFirstWithoutDeletingHistory() => WpfTestHost.Invoke(() =>
    {
        using var fixture = new SpectrumHistoryFixture();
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
        using var fixture = new SpectrumHistoryFixture();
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
        using var fixture = new SpectrumHistoryFixture();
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
        using var fixture = new SpectrumHistoryFixture();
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
}
