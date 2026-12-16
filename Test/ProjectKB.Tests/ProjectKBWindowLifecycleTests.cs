using FlowEngineLib;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using SqlSugar;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Xunit;

namespace ProjectKB.Tests;

public sealed class ProjectKBWindowLifecycleTests
{
    [Fact]
    public async Task CommandThreadRespectsStationPreparationProcessingAndClose()
    {
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var window = (ProjectKBWindow)RuntimeHelpers.GetUninitializedObject(typeof(ProjectKBWindow));
        Assert.True(await Task.Run(window.CanStartFromCommand));
        Assert.True(window.TryReserveFlowStart());
        Assert.False(await Task.Run(window.CanStartFromCommand));
        Assert.False(window.TryReserveFlowStart()); // another button or Modbus trigger cannot take over
        Assert.False(await Task.Run(window.CanStartFromCommand));

        typeof(ProjectKBWindow).GetField("_isFlowLifecycleActive", fields)!.SetValue(window, false);
        Assert.True(await Task.Run(window.CanStartFromCommand));
        typeof(ProjectKBWindow).GetField("_isDisposed", fields)!.SetValue(window, true);
        Assert.False(await Task.Run(window.CanStartFromCommand));
        Assert.False(window.TryReserveFlowStart());
    }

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
    public void DetachResultListViewStopsTheClosedViewFromFollowingSharedSelection()
    {
        RunSta(() =>
        {
            ObservableCollection<string> items = ["first", "second"];
            SelectionState state = new();
            ListView closedView = CreateBoundList(items, state);
            closedView.ContextMenu = new ContextMenu();
            closedView.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy));

            int closedNotifications = 0;
            SelectionChangedEventHandler closedHandler = (_, _) => closedNotifications++;
            closedView.SelectionChanged += closedHandler;
            closedView.SelectedIndex = 0;
            PumpDataBinding();
            closedNotifications = 0;

            ProjectKBWindow.DetachResultListView(closedView, closedHandler);

            ListView currentView = CreateBoundList(items, state);
            int currentNotifications = 0;
            currentView.SelectionChanged += (_, _) => currentNotifications++;
            PumpDataBinding();
            currentNotifications = 0;

            currentView.SelectedIndex = 1;
            PumpDataBinding();

            Assert.Equal(0, closedNotifications);
            Assert.Equal(1, currentNotifications);
            Assert.Null(closedView.ItemsSource);
            Assert.Null(closedView.ContextMenu);
            Assert.Empty(closedView.CommandBindings);
            Assert.Null(BindingOperations.GetBindingExpression(closedView, Selector.SelectedIndexProperty));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnavailableHistorySelectionClearsThePreviousResultText(bool corruptPayload)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectKB-HistorySelection-");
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
                var previous = new KBItemMaster { SN = "SN-A", Items = [new() { Name = "A", Lv = 10 }] };
                var unreadable = new KBItemMaster { SN = "SN-B", Items = [new() { Name = "B", Lv = 20 }] };
                manager.Save(previous);
                manager.Save(unreadable);
                db.Ado.ExecuteCommand("UPDATE KBItemMaster SET ResultPayloadGzip = X'00FF00FF' WHERE Id = @id;", new SugarParameter("@id", unreadable.Id));
                manager.LoadAll();

                var details = new RichTextBox();
                var history = new ListView { ItemsSource = manager.ViewResluts };
                Exception? loadError = null;
                history.SelectionChanged += (_, _) =>
                {
                    var result = history.SelectedItem as KBItemMaster;
                    if (!ProjectKBWindow.TryLoadSelectedResult(result, details, manager.LoadResultPayload, out loadError))
                        return;
                    details.Document.Blocks.Clear();
                    details.AppendText(result.SN);
                };
                history.SelectedItem = manager.ViewResluts.Single(item => item.Id == previous.Id);
                Assert.Contains("SN-A", new TextRange(details.Document.ContentStart, details.Document.ContentEnd).Text);
                details.SelectAll();
                Assert.False(details.Selection.IsEmpty);

                history.SelectedItem = corruptPayload ? manager.ViewResluts.Single(item => item.Id == unreadable.Id) : null;

                Assert.Equal(corruptPayload, loadError != null);
                Assert.Empty(new TextRange(details.Document.ContentStart, details.Document.ContentEnd).Text.Trim());
                Assert.True(details.Selection.IsEmpty);
            });
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData("en-US", ".")]
    [InlineData("fr-FR", ",")]
    public void HistoryKeyDetailsPreserveClipboardColumnsAndFailureHighlight(string cultureName, string separator)
    {
        RunSta(() =>
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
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
                $"[]]\t6{separator}00\t5{separator}00%\t",
                $"[PASS]\t7{separator}00\t10{separator}00%\t",
                $"[LOW]\t2{separator}00\t12{separator}00%\tFail",
                $"[SAVED]\t8{separator}00\t8{separator}00%\tFail",
                $"[LAST]\t7{separator}00\t1{separator}00%\t",
            ];
            Assert.Equal(expectedLines, clipboardText.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));

            Run[] runs = paragraph.Inlines.Cast<Run>().ToArray();
            Assert.Equal(6, runs.Length);
            Assert.All(new[] { runs[2], runs[4] }, failure =>
            {
                Assert.Equal("Fail" + Environment.NewLine, failure.Text);
                Assert.Same(Brushes.Yellow, failure.Foreground);
                Assert.Equal(FontWeights.Bold, failure.FontWeight);
                Assert.Equal(runs[0].FontSize, failure.FontSize);
            });
            Assert.All(new[] { runs[0], runs[1], runs[3], runs[5] }, normal =>
            {
                Assert.Same(Brushes.Black, normal.Foreground);
                Assert.Equal(FontWeights.Normal, normal.FontWeight);
            });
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

    private static ListView CreateBoundList(ObservableCollection<string> items, SelectionState state)
    {
        ListView listView = new() { ItemsSource = items };
        BindingOperations.SetBinding(listView, Selector.SelectedIndexProperty, new Binding(nameof(SelectionState.SelectedIndex))
        {
            Source = state,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        return listView;
    }

    private static void PumpDataBinding()
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
    }

    private sealed class SelectionState : INotifyPropertyChanged
    {
        public int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                if (_selectedIndex == value) return;
                _selectedIndex = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedIndex)));
            }
        }
        private int _selectedIndex = -1;

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
