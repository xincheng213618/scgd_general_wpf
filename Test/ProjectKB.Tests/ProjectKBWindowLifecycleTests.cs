using FlowEngineLib;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using SqlSugar;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Xunit;

namespace ProjectKB.Tests;

public sealed class ProjectKBWindowLifecycleTests
{
    [Fact]
    public async Task SelectionRefreshWaitsForTheCapturedRunAndAppliesOnlyTheLatestGraph()
    {
        var refresh = new KBFlowGraphRefresh();
        var preprocessing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> graphLoads = [];
        string selectedGraph = "A";
        string capturedGraph = selectedGraph;
        Task<string> dispatch = PrepareAndDispatchAsync();

        selectedGraph = "intermediate selection";
        Task firstRefresh = refresh.RequestAsync(runInProgress: true, LoadSelectedGraph);
        selectedGraph = "B";
        Task latestRefresh = refresh.RequestAsync(runInProgress: true, LoadSelectedGraph);
        Assert.Same(firstRefresh, latestRefresh);
        Assert.False(latestRefresh.IsCompleted);
        Assert.Equal("A", Assert.Single(graphLoads));

        preprocessing.SetResult();
        Assert.Equal("A", await dispatch);
        refresh.ApplyPending(runInProgress: true, LoadSelectedGraph);
        Assert.False(latestRefresh.IsCompleted);
        Assert.Equal("A", Assert.Single(graphLoads));

        refresh.ApplyPending(runInProgress: false, LoadSelectedGraph);
        await latestRefresh;
        refresh.ApplyPending(runInProgress: false, LoadSelectedGraph);
        Assert.Equal(new[] { "A", "B" }, graphLoads);

        async Task<string> PrepareAndDispatchAsync()
        {
            graphLoads.Add(capturedGraph);
            await preprocessing.Task;
            return graphLoads[^1];
        }

        void LoadSelectedGraph() => graphLoads.Add(selectedGraph);
    }

    [Fact]
    public async Task ClosingDiscardsTheDeferredGraphWithoutLoadingIt()
    {
        var refresh = new KBFlowGraphRefresh();
        int loads = 0;
        Task pending = refresh.RequestAsync(runInProgress: true, () => loads++);

        refresh.Close();
        await pending;
        refresh.ApplyPending(runInProgress: false, () => loads++);

        Assert.Equal(0, loads);
    }

    [Fact]
    public void HistoryKeyDetailsPreserveClipboardColumnsWithDecimalCommas()
    {
        RunSta(() =>
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var result = new KBItemMaster
            {
                Items =
                [
                    new() { Name = "]", Lv = 6, Lc = 0.05, Result = true },
                    new() { Name = "PASS", Lv = 7, Lc = 0.10, Result = true },
                    new() { Name = "LOW", Lv = 2, Lc = 0.12, Result = true },
                    new() { Name = "SAVED", Lv = 8, Lc = 0.08, Result = false },
                    new() { Name = "LAST", Lv = 7, Lc = 0.01, Result = true },
                ],
            };
            var recipe = new KBRecipeConfig { EnableKeyLvLimit = true, MinKeyLv = 4, MaxKeyLv = 10, EnableKeyLcLimit = false };
            Paragraph paragraph = ProjectKBWindow.CreateKeyDetailsParagraph(result, recipe, Brushes.Black);
            var document = new FlowDocument(paragraph);
            var plainText = new TextRange(document.ContentStart, document.ContentEnd).Text;
            string clipboardText = ProjectKBWindow.FormatOutputTextForClipboard(plainText);
            string[] expectedLines =
            [
                "按键 (PT)\t亮度 (Lv)\t局部对比度 (LC)\t结果 (Result)",
                "[]]\t6,00\t5,00%\t",
                "[PASS]\t7,00\t10,00%\t",
                "[LOW]\t2,00\t12,00%\tFail",
                "[SAVED]\t8,00\t8,00%\tFail",
                "[LAST]\t7,00\t1,00%\t",
            ];
            Assert.Equal(expectedLines, clipboardText.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoryPreviewSkipsInvalidKeyRectanglesAndKeepsTheMeasurements(bool recordedNeighborhood)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-HistoryKeyGeometry-");
        try
        {
            RunSta(() =>
            {
                using var db = new SqlSugarClient(new ConnectionConfig
                {
                    ConnectionString = $"Data Source={Path.Combine(directory.FullName, "history.db")};Pooling=False",
                    DbType = DbType.Sqlite,
                    IsAutoCloseConnection = true,
                });
                using var manager = new ViewResultManager(new ViewResultManagerConfig { AutoRefresh = false }, db);
                var historical = new KBItemMaster
                {
                    SN = "HISTORICAL", FlowStatus = FlowStatus.Completed, Result = true,
                    KeyLcNeighborhoodVersion = recordedNeighborhood ? 2 : null,
                    KeyLcNeighborhoodRadiusMm = recordedNeighborhood ? 10 : null,
                    KeyLcPixelsPerMillimeter = recordedNeighborhood ? 10 : null,
                    Items =
                    [
                        new() { Name = "MISSING", Lv = 7, Lc = 0.2 },
                        new() { Name = "NEGATIVE", Lv = 8, Lc = 0.2, KBKeyRect = new KBKeyRect { X = 20, Y = 20, Width = -1, Height = 10 } },
                        new() { Name = "ZERO", Lv = 9, Lc = 0.2, KBKeyRect = new KBKeyRect { X = 20, Y = 20, Width = 10, Height = 0 } },
                        new() { Name = "TARGET", Lv = 10, Lc = 0.2, KBKeyRect = new KBKeyRect { X = 20, Y = 20, Width = 20, Height = 10 } },
                        new() { Name = "NEIGHBOR", Lv = 11, Lc = 0.2, KBKeyRect = new KBKeyRect { X = 45, Y = 20, Width = 8, Height = 9 } },
                    ],
                };
                manager.Save(historical);
                manager.LoadAll();
                KBItemMaster selected = Assert.Single(manager.ViewResluts);
                manager.LoadCsvExportPayload(selected);

                using var canvas = new DrawCanvas();
                Dictionary<KBItem, DVRectangle> visuals = [];
                ProjectKBWindow.RenderHistoryKeyOverlays(selected, canvas, visuals);
                Assert.Equal(2, canvas.Visuals.Count);
                Assert.Equal(new[] { "TARGET", "NEIGHBOR" }, visuals.Keys.Select(item => item.Name));
                KBItem target = Assert.Single(selected.Items, item => item.Name == "TARGET");
                Assert.Same(target, ProjectKBWindow.HitTestDisplayedKey(visuals, new Point(22, 22)));
                Assert.Null(ProjectKBWindow.HitTestDisplayedKey(visuals, new Point(1, 1)));
                KBItem neighbor = Assert.Single(ProjectKBWindow.GetDisplayedLcNeighbors(selected, visuals.Keys, target,
                    out _, out _, out string neighborhoodMode));
                Assert.Equal("NEIGHBOR", neighbor.Name);
                Assert.StartsWith(recordedNeighborhood ? "CenterDistance/" : "Legacy/", neighborhoodMode);

                string csvPath = Path.Combine(directory.FullName, "history.csv");
                selected.SaveCsv(csvPath, KBCsvDataType.Lv);
                string[] rows = File.ReadAllLines(csvPath);
                string[] headers = rows[0].Split(',');
                string[] values = rows[1].Split(',');
                Assert.Equal("7.00", values[Array.IndexOf(headers, "MISSING")]);
                Assert.Equal("8.00", values[Array.IndexOf(headers, "NEGATIVE")]);
                Assert.Equal("9.00", values[Array.IndexOf(headers, "ZERO")]);
            });
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        Assert.True(thread.TrySetApartmentState(ApartmentState.STA));
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "STA lifecycle test did not finish.");

        if (failure != null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
