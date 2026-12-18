using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using SqlSugar;

namespace ColorVision.UI.Tests;

public sealed partial class CalibrationResultOwnershipTests
{
    [Fact]
    public Task RecentHistoryFiltersByCalibrationOwnerBeforePagingAcrossDatabases() => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new Fixture();
        string cameraCode = fixture.SeedHistory();
        var view = fixture.FirstView;

        await view.LoadRecentHistoryAsync().WaitAsync(Deadline);

        Assert.Equal(new[] { "original-calibrated-camera", "original-with-legacy-parameters", "original-first" },
            view.ViewResults.Select(row => row.ResultMsg));
        Assert.All(view.ViewResults, row => Assert.Same(fixture.Original, row.DatabaseEndpoint));
        Assert.Equal(cameraCode, view.ViewResults[0].DeviceCode);
        int calibratedId = view.ViewResults[0].Id;

        fixture.SwitchDatabase();
        await view.LoadRecentHistoryAsync().WaitAsync(Deadline);

        Assert.Equal(new[] { "replacement-calibrated-camera", "replacement-with-legacy-parameters", "replacement-first" },
            view.ViewResults.Select(row => row.ResultMsg));
        var replacement = view.ViewResults[0];
        Assert.Equal(calibratedId, replacement.Id);
        Assert.Equal("replacement-calibrated-camera", replacement.ResultMsg);
        Assert.All(view.ViewResults, row => Assert.Same(fixture.Replacement, row.DatabaseEndpoint));
        Assert.Equal(1, fixture.OriginalReads);
        Assert.Equal(1, fixture.ReplacementReads);
    });

    [Fact]
    public Task AdvancedHistorySharesScopeAndKeepsNewerResultsWhenItFinishesLate() => WpfTestHost.Invoke(async () =>
    {
        using var fixture = new Fixture();
        string cameraCode = fixture.SeedHistory();
        var view = fixture.FirstView;
        var advanced = view.CreateHistoryQuery(out Action finishQuery);
        using var dialogDb = advanced.Db;
        try
        {
            Assert.True(advanced.IsReadOnly);
            Assert.False(advanced.DeleteAllCommand.CanExecute(null));
            Assert.False(advanced.TruncateTableCommand.CanExecute(null));
            int rowCount = fixture.CountHistoryRows("original");
            advanced.DeleteAllCommand.Execute(null);
            advanced.TruncateTableCommand.Execute(null);
            advanced.DeleteAll();
            advanced.TruncateTable();
            Assert.Equal(rowCount, fixture.CountHistoryRows("original"));

            advanced.QueryConfig.Count = 1;
            advanced.QueryConfig.OrderByType = OrderByType.Desc;
            advanced.AddPropertyInfo(typeof(MeasureResultImgModel).GetProperty(nameof(MeasureResultImgModel.DeviceCode))!);
            QueryCondition filter = Assert.Single(advanced.QueryConditions);
            filter.InputText = fixture.Second.Code;
            await advanced.QueryDBAsync(CancellationToken.None).WaitAsync(Deadline);
            Assert.Empty(view.ViewResults);

            filter.InputText = cameraCode;
            await advanced.QueryDBAsync(CancellationToken.None).WaitAsync(Deadline);
            Assert.Equal("original-calibrated-camera", Assert.Single(view.ViewResults).ResultMsg);

            var converted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            advanced.PreQuery += (_, _) =>
            {
                var convert = advanced.BatchConverter!;
                advanced.BatchConverter = rows =>
                {
                    Assert.False(view.Dispatcher.CheckAccess());
                    ViewResultImage[] prepared = convert(rows).ToArray();
                    Assert.Equal("original-calibrated-camera", Assert.Single(prepared).ResultMsg);
                    converted.SetResult();
                    release.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
                    return prepared;
                };
            };
            Task oldRequest = advanced.QueryDBAsync(CancellationToken.None);
            ViewResultImage latest;
            try
            {
                await converted.Task.WaitAsync(Deadline);
                await view.LoadRecentHistoryAsync().WaitAsync(Deadline);
                Assert.Equal(3, view.ViewResults.Count);
                latest = view.ViewResults[0];
                Assert.Equal("original-calibrated-camera", latest.ResultMsg);
            }
            finally { release.TrySetResult(); }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => oldRequest.WaitAsync(Deadline));
            Assert.Equal(3, view.ViewResults.Count);
            Assert.Same(latest, view.ViewResults[0]);
            Assert.Equal(0, fixture.ReplacementReads);
        }
        finally { finishQuery(); }
    });
}
